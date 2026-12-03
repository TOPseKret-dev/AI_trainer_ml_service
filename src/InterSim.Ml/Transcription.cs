using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;
using MediaTypeHeaderValue = System.Net.Http.Headers.MediaTypeHeaderValue;

namespace InterSim.Ml;

internal sealed partial class Transcription(Settings settings, IHttpClientFactory clients, ILogger<Transcription> log)
{
    private const int FileLimit = 25_000_000;
    private const int WireLimit = FileLimit + 65_536;
    private const int SharedLimit = 32 * 1024 * 1024;
    private const int AdmissionLimit = 14;
    private readonly SemaphoreSlim slots = new(4, 4);
    private readonly object admission = new();
    private int ongoing;
    private int reserved;

    internal async Task<IResult> Run(HttpContext http, bool redirect)
    {
        lock (admission)
        {
            if (ongoing >= AdmissionLimit)
                return Error(http, new AudioError("ASR_QUEUE_FULL", 503, true));
            ongoing++;
        }

        var bytes = 0;
        Guid? attemptId = null;
        try
        {
            using var upload = new MemoryStream();
            using (var uploadBudget = Wire.Timeout(http.RequestAborted, TimeSpan.FromSeconds(30)))
            {
                var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (true)
                    {
                        var count = await http.Request.Body.ReadAsync(chunk.AsMemory(), uploadBudget.Token);
                        if (count == 0)
                            break;
                        if (bytes + count > WireLimit)
                            throw new AudioError("PAYLOAD_TOO_LARGE", 413);
                        lock (admission)
                        {
                            if (reserved + count > SharedLimit)
                                throw new AudioError("ASR_QUEUE_FULL", 503, true);
                            reserved += count;
                            bytes += count;
                        }
                        upload.Write(chunk, 0, count);
                    }
                }
                catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
                {
                    throw new AudioError("ASR_TIMEOUT", 504, true);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
            }

            if (redirect)
                return Routes.Redirect(http, "/api/v1/transcriptions");
            if (!HttpMethods.IsPost(http.Request.Method))
                return Routes.MethodNotAllowed(http, "POST");

            upload.Position = 0;
            var input = await ReadForm(http.Request.ContentType, upload, http.RequestAborted);
            if (!Guid.TryParse(input.AttemptId, out var attempt) ||
                !Guid.TryParse(input.SpecializationId, out _) ||
                input.Question is null || Wire.Length(input.Question) is not (>= 1 and <= 10000) ||
                !TryDate(input.Deadline, out var deadline) || input.Audio is null)
                return Error(http, new AudioError("ASR_INVALID_INPUT", 422), validation: true);

            attemptId = attempt;
            if (!HasTimezone(input.Deadline!))
                throw new AudioError("ASR_INVALID_INPUT", 422);
            if (Wire.MediaType(input.AudioMime) != "audio/webm")
                throw new AudioError("AUDIO_FORMAT_UNSUPPORTED", 415);
            if (input.Audio.Length > FileLimit)
                throw new AudioError("PAYLOAD_TOO_LARGE", 413);
            if (input.Audio.Length == 0)
                throw new AudioError("AUDIO_EMPTY", 422);

            return await Transcribe(input.Audio, attempt, input.Question, deadline, http.RequestAborted);
        }
        catch (InvalidMultipart error)
        {
            return Wire.Result(new { detail = error.Message }, 400);
        }
        catch (AudioError error)
        {
            return Error(http, error, attemptId);
        }
        finally
        {
            lock (admission)
            {
                ongoing--;
                reserved -= bytes;
            }
        }
    }

    private static IResult Error(HttpContext http, AudioError error, Guid? attempt = null, bool validation = false)
    {
        if (error.RetryAfter is { } retry)
            http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        var details = new JsonObject();
        if (attempt.HasValue)
            details["attempt_id"] = attempt.Value.ToString();
        details["retryable"] = error.Retryable;
        return Wire.Result(new
        {
            error = new
            {
                code = error.Code,
                message = validation ? "Invalid ASR input" : error.Code,
                details
            }
        }, error.Status);
    }

