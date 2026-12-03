using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal sealed class InterviewRuntime(Settings settings, IHttpClientFactory clients, ILogger<InterviewRuntime> log)
{
    private static readonly JsonObject Prompts = Wire.AssetObject("interview.json");
    private static readonly Dictionary<string, ContractSchema> Inputs = new[] { "interviewer", "evaluator" }
        .ToDictionary(operation => operation, operation => new ContractSchema(Wire.AssetObject($"{operation}_input.schema.json")));
    private static readonly Dictionary<string, ContractSchema> Outputs = new[] { "interviewer", "evaluator" }
        .ToDictionary(operation => operation, operation => new ContractSchema(Prompts[operation]!["schema"]!.AsObject()));

    internal async Task<IResult> Run(HttpContext http, string operation)
    {
        var state = new OperationState(operation);
        http.Response.Headers["X-Correlation-ID"] = state.Correlation;
        var status = 200;
        string? failure = null;
        try
        {
            if (!HttpMethods.IsPost(http.Request.Method) || !Wire.IsJson(http.Request.ContentType))
                throw new MlError("INVALID_INPUT");

            JsonObject request;
            try
            {
                using var buffer = new MemoryStream();
                await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
                request = Wire.Parse(buffer.ToArray()) as JsonObject ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new MlError("INVALID_INPUT");
            }

            var deadline = Validate(request, operation);
            state.Configure(settings.RequestTimeout, deadline);
            var isInterviewer = operation == "interviewer";
            var result = isInterviewer && CompareCounters(request) >= 0
                ? new JsonObject { ["action"] = "complete", ["message"] = null }
                : await Generate(request, state, http.RequestAborted);
            result["meta"] = state.Meta();
            // The final serialization belongs to the same budget as inference.
            var bytes = Wire.Serialize(result);
            state.Remaining();
            return new WireResponse(bytes, 200);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            failure = "cancelled";
            throw;
        }
        catch (MlError error)
        {
            failure = error.Code;
            status = error.Definition.Status;
            return Error(http, state, error);
        }
        catch (Exception exception)
        {
            failure = "ML_INTERNAL_ERROR";
            status = 500;
            log.LogError("operation={Operation} exception_type={Type}", operation, exception.GetType().Name);
            return Error(http, state, new MlError("INTERNAL_ERROR"));
        }
        finally
        {
            log.LogInformation(
                "operation={Operation} correlation_id={CorrelationId} status={Status} error_code={ErrorCode} duration_ms={Duration} provider_attempts={Attempts}",
                operation, state.Correlation, failure == "cancelled" ? null : status, failure, state.Elapsed, state.Attempts.Count);
        }
    }

    private static IResult Error(HttpContext http, OperationState context, MlError error)
    {
        var details = new JsonObject
        {
            ["operation"] = context.Name,
            ["retryable"] = error.Definition.Retryable,
            ["correlation_id"] = context.Correlation,
            ["provider_attempts"] = context.Attempts.Count
        };
        if (error.RetryAfter is { } retry)
        {
            details["retry_after_seconds"] = retry;
            http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        }
        return Wire.Result(new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = error.Code,
                ["message"] = error.Definition.Message,
                ["details"] = details
            },
            ["meta"] = context.Meta()
        }, error.Definition.Status);
    }

    private static DateTimeOffset? Validate(JsonObject request, string operation)
    {
        if (request["dialogue"] is JsonArray dialogue)
            foreach (var message in dialogue.OfType<JsonObject>())
                if (message["role"].Text() is "Candidate" or "Interviewer")
                    message["role"] = message["role"].Text()!.ToLowerInvariant();
        if (operation == "evaluator" && request["target_level"].Text() is "Junior" or "Middle" or "Senior")
            request["target_level"] = request["target_level"].Text()!.ToLowerInvariant();
        if (Inputs[operation].Issues(request).Count != 0)
            throw new MlError("INVALID_INPUT");

        DateTimeOffset? deadline = null;
        if (request.ContainsKey("deadline_at"))
        {
            var text = request["deadline_at"].Text()!.ToUpperInvariant();
            var point = text.IndexOf('.');
            if (point >= 0)
            {
                var suffix = text.EndsWith('Z') ? text.Length - 1 : text.Length - 6;
                if (suffix - point > 7)
                    text = text[..(point + 7)] + text[suffix..];
            }
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new MlError("INVALID_INPUT");
            deadline = parsed;
        }

        var criteria = request["criteria"]!.AsArray();
        if (criteria.Select(criterion => criterion!["criterion_id"].Text()).Distinct().Count() != criteria.Count)
            throw new MlError("INVALID_INPUT");

        if (operation == "evaluator")
        {
            foreach (var criterion in criteria)
            {
                var anchors = criterion!["anchors"]!.AsArray();
                if (!anchors.Select(anchor => anchor!["score"].Number()).Order().SequenceEqual(
                    Enumerable.Range(0, anchors.Count).Select(score => (decimal?)score)))
                    throw new MlError("INVALID_INPUT");
            }
            if (!request["dialogue"]!.AsArray().Any(message => message!["role"].Text() == "candidate"))
                throw new MlError("NOTHING_TO_EVALUATE");
        }
        return deadline;
    }

    private static int CompareCounters(JsonObject request) =>
        BigInteger.Parse(request["follow_up_count"]!.ToJsonString(), CultureInfo.InvariantCulture).CompareTo(
            BigInteger.Parse(request["max_follow_ups"]!.ToJsonString(), CultureInfo.InvariantCulture));

    private async Task<JsonObject> Generate(JsonObject request, OperationState state, CancellationToken aborted)
    {
        var prompt = Prompts[state.Name]!.AsObject();
        var format = prompt[settings.Provider]!;
        var trusted = TrustedConfig(request, state.Name);
        var messages = new JsonArray(
            Message("system", prompt["prompt"].Text()!),
            Message("system", "Trusted task configuration:\n" + CheckpointJson.Format(trusted)),
            Message("system", format["instruction"].Text()!));
        foreach (var turn in request["dialogue"]!.AsArray())
            messages.Add(Message(turn!["role"].Text() == "candidate" ? "user" : "assistant", turn["content"].Text()!));

        using var budget = Wire.Timeout(aborted, state.Remaining());
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var content = await Complete(state, messages, format["format"]!, budget.Token, aborted);
                state.Remaining();
                JsonNode? result;
                try
                {
                    result = Wire.Parse(content);
                }
                catch (JsonException)
                {
                    throw new MlError("SCHEMA_ERROR", issue: "json_syntax");
                }
                if (result is not JsonObject output)
                    throw new MlError("SCHEMA_ERROR", issue: result is null ? "root_null" : "root_type");
                if (Outputs[state.Name].Issues(output).Count != 0)
                    throw new MlError("SCHEMA_ERROR", issue: "schema");
                if (output["criteria"] is JsonArray evaluated)
                {
                    if (evaluated.Select(item => item!["criterion_id"].Text()).Distinct().Count() != evaluated.Count ||
                        evaluated.Any(item => !Unique(item!["evidence"]!.AsArray())))
                        throw new MlError("SCHEMA_ERROR", issue: "schema");
                    if (!EvaluationMatches(request, output))
                        throw new MlError("SCHEMA_ERROR", issue: "domain");
                }
                state.Remaining();
                return output;
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                throw new MlError("TIMEOUT");
            }
            catch (MlError error) when (attempt == 1 && error.Definition.Repairable)
            {
                state.Remaining();
                messages.Insert(3, Message("system", "Предыдущий результат нарушил контракт ответа. " +
                    $"Код нарушения: {error.Code}. Верни новый результат строго по исходной trusted configuration " +
                    "и JSON Schema. Соблюдай action/message и status/score/evidence. " +
                    "Не добавляй посторонние поля. " + RepairHint(error)));
            }
        }
        throw new InvalidOperationException("No generation result");
    }

    private static JsonObject TrustedConfig(JsonObject request, string operation)
    {
        var result = new JsonObject { ["question"] = request["question"]?.DeepClone() };
        if (operation == "evaluator")
        {
            result["target_level"] = request["target_level"]?.DeepClone();
            result["reference_answer"] = request["reference_answer"]?.DeepClone();
        }
        result["criteria"] = new JsonArray(request["criteria"]!.AsArray().Select(criterion =>
        {
            var item = new JsonObject
            {
                ["criterion_id"] = criterion!["criterion_id"]?.DeepClone(),
                ["description"] = criterion["description"]?.DeepClone()
            };
            if (criterion["anchors"] is JsonArray anchors)
                item["anchors"] = new JsonArray(anchors.Select(anchor => (JsonNode)new JsonObject
                {
                    ["score"] = anchor!["score"]?.DeepClone(),
                    ["description"] = anchor["description"]?.DeepClone()
                }).ToArray());
            return (JsonNode)item;
        }).ToArray());
        if (operation == "interviewer")
        {
            result["follow_up_count"] = request["follow_up_count"]?.DeepClone();
            result["max_follow_ups"] = request["max_follow_ups"]?.DeepClone();
        }
        return result;
    }

    private async Task<string> Complete(OperationState state, JsonArray messages, JsonNode format,
        CancellationToken token, CancellationToken aborted)
    {
        if (settings.OpenRouterKey.Length == 0)
            throw new MlError("PROVIDER_NOT_CONFIGURED");
        var payload = new JsonObject
        {
            ["model"] = settings.Model,
            ["messages"] = messages.DeepClone(),
            ["temperature"] = state.Name == "interviewer" ? 0.2 : 0.0,
            ["provider"] = new JsonObject
            {
                ["order"] = new JsonArray(JsonValue.Create(settings.Provider)),
                ["allow_fallbacks"] = false,
                ["require_parameters"] = true
            },
            ["reasoning"] = new JsonObject { ["enabled"] = false },
            ["response_format"] = format.DeepClone()
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, settings.OpenRouterEndpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenRouterKey);
        message.Content = new ByteArrayContent(Wire.Serialize(payload));
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var call = Wire.Timeout(token, settings.ProviderTimeout);
        var usage = new Attempt();
        state.Attempts.Add(usage);
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        string? finish = null;
        try
        {
            using var client = clients.CreateClient("interview");
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, call.Token);
            status = (int)response.StatusCode;
            JsonNode? value;
            try
            {
                value = Wire.Parse(await response.Content.ReadAsByteArrayAsync(call.Token));
            }
            catch (JsonException)
            {
                value = null;
            }
            usage.Record(value.Field("usage"));
            if (!response.IsSuccessStatusCode || value is JsonObject envelope && envelope.ContainsKey("error"))
                throw UpstreamError(status.Value, value.Field("error"), response);

            if (value.Field("choices") is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
                throw new MlError("INVALID_RESPONSE");
            if (choice.ContainsKey("error"))
                throw UpstreamError(200, choice["error"], response);

            finish = choice["finish_reason"].Text();
            var completion = choice["message"] as JsonObject;
            var refusal = completion?["refusal"];
            if (finish == "content_filter" || refusal.IsTrue() || !string.IsNullOrWhiteSpace(refusal.Text()))
                throw new MlError("POLICY_REFUSAL");
            if (finish == "length")
                throw new MlError("OUTPUT_TRUNCATED");
            if (finish != "stop" || completion is null || !completion.TryGetPropertyValue("content", out var content) ||
                completion.TryGetPropertyValue("role", out var role) && role.Text() != "assistant")
                throw new MlError("INVALID_RESPONSE");
            if (content is null || content.Text() is { } text && string.IsNullOrWhiteSpace(text))
                throw new MlError("EMPTY_RESPONSE");
            return content.Text() ?? throw new MlError("INVALID_RESPONSE");
        }
        catch (HttpRequestException error)
        {
            throw new MlError(error.HttpRequestError is HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded
                ? "INVALID_RESPONSE" : "UNAVAILABLE");
        }
        catch (HttpIOException)
        {
            throw new MlError("INVALID_RESPONSE");
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            throw new MlError("TIMEOUT");
        }
        finally
        {
            log.LogInformation(
                "operation={Operation} correlation_id={CorrelationId} model={Model} provider={Provider} attempt={Attempt} http_status={Status} finish_reason={Finish} latency_ms={Latency}",
                state.Name, state.Correlation, settings.Model, settings.Provider, state.Attempts.Count,
                status, finish is "stop" or "length" or "content_filter" or "error" or "tool_calls" ? finish : null,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static readonly HashSet<string> Auth = ["invalid_api_key", "authentication_error", "permission_denied",
        "access_denied", "region_not_supported", "country_not_supported", "provider_access_denied"];
    private static readonly HashSet<string> Quota = ["insufficient_quota", "quota_exceeded", "insufficient_credits",
        "insufficient_balance", "billing_hard_limit_reached", "payment_required"];
    private static readonly HashSet<string> Config = ["model_not_found", "invalid_model", "invalid_provider",
        "invalid_request_error", "unsupported_parameter", "unsupported_model", "no_endpoints_found"];
    private static readonly HashSet<string> ConfigParams =
        ["model", "provider", "response_format", "temperature", "reasoning", "route", "endpoint"];

    private static MlError UpstreamError(int status, JsonNode? error, HttpResponseMessage response)
    {
        var code = error.Field("code");
        var type = error.Field("type").Text()?.ToLowerInvariant();
        var signal = code.Text()?.ToLowerInvariant();
        var statuses = new HashSet<int> { status };
        if (code.IsInteger() && code.Number() is >= 400 and <= 599)
            statuses.Add((int)code.Number()!.Value);
        else if (signal is { Length: 3 } && int.TryParse(signal, NumberStyles.None, CultureInfo.InvariantCulture, out var upstream)
            && upstream is >= 400 and <= 599)
            statuses.Add(upstream);
        bool Has(HashSet<string> list) => list.Contains(type ?? "") || list.Contains(signal ?? "");
        if (Has(Auth) || statuses.Overlaps([401, 403]))
            return new MlError("PROVIDER_AUTH_ERROR");
        if (Has(Quota) || statuses.Contains(402))
            return new MlError("PROVIDER_QUOTA_EXCEEDED");
        if (Has(Config) || statuses.Overlaps([400, 404, 422]) && ConfigParams.Contains(error.Field("param").Text() ?? ""))
            return new MlError("PROVIDER_CONFIG_ERROR");
        if (statuses.Overlaps([408, 504]))
            return new MlError("TIMEOUT");
        if (statuses.Contains(429))
            return new MlError("RATE_LIMITED", Wire.RetryAfter(response));
        return new MlError(statuses.Any(number => number >= 500) ? "UNAVAILABLE" : "INVALID_RESPONSE");
    }

    private static bool EvaluationMatches(JsonObject request, JsonObject output)
    {
        var rubric = request["criteria"]!.AsArray().ToDictionary(item => item!["criterion_id"].Text()!);
        var messages = request["dialogue"]!.AsArray().Where(item => item!["role"].Text() == "candidate")
            .Select(item => item!["content"].Text()!).ToArray();
        var evaluations = output["criteria"]!.AsArray();
        if (evaluations.Count != rubric.Count)
            return false;

        foreach (var item in evaluations)
        {
            if (!rubric.TryGetValue(item!["criterion_id"].Text()!, out var criterion))
                return false;
            var maximum = criterion!["anchors"]!.AsArray().Count - 1;
            var score = item["score"].Number();
            if (score is null || score > maximum)
                return false;
            if (item["status"].Text() == "correct" && score != maximum ||
                item["status"].Text() == "partial" && score >= maximum)
                return false;
            if (item["evidence"]!.AsArray().Any(evidence =>
                !messages.Any(text => text.Contains(evidence.Text()!, StringComparison.Ordinal))))
                return false;
        }
        return true;
    }

    private static bool Unique(JsonArray values) =>
        values.Select(value => value.Text()).Distinct().Count() == values.Count;

    private static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };

    private static string RepairHint(MlError error) => (error.Issue ?? error.Code) switch
    {
        "ML_EMPTY_RESPONSE" => "Сформируй ответ целиком. Не оставляй content пустым.",
        "ML_OUTPUT_TRUNCATED" => "Сделай формулировки короче, но сохрани все обязательные поля.",
        "json_syntax" => "Проверь кавычки, запятые и закрывающие скобки JSON.",
        "root_null" => "Верни объект целиком. null допустим только в предусмотренном поле.",
        "root_type" => "Объект верхнего уровня обязателен. Не возвращай массив или скаляр.",
        "schema" => "Заполни обязательные поля и проверь их типы по схеме.",
        "domain" => "Проверь точный набор criterion_id, score по anchors, согласованность status и evidence. Цитируй только дословный фрагмент реплики кандидата.",
        _ => ""
    };

    private sealed class OperationState(string name)
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly DateTimeOffset received = DateTimeOffset.UtcNow;
        private TimeSpan budget;
        internal string Name { get; } = name;
        internal string Correlation { get; } = Guid.NewGuid().ToString("N");
        internal List<Attempt> Attempts { get; } = [];
        internal long Elapsed => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        internal void Configure(TimeSpan local, DateTimeOffset? deadline)
        {
            budget = deadline is { } ends ? Min(local, ends - received - TimeSpan.FromSeconds(5)) : local;
            Remaining();
        }

        internal TimeSpan Remaining()
        {
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : throw new MlError("TIMEOUT");
        }

        private JsonNode? Total(Func<Attempt, BigInteger?> select, bool reasoning = false)
        {
            if (Attempts.Count == 0)
                return reasoning ? null : JsonValue.Create(0);
            var sum = BigInteger.Zero;
            foreach (var attempt in Attempts)
            {
                if (select(attempt) is not { } value)
                    return null;
                sum += value;
            }
            return Wire.Parse(sum.ToString(CultureInfo.InvariantCulture));
        }

        internal JsonObject Meta() => new()
        {
            ["duration_ms"] = Elapsed,
            ["provider_attempts"] = Attempts.Count,
            ["prompt_tokens"] = Total(attempt => attempt.Prompt),
            ["completion_tokens"] = Total(attempt => attempt.Completion),
            ["reasoning_tokens"] = Total(attempt => attempt.Reasoning, reasoning: true)
        };

        private static TimeSpan Min(TimeSpan first, TimeSpan second) => first < second ? first : second;
    }

    private sealed class Attempt
    {
        internal BigInteger? Prompt { get; private set; }
        internal BigInteger? Completion { get; private set; }
        internal BigInteger? Reasoning { get; private set; }

        internal void Record(JsonNode? usage)
        {
            Prompt = Tokens(usage.Field("prompt_tokens"));
            Completion = Tokens(usage.Field("completion_tokens"));
            Reasoning = Tokens(usage.Field("completion_tokens_details").Field("reasoning_tokens"));
        }

        private static BigInteger? Tokens(JsonNode? value) =>
            value.IsInteger() && BigInteger.TryParse(value!.ToJsonString(), CultureInfo.InvariantCulture, out var count) &&
            count >= BigInteger.Zero ? count : null;
    }
}

