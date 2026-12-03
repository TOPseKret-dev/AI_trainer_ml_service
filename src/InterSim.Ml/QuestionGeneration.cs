using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace InterSim.Ml;

internal sealed class QuestionGeneration(Settings settings, IHttpClientFactory clients, ILogger<QuestionGeneration> log)
{
    private const int BodyLimit = 262144;

    internal async Task<IResult> Run(HttpContext http)
    {
        var correlation = Guid.NewGuid().ToString("N");
        http.Response.Headers["X-Correlation-ID"] = correlation;
        string? id = null;
        try
        {
            if (Wire.MediaType(http.Request.ContentType) != "application/json")
                throw new QuestionError("UNSUPPORTED_MEDIA_TYPE");
            if (http.Request.ContentLength is > BodyLimit)
                throw new QuestionError("PAYLOAD_TOO_LARGE");

            byte[] body;
            using (var upload = Wire.Timeout(http.RequestAborted, TimeSpan.FromSeconds(30)))
            {
                try { body = await Wire.ReadAsync(http.Request.Body, BodyLimit, upload.Token); }
                catch (BodyTooLarge) { throw new QuestionError("PAYLOAD_TOO_LARGE"); }
                catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
                {
                    throw new QuestionError("REQUEST_TIMEOUT");
                }
            }

            JsonNode? input;
            try { input = body.Length == 0 ? null : Wire.Parse(body); }
            catch (JsonException) { throw new QuestionError("INVALID_INPUT"); }

            QuestionSettings generation;
            try { generation = settings.QuestionGeneration.Value; }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                throw new QuestionError("INTERNAL_ERROR");
            }

            var request = QuestionContracts.Request(input);
            id = request["request_id"].Text()!;
            var result = await Generate(generation, request, Guid.Parse(id), http.RequestAborted);
            log.LogInformation(
                "event=question_generation_result correlation_id={CorrelationId} request_id={RequestId} status={Status} questions={Questions} calls={Calls} cost_usd={Cost}",
                correlation, id, result["status"].Text(), result["questions"]!.AsArray().Count,
                result["metrics"]!["calls"].Number(), result["metrics"]!["cost_usd"].Number());
            return Wire.Result(result);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            log.LogInformation("event=question_generation_cancelled correlation_id={CorrelationId} request_id={RequestId}", correlation, id);
            throw;
        }
        catch (QuestionError error)
        {
            return Error(http, error, correlation, id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Error(http, new QuestionError("STORAGE_UNAVAILABLE"), correlation, id);
        }
        catch (Exception error)
        {
            log.LogError("event=generation_exception exception_type={Type} correlation_id={CorrelationId}", error.GetType().Name, correlation);
            return Error(http, new QuestionError("INTERNAL_ERROR"), correlation, id);
        }
    }

    private async Task<JsonObject> Generate(QuestionSettings generation, JsonObject request, Guid id, CancellationToken token)
    {
        if (generation.Key.Length == 0 || generation.Key.Any(char.IsWhiteSpace))
            throw new QuestionError("PROVIDER_NOT_CONFIGURED");

        QuestionJournal.EnsurePrivateDirectory(generation.StateDirectory);
        using var requestLock = QuestionJournal.Acquire(Path.Combine(generation.StateDirectory, $".http-{id:D}.lock"), "JOB_BUSY");
        using var capacity = AcquireCapacity(generation);
        token.ThrowIfCancellationRequested();

        var identityRequest = request.CloneObject();
        identityRequest.Remove("request_id");
        var materials = QuestionContracts.Materials(request);
        var identity = CheckpointJson.Hash(new JsonObject
        {
            ["request"] = identityRequest,
            ["settings"] = generation.Policy.DeepClone(),
            ["prompt"] = QuestionContracts.Settings["version"]!.DeepClone(),
            ["materials"] = materials.DeepClone()
        });

        using var journal = new QuestionJournal(generation.StateDirectory, id, identity);
        if (journal.Data["result"] is JsonObject stored)
        {
            QuestionContracts.ValidateResult(stored);
            return stored;
        }

        using var client = clients.CreateClient("questiongen");
        var run = new RunState(request, materials, id, generation, journal, client, token);
        var result = await run.Execute();
        QuestionContracts.ValidateResult(result);
        journal.Data["result"] = result;
        journal.Save();
        return result;
    }

