using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

/// <summary>How a start of pSyCo ended its claim on a data folder.</summary>
internal abstract record InstanceClaim
{
    private InstanceClaim() { }

    /// <summary>This process holds the data folder and opens the window.</summary>
    internal sealed record Claimed(RunningInstance Instance) : InstanceClaim;

    /// <summary>The running process took the request; this process ends.</summary>
    internal sealed record HandedOff : InstanceClaim;

    /// <summary>Another process held the data folder for the whole bound without taking the request.</summary>
    /// <param name="Connected">True when that process had its request pipe open but did not answer.</param>
    internal sealed record Unanswered(bool Connected) : InstanceClaim;

    /// <summary>The data folder could not be locked, so this process opens its window without a claim.</summary>
    internal sealed record Unlocked(string Problem) : InstanceClaim;
}

/// <summary>
/// Holds one data folder for this process, and receives the requests of later starts
/// that name the same data folder.
/// </summary>
/// <remarks>
/// An open lock file in the data folder is the claim. The request pipe is open only while the
/// window takes requests. Its name holds the user's SID and a hash of the data folder, and its
/// access list admits only that user.
/// </remarks>
internal sealed class RunningInstance
{
    internal const int MessageLimit = 256 * 1024;
    private const int LengthSize = sizeof(int);
    private const byte Accepted = 1;
    private const byte Refused = 0;
    private static readonly TimeSpan HandoffBound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectSlice = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ReadBound = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly FileStream _lock;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();

    private RunningInstance(FileStream claim, string pipeName)
    {
        _lock = claim;
        _pipeName = pipeName;
    }

    /// <summary>
    /// Claims <paramref name="dataFolder"/> for this process, or hands the command line to the
    /// process that holds it. Waits at most 10 seconds for a process that is starting or ending.
    /// </summary>
    internal static Task<InstanceClaim> ClaimAsync(string dataFolder, string currentDirectory, IReadOnlyList<string> arguments) =>
        Task.Run<InstanceClaim>(async () =>
        {
            var pipeName = PipeName(UserSid(), dataFolder);
            var message = Encode(currentDirectory, arguments);
            var waited = Stopwatch.StartNew();
            var connected = false;
            while (true)
            {
                try
                {
                    Directory.CreateDirectory(dataFolder);
                    var claim = new FileStream(Path.Join(dataFolder, "Instance.lock"), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
                    return new InstanceClaim.Claimed(new RunningInstance(claim, pipeName));
                }
                catch (IOException error) when ((error.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
                {
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return new InstanceClaim.Unlocked($"pSyCo could not lock its data folder “{dataFolder}” ({error.Message}). " +
                        "Another start can open a second pSyCo on it.");
                }

                var remaining = HandoffBound - waited.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return new InstanceClaim.Unanswered(connected);
                switch (await HandOffAsync(pipeName, message, remaining).ConfigureAwait(false))
                {
                    case Handoff.Accepted:
                        return new InstanceClaim.HandedOff();
                    case Handoff.Silent:
                        connected = true;
                        break;
                }
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            }
        });

    /// <summary>
    /// Takes the requests of later starts until <see cref="StopListening"/>, then frees the data
    /// folder for the next start. Call it on the window's thread.
    /// </summary>
    /// <param name="accept">Applies a request on the window's thread; false when the window is ending.</param>
    internal void Listen(Func<StartRequest, bool> accept) => _ = Work.ObserveAsync(ListenAsync(accept, _stop.Token));

    internal void StopListening() => _ = _stop.CancelAsync();

    /// <summary>Tells the person that a start could not hand over its request, off the window's thread.</summary>
    internal static Task ShowUnansweredAsync(InstanceClaim.Unanswered unanswered, string dataFolder) => Task.Run(() =>
    {
        var text = unanswered.Connected
            ? "pSyCo is running but does not answer, so it could not take this request."
            : "pSyCo is still starting or ending, so it could not take this request. Try again in a moment.";
        _ = MessageBoxW(0, $"{text}\n\nData folder: {dataFolder}", "pSyCo", MessageBoxIconWarning);
    });

    /// <summary>The request pipe's name: one per user and per data folder, whatever the folder's case or last separator.</summary>
    internal static string PipeName(string userSid, string dataFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder)).ToUpperInvariant();
        return $"pSyCo.{userSid}.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)), 0, 16)}";
    }

    /// <summary>
    /// A handoff message: the body's length as 4 bytes, little-endian, then the current directory
    /// and the arguments in UTF-8, separated by null characters, which a command line cannot hold.
    /// </summary>
    internal static byte[] Encode(string currentDirectory, IReadOnlyList<string> arguments)
    {
        if (currentDirectory.Contains('\0') || arguments.Any(argument => argument.Contains('\0')))
            throw new ArgumentException("A command line cannot hold a null character.", nameof(arguments));
        var text = string.Join('\0', arguments.Prepend(currentDirectory));
        var length = StrictUtf8.GetByteCount(text);
        if (length > MessageLimit)
            throw new ArgumentException("The command line is longer than a handoff message.", nameof(arguments));
        var message = new byte[LengthSize + length];
        BinaryPrimitives.WriteInt32LittleEndian(message, length);
        StrictUtf8.GetBytes(text, message.AsSpan(LengthSize));
        return message;
    }

    /// <returns>The body's length; null when it is negative or over <see cref="MessageLimit"/>.</returns>
    internal static int? BodyLength(ReadOnlySpan<byte> prefix) =>
        BinaryPrimitives.ReadInt32LittleEndian(prefix) is var length and >= 0 and <= MessageLimit ? length : null;

    /// <returns>The current directory and the arguments; null when the body is not UTF-8.</returns>
    internal static (string CurrentDirectory, string[] Arguments)? DecodeBody(ReadOnlySpan<byte> body)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        var parts = text.Split('\0');
        return (parts[0], parts[1..]);
    }