internal sealed record MlErrorDefinition(int Status, string Message, bool Retryable = false, bool Repairable = false);

internal sealed class MlError(string code, int? retryAfter = null, string? issue = null) : Exception(code)
{
    private static readonly Dictionary<string, MlErrorDefinition> Errors = new()
    {
        ["INVALID_INPUT"] = new(422, "Invalid ML request"),
        ["NOTHING_TO_EVALUATE"] = new(422, "No candidate answer to evaluate"),
        ["PROVIDER_NOT_CONFIGURED"] = new(503, "OPENROUTER_API_KEY is not configured"),
        ["PROVIDER_AUTH_ERROR"] = new(503, "ML provider access denied"),
        ["PROVIDER_QUOTA_EXCEEDED"] = new(503, "ML provider quota exceeded"),
        ["PROVIDER_CONFIG_ERROR"] = new(503, "Invalid ML provider configuration"),
        ["RATE_LIMITED"] = new(503, "ML provider rate limited the request", true),
        ["UNAVAILABLE"] = new(503, "ML provider is unavailable", true),
        ["QUEUE_FULL"] = new(503, "ML queue is full", true),
        ["TIMEOUT"] = new(504, "ML provider request timed out", true),
        ["QUEUE_TIMEOUT"] = new(504, "ML queue deadline exceeded", true),
        ["EMPTY_RESPONSE"] = new(502, "ML provider returned empty content", Repairable: true),
        ["OUTPUT_TRUNCATED"] = new(502, "ML output was truncated", Repairable: true),
        ["SCHEMA_ERROR"] = new(502, "ML output violated the result contract", Repairable: true),
        ["INVALID_RESPONSE"] = new(502, "ML provider returned an invalid response"),
        ["POLICY_REFUSAL"] = new(422, "ML provider refused the request"),
        ["INTERNAL_ERROR"] = new(500, "Internal ML service error")
    };

    internal string Code { get; } = "ML_" + code;
    internal MlErrorDefinition Definition { get; } = Errors[code];
    internal int? RetryAfter { get; } = retryAfter;
    internal string? Issue { get; } = issue;
}
