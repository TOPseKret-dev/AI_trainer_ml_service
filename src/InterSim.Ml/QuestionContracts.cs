using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace InterSim.Ml;

internal sealed class QuestionContracts
{
    private static readonly JsonObject Catalog = Wire.AssetObject("catalog.json");
    private static readonly JsonObject CaseFolding = Wire.AssetObject("casefold.json");
    internal static readonly JsonObject Settings = Wire.AssetObject("questiongen.json");
    private static readonly JsonObject Input = Wire.AssetObject("question_generation_input.schema.json");
    private static readonly ContractSchema RequestSchema = new(Input);
    private static readonly ContractSchema ResultSchema = new(Wire.AssetObject("question_generation_output.schema.json"));
    private static readonly Dictionary<string, ContractSchema> Stages = Settings["stages"]!.AsObject().ToDictionary(
        stage => stage.Key, stage => new ContractSchema(stage.Value!["schema"]!.AsObject()));
    private static readonly string[] GradeOrder = ["Junior", "Middle", "Senior"];
    private static readonly HashSet<string> StructuralStrings =
        ["request_id", "specialization", "grade", "min_grade", "severity"];

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["кхд"] = "dwh",
        ["требования"] = "requirements",
        ["сбор требований"] = "requirements",
        ["интеграции"] = "integration",
        ["базы данных"] = "databases",
        ["транзакции"] = "databases",
        ["качество данных"] = "etl"
    };

    internal static JsonObject Request(JsonNode? raw)
    {
        if (raw is not JsonObject request)
            throw new QuestionError("INVALID_INPUT");
        var normalized = request.CloneObject();
        Trim(normalized);
        if (RequestSchema.Issues(normalized).Count != 0)
            throw new QuestionError("INVALID_INPUT");

        normalized = Ordered(normalized, Input, Input).AsObject();
        var id = normalized["request_id"].Text()!;
        if (!Guid.TryParseExact(id, "D", out var guid))
            throw new QuestionError("INVALID_INPUT");
        normalized["request_id"] = guid.ToString();
        if (!Unique(normalized["existing_questions"]!.AsArray(), "id") ||
            !Unique(normalized["materials"]!.AsArray(), "id") ||
            normalized["materials"]!.AsArray().Any(item => item!["id"].Text()!.StartsWith("matrix:", StringComparison.Ordinal)) ||
            Encoding.UTF8.GetByteCount(CheckpointJson.Format(normalized)) > 120000)
            throw new QuestionError("INVALID_INPUT");
        return normalized;
    }

    internal static JsonObject StageValue(string stage, JsonNode? raw)
    {
        if (raw is not JsonObject obj)
            throw new InvalidGeneration("Invalid structured response", [new SchemaIssue("", "model_type")]);
        Trim(obj);
        var issues = Stages[stage].Issues(obj);
        if (issues.Count != 0)
            throw new InvalidGeneration("Invalid structured response", issues.Take(20).ToArray());
        var schema = Settings["stages"]![stage]!["schema"]!.AsObject();
        return Ordered(obj, schema, schema).AsObject();
    }

    internal static JsonObject CompileCandidate(JsonObject candidate, JsonObject request, JsonArray existing)
    {
        var grades = candidate["grade_configs"]!.AsArray().Select(reference => reference!["grade"].Text()!).ToArray();
        var criteria = candidate["criteria"]!.AsArray();
        if (!grades.SequenceEqual(Grades(grades[0])) || !Unique(criteria, "id") || !Unique(criteria, "description"))
            throw ModelIssue("");
        foreach (var criterion in criteria)
        {
            var configs = criterion!["grade_configs"]!.AsArray();
            if (!configs.Select(config => config!["grade"].Text()).SequenceEqual(grades))
                throw ModelIssue("");
            for (var index = 0; index < configs.Count; index++)
            {
                var anchors = configs[index]!["anchors"]!.AsArray();
                if (!anchors.Select(anchor => anchor!["score"].Number()).SequenceEqual(new decimal?[] { 0, 1, 2 }) ||
                    !Unique(anchors, "description"))
                    throw ModelIssue($"criteria.{criteria.IndexOf(criterion)}.grade_configs.{index}");
                anchors[0]!["description"] = Settings["zero"].Text();
                anchors[1]!["description"] = Settings["partial"].Text();
                if (!Unique(anchors, "description"))
                    throw ModelIssue($"criteria.{criteria.IndexOf(criterion)}.grade_configs.{index}");
            }
        }

        if (!grades.SequenceEqual(Grades(request["grade"].Text()!)))
            throw new InvalidGeneration("grade_configs must cover requested minimum grade through Senior");
        var text = candidate["text"].Text()!;
        if (!Regex.IsMatch(text, "[а-яА-Я]{3}"))
            throw new InvalidGeneration("question must be in Russian");
        foreach (var value in candidate["grade_configs"]!.AsArray().Select(item => item!["reference_answer"].Text()!).Prepend(text))
            if (Regex.IsMatch(value, @"\[STUB|\bTODO\b|\bLorem ipsum\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidGeneration("placeholder content forbidden");

        var normalized = Normalize(text);
        if (existing.Any(item => Normalize(item!["text"].Text()!) == normalized))
            throw new InvalidGeneration("exact duplicate of existing question");
        return candidate;
    }

    internal static void Review(string stage, JsonObject review)
    {
        var checks = review["checks"]!.AsObject();
        var blocking = Blocking(review);
        if (checks.All(item => item.Value.IsTrue()) == blocking)
            throw ModelIssue("");
        if (stage == "distinct" && checks.Any(item => item.Key != "distinctness" && !item.Value.IsTrue()))
            throw new InvalidGeneration("distinct review may fail only distinctness check");
    }

    internal static void ValidateResult(JsonObject result)
    {
        if (ResultSchema.Issues(result).Count != 0)
            throw new InvalidOperationException("Checkpoint result does not match the HTTP contract");
    }

    internal static bool Blocking(JsonObject review) => review["defects"]!.AsArray()
        .Any(defect => defect!["severity"].Text() is "major" or "critical");

    internal static string[] Grades(string minimum) => GradeOrder[Array.IndexOf(GradeOrder, minimum)..];

    internal static JsonArray Materials(JsonObject request)
    {
        var normalized = Normalize(request["area"].Text()!);
        var area = Aliases.GetValueOrDefault(normalized, normalized);
        var materials = new JsonArray();
        foreach (var entry in Catalog["competencies"]!.AsArray())
        {
            if (entry!["area"].Text() != area)
                continue;
            materials.Add(new JsonObject
            {
                ["id"] = "matrix:" + entry["competency_id"].Text(),
                ["text"] = string.Join("; ", entry["source_refs"]!.AsArray().Select(item => item!["label"].Text())) +
                    ". " + entry["interpretation"].Text()
            });
        }
        foreach (var item in request["materials"]!.AsArray())
            materials.Add(item!.DeepClone());
        return materials;
    }

    internal static string Normalize(string text)
    {
        var result = new StringBuilder();
        var space = false;
        foreach (var input in text.EnumerateRunes())
        {
            var folded = CaseFolding[input.ToString()].Text() ?? input.ToString();
            foreach (var rune in folded.EnumerateRunes())
            {
                if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherNumber or UnicodeCategory.LetterNumber || rune.Value == '_')
                {
                    if (space && result.Length > 0)
                        result.Append(' ');
                    space = false;
                    result.Append(rune.Value == 'ё' ? "е" : rune.ToString());
                }
                else
                    space = true;
            }
        }
        return result.ToString();
    }

    private static InvalidGeneration ModelIssue(string path) => new("Invalid value", [new SchemaIssue(path, "value_error")]);

    private static bool Unique(JsonArray array, string key) =>
        array.Select(item => item![key].Text()).Distinct().Count() == array.Count;

    private static void Trim(JsonNode value)
    {
        if (value is JsonObject obj)
        {
            foreach (var (key, member) in obj.ToArray())
            {
                if (member.Text() is { } text && !StructuralStrings.Contains(key))
                    obj[key] = PythonTrim(text);
                else if (member is not null)
                    Trim(member);
            }
        }
        else if (value is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
                if (array[index].Text() is { } text)
                    array[index] = PythonTrim(text);
                else if (array[index] is { } item)
                    Trim(item);
        }
    }

    private static string PythonTrim(string text)
    {
        static bool Space(char value) => char.IsWhiteSpace(value) || value is >= '\x1c' and <= '\x1f';
        var start = 0;
        var end = text.Length;
        while (start < end && Space(text[start]))
            start++;
        while (end > start && Space(text[end - 1]))
            end--;
        return text[start..end];
    }

    // Reconstruct Pydantic's field order and defaults. The emitted nested text is part of call identity.
    private static JsonNode Ordered(JsonNode value, JsonObject schema, JsonObject root)
    {
        if (schema["$ref"].Text() is { } reference)
            schema = root["$defs"]![reference.Split('/')[^1]]!.AsObject();
        if (schema["anyOf"] is JsonArray alternatives)
        {
            var first = alternatives[0]!.AsObject();
            return Ordered(value, first, root);
        }
        if (value is JsonObject obj && schema["properties"] is JsonObject properties)
        {
            var result = new JsonObject();
            foreach (var (key, definition) in properties)
            {
                var field = definition!.AsObject();
                if (obj.TryGetPropertyValue(key, out var member))
                    result[key] = member is null ? null : Ordered(member, field, root);
                else if (field.TryGetPropertyValue("default", out var defaultValue))
                    result[key] = defaultValue?.DeepClone();
                else if (key is "existing_questions" or "materials" or "skills")
                    result[key] = new JsonArray();
            }
            return result;
        }
        if (value is JsonArray array && schema["items"] is JsonObject item)
            return new JsonArray(array.Select(member => member is null ? null : Ordered(member, item, root)).ToArray());
        if (schema["type"].Text() == "number" && value.Number() is { } number)
        {
            var text = ((double)number).ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
            return Wire.Parse(text.Contains('.') || text.Contains('e') ? text : text + ".0")!;
        }
        return value.DeepClone();
    }
}

internal sealed class InvalidGeneration(string message, IReadOnlyList<SchemaIssue>? issues = null) : Exception(message)
{
    internal IReadOnlyList<SchemaIssue>? Issues { get; } = issues;
}
