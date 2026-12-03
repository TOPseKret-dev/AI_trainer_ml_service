using System.Globalization;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal sealed record Settings(
    string OpenAiKey, Uri OpenAiEndpoint, string Model, string ReasoningEffort,
    int InterviewerOutputTokens, int EvaluatorOutputTokens,
    TimeSpan ProviderTimeout, TimeSpan RequestTimeout, string GroqKey, Uri GroqEndpoint,
    Lazy<QuestionSettings> QuestionGeneration)
{
    internal static Settings Read(IConfiguration config)
    {
        string Get(string name, string fallback = "") => Find(config, name) ?? fallback;
        var model = Get("OPENAI_MODEL", "gpt-6.2-sol");
        var effort = Get("OPENAI_REASONING_EFFORT", "low");
        if (model != "gpt-6.2-sol")
            throw new InvalidOperationException("Set OPENAI_MODEL to gpt-6.2-sol");
        if (effort is not ("low" or "medium" or "high"))
            throw new InvalidOperationException("Set OPENAI_REASONING_EFFORT to low, medium or high");

        var key = Get("OPENAI_API_KEY").Trim();
        var endpoint = Endpoint(Get("OPENAI_BASE_URL", "https://api.openai.com/v1"), "/responses");
        return new Settings(
            key, endpoint, model, effort,
            Integer(config, "OPENAI_INTERVIEWER_MAX_OUTPUT_TOKENS", 4096, 256, 128000),
            Integer(config, "OPENAI_EVALUATOR_MAX_OUTPUT_TOKENS", 12288, 512, 128000),
            TimeSpan.FromSeconds(Float(config, "OPENAI_TIMEOUT_SECONDS", 55)),
            TimeSpan.FromSeconds(Float(config, "LLM_REQUEST_TIMEOUT_SECONDS", 55, 55)),
            Get("ASR_GROQ_API_KEY"), Endpoint(Get("ASR_GROQ_BASE_URL", "https://api.groq.com/openai/v1"), "/audio/transcriptions"),
            new Lazy<QuestionSettings>(() => ReadQuestionSettings(config, key, endpoint)));
    }

    private static QuestionSettings ReadQuestionSettings(IConfiguration config, string openAiKey, Uri endpoint)
    {
        string Get(string name, string fallback = "") => Find(config, name) ?? fallback;
        var policy = Wire.AssetObject("questiongen.json")["policy"]!.AsObject();
        var configuredPolicy = Find(config, "QUESTIONGEN_POLICY") is { } jsonPolicy
            ? Wire.Parse(jsonPolicy)?.AsObject() ?? throw new InvalidOperationException("Invalid QUESTIONGEN_POLICY")
            : new JsonObject();
        foreach (var (key, value) in configuredPolicy)
        {
            if (!policy.ContainsKey(key))
                throw new InvalidOperationException("Unknown question generation policy setting");
            policy[key] = value?.DeepClone();
        }
        foreach (var name in new[] { "planner", "writer", "fallback_writer", "reviewer" })
        {
            var key = $"QUESTIONGEN_POLICY__{name.ToUpperInvariant()}";
            if (Find(config, key) is { } json)
                policy[name] = Wire.Parse(json);
            var entry = policy[name]!.AsObject();
            entry["model"] = Get(key + "__MODEL", entry["model"].Text() ?? "");
            foreach (var field in new[] { "input_usd_per_million", "output_usd_per_million" })
                SetFloat(config, key + "__" + field.ToUpperInvariant(), entry, field, 100, installed: Find(config, key) is not null || configuredPolicy.ContainsKey(name));
            if (!System.Text.RegularExpressions.Regex.IsMatch(entry["model"].Text()!, @"^[a-zA-Z0-9][a-zA-Z0-9._-]{2,127}\z") ||
                Wire.Length(entry["model"].Text()!) > 128 ||
                entry.Any(item => item.Key is not ("model" or "input_usd_per_million" or "output_usd_per_million")))
                throw new InvalidOperationException("Invalid question generation model policy");
        }

        string Model(string name) => policy[name]!["model"].Text()!;
        if (Model("reviewer") == Model("writer") || Model("reviewer") == Model("fallback_writer"))
            throw new InvalidOperationException("Question generation reviewer must use a different model from both writers");

        SetFloat(config, "QUESTIONGEN_POLICY__MAX_COST_USD", policy, "max_cost_usd", 10, configuredPolicy.ContainsKey("max_cost_usd"));
        SetFloat(config, "QUESTIONGEN_POLICY__DEADLINE_SECONDS", policy, "deadline_seconds", 3600, configuredPolicy.ContainsKey("deadline_seconds"));
        SetFloat(config, "QUESTIONGEN_POLICY__CALL_TIMEOUT_SECONDS", policy, "call_timeout_seconds", 300, configuredPolicy.ContainsKey("call_timeout_seconds"));

        foreach (var (name, min, max) in new[]
        {
            ("max_rounds", 1, 3), ("attempts_per_stage", 1, 3), ("planner_tokens", 1000, 16384),
            ("writer_tokens", 1000, 24576), ("reviewer_tokens", 1000, 16384), ("max_request_bytes", 10000, 300000)
        })
        {
            if (!policy[name].IsInteger() || policy[name].Number() is not { } value || value < min || value > max)
                throw new InvalidOperationException("Invalid integer question generation setting");
            policy[name] = Integer(config, "QUESTIONGEN_POLICY__" + name.ToUpperInvariant(), (int)value, min, max);
        }

        foreach (var name in new[] { "plan_slots", "semantic_deduplication" })
        {
            if (Find(config, "QUESTIONGEN_POLICY__" + name.ToUpperInvariant()) is not { } raw)
            {
                if (policy[name]?.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                    throw new InvalidOperationException("Invalid boolean question generation setting");
                continue;
            }
            policy[name] = raw.ToLowerInvariant() switch
            {
                "1" or "true" or "yes" or "on" => true,
                "0" or "false" or "no" or "off" => false,
                _ => throw new InvalidOperationException($"Invalid question generation option {name}")
            };
        }

        var questionKey = Get("QUESTIONGEN_API_KEY").Trim();
        return new QuestionSettings(
            questionKey.Length == 0 ? openAiKey : questionKey, endpoint,
            Get("QUESTIONGEN_STATE_DIR", "artifacts/question-generation"),
            Integer(config, "QUESTIONGEN_MAX_CONCURRENT", 1, 1, 8), policy);
    }

    private static Uri Endpoint(string url, string suffix)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + suffix, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Expected an HTTP provider URL");
        return uri;
    }

    private static void SetFloat(IConfiguration config, string key, JsonObject obj, string field, double max, bool installed = false)
    {
        var value = Float(config, key, (double)(obj[field].Number() ?? 0), max);
        if (!installed && Find(config, key) is null)
            return;
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E'))
            text += ".0";
        obj[field] = Wire.Parse(text.Replace('E', 'e'));
    }

    internal static int Integer(IConfiguration config, string key, int fallback, int min, int max)
    {
        var raw = Find(config, key);
        if (raw is null)
            return fallback;
        if (int.TryParse(raw, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
            return value;
        throw new InvalidOperationException($"Invalid setting {key}");
    }

    private static string? Find(IConfiguration config, string key) => config[key] ?? config[key.Replace("__", ":")];

    private static double Float(IConfiguration config, string key, double fallback, double maximum = 86400 * 365d)
    {
        var raw = Find(config, key);
        var value = raw is null ? fallback :
            double.TryParse(raw, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN;
        if (!double.IsFinite(value) || value <= 0 || value > maximum)
            throw new InvalidOperationException($"Invalid setting {key}");
        return value;
    }
}

internal sealed record QuestionSettings(string Key, Uri Endpoint, string StateDirectory, int JobCapacity, JsonObject Policy);