    private static SafeFileHandle AcquireCapacity(QuestionSettings generation)
    {
        for (var index = 0; index < generation.JobCapacity; index++)
        {
            try
            {
                return QuestionJournal.Acquire(Path.Combine(generation.StateDirectory, $".capacity-{index}.lock"), "CAPACITY_EXCEEDED");
            }
            catch (QuestionError error) when (error.Name == "CAPACITY_EXCEEDED") { }
        }
        throw new QuestionError("CAPACITY_EXCEEDED");
    }

    private static IResult Error(HttpContext http, QuestionError error, string correlation, string? id)
    {
        var details = new JsonObject
        {
            ["correlation_id"] = correlation,
            ["retryable"] = error.Retryable
        };
        if (id is not null)
            details["request_id"] = id;
        if (error.Name is "JOB_BUSY" or "CAPACITY_EXCEEDED")
        {
            details["retry_after_seconds"] = 2;
            http.Response.Headers.RetryAfter = "2";
        }
        return Wire.Result(new
        {
            error = new
            {
                code = "QGEN_" + error.Name,
                message = error.Message,
                details
            }
        }, error.Status);
    }

    private sealed class RunState
    {
        private readonly JsonObject request;
        private readonly JsonArray materials;
        private readonly Guid id;
        private readonly QuestionSettings settings;
        private readonly QuestionJournal journal;
        private readonly HttpClient client;
        private readonly CancellationToken aborted;
        private readonly JsonArray warnings = [];
        private readonly JsonArray existing;
        private readonly string[] grades;
        private readonly int count;
        private readonly decimal startedAt;
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly double budget;
        private JsonArray? targets;

        internal RunState(JsonObject request, JsonArray materials, Guid id, QuestionSettings settings,
            QuestionJournal journal, HttpClient client, CancellationToken aborted)
        {
            this.request = request;
            this.materials = materials;
            this.id = id;
            this.settings = settings;
            this.journal = journal;
            this.client = client;
            this.aborted = aborted;
            count = (int)request["count"].Number()!.Value;
            existing = (JsonArray)request["existing_questions"]!.DeepClone();
            grades = QuestionContracts.Grades(request["grade"].Text()!);
            startedAt = journal.Data["started_at"].Number() ?? UnixNow();
            journal.Data["started_at"] = startedAt;
            journal.Save();
            budget = Math.Max(0, (double)(Number("deadline_seconds") - (UnixNow() - startedAt)));
        }

