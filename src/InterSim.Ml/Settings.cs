using System.Globalization;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal sealed record Settings(
    string OpenRouterKey, Uri OpenRouterEndpoint, string Model, string Provider,
    TimeSpan ProviderTimeout, TimeSpan RequestTimeout, string GroqKey, Uri GroqEndpoint,
    Lazy<QuestionSettings> QuestionGeneration)
{
    internal static Settings Read(IConfiguration config)
    {
        string Get(string name, string fallback = "") => Find(config, name) ?? fallback;
        var model = Get("OPENROUTER_MODEL", "qwen/qwen3.5-27b");
        var provider = Get("OPENROUTER_PROVIDER", "deepinfra/fp8");
        if ((model, provider) is not (("deepseek/deepseek-v4.1-flash", "deepinfra/fp8") or
            ("qwen/qwen3.5-27b", "deepinfra/fp8" or "alibaba")))
            throw new InvalidOperationException("Set OPENROUTER_MODEL and OPENROUTER_PROVIDER to a supported pair");

        var key = Get("OPENROUTER_API_KEY").Trim();
        return new Settings(
            key, Endpoint(Get("OPENROUTER_BASE_URL", "https://openrouter.ai/api/v1"), "/chat/completions"),
            model, provider, TimeSpan.FromSeconds(Float(config, "OPENROUTER_TIMEOUT_SECONDS", 55)),
            TimeSpan.FromSeconds(Float(config, "LLM_REQUEST_TIMEOUT_SECONDS", 55, 55)),
            Get("ASR_GROQ_API_KEY"), Endpoint(Get("ASR_GROQ_BASE_URL", "https://api.groq.com/openai/v1"), "/audio/transcriptions"),
            new Lazy<QuestionSettings>(() => ReadQuestionSettings(config, key)));
    }

    private static QuestionSettings ReadQuestionSettings(IConfiguration config, string openRouterKey)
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
        foreach (var name in new[] { "writer", "fallback_writer", "reviewer" })
        {
            var key = $"QUESTIONGEN_POLICY__{name.ToUpperInvariant()}";
            if (Find(config, key) is { } json)
                policy[name] = Wire.Parse(json);
            var entry = policy[name]!.AsObject();
            entry["model"] = Get(key + "__MODEL", entry["model"].Text() ?? "");
            foreach (var field in new[] { "input_usd_per_million", "output_usd_per_million" })
                SetFloat(config, key + "__" + field.ToUpperInvariant(), entry, field, 100, installed: Find(config, key) is not null || configuredPolicy.ContainsKey(name));
            if (!System.Text.RegularExpressions.Regex.IsMatch(entry["model"].Text()!, @"^\S+/\S+$") ||
                Wire.Length(entry["model"].Text()!) > 128 ||
                entry.Any(item => item.Key is not ("model" or "input_usd_per_million" or "output_usd_per_million")))
                throw new InvalidOperationException("Invalid question generation model policy");
        }

        string Family(string name) => policy[name]!["model"].Text()!.Split('/')[0];
        if (Family("reviewer") == Family("writer") || Family("reviewer") == Family("fallback_writer"))
            throw new InvalidOperationException("Question generation reviewer must belong to a different model family");

        SetFloat(config, "QUESTIONGEN_POLICY__MAX_COST_USD", policy, "max_cost_usd", 10, configuredPolicy.ContainsKey("max_cost_usd"));
        SetFloat(config, "QUESTIONGEN_POLICY__DEADLINE_SECONDS", policy, "deadline_seconds", 3600, configuredPolicy.ContainsKey("deadline_seconds"));
        SetFloat(config, "QUESTIONGEN_POLICY__CALL_TIMEOUT_SECONDS", policy, "call_timeout_seconds", 300, configuredPolicy.ContainsKey("call_timeout_seconds"));

        foreach (var (name, min, max) in new[]
        {
            ("max_rounds", 1, 3), ("attempts_per_stage", 1, 3), ("writer_tokens", 1000, 16000),
            ("reviewer_tokens", 1000, 8000), ("max_request_bytes", 10000, 300000)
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
            questionKey.Length == 0 ? openRouterKey : questionKey,
            Endpoint(Get("QUESTIONGEN_BASE_URL", "https://openrouter.ai/api/v1"), "/chat/completions"),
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
