using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InterSim.Ml;

internal sealed class Routes(Settings settings, InterviewRuntime interview, Transcription transcription, QuestionGeneration questions)
{
    private static readonly byte[] OpenApi = Wire.Asset("openapi.json");
    private static readonly Dictionary<string, byte[]> Documentation = new()
    {
        ["/docs"] = Wire.Asset("docs.html"),
        ["/docs/oauth2-redirect"] = Wire.Asset("oauth2-redirect.html"),
        ["/redoc"] = Wire.Asset("redoc.html")
    };
    private static readonly HashSet<string> PostPaths =
        ["/api/v1/interviewer", "/api/v1/evaluator", "/api/v1/transcriptions",
            "/api/v1/question-bank/generate", "/api/v1/question-generation"];
    private static readonly HashSet<string> HealthPaths = ["/health", "/health/live", "/health/ready"];

    internal async Task<IResult> Match(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "";
        var clean = path.TrimEnd('/');
        var method = http.Request.Method;
        if (clean == "/api/v1/transcriptions")
            return await transcription.Run(http, clean != path);

        if (clean != path && (PostPaths.Contains(clean) || HealthPaths.Contains(clean) ||
            Documentation.ContainsKey(clean) || clean == "/openapi.json"))
            return Redirect(http, clean);

        if (path is "/api/v1/interviewer" or "/api/v1/evaluator")
            return await interview.Run(http, path.EndsWith("/interviewer", StringComparison.Ordinal) ? "interviewer" : "evaluator");

        if (PostPaths.Contains(path))
        {
            if (!HttpMethods.IsPost(method))
                return MethodNotAllowed(http, "POST");
            return path == "/api/v1/question-generation" ? await questions.Run(http) : await LegacyQuestionBank.Run(http);
        }

        if (HealthPaths.Contains(path) || path == "/openapi.json" || Documentation.ContainsKey(path))
        {
            var docs = !HealthPaths.Contains(path);
            if (!HttpMethods.IsGet(method) && !(docs && HttpMethods.IsHead(method)))
                return MethodNotAllowed(http, docs ? "HEAD, GET" : "GET");
            if (path == "/openapi.json")
                return new WireResponse(OpenApi, 200);
            if (Documentation.TryGetValue(path, out var document))
                return Results.Bytes(document, "text/html; charset=utf-8");
            if (path == "/health/ready" && settings.OpenRouterKey.Length == 0)
                return Wire.Result(new { detail = "OPENROUTER_API_KEY is not configured" }, 503);
            return Wire.Result(new { status = path == "/health/ready" ? "ready" : "ok", service = "ml-service" });
        }
        return Wire.Result(new { detail = "Not Found" }, 404);
    }

    internal static IResult MethodNotAllowed(HttpContext http, string allowed)
    {
        http.Response.Headers.Allow = allowed;
        return Wire.Result(new { detail = "Method Not Allowed" }, 405);
    }

    internal static IResult Redirect(HttpContext http, string path) => Results.Redirect(
        $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}{path}{http.Request.QueryString}",
        preserveMethod: true);
}

internal static class LegacyQuestionBank
{
    private static readonly string[] Grades = ["junior", "middle", "senior"];