        internal async Task<JsonObject> Execute()
        {
            if (!request["bank_context_complete"].IsTrue())
                Warn("bank_context_incomplete", "Уникальность проверена только относительно переданных вопросов.");
            if (materials.Count == 0)
                Warn("no_source_materials", "Материалы области не переданы; использованы знания модели.");

            var questions = new JsonArray();
            var rejected = new JsonArray();
            try
            {
                if (settings.Policy["plan_slots"].IsTrue())
                {
                    var planData = new JsonObject
                    {
                        ["area"] = request["area"]!.DeepClone(),
                        ["comment"] = request["comment"]!.DeepClone(),
                        ["min_grade"] = request["grade"]!.DeepClone(),
                        ["count"] = count,
                        ["materials"] = materials.DeepClone(),
                        ["existing_questions"] = existing.DeepClone()
                    };
                    try
                    {
                        var (plan, _) = await Structured("plan", planData, -1, 0);
                        targets = plan["targets"]!.AsArray();
                        journal.Data["plan"] = plan;
                        journal.Save();
                    }
                    catch (InvalidGeneration)
                    {
                        throw new StopGeneration("planning_failed");
                    }
                }

                for (var index = 0; index < count; index++)
                {
                    var key = index.ToString(CultureInfo.InvariantCulture);
                    var state = journal.Slots[key] as JsonObject ?? new JsonObject();
                    if (state.Parent is null)
                        journal.Slots[key] = state;
                    var question = state["accepted"] as JsonObject;
                    if (question is null && !state["finished"].IsTrue())
                        question = await Slot(index, state);

                    if (question is not null)
                    {
                        questions.Add(question.DeepClone());
                        existing.Add(new JsonObject
                        {
                            ["id"] = question["id"]!.DeepClone(),
                            ["text"] = question["text"]!.DeepClone(),
                            ["skills"] = question["skills"]!.DeepClone(),
                            ["area"] = question["area"]!.DeepClone()
                        });
                    }
                    else if (state["rejected"] is { } declined)
                        rejected.Add(declined.DeepClone());
                }
            }
            catch (StopGeneration error)
            {
                Warn(error.Message, "Генерация остановлена; готовые вопросы и доступные кандидаты сохранены.");
            }

            aborted.ThrowIfCancellationRequested();
            foreach (var (position, slotState) in journal.Slots)
            {
                var index = int.Parse(position, CultureInfo.InvariantCulture);
                var state = slotState!.AsObject();
                if (state["candidate"] is not null && state["accepted"] is null &&
                    !rejected.Any(item => item!["slot"].Number() == index))
                    rejected.Add(Rejected(index, state));
            }
            if (questions.Count < count)
                Warn("count_shortfall", $"Получено {questions.Count} из {count} проверенных черновиков.");
            var (known, uncertain) = Totals();
            if (known + uncertain > Number("max_cost_usd"))
                Warn("cost_overrun", "Провайдер сообщил стоимость выше расчётного лимита; новые вызовы остановлены.");
            if (uncertain != 0)
                Warn("cost_uncertain", "Часть расходов неизвестна; для лимита удержана верхняя оценка.");

            return new JsonObject
            {
                ["schema_version"] = "1.0",
                ["job_id"] = id.ToString(),
                ["status"] = questions.Count == count ? "completed" : questions.Count == 0 ? "failed" : "partial",
                ["questions"] = questions,
                ["rejected_candidates"] = rejected,
                ["warnings"] = warnings,
                ["metrics"] = new JsonObject
                {
                    ["calls"] = journal.Calls.Count(call => call.Value!.Field("dispatched")?.GetValueKind() != JsonValueKind.False),
                    ["cost_usd"] = known,
                    ["reserved_uncertain_usd"] = uncertain,
                    ["elapsed_seconds"] = Math.Round(Math.Max(0, UnixNow() - startedAt), 3)
                }
            };
        }