    private static async Task<AudioInput> ReadForm(string? contentType, Stream body, CancellationToken token)
    {
        if (Wire.MediaType(contentType) != "multipart/form-data")
            return new AudioInput();
        if (!Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media) || !media.Boundary.HasValue)
            throw new InvalidMultipart("Missing boundary in multipart.");

        var boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value!;
        var input = new AudioInput();
        try
        {
            var reader = new MultipartReader(boundary, body) { HeadersCountLimit = 64, HeadersLengthLimit = 65_536 };
            var files = 0;
            var fields = 0;
            while (await reader.ReadNextSectionAsync(token) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.Name.HasValue)
                    throw new InvalidMultipart("The Content-Disposition header field \"name\" must be provided.");

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                {
                    if (++files > 1000)
                        throw new InvalidMultipart("Too many files. Maximum number of files is 1000.");
                    if (name == "file")
                    {
                        input.Audio = await Wire.ReadAsync(section.Body, WireLimit, token);
                        input.AudioMime = section.ContentType;
                    }
                    else if (name is "attempt_id" or "question_text" or "specialization_id" or "deadline_at")
                    {
                        input.Set(name, null);
                    }
                    continue;
                }

                if (++fields > 1000)
                    throw new InvalidMultipart("Too many fields. Maximum number of fields is 1000.");
                try
                {
                    var value = Encoding.UTF8.GetString(await Wire.ReadAsync(section.Body, 1024 * 1024, token));
                    if (name == "file")
                        input.Audio = null;
                    else
                        input.Set(name, value);
                }
                catch (BodyTooLarge)
                {
                    throw new InvalidMultipart("Part exceeded maximum size of 1024KB.");
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidMultipart("There was an error parsing the body");
        }
        return input;
    }

