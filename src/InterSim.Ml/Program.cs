using System.Net;
using InterSim.Ml;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
if (config["ML_LOG_LEVEL"] is { } level)
{
    builder.Logging.SetMinimumLevel(level.ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" or "information" => LogLevel.Information,
        "warn" or "warning" => LogLevel.Warning,
        "error" => LogLevel.Error,
        "critical" => LogLevel.Critical,
        _ => throw new InvalidOperationException("Invalid ML_LOG_LEVEL")
    });
}
if (config["ASPNETCORE_URLS"] is null && config["ASPNETCORE_HTTP_PORTS"] is null && config["urls"] is null)
    builder.WebHost.UseUrls("http://0.0.0.0:8001");
builder.WebHost.ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = null;
});
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(Settings.Integer(config, "ML_SHUTDOWN_TIMEOUT_SECONDS", 60, 1, 3600)));
var settings = Settings.Read(config);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<InterviewRuntime>();
builder.Services.AddSingleton<Transcription>();
builder.Services.AddSingleton<QuestionGeneration>();
builder.Services.AddSingleton<Routes>();
foreach (var name in new[] { "interview", "questiongen", "groq" })
{
    builder.Services.AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = name == "questiongen" ? TimeSpan.FromSeconds(10) : Timeout.InfiniteTimeSpan,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5),
            MaxConnectionsPerServer = 100
        });
}

var app = builder.Build();
var routes = app.Services.GetRequiredService<Routes>();
var concurrency = Settings.Integer(config, "ML_CONCURRENCY", 32, 1, int.MaxValue);
var active = 0;
app.Run(async http =>
{
    var status = 200;
    var start = System.Diagnostics.Stopwatch.GetTimestamp();
    try
    {
        if (Interlocked.Increment(ref active) > concurrency)
            await Results.Text("Service Unavailable", statusCode: 503).ExecuteAsync(http);
        else
            await (await routes.Match(http)).ExecuteAsync(http);
        status = http.Response.StatusCode;
    }
    catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
    {
        status = 499;
    }
    catch (IOException) when (http.RequestAborted.IsCancellationRequested)
    {
        status = 499;
    }
    catch (Exception exception) when (!http.Response.HasStarted)
    {
        status = 500;
        app.Logger.LogError("event=unhandled_request exception_type={Type}", exception.GetType().Name);
        await Results.Text("Internal Server Error", statusCode: 500).ExecuteAsync(http);
    }
    finally
    {
        Interlocked.Decrement(ref active);
        app.Logger.LogInformation("method={Method} status={Status} duration_ms={Duration}",
            http.Request.Method, status, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
});

await app.RunAsync();