        private async Task<JsonObject?> Slot(int slot, JsonObject state)
        {
            var data = new JsonObject
            {
                ["area"] = request["area"]!.DeepClone(),
                ["comment"] = request["comment"]!.DeepClone(),
                ["min_grade"] = request["grade"]!.DeepClone(),
                ["grades"] = Strings(grades),
                ["slot"] = slot + 1,
                ["count"] = count,
                ["materials"] = materials.DeepClone(),
                ["existing_questions"] = existing.DeepClone()
            };
            if (targets is not null)
            {
                data["target"] = targets[slot]!.DeepClone();
                data["all_targets"] = targets.DeepClone();
            }
            var baseData = data.CloneObject();
            if (state["round_inputs"] is not JsonObject savedInputs)
            {
                savedInputs = new JsonObject();
                state["round_inputs"] = savedInputs;
            }
            for (var round = 0; round < Number("max_rounds"); round++)
            {
                if (round > 0)
                {
                    data = data.CloneObject();
                    data["previous_candidate"] = state["candidate"]?.DeepClone();
                    data["feedback"] = (state["review"] ?? state["errors"])?.DeepClone();
                    data["repair_mode"] = round >= 2 && NeedsRedesign(state["review"]) ? "redesign" : "repair";
                }
                var key = round.ToString(CultureInfo.InvariantCulture);
                if (savedInputs[key] is JsonObject saved)
                    data = saved;
                else
                    savedInputs[key] = data;
                journal.Save();
                try
                {
                    var (candidate, writer) = await Structured("write", data, slot, round);
                    state["candidate"] = candidate;
                    state["writer"] = writer;
                    state["review"] = null;
                    state["distinct_review"] = null;
                    journal.Save();

                    var reviewData = baseData.CloneObject();
                    reviewData["candidate"] = candidate.DeepClone();
                    var (review, reviewer) = await Structured("review", reviewData, slot, round);
                    if (settings.Policy["semantic_deduplication"].IsTrue() && existing.Count > 0 && !QuestionContracts.Blocking(review))
                    {
                        var distinctData = new JsonObject
                        {
                            ["area"] = request["area"]!.DeepClone(),
                            ["comment"] = request["comment"]!.DeepClone(),
                            ["candidate"] = new JsonObject
                            {
                                ["text"] = candidate["text"]!.DeepClone(),
                                ["skills"] = candidate["skills"]!.DeepClone(),
                                ["criteria"] = Wire.Copies(candidate["criteria"]!.AsArray().Select(criterion => criterion!["description"]))
                            },
                            ["existing_questions"] = existing.DeepClone()
                        };
                        var (distinct, _) = await Structured("distinct", distinctData, slot, round);
                        state["distinct_review"] = distinct;
                        if (QuestionContracts.Blocking(distinct))
                            review = distinct.CloneObject();
                    }
                    state["review"] = review;
                    journal.Save();
                    if (!QuestionContracts.Blocking(review))
                    {
                        var accepted = candidate.CloneObject();
                        accepted["id"] = DraftId(id, slot).ToString();
                        accepted["specialization"] = "analytics";
                        accepted["area"] = request["area"]!.DeepClone();
                        accepted["min_grade"] = request["grade"]!.DeepClone();
                        accepted["grades"] = Strings(grades);
                        accepted["status"] = "draft";
                        accepted["generation"] = new JsonObject
                        {
                            ["source"] = "model_generated",
                            ["comment"] = request["comment"]!.DeepClone(),
                            ["model"] = writer,
                            ["reviewer_model"] = reviewer,
                            ["prompt_version"] = QuestionContracts.Settings["version"]!.DeepClone(),
                            ["plan_target"] = targets?[slot]?["intent"]?.DeepClone(),
                            ["material_ids"] = Wire.Copies(materials.Select(material => material!["id"])),
                            ["quality_status"] = "passed",
                            ["review"] = review.DeepClone(),
                            ["distinctness_review"] = state["distinct_review"]?.DeepClone()
                        };
                        state["accepted"] = accepted;
                        state["finished"] = true;
                        journal.Save();
                        return accepted;
                    }
                }
                catch (InvalidGeneration error)
                {
                    state["errors"] = error.Message;
                    journal.Save();
                }
            }
            state["finished"] = true;
            if (state["candidate"] is not null)
                state["rejected"] = Rejected(slot, state);
            Warn("quality_attempts_exhausted", "Исчерпан лимит исправлений вопроса." +
                (state["errors"].Text() is { } errorText ? " Последняя техническая ошибка: " + Wire.Prefix(errorText, 700) : ""), slot);
            journal.Save();
            return null;
        }

        private static bool NeedsRedesign(JsonNode? review) =>
            review.Field("checks") is JsonObject checks &&
            checks.Any(item => (item.Key is "distinctness" or "scope_alignment" or "grade_fit" or "factual_correctness") &&
                               !item.Value.IsTrue());