    private static bool HasTimezone(string text) => System.Text.RegularExpressions.Regex.IsMatch(
        text, @"(?i)(z|[+-]\d{2}:?\d{2})$") ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static bool TryDate(string? text, out DateTimeOffset value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var timestamp) &&
            double.IsFinite(timestamp))
        {
            try
            {
                value = DateTimeOffset.UnixEpoch.AddSeconds(Math.Abs(timestamp) > 2e10 ? timestamp / 1000 : timestamp);
                return true;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return text?.Contains('-') == true
            ? DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value)
            : DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }

    private async Task<IResult> Transcribe(byte[] audio, Guid attempt, string question, DateTimeOffset deadline, CancellationToken aborted)
    {
        var received = DateTimeOffset.UtcNow;
        var start = Stopwatch.GetTimestamp();
        var remaining = Math.Min(30, (deadline - received).TotalSeconds);
        if (remaining <= 0)
            throw new AudioError("ASR_TIMEOUT", 504, true);
        using var elapsed = Wire.Timeout(aborted, TimeSpan.FromSeconds(remaining));
        var entered = false;
        try
        {
            using (var queue = Wire.Timeout(aborted, TimeSpan.FromSeconds(Math.Min(remaining, 10))))
            {
                try
                {
                    await slots.WaitAsync(queue.Token);
                    entered = true;
                }
                catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
                {
                    throw new AudioError("ASR_QUEUE_TIMEOUT", 504, true);
                }
            }
            var processing = Stopwatch.GetTimestamp();
            if (settings.GroqKey.Length == 0)
                throw new AudioError("ASR_NOT_CONFIGURED", 503);
            var duration = await Decode(audio, elapsed.Token);
            var text = await Recognize(audio, question, elapsed.Token);
            return Wire.Result(new
            {
                attempt_id = attempt,
                recognized_text = text,
                audio_duration_ms = duration,
                language = "ru",
                provider = "groq",
                model = "whisper-large-v3-turbo",
                ml_received_at = received,
                queue_ms = (long)Math.Round(Stopwatch.GetElapsedTime(start, processing).TotalMilliseconds),
                processing_ms = (long)Math.Round(Stopwatch.GetElapsedTime(processing).TotalMilliseconds),
                glossary_version = (string?)null
            });
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            throw new AudioError("ASR_TIMEOUT", 504, true);
        }
        finally
        {
            if (entered)
                slots.Release();
        }
    }

    private async Task<int> Decode(byte[] audio, CancellationToken token)
    {
        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("intersim-asr-");
            var file = Path.Combine(directory.FullName, "input.webm");
            await File.WriteAllBytesAsync(file, audio, token);
            var probe = Wire.Parse(await RunProcess("ffprobe",
                ["-v", "error", "-protocol_whitelist", "file", "-show_streams", "-show_format", "-of", "json", file],
                1024 * 1024, token));
            if (probe.Field("streams") is not JsonArray { Count: 1 } streams ||
                streams[0].Field("codec_name").Text() != "opus" ||
                !(probe.Field("format").Field("format_name").Text() ?? "").Contains("webm", StringComparison.Ordinal))
                throw new AudioError("AUDIO_FORMAT_UNSUPPORTED", 415);

            var pcm = await RunProcess("ffmpeg",
                ["-v", "error", "-nostdin", "-xerror", "-protocol_whitelist", "file", "-i", file, "-t", "181",
                    "-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"],
                181 * 32000 + 32000, token);
            var duration = pcm.Length / 32d;
            if (duration > 180000)
                throw new AudioError("AUDIO_DURATION_EXCEEDED", 422);
            if (pcm.Length == 0)
                throw new AudioError("AUDIO_INVALID", 422);
            if (!VoiceActivity.HasSpeech(pcm))
                throw new AudioError("ASR_NO_SPEECH", 422);
            return (int)Math.Round(duration);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException ||
            error is Win32Exception { NativeErrorCode: 2 })
        {
            throw new AudioError("ASR_NOT_CONFIGURED", 503);
        }
        catch (Exception error) when (error is JsonException or BodyTooLarge)
        {
            throw new AudioError("AUDIO_INVALID", 422);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new AudioError("ASR_UNAVAILABLE", 503, true);
        }
        finally
        {
            if (directory is not null)
            {
                try { directory.Delete(recursive: true); }
                catch (IOException) { log.LogWarning("event=asr_temp_cleanup_failed"); }
                catch (UnauthorizedAccessException) { log.LogWarning("event=asr_temp_cleanup_failed"); }
            }
        }
    }

    private static async Task<byte[]> RunProcess(string executable, string[] arguments, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = Wire.ReadAsync(process.StandardOutput.BaseStream, limit, token);
        var stderr = Wire.ReadAsync(process.StandardError.BaseStream, 1024 * 1024, token);
        try
        {
            await Task.WhenAny(stdout, stderr);
            // Surface a limit or cancellation before waiting for a child blocked on a full pipe.
            if (stdout.IsCompleted || stderr.IsCompleted)
                await (stdout.IsCompleted ? stdout : stderr);
            var output = await stdout;
            var diagnostic = await stderr;
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0 || Encoding.UTF8.GetString(diagnostic).Contains("File ended prematurely", StringComparison.Ordinal))
                throw new AudioError("AUDIO_INVALID", 422);
            return output;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            try { await Task.WhenAll(stdout, stderr); }
            catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
        }
    }

    private async Task<string> Recognize(byte[] data, string question, CancellationToken token)
    {
        using var client = clients.CreateClient("groq");
        using var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/webm");
        using var form = new MultipartFormDataContent();
        form.Add(file, "file", "audio.webm");
        form.Add(new StringContent("whisper-large-v3-turbo"), "model");
        form.Add(new StringContent("ru"), "language");
        form.Add(new StringContent("0"), "temperature");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent(Wire.Prefix(question, 200)), "prompt");
        using var message = new HttpRequestMessage(HttpMethod.Post, settings.GroqEndpoint) { Content = form };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.GroqKey);
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            log.LogInformation("function=asr_provider status={Status}", status);
            if (status is 408 or 504)
                throw new AudioError("ASR_TIMEOUT", 504, true);
            if (status is 401 or 403)
                throw new AudioError("ASR_PROVIDER_AUTH_ERROR", 503);
            if (status == 429 || status >= 500)
                throw new AudioError("ASR_UNAVAILABLE", 503, true, Wire.RetryAfter(response, 86400));
            if (status != 200)
                throw new AudioError("ASR_PROVIDER_CONFIG_ERROR", 503);

            var payload = Wire.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var text = payload.Field("text").Text();
            if (text is null || Wire.Length(text) > 100000)
                throw new AudioError("ASR_INVALID_RESPONSE", 502, true);
            if (string.IsNullOrWhiteSpace(text) || payload.Field("segments") is JsonArray { Count: > 0 } segments &&
                segments.All(segment => segment.Field("no_speech_prob").Number() >= 0.6m && segment.Field("avg_logprob").Number() < -1))
                throw new AudioError("ASR_NO_SPEECH", 422);
            return text.Trim();
        }
        catch (JsonException)
        {
            throw new AudioError("ASR_INVALID_RESPONSE", 502, true);
        }
        catch (Exception error) when (error is HttpRequestException or HttpIOException)
        {
            throw new AudioError("ASR_UNAVAILABLE", 503, true);
        }
    }

    private sealed class AudioInput
    {
        internal byte[]? Audio { get; set; }
        internal string? AudioMime { get; set; }
        internal string? AttemptId { get; private set; }
        internal string? SpecializationId { get; private set; }
        internal string? Question { get; private set; }
        internal string? Deadline { get; private set; }

        internal void Set(string? name, string? value)
        {
            switch (name)
            {
                case "attempt_id": AttemptId = value; break;
                case "specialization_id": SpecializationId = value; break;
                case "question_text": Question = value; break;
                case "deadline_at": Deadline = value; break;
            }
        }
    }

    private sealed class InvalidMultipart(string message) : Exception(message);
    private sealed class AudioError(string code, int status, bool retryable = false, int? retryAfter = null) : Exception(code)
    {
        internal string Code { get; } = code;
        internal int Status { get; } = status;
        internal bool Retryable { get; } = retryable;
        internal int? RetryAfter { get; } = retryAfter;
    }
}

