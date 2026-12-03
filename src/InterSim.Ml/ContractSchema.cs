using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace InterSim.Ml;

internal sealed record SchemaIssue(string Path, string Type);

/// <summary>Evaluates the vocabulary used by the frozen service and provider contracts.</summary>
internal sealed class ContractSchema(JsonObject root)
{
    internal List<SchemaIssue> Issues(JsonNode? value)
    {
        var errors = new List<SchemaIssue>();
        Check(root, value, "", errors);
        return errors;
    }

    private void Check(JsonObject schema, JsonNode? value, string path, List<SchemaIssue> errors)
    {
        void Error(string type) => errors.Add(new SchemaIssue(path, type));

        if (schema["$ref"].Text() is { } reference)
        {
            JsonNode? resolved = root;
            foreach (var token in reference[2..].Split('/'))
                resolved = resolved![token.Replace("~1", "/").Replace("~0", "~")];
            Check(resolved!.AsObject(), value, path, errors);
        }

        if (schema["anyOf"] is JsonArray anyOf)
        {
            var alternatives = anyOf.Select(option => Errors(option!.AsObject(), value, path)).ToArray();
            if (alternatives.All(list => list.Count != 0))
                errors.AddRange(alternatives[0]);
        }
        if (schema["oneOf"] is JsonArray oneOf &&
            oneOf.Count(option => Errors(option!.AsObject(), value, path).Count == 0) != 1)
            Error("value_error");
        if (schema["allOf"] is JsonArray allOf)
            foreach (var option in allOf)
                Check(option!.AsObject(), value, path, errors);

        if (schema["if"] is JsonObject condition)
        {
            var branch = Errors(condition, value, path).Count == 0 ? "then" : "else";
            if (schema[branch] is JsonObject selected)
                Check(selected, value, path, errors);
        }

        if (schema.TryGetPropertyValue("const", out var expected) && !JsonNode.DeepEquals(expected, value))
            Error("literal_error");
        if (schema["enum"] is JsonArray enumeration && !enumeration.Any(item => JsonNode.DeepEquals(item, value)))
            Error("literal_error");

        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        var typeError = schema["type"].Text() switch
        {
            "object" when kind != JsonValueKind.Object => "model_type",
            "array" when kind != JsonValueKind.Array => "list_type",
            "string" when kind != JsonValueKind.String => "string_type",
            "boolean" when kind is not (JsonValueKind.True or JsonValueKind.False) => "bool_type",
            "integer" when !value.IsInteger() => "int_type",
            "number" when kind != JsonValueKind.Number => "float_type",
            "null" when kind != JsonValueKind.Null => "none_required",
            _ => null
        };
        if (typeError is not null)
        {
            Error(typeError);
            return;
        }

        if (value is JsonObject obj && schema["properties"] is JsonObject properties)
        {
            var required = (schema["required"] as JsonArray)?.Select(item => item!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal) ?? [];
            foreach (var (key, property) in properties)
            {
                var propertyPath = Join(path, key);
                if (obj.TryGetPropertyValue(key, out var member))
                    Check(property!.AsObject(), member, propertyPath, errors);
                else if (required.Contains(key))
                    errors.Add(new SchemaIssue(propertyPath, "missing"));
            }
            if (schema["additionalProperties"]?.GetValueKind() == JsonValueKind.False)
                foreach (var key in obj.Select(pair => pair.Key).Where(key => !properties.ContainsKey(key)))
                    errors.Add(new SchemaIssue(Join(path, key), "extra_forbidden"));
        }

        if (value is JsonArray array)
        {
            if (schema["minItems"].Number() is { } minimum && array.Count < minimum)
                Error("too_short");
            if (schema["maxItems"].Number() is { } maximum && array.Count > maximum)
                Error("too_long");
            if (schema["uniqueItems"].IsTrue() &&
                array.Select(item => CheckpointJson.Format(item, sorted: true)).Distinct().Count() != array.Count)
                Error("value_error");
            if (schema["items"] is JsonObject itemSchema)
                for (var index = 0; index < array.Count; index++)
                    Check(itemSchema, array[index], Join(path, index.ToString()), errors);
        }

        if (value.Text() is { } text)
        {
            var length = Wire.Length(text);
            if (schema["minLength"].Number() is { } minimum && length < minimum)
                Error("string_too_short");
            else if (schema["maxLength"].Number() is { } maximum && length > maximum)
                Error("string_too_long");
            else if (schema["pattern"].Text() is { } pattern && !Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant))
                Error("string_pattern_mismatch");
        }

        if (kind == JsonValueKind.Number && schema["type"].Text() is ("integer" or "number"))
        {
            // Python accepts unbounded non-negative integers on MI-007 input.
            var number = value.Number();
            if (number is null && schema["type"].Text() == "number")
                Error("finite_number");
            if (schema["minimum"].Number() is { } min && (number < min || number is null && value!.ToJsonString().StartsWith('-')))
                Error("greater_than_equal");
            if (schema["maximum"].Number() is { } max && (number > max || number is null))
                Error("less_than_equal");
            if (schema["exclusiveMinimum"].Number() is { } exclusive && (number <= exclusive || number is null))
                Error("greater_than");
        }
    }

    private List<SchemaIssue> Errors(JsonObject schema, JsonNode? value, string path)
    {
        var errors = new List<SchemaIssue>();
        Check(schema, value, path, errors);
        return errors;
    }

    private static string Join(string path, string key) => path.Length == 0 ? key : path + "." + key;
}