        private async Task<(JsonObject Value, string Model)> Structured(string stage, JsonObject data, int slot, int round)
        {
            JsonArray? feedback = null;
            var maxAttempts = (int)Number("attempts_per_stage");
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                var policyName = stage switch
                {
                    "plan" => "planner",
                    "review" or "distinct" => "reviewer",
                    _ => attempt == 0 ? "writer" : "fallback_writer"
                };
                var policy = settings.Policy[policyName]!.AsObject();
                var input = data.CloneObject();
                if (feedback is not null)
                    input["format_errors"] = feedback.DeepClone();
                try
                {
                    var entry = await Call(stage, input, policy, $"{slot}:{round}:{stage}:{attempt}");
                    if (entry["finish_reason"].Text() == "content_filter")
                        throw new StopGeneration("policy_refusal");
                    if (entry["finish_reason"].Text() != "stop")
                        throw new InvalidGeneration("incomplete output: " + entry["finish_reason"].Text());
                    var content = entry["content"].Text()!.Trim();
                    if (content.StartsWith("\x60\x60\x60json\n", StringComparison.Ordinal) &&
                        content.EndsWith("\n\x60\x60\x60", StringComparison.Ordinal))
                        content = content[8..^4];
                    var value = QuestionContracts.StageValue(stage, Wire.Parse(content, rejectDuplicates: true));
                    if (stage is "review" or "distinct")
                        QuestionContracts.Review(stage, value);
                    if (stage == "plan")
                    {
                        var intents = value["targets"]!.AsArray().Select(target => QuestionContracts.Normalize(target!["intent"].Text()!)).ToArray();
                        if (intents.Length != count || intents.Distinct().Count() != intents.Length)
                            throw new InvalidGeneration("plan must contain exactly count distinct targets");
                    }
                    if (stage == "write")
                        value = QuestionContracts.CompileCandidate(value, request, existing);
                    return (value, entry["model"].Text()!);
                }
                catch (ProviderFailure error)
                {
                    if (!error.Retryable)
                        throw new StopGeneration(error.Message);
                    feedback = new JsonArray(new JsonObject { ["type"] = error.Message });
                    if (attempt + 1 < maxAttempts)
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(0.5 * (attempt + 1), Math.Max(0, Remaining()))), aborted);
                }
                catch (InvalidGeneration error)
                {
                    feedback = error.Issues is { } issues
                        ? new JsonArray(issues.Select(issue => (JsonNode)new JsonObject { ["path"] = issue.Path, ["type"] = issue.Type }).ToArray())
                        : new JsonArray(new JsonObject { ["path"] = "candidate", ["type"] = error.Message });
                }
                catch (JsonException)
                {
                    feedback = new JsonArray(new JsonObject { ["path"] = "response", ["type"] = "invalid_or_truncated_json" });
                }
            }
            throw new InvalidGeneration(CheckpointJson.Format(feedback, spaced: true));
        }

        private async Task<JsonObject> Call(string stage, JsonObject data, JsonObject policy, string key)
        {
            var stageAssets = QuestionContracts.Settings["stages"]![stage]!.AsObject();
            var maxTokens = (int)Number(stage switch
            {
                "plan" => "planner_tokens",
                "review" or "distinct" => "reviewer_tokens",
                _ => "writer_tokens"
            });
            var messages = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = stageAssets["prompt"]!.DeepClone() },
                new JsonObject { ["role"] = "user", ["content"] = CheckpointJson.Format(data) });
            var payload = OpenAiResponses.Payload(policy["model"].Text()!, messages, stageAssets, maxTokens);
            var size = Encoding.UTF8.GetByteCount(CheckpointJson.Format(payload, spaced: true));
            if (size > Number("max_request_bytes"))
                throw new StopGeneration("context_limit");
            var identity = CheckpointJson.Hash(payload);
            if (journal.Calls[key] is JsonObject previous)
            {
                if (previous["identity"].Text() != identity)
                    throw new InvalidOperationException("Checkpoint call identity mismatch");
                return previous["response"] as JsonObject ?? throw new ProviderFailure(
                    previous["error"].Text() ?? "interrupted_uncertain",
                    previous["retryable"]?.GetValueKind() != JsonValueKind.False);
            }

            aborted.ThrowIfCancellationRequested();
            if (Remaining() <= 0)
                throw new StopGeneration("deadline_exceeded");
            var reservation = EstimatedCost(policy, size + 1024, maxTokens);
            var (known, uncertain) = Totals();
            if (known + uncertain >= Number("max_cost_usd") || known + uncertain + reservation > Number("max_cost_usd"))
                throw new StopGeneration("budget_exhausted");

            var entry = new JsonObject
            {
                ["identity"] = identity,
                ["reservation"] = reservation,
                ["cost"] = 0,
                ["status"] = "pending",
                ["model"] = policy["model"]!.DeepClone(),
                ["stage"] = stage
            };
            journal.Calls[key] = entry;
            journal.Save();
            if (aborted.IsCancellationRequested || Remaining() <= 0)
            {
                entry["status"] = "failed";
                entry["error"] = "not_dispatched";
                entry["dispatched"] = false;
                journal.Save();
                aborted.ThrowIfCancellationRequested();
                throw new StopGeneration("deadline_exceeded");
            }

            JsonObject completion;
            try
            {
                completion = await Transport(payload, TimeSpan.FromSeconds(
                    Math.Min((double)Number("call_timeout_seconds"), Math.Max(0.001, Remaining()))));
            }
            catch (ProviderFailure error)
            {
                entry["status"] = error.NoCharge ? "failed" : "uncertain";
                entry["error"] = error.Message;
                entry["retryable"] = error.Retryable;
                journal.Save();
                throw;
            }
            catch (OperationCanceledException)
            {
                entry["status"] = "uncertain";
                entry["error"] = "cancelled_uncertain";
                journal.Save();
                throw;
            }
            var cost = completion["input_tokens"].Number() is { } input &&
                completion["output_tokens"].Number() is { } output
                ? (decimal?)EstimatedCost(policy, input, output) : null;
            completion["cost_usd"] = cost;
            entry["response"] = completion;
            entry["cost"] = cost ?? 0;
            entry["status"] = cost is null ? "uncertain" : "completed";
            journal.Save();
            return completion;
        }

        private async Task<JsonObject> Transport(JsonObject body, TimeSpan timeout)
        {
            using var elapsed = Wire.Timeout(aborted, timeout);
            using var requestMessage = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint);
            requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
            requestMessage.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(CheckpointJson.Format(body)));
            requestMessage.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            try
            {
                using var response = await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, elapsed.Token);
                var status = (int)response.StatusCode;
                if (status is not (200 or 429))
                    throw new ProviderFailure($"http_{status}", status is 408 or 500 or 502 or 503 or 504,
                        status is 400 or 401 or 402 or 403 or 404 or 422);
                await using var stream = await response.Content.ReadAsStreamAsync(elapsed.Token);
                var bytes = await Wire.ReadAsync(stream, 2_000_000, elapsed.Token);
                var content = new UTF8Encoding(false, true).GetString(bytes)
                    .Replace(settings.Key, "[REDACTED]", StringComparison.Ordinal);

                if (status == 429)
                {
                    JsonNode? detail;
                    try { detail = Wire.Parse(content); }
                    catch (JsonException) { detail = null; }
                    var quota = OpenAiResponses.UpstreamError(429, detail.Field("error")).Code == "ML_PROVIDER_QUOTA_EXCEEDED";
                    throw new ProviderFailure("http_429", retryable: !quota, noCharge: true);
                }
                if (Wire.Parse(content) is not JsonObject value)
                    throw new ProviderFailure("provider_error");
                var usage = value["usage"];
                var input = OpenAiResponses.TokenNumber(usage.Field("input_tokens"));
                var output = OpenAiResponses.TokenNumber(usage.Field("output_tokens"));
                var model = value["model"].Text();
                if (string.IsNullOrWhiteSpace(model) || Wire.Length(model) > 128)
                    model = body["model"].Text()!;

                string finalText = "";
                string finish;
                if (value["error"] is { } error)
                {
                    var failure = OpenAiResponses.UpstreamError(200, error).Code;
                    if (failure is "ML_PROVIDER_AUTH_ERROR" or "ML_PROVIDER_CONFIG_ERROR" or "ML_PROVIDER_QUOTA_EXCEEDED")
                        throw new ProviderFailure(failure.ToLowerInvariant(), retryable: false);
                    finish = "error";
                }
                else
                {
                    try
                    {
                        finalText = OpenAiResponses.FinalText(value);
                        finish = "stop";
                    }
                    catch (MlError errorResponse)
                    {
                        finish = errorResponse.Code switch
                        {
                            "ML_OUTPUT_TRUNCATED" => "length",
                            "ML_POLICY_REFUSAL" => "content_filter",
                            "ML_EMPTY_RESPONSE" => "empty",
                            _ => "invalid"
                        };
                    }
                }
                return new JsonObject
                {
                    ["content"] = finalText,
                    ["cost_usd"] = null,
                    ["model"] = model,
                    ["finish_reason"] = finish,
                    ["generation_id"] = value["id"].Text() ?? "",
                    ["input_tokens"] = input,
                    ["output_tokens"] = output
                };
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                throw new ProviderFailure("timeout_uncertain");
            }
            catch (BodyTooLarge)
            {
                throw new ProviderFailure("response_too_large");
            }
            catch (Exception error) when (error is HttpRequestException or HttpIOException)
            {
                throw new ProviderFailure("transport_uncertain");
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException)
            {
                throw new ProviderFailure("invalid_provider_response");
            }
        }

        // Match the demo's conservative policy for possible cache writes and long context.
        private static decimal EstimatedCost(JsonObject policy, decimal input, decimal output)
        {
            var longContext = input > 272_000;
            var inputCost = input * policy["input_usd_per_million"].Number()!.Value * (longContext ? 2.5m : 1.25m);
            var outputCost = output * policy["output_usd_per_million"].Number()!.Value * (longContext ? 1.5m : 1m);
            return (inputCost + outputCost) / 1_000_000;
        }

        private (decimal Known, decimal Uncertain) Totals()
        {
            var known = 0m;
            var uncertain = 0m;
            foreach (var (_, call) in journal.Calls)
            {
                known += call!.Field("cost").Number() ?? 0;
                if (call.Field("status").Text() is "pending" or "uncertain")
                    uncertain += call.Field("reservation").Number() ?? 0;
            }
            return (known, uncertain);
        }

        private static JsonObject Rejected(int slot, JsonObject state) => new()
        {
            ["slot"] = slot,
            ["candidate"] = state["candidate"]!.DeepClone(),
            ["quality_status"] = state["review"] is null ? "unverified" : "needs_revision",
            ["issues"] = state["review"].Field("defects") is JsonArray { Count: > 0 } defects ? defects.DeepClone() :
                new JsonArray(new JsonObject
                {
                    ["severity"] = "major",
                    ["path"] = "review",
                    ["explanation"] = "Проверка качества не завершена.",
                    ["required_change"] = "Нужна независимая проверка перед использованием."
                })
        };

        private void Warn(string code, string message, int? slot = null) =>
            warnings.Add(new JsonObject { ["code"] = code, ["message"] = message, ["slot"] = slot });

        private double Remaining() => budget - Stopwatch.GetElapsedTime(started).TotalSeconds;
        private decimal Number(string name) => settings.Policy[name].Number()!.Value;
        private static decimal UnixNow() => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks / (decimal)TimeSpan.TicksPerSecond;
        private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray());

        private static Guid DraftId(Guid request, int slot)
        {
            var name = Encoding.UTF8.GetBytes(slot.ToString(CultureInfo.InvariantCulture));
            var hash = SHA1.HashData([.. request.ToByteArray(bigEndian: true), .. name]);
            hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
            return new Guid(hash.AsSpan(0, 16), bigEndian: true);
        }
    }

    private sealed class StopGeneration(string code) : Exception(code);
    private sealed class ProviderFailure(string code, bool retryable = true, bool noCharge = false) : Exception(code)
    {
        internal bool Retryable { get; } = retryable;
        internal bool NoCharge { get; } = noCharge;
    }
}