internal static partial class VoiceActivity
{
    internal static unsafe bool HasSpeech(byte[] pcm)
    {
        const int frameBytes = 960;
        var count = (pcm.Length + frameBytes - 1) / frameBytes;
        var required = Math.Min(4, Math.Max(1, (count + 1) / 2));
        if (Create(out var handle) != 0)
            throw new IOException("Unable to allocate WebRTC VAD");
        using var vad = new VadHandle(handle);
        if (vad.IsInvalid || Init(vad) != 0 || SetMode(vad, 3) != 0)
            throw new IOException("Unable to initialize WebRTC VAD");

        Span<byte> frame = stackalloc byte[frameBytes];
        var consecutive = 0;
        for (var offset = 0; offset < pcm.Length; offset += frameBytes)
        {
            frame.Clear();
            pcm.AsSpan(offset, Math.Min(frameBytes, pcm.Length - offset)).CopyTo(frame);
            fixed (byte* pointer = frame)
            {
                var voiced = ProcessFrame(vad, 16000, (short*)pointer, frameBytes / 2);
                if (voiced < 0)
                    throw new IOException("WebRTC VAD rejected PCM frame");
                consecutive = voiced == 1 ? consecutive + 1 : 0;
            }
            if (consecutive >= required)
                return true;
        }
        return false;
    }

    private sealed class VadHandle : SafeHandle
    {
        internal VadHandle(IntPtr value) : base(IntPtr.Zero, true) => SetHandle(value);
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() { Free(handle); return true; }
    }

    [LibraryImport("intersim_vad", EntryPoint = "WebRtcVad_Create")]
    private static partial int Create(out IntPtr handle);
    [LibraryImport("intersim_vad", EntryPoint = "WebRtcVad_Free")]
    private static partial void Free(IntPtr handle);
    [LibraryImport("intersim_vad", EntryPoint = "WebRtcVad_Init")]
    private static partial int Init(VadHandle handle);
    [LibraryImport("intersim_vad", EntryPoint = "WebRtcVad_set_mode")]
    private static partial int SetMode(VadHandle handle, int mode);
    [LibraryImport("intersim_vad", EntryPoint = "WebRtcVad_Process")]
    private static unsafe partial int ProcessFrame(VadHandle handle, int rate, short* pcm, nuint samples);
}