    internal static async Task<IResult> Run(HttpContext http)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        JsonNode? root;
        try
        {
            root = buffer.Length == 0 ? null : Wire.IsJson(http.Request.ContentType)
                ? Wire.Parse(buffer.ToArray())
                : JsonValue.Create(Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (JsonException exception)
        {
            var contents = Encoding.UTF8.GetString(buffer.ToArray());
            var lines = contents.Split('\n');
            var line = (int)(exception.LineNumber ?? 0);
            var position = lines.Take(line).Sum(value => Wire.Length(value) + 1);
            if (line < lines.Length)
            {
                var bytes = Encoding.UTF8.GetBytes(lines[line]);
                position += Wire.Length(Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, (int)(exception.BytePositionInLine ?? 0)))));
            }
            var trimmed = contents.TrimEnd();
            var error = JsonError(trimmed, position);
            return Wire.Result(new
            {
                detail = new[] { new
            {
                type = "json_invalid", loc = new object[] { "body", position }, msg = "JSON decode error",
                input = new JsonObject(), ctx = new { error }
            } }
            }, 422);
        }

        if (root is not JsonObject input)
        {
            if (buffer.Length == 0)
                return Wire.Result(new
                {
                    detail = new[] { new
                {
                    type = "missing", loc = new[] { "body" }, msg = "Field required", input = (object?)null
                } }
                }, 422);

            return Wire.Result(new
            {
                detail = new[] { new
            {
                type = "model_attributes_type", loc = new[] { "body" },
                msg = "Input should be a valid dictionary or object to extract fields from", input = root
            } }
            }, 422);
        }

        var errors = new List<JsonObject>();
        void Error(string field, string type, string message, JsonNode? value, JsonObject? context = null)
        {
            var error = new JsonObject
            {
                ["type"] = type,
                ["loc"] = new JsonArray(JsonValue.Create("body"), JsonValue.Create(field)),
                ["msg"] = message,
                ["input"] = value?.DeepClone()
            };
            if (context is not null)
                error["ctx"] = context;
            errors.Add(error);
        }

        foreach (var name in new[] { "specialization", "topic", "min_grade", "difficulty", "count" })
        {
            if (!input.TryGetPropertyValue(name, out var field))
            {
                if (name != "count")
                    Error(name, "missing", "Field required", input);
                continue;
            }

            if (name == "min_grade")
            {
                if (!Grades.Contains(field.Text()))
                    Error(name, "enum", "Input should be 'junior', 'middle' or 'senior'", field,
                        new JsonObject { ["expected"] = "'junior', 'middle' or 'senior'" });
            }
            else if (name == "count")
            {
                if (!field.IsInteger())
                    Error(name, "int_type", "Input should be a valid integer", field);
                else if (field.Number() < 1 || field.Number() is null && field!.ToJsonString().StartsWith('-'))
                    Error(name, "greater_than_equal", "Input should be greater than or equal to 1", field,
                        new JsonObject { ["ge"] = 1 });
                else if (field.Number() is null or > 50)
                    Error(name, "less_than_equal", "Input should be less than or equal to 50", field,
                        new JsonObject { ["le"] = 50 });
            }
            else if (field.Text() is not { } text)
                Error(name, "string_type", "Input should be a valid string", field);
            else if (text.Length == 0)
                Error(name, "string_too_short", "String should have at least 1 character", field,
                    new JsonObject { ["min_length"] = 1 });
            else if (string.IsNullOrWhiteSpace(text))
                Error(name, "string_pattern_mismatch", "String should match pattern '\\S'", field,
                    new JsonObject { ["pattern"] = "\\S" });
        }
        foreach (var (name, field) in input)
            if (name is not ("specialization" or "topic" or "min_grade" or "difficulty" or "count"))
                Error(name, "extra_forbidden", "Extra inputs are not permitted", field);

        if (errors.Count != 0)
            return Wire.Result(new { detail = errors }, 422);

        var topic = input["topic"].Text();
        var grades = Grades[Array.IndexOf(Grades, input["min_grade"].Text())..];
        var total = (int)(input["count"].Number() ?? 10);
        return Wire.Result(new
        {
            questions = Enumerable.Range(1, total).Select(index => new
            {
                question_text = $"[STUB {index}] Технический вопрос по теме {topic}",
                reference_answers = grades.Select(grade => new { grade, reference_answer = $"[STUB] Эталонный ответ для грейда {grade}." }),
                criteria = new[] { new
                {
                    criterion_id = $"stub_criterion_{index}",
                    description = $"[STUB] Критерий по теме {topic}.",
                    grade_configs = grades.Select(grade => new
                    {
                        grade, weight = 1.0, max_score = 3, expected_level = $"[STUB] Ожидаемый уровень: {grade}.",
                        anchors = Enumerable.Range(0, 4).Select(score => new { score, description = $"[STUB] Описание балла {score}." })
                    })
                } }
            })
        });
    }

    private static string JsonError(string content, int index)
    {
        var before = content[..Math.Min(index, content.Length)].TrimEnd();
        if (before.EndsWith('{') || before.EndsWith(',') && content.TrimStart().StartsWith('{'))
            return "Expecting property name enclosed in double quotes";
        if (before.Length == 0 || before.EndsWith(':') || before.EndsWith('['))
            return "Expecting value";
        return "Expecting ',' delimiter";
    }
}