internal sealed class QuestionError(string name) : Exception(Definitions[name].Message)
{
    private static readonly Dictionary<string, (int Status, bool Retryable, string Message)> Definitions = new()
    {
        ["INVALID_INPUT"] = (422, false, "Invalid question generation input"),
        ["PAYLOAD_TOO_LARGE"] = (413, false, "Question generation body is too large"),
        ["UNSUPPORTED_MEDIA_TYPE"] = (415, false, "Expected application/json"),
        ["REQUEST_TIMEOUT"] = (408, true, "Question generation body upload timed out"),
        ["IDEMPOTENCY_CONFLICT"] = (409, false, "Request ID already uses different input or policy"),
        ["JOB_BUSY"] = (409, true, "This question generation request is already running"),
        ["CAPACITY_EXCEEDED"] = (503, true, "Question generation capacity is occupied"),
        ["PROVIDER_NOT_CONFIGURED"] = (503, false, "Question generation provider is not configured"),
        ["STORAGE_UNAVAILABLE"] = (503, true, "Question generation state storage is unavailable"),
        ["INTERNAL_ERROR"] = (500, false, "Internal question generation error")
    };

    internal string Name { get; } = name;
    internal int Status { get; } = Definitions[name].Status;
    internal bool Retryable { get; } = Definitions[name].Retryable;
}