    private enum Handoff
    {
        NotListening,
        Accepted,
        Refused,
        Silent
    }

    private static async Task<Handoff> HandOffAsync(string pipeName, byte[] message, TimeSpan remaining)
    {
        using var bound = new CancellationTokenSource(remaining);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            var slice = remaining < ConnectSlice ? remaining : ConnectSlice;
            await pipe.ConnectAsync((int)Math.Ceiling(slice.TotalMilliseconds), bound.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            return Handoff.NotListening;
        }

        try
        {
            // Windows lets the running window come forward only when this start, which has the foreground, allows it.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server))
                AllowSetForegroundWindow(server);
            await pipe.WriteAsync(message, bound.Token).ConfigureAwait(false);
            var answer = new byte[1];
            var read = await pipe.ReadAsync(answer, bound.Token).ConfigureAwait(false);
            return read == 1 && answer[0] == Accepted ? Handoff.Accepted : Handoff.Refused;
        }
        catch (OperationCanceledException)
        {
            return Handoff.Silent;
        }
        catch (IOException)
        {
            return Handoff.Refused;
        }
    }

    // The awaits resume on the window's thread, so accept runs there. Pipe and file calls that
    // can wait run on the pool; the reads and writes are overlapped and return at once.
    private async Task ListenAsync(Func<StartRequest, bool> accept, CancellationToken stop)
    {
        try
        {
            while (await OpenServerAsync(stop) is { } server)
            {
                try
                {
                    await server.WaitForConnectionAsync(stop);
                    using var slow = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    slow.CancelAfter(ReadBound);
                    var request = await ReadRequestAsync(server, slow.Token);
                    var accepted = request is not null && !stop.IsCancellationRequested && accept(request);
                    await server.WriteAsync(new[] { accepted ? Accepted : Refused }, slow.Token);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                }
                finally
                {
                    await Task.Run(server.Dispose);
                }
            }
        }
        finally
        {
            // A window that lost its pipe keeps the data folder, so no second process opens on it.
            if (stop.IsCancellationRequested)
                await Task.Run(_lock.Dispose);
        }
    }

    /// <returns>The pipe's one server end; null when listening stopped, or when another pipe kept the name for the whole bound.</returns>
    /// <remarks>An ending process can still hold the name for a moment after it freed the data folder.</remarks>
    private async Task<NamedPipeServerStream?> OpenServerAsync(CancellationToken stop)
    {
        var waited = Stopwatch.StartNew();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                return await Task.Run(() => CreateServer(_pipeName), stop);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (waited.Elapsed > HandoffBound)
                {
                    Trace.TraceWarning("pSyCo could not open its request pipe, so later starts cannot reach this window: {0}", error);
                    return null;
                }
            }
            try
            {
                await Task.Delay(RetryDelay, stop);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    private static async Task<StartRequest?> ReadRequestAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        var prefix = new byte[LengthSize];
        await server.ReadExactlyAsync(prefix, cancellationToken);
        if (BodyLength(prefix) is not { } length)
            return null;
        var body = new byte[length];
        await server.ReadExactlyAsync(body, cancellationToken);
        return DecodeBody(body) is { } line ? StartRequest.Parse(line.Arguments, line.CurrentDirectory) : null;
    }

    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        // The user, but not over the network. The descriptor sets no integrity label: writing one needs a
        // privilege that an ordinary process does not hold, and the create then fails.
        var security = new PipeSecurity();
        security.SetSecurityDescriptorSddlForm($"D:P(D;;GA;;;NU)(A;;GA;;;{UserSid()})");
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private static string UserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new UnauthorizedAccessException("The process has no user.");
    }

    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const uint MessageBoxIconWarning = 0x30;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
