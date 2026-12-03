using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace InterSim.Ml;

internal sealed partial class QuestionJournal : IDisposable
{
    private const int ReadWrite = 2;
    private const int Create = 64;
    private const int CloseOnExec = 524288;
    private const int DirectoryOnly = 65536;
    private const int ExclusiveNonblocking = 2 | 4;
    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string root;
    private readonly string path;
    private readonly SafeFileHandle handle;

    internal JsonObject Data { get; }
    internal JsonObject Calls => Data["calls"]!.AsObject();
    internal JsonObject Slots => Data["slots"]!.AsObject();

    internal QuestionJournal(string root, Guid id, string identity)
    {
        this.root = root;
        path = Path.Combine(root, $"{id:D}.json");
        handle = Acquire(Path.Combine(root, $"{id:D}.lock"), "JOB_BUSY");
        try
        {
            Data = File.Exists(path) ? Wire.Parse(File.ReadAllBytes(path)) as JsonObject
                ?? throw new JsonException("Invalid checkpoint")
                : new JsonObject
                {
                    ["identity"] = identity,
                    ["calls"] = new JsonObject(),
                    ["slots"] = new JsonObject(),
                    ["result"] = null
                };

            if (Data["identity"].Text() != identity)
                throw new QuestionError("IDEMPOTENCY_CONFLICT");
            if (Data["calls"] is not JsonObject || Data["slots"] is not JsonObject)
                throw new JsonException("Invalid checkpoint structure");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void EnsurePrivateDirectory(string root)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Question generation requires Linux flock");
        Directory.CreateDirectory(root, PrivateDirectory);
        if (Stat(root, out var owner, out var mode) != 0 || owner != EffectiveUid() || (mode & 63) != 0)
            throw new QuestionError("STORAGE_UNAVAILABLE");
    }

    private static unsafe int Stat(string path, out uint uid, out ushort mode)
    {
        // Linux statx has a stable ABI across the supported architectures.
        Span<byte> data = stackalloc byte[256];
        fixed (byte* pointer = data)
        {
            var result = Statx(-100, path, 0, 0x0000000a, pointer);
            uid = result == 0 ? BitConverter.ToUInt32(data[20..24]) : 0;
            mode = result == 0 ? BitConverter.ToUInt16(data[28..30]) : (ushort)0;
            return result;
        }
    }

    internal static SafeFileHandle Acquire(string path, string busyCode)
    {
        var file = Open(path, ReadWrite | Create | CloseOnExec, (uint)PrivateFile);
        if (file < 0)
            throw new IOException("Unable to open generation lock");
        var handle = new SafeFileHandle((IntPtr)file, true);
        if (Flock(handle, ExclusiveNonblocking) == 0)
            return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == 11)
            throw new QuestionError(busyCode);
        throw new IOException("Unable to acquire generation lock");
    }

    internal void Save()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Question generation requires Linux fsync");
        var temp = Path.Combine(root, $".checkpoint-{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = PrivateFile
            }))
            {
                stream.Write(Encoding.UTF8.GetBytes(CheckpointJson.Format(Data)));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            var directory = Open(root, DirectoryOnly | CloseOnExec, 0);
            if (directory < 0)
                throw new IOException("Unable to open checkpoint directory");
            using var directoryHandle = new SafeFileHandle((IntPtr)directory, true);
            if (Sync(directoryHandle) != 0)
                throw new IOException("Unable to sync checkpoint directory");
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public void Dispose() => handle.Dispose();

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, uint mode);
    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(SafeFileHandle fd, int operation);
    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Sync(SafeFileHandle fd);
    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int Statx(int fd, string path, int flags, uint mask, byte* data);
    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint EffectiveUid();
}
