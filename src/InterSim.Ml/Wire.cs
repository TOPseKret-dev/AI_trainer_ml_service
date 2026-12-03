using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal static class Wire
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static byte[] Asset(string name)
    {
        using var stream = typeof(Wire).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing resource {name}");
        using var contents = new MemoryStream();
        stream.CopyTo(contents);
        return contents.ToArray();
    }

    internal static JsonObject AssetObject(string name) => Parse(Asset(name))!.AsObject();

    internal static JsonNode? Parse(ReadOnlyMemory<byte> bytes, bool rejectDuplicates = false)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 128 });
        return Copy(document.RootElement, rejectDuplicates);
    }

    internal static JsonNode? Parse(string text, bool rejectDuplicates = false) =>
        Parse(Encoding.UTF8.GetBytes(text), rejectDuplicates);

    private static JsonNode? Copy(JsonElement element, bool rejectDuplicates)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (rejectDuplicates && obj.ContainsKey(property.Name))
                        throw new JsonException("Duplicate JSON property");
                    obj[property.Name] = Copy(property.Value, rejectDuplicates);
                }
                return obj;
            case JsonValueKind.Array:
                return new JsonArray(element.EnumerateArray().Select(item => Copy(item, rejectDuplicates)).ToArray());
            case JsonValueKind.Null:
                return null;
            default:
                return JsonValue.Create(element.Clone());
        }
    }

    internal static string? Text(this JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static bool IsTrue(this JsonNode? node) => node?.GetValueKind() == JsonValueKind.True;
    internal static JsonNode? Field(this JsonNode? node, string key) => (node as JsonObject)?[key];

    internal static decimal? Number(this JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.Number &&
        decimal.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    internal static bool IsInteger(this JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.Number &&
        node.ToJsonString().IndexOfAny(['.', 'e', 'E']) < 0;

    internal static int Length(string text) => text.EnumerateRunes().Count();
    internal static string Prefix(string text, int length) =>
        string.Concat(text.EnumerateRunes().Take(length).Select(rune => rune.ToString()));

    internal static JsonObject CloneObject(this JsonObject value) => (JsonObject)value.DeepClone();

    internal static JsonArray Copies(IEnumerable<JsonNode?> items) =>
        new(items.Select(item => item?.DeepClone()).ToArray());

    internal static IResult Result(object value, int status = 200) =>
        new WireResponse(Serialize(value), status);

    internal static byte[] Serialize(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    internal static CancellationTokenSource Timeout(CancellationToken parent, TimeSpan duration)
    {
        var scope = CancellationTokenSource.CreateLinkedTokenSource(parent);
        // Timer accepts at most UInt32.MaxValue - 1 ms.
        scope.CancelAfter(duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Min(duration.TotalMilliseconds, uint.MaxValue - 1d)));
        return scope;
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        using var result = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0)
                return result.ToArray();
            if (result.Length + count > limit)
                throw new BodyTooLarge();
            result.Write(buffer, 0, count);
        }
    }

    internal static bool IsJson(string? contentType) =>
        contentType is null || MediaType(contentType) == "application/json" ||
        (MediaType(contentType).StartsWith("application/", StringComparison.Ordinal) &&
         MediaType(contentType).EndsWith("+json", StringComparison.Ordinal));

    internal static string MediaType(string? value) =>
        (value ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();

    internal static int? RetryAfter(HttpResponseMessage response, int maximum = int.MaxValue)
    {
        var raw = response.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
        if (long.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return (int)Math.Min(seconds, maximum);
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return (int)Math.Clamp(Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds), 0, maximum);
        return null;
    }
}

internal sealed class WireResponse(byte[] bytes, int status) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}

internal sealed class BodyTooLarge : IOException;

// Python's JSON separators, Unicode and number spelling are part of the persisted job identity.
internal static class CheckpointJson
{
    internal static string Hash(JsonNode value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Format(value, sorted: true))));

    internal static string Format(JsonNode? value, bool sorted = false, bool spaced = false)
    {
        var builder = new StringBuilder();
        Append(value);
        return builder.ToString();

        void Append(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                builder.Append('{');
                IEnumerable<KeyValuePair<string, JsonNode?>> properties = obj;
                if (sorted)
                    properties = properties.OrderBy(property => property.Key, UnicodeScalarComparer.Instance);
                var first = true;
                foreach (var property in properties)
                {
                    Separator(ref first);
                    String(property.Key);
                    builder.Append(spaced ? ": " : ":");
                    Append(property.Value);
                }
                builder.Append('}');
            }
            else if (node is JsonArray array)
            {
                builder.Append('[');
                var first = true;
                foreach (var item in array)
                {
                    Separator(ref first);
                    Append(item);
                }
                builder.Append(']');
            }
            else if (node.Text() is { } text)
                String(text);
            else
                builder.Append(node?.ToJsonString() ?? "null");
        }

        void Separator(ref bool first)
        {
            if (!first)
                builder.Append(spaced ? ", " : ",");
            first = false;
        }

        void String(string text)
        {
            builder.Append('"');
            foreach (var character in text)
            {
                switch (character)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    case < ' ': builder.Append("\\u").Append(((int)character).ToString("x4")); break;
                    default: builder.Append(character); break;
                }
            }
            builder.Append('"');
        }
    }

    private sealed class UnicodeScalarComparer : IComparer<string>
    {
        internal static readonly UnicodeScalarComparer Instance = new();

        public int Compare(string? first, string? second)
        {
            var left = (first ?? "").EnumerateRunes().GetEnumerator();
            var right = (second ?? "").EnumerateRunes().GetEnumerator();
            while (left.MoveNext())
            {
                if (!right.MoveNext())
                    return 1;
                var comparison = left.Current.Value.CompareTo(right.Current.Value);
                if (comparison != 0)
                    return comparison;
            }
            return right.MoveNext() ? -1 : 0;
        }
    }
}
