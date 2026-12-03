using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal static class OpenAiResponses
{
    internal static JsonObject Payload(string model, JsonArray messages, JsonObject assets, int maxTokens,
        string reasoning = "low") => new()
        {
            ["model"] = model,
            ["input"] = new JsonArray(messages.Select(message =>
            {
                var item = message!.AsObject().CloneObject();
                if (item["role"].Text() == "system")
                    item["role"] = "developer";
                return (JsonNode)item;
            }).ToArray()),
            ["store"] = false,
            ["service_tier"] = "default",
            ["reasoning"] = new JsonObject { ["effort"] = reasoning },
            ["max_output_tokens"] = maxTokens,
            ["text"] = new JsonObject
            {
                ["format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["name"] = assets["schema"]!["title"]!.DeepClone(),
                    ["strict"] = true,
                    ["schema"] = assets["provider_schema"]!.DeepClone()
                }
            }
        };

    internal static string FinalText(JsonObject response)
    {
        var status = response["status"].Text();
        if (status == "incomplete")
        {
            var reason = response["incomplete_details"].Field("reason").Text();
            if (reason == "max_output_tokens")
                throw new MlError("OUTPUT_TRUNCATED");
            if (reason == "content_filter")
                throw new MlError("POLICY_REFUSAL");
        }
        if (status != "completed" || response["output"] is not JsonArray output)
            throw new MlError("INVALID_RESPONSE");

        var text = new StringBuilder();
        foreach (var item in output)
        {
            if (item is not JsonObject message)
                throw new MlError("INVALID_RESPONSE");
            if (message["type"].Text() == "reasoning")
                continue;
            if (message["type"].Text() != "message" || message["role"].Text() != "assistant" ||
                message.TryGetPropertyValue("status", out var messageStatus) && messageStatus.Text() != "completed" ||
                message["content"] is not JsonArray parts)
                throw new MlError("INVALID_RESPONSE");
            foreach (var part in parts)
            {
                if (part is not JsonObject content)
                    throw new MlError("INVALID_RESPONSE");
                if (content["type"].Text() == "refusal")
                    throw new MlError("POLICY_REFUSAL");
                if (content["type"].Text() != "output_text" || content["text"].Text() is not { } slice)
                    throw new MlError("INVALID_RESPONSE");
                if (message["phase"].Text() != "commentary")
                    text.Append(slice);
            }
        }
        var result = text.ToString();
        return string.IsNullOrWhiteSpace(result) ? throw new MlError("EMPTY_RESPONSE") : result;
    }

    private static readonly HashSet<string> Auth = ["invalid_api_key", "authentication_error", "permission_denied",
        "access_denied", "region_not_supported", "country_not_supported", "provider_access_denied"];
    private static readonly HashSet<string> Quota = ["insufficient_quota", "quota_exceeded", "insufficient_credits",
        "insufficient_balance", "billing_hard_limit_reached", "payment_required"];
    private static readonly HashSet<string> Config = ["model_not_found", "invalid_model", "invalid_json_schema",
        "unsupported_value", "invalid_provider", "invalid_request_error", "unsupported_parameter",
        "unsupported_model", "no_endpoints_found"];
    private static readonly HashSet<string> ConfigParams =
        ["model", "provider", "text", "text.format", "max_output_tokens", "temperature", "reasoning", "route", "endpoint"];

    internal static MlError UpstreamError(int status, JsonNode? error, int? retryAfter = null)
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
        bool Signal(string name) => signal == name || type == name;

        if (Has(Auth) || statuses.Overlaps([401, 403]))
            return new MlError("PROVIDER_AUTH_ERROR");
        if (Has(Quota) || statuses.Contains(402))
            return new MlError("PROVIDER_QUOTA_EXCEEDED");
        if (Has(Config) || statuses.Overlaps([400, 404, 422]) && ConfigParams.Contains(error.Field("param").Text() ?? ""))
            return new MlError("PROVIDER_CONFIG_ERROR");
        if (statuses.Overlaps([408, 504]))
            return new MlError("TIMEOUT");
        if (statuses.Contains(429) || Signal("rate_limit_exceeded"))
            return new MlError("RATE_LIMITED", retryAfter);
        return new MlError(statuses.Any(number => number >= 500) || Signal("server_error") || Signal("overloaded")
            ? "UNAVAILABLE" : "INVALID_RESPONSE");
    }

    internal static decimal? TokenNumber(JsonNode? value) =>
        value.IsInteger() && value.Number() is { } count && count >= 0 ? count : null;
}
