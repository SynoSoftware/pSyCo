using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>Starts this program as administrator so that it calls <see cref="Administrator.RunAsync"/> with <paramref name="key"/>.
/// It returns once the person has answered Windows' question.</summary>
/// <exception cref="Win32Exception">The person refused, or Windows could not start it.</exception>
public delegate System.Diagnostics.Process? StartAsAdministrator(string key);

/// <summary>Runs files again that Windows denied, in a second process of this program that has administrator rights and no window.</summary>
/// <remarks>
/// <para>To the queue and to the person it is a retry like any other. Only the work of its turn differs: the second process runs the
/// files with this engine and tells over a pipe how far it is, what it asks and how it ended.</para>
/// <para>The person's other programs must not gain anything from that process. Only an administrator can open the pipe, only the
/// started process gets the orders, and it accepts only orders whose hash is on its command line, from a window of this same
/// program. Windows refuses it every junction that a program without administrator rights made; the window follows those of the
/// person before (<see cref="RealFolder"/>). A symbolic link is not covered; without administrator rights a
/// program can make one only in Windows' Developer Mode.</para>
/// </remarks>
public static partial class Administrator
{
    internal const int Cancelled = 1223;
    private const int InvalidData = 13;
    private const int GeneralFailure = 31;
    private const int NameLength = 32;
    private const string PipePrefix = "psyco-administrator-";
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly Lazy<bool> CanAskOnce = new(ReadCanAsk);
    // The page asks for each of many files at once, and a letter hardly ever changes.
    private const long LetterMilliseconds = 1000;
    private static readonly ConcurrentDictionary<char, (long ReadAt, bool IsLocal)> Letters = new();

    /// <summary>Whether this process has no administrator rights, so Windows can ask for them. A person whose account has none gives
    /// the password of an administrator.</summary>
    /// <remarks>Windows before version 22H2 of Windows 10 cannot refuse the junctions of other programs.</remarks>
    public static bool CanAsk => CanAskOnce.Value;

    private static unsafe bool ReadCanAsk()
    {
        const uint query = 8;
        const int elevation = 20;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19045))
            return false;
        var opened = RunningProcess.OpenProcessToken(RunningProcess.GetCurrentProcess(), query, out var token) != 0;
        using (token)
        {
            int isElevated;
            uint length;
            return opened && GetTokenInformation(token, elevation, &isElevated, sizeof(int), &length) != 0 && isElevated == 0;
        }
    }

    /// <summary>Whether administrator rights can help with a path that Windows denied. A server decides by its own rules.</summary>
    /// <remarks>It reads only what the letter stands for, so a drive that does not answer cannot delay it.</remarks>
    public static bool Reaches(string path)
    {
        if (path is not [var letter, ':', '\\', ..] || !char.IsAsciiLetter(letter))
            return false;
        var now = Environment.TickCount64;
        if (Letters.TryGetValue(letter, out var known) && now - known.ReadAt < LetterMilliseconds)
            return known.IsLocal;
        var isLocal = IsLocal(path[..2]);
        Letters[letter] = (now, isLocal);
        return isLocal;
    }

    private static bool IsLocal(string drive)
    {
        var holder = SessionLetter.ReadFolder(drive) is [_, ':', ..] folder ? folder[..2] : drive;
        // A share's device is the program that reaches servers, and the letter follows it, as in "\Device\LanmanRedirector\;Z:".
        return SessionLetter.ReadDevice(holder) is { } device && device.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            !device.Contains(@"\;", StringComparison.Ordinal) && !device.Contains("Mup", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the started process does: the orders that the window hands over, and nothing else.</summary>
    /// <returns>The process's exit code: 0 or Windows' error.</returns>
    public static async Task<int> RunAsync(string key)
    {
        var error = RefuseNewLinks();
        if (error == 0)
            error = OwnNewFiles();
        return error == 0 ? await ServeAsync(key).ConfigureAwait(false) : error;
    }

    /// <summary><see cref="RunAsync"/> without the rules that hold for the whole process.</summary>
    internal static async Task<int> ServeAsync(string key)
    {
        if (key.Length <= NameLength || !key.All(char.IsAsciiHexDigit))
            return InvalidData;
        try
        {
            // The window must not act with the rights of this process.
            var pipe = new NamedPipeClientStream(".", PipePrefix + key[..NameLength], PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Anonymous);
            await using var closing = pipe.ConfigureAwait(false);
            using (var limit = new CancellationTokenSource(ConnectLimit))
                await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            // Any program can start this one with a key of its own, and Windows' question then names pSyCo.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var window) == 0 || RunningProcess.ReadImage(window) is not { } image ||
                !image.Equals(RunningProcess.ReadImage((uint)Environment.ProcessId), StringComparison.OrdinalIgnoreCase))
                return InvalidData;
            var bytes = await Messages.ReadBytesAsync(pipe).ConfigureAwait(false);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != key[NameLength..])
                return InvalidData;
            var orders = Messages.Parse<AdministratorOrders>(bytes);
            using var letters = SessionLetter.Define(orders.Letters, out var refused);
            if (refused is not null)
            {
                await Messages.SendAsync(pipe, AdministratorUpdate.Refuse(orders, refused)).ConfigureAwait(false);
                return 0;
            }
            using var links = RealFolder.Use(orders.Links);
            await new FileOperations().ServeAsync(orders, pipe).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return Cancelled;
        }
        catch (JsonException)
        {
            return InvalidData;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return (failure.HResult & 0xFFFF) is var code and not 0 ? code : GeneralFailure;
        }
    }

    /// <summary>Does the orders and answers the window until they are done. When the window goes away, the work stops.</summary>
    /// <param name="read">Describes the progress since the last call.</param>
    internal static async Task ServeAsync<TProgress, TReport>(Operation<TProgress, TReport> run, OperationQueue queue, Stream pipe,
        Func<TProgress, AdministratorUpdate> read, Func<TReport, AdministratorUpdate> end) where TProgress : struct
    {
        try
        {
            var command = Messages.ReadAsync<AdministratorCommand>(pipe);
            var isPaused = false;
            var received = 0L;
            // An answer starts the turn again. Until then its standing still does not mean that it needs the person.
            var startsNeeded = 0L;
            (TProgress Progress, bool IsQuiet, TransferLocations? Stalled)? told = null;
            while (!run.Completion.IsCompleted)
            {
                await Task.WhenAny(run.Completion, command, Task.Delay(Tick)).ConfigureAwait(false);
                if (command.IsCompleted)
                {
                    var (act, answers) = await command.ConfigureAwait(false);
                    received++;
                    switch (act)
                    {
                        case AdministratorAct.Stop:
                            _ = run.StopAsync();
                            break;
                        case AdministratorAct.Answer when run is TransferRun transfer:
                            var before = queue.Observe(run.Id)?.Status;
                            var hasWork = false;
                            foreach (var (question, decision) in answers)
                                hasWork |= transfer.Answer(question, decision) && decision != TransferDecision.Skip;
                            if (hasWork && before is { Grant: null })
                                startsNeeded = before.Value.LastStart + 1;
                            break;
                        default:
                            isPaused = act == AdministratorAct.Pause;
                            break;
                    }
                    told = null;
                    command = Messages.ReadAsync<AdministratorCommand>(pipe);
                }
                if (queue.Observe(run.Id)?.Status.IsPaused != isPaused)
                    queue.SetPaused(run.Id, isPaused);
                var turn = queue.Observe(run.Id)?.Status;
                var stalled = turn?.StalledTransfer;
                var isQuiet = turn is { Grant: null, StalledTransfer: null } still && (still.IsPaused || still.LastStart >= startsNeeded);
                var progress = run.ReadProgress().Progress;
                if (told is { } last && last.IsQuiet == isQuiet && last.Stalled == stalled && last.Progress.Equals(progress))
                    continue;
                told = (progress, isQuiet, stalled);
                await Messages.SendAsync(pipe, read(progress) with { IsQuiet = isQuiet, Stalled = stalled, Received = received }).ConfigureAwait(false);
            }
            await Messages.SendAsync(pipe, end(await run.Completion.ConfigureAwait(false))).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await run.StopAsync().ConfigureAwait(false);
            await ((Task)run.Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    /// <summary>Makes Windows refuse this process every path through a junction that a program without administrator rights made.</summary>
    private static unsafe int RefuseNewLinks()
    {
        const int redirectionTrust = 16;
        uint enforce = 1;
        return SetProcessMitigationPolicy(redirectionTrust, &enforce, sizeof(uint)) != 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Makes the user the owner of what this process creates. Windows would give it to the Administrators group, and then the
    /// person could not change its permissions.</summary>
    private static unsafe int OwnNewFiles()
    {
        const uint queryAndAdjustDefault = 0x88;
        const int tokenOwner = 4;
        using var identity = WindowsIdentity.GetCurrent();
        var user = new byte[identity.User!.BinaryLength];
        identity.User.GetBinaryForm(user, 0);
        var opened = RunningProcess.OpenProcessToken(RunningProcess.GetCurrentProcess(), queryAndAdjustDefault, out var token) != 0;
        using (token)
        {
            if (!opened)
                return Marshal.GetLastPInvokeError();
            fixed (byte* sid = user)
            {
                var owner = sid;
                return SetTokenInformation(token, tokenOwner, &owner, (uint)sizeof(byte*)) != 0 ? 0 : Marshal.GetLastPInvokeError();
            }
        }
    }

    /// <summary>Whole messages over a pipe, each after its length.</summary>
    internal static class Messages
    {
        // Far above a message about 100,000 files, so a wrong length cannot take the memory of either process.
        private const int MostBytes = 256 << 20;

        private static readonly JsonSerializerOptions Options = new()
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { NameCases } }
        };

        internal static byte[] Write<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Options);

        internal static T Parse<T>(byte[] message) => JsonSerializer.Deserialize<T>(message, Options) ?? throw new JsonException();

        internal static T Parse<T>(JsonElement message) => message.Deserialize<T>(Options) ?? throw new JsonException();

        internal static Task SendAsync<T>(Stream pipe, T message) => SendBytesAsync(pipe, Write(message));

        internal static async Task SendBytesAsync(Stream pipe, byte[] message)
        {
            await pipe.WriteAsync(BitConverter.GetBytes(message.Length)).ConfigureAwait(false);
            await pipe.WriteAsync(message).ConfigureAwait(false);
        }

        internal static async Task<T> ReadAsync<T>(Stream pipe) => Parse<T>(await ReadBytesAsync(pipe).ConfigureAwait(false));

        internal static async Task<byte[]> ReadBytesAsync(Stream pipe)
        {
            var prefix = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(prefix).ConfigureAwait(false);
            var length = BitConverter.ToInt32(prefix);
            if (length is < 0 or > MostBytes)
                throw new IOException($"A message of {length} bytes.");
            var message = new byte[length];
            await pipe.ReadExactlyAsync(message).ConfigureAwait(false);
            return message;
        }

        // The cases of these types are the records inside them.
        private static void NameCases(JsonTypeInfo type)
        {
            if (type.Type != typeof(TransferItem) && type.Type != typeof(EntryEditOutcome) && type.Type != typeof(DeleteOutcome))
                return;
            type.PolymorphismOptions = new();
            foreach (var nested in type.Type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
            {
                if (nested.IsSubclassOf(type.Type))
                    type.PolymorphismOptions.DerivedTypes.Add(new(nested, nested.Name));
            }
        }
    }

    /// <summary>The window's end of the pipe.</summary>
    internal sealed class Session : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly byte[] _orders;

        private Session(NamedPipeServerStream pipe, byte[] orders) => (_pipe, _orders) = (pipe, orders);

        /// <summary>Why the work ended without a last update; null when a Stop ended it.</summary>
        internal EntryEditOutcome? Lost { get; private set; }

        /// <summary>Has Windows ask the person, and waits until the process is there.</summary>
        /// <returns>The session, or Windows' error; <see cref="Cancelled"/> when the person refused.</returns>
        /// <remarks>A Stop does not take Windows' question back. A process that starts after it finds no pipe and ends.</remarks>
        internal static async Task<(Session? Session, int Error)> StartAsync(AdministratorOrders orders, StartAsAdministrator start, CancellationToken stop)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                var bytes = Messages.Write(orders);
                var name = Convert.ToHexString(RandomNumberGenerator.GetBytes(NameLength / 2));
                var access = new PipeSecurity();
                access.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                pipe = NamedPipeServerStreamAcl.Create(PipePrefix + name, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, inBufferSize: 0, outBufferSize: 0, access);
                using var process = await Task.Run(() => start(name + Convert.ToHexString(SHA256.HashData(bytes))), CancellationToken.None)
                    .WaitAsync(stop).ConfigureAwait(false);
                if (process is null)
                    return (null, GeneralFailure);

                var connected = pipe.WaitForConnectionAsync(stop);
                var ended = process.WaitForExitAsync(stop);
                await Task.WhenAny(connected, ended).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (!connected.IsCompleted)
                    return (null, process.ExitCode is > 0 and var code ? code : GeneralFailure);
                await connected.ConfigureAwait(false);
                if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) == 0 || client != process.Id)
                    return (null, InvalidData);
                var session = new Session(pipe, bytes);
                pipe = null;
                return (session, 0);
            }
            catch (Win32Exception error)
            {
                return (null, error.NativeErrorCode);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return (null, (error.HResult & 0xFFFF) is var code and not 0 ? code : GeneralFailure);
            }
            finally
            {
                if (pipe is not null)
                    await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Hands over the orders in the turn and follows the work. The process stands still while the turn makes room or is
        /// paused, and while only the person's answers are missing the turn holds no drive.</summary>
        /// <param name="answers">What the person answers; null for a kind of operation that asks nothing.</param>
        /// <returns>The last update; null when the process went away, and then only what it told is known.</returns>
        internal async Task<AdministratorUpdate?> RunAsync(OperationWork work, ChannelReader<TransferAnswer>? answers,
            Action<AdministratorUpdate> observe, CancellationToken stop)
        {
            var (queue, turn) = work;
            try
            {
                if (!await queue.EnterWorkAsync(turn, stop).ConfigureAwait(false))
                    return null;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return null;
            }
            var isWorking = true;
            // The commands go out one after the other without holding up the loop below. It must go on reading, because each process
            // can stand still in a write until the other one reads.
            var sending = Task.CompletedTask;
            var sent = 0L;
            // An update that left before the answer arrived still has the question.
            HashSet<TransferQuestionId> settled = [];
            try
            {
                await Messages.SendBytesAsync(_pipe, _orders).ConfigureAwait(false);
                var never = new TaskCompletionSource<bool>().Task;
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var stopping = stop.Register(() => stopped.TrySetResult());
                var update = Messages.ReadAsync<AdministratorUpdate>(_pipe);
                var answered = WaitForAnswer();
                var (isPaused, isStopping, isQuiet, asks) = (false, false, false, false);
                while (true)
                {
                    var observed = queue.Observe(turn);
                    if (stop.IsCancellationRequested && !isStopping)
                    {
                        isStopping = true;
                        Send(AdministratorAct.Stop);
                    }
                    else if (!isStopping && !isPaused && observed?.Status.Mode is TurnMode.Yielding or TurnMode.SetAside)
                    {
                        isPaused = true;
                        Send(AdministratorAct.Pause);
                    }
                    if (isQuiet && !isStopping && (isPaused || asks))
                    {
                        isWorking = false;
                        queue.LeaveWork(turn);
                        try
                        {
                            if (!isPaused && queue.WaitForAnswer(turn))
                            {
                                await answered.WaitAsync(stop).ConfigureAwait(false);
                                queue.ResumeAnswered(turn);
                            }
                            isWorking = await queue.EnterWorkAsync(turn, stop).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested)
                        {
                        }
                        // Without a turn only Stop is left.
                        if (!isWorking)
                        {
                            await stopped.Task.ConfigureAwait(false);
                            continue;
                        }
                        if (isPaused)
                            Send(AdministratorAct.Resume);
                        isPaused = isQuiet = false;
                    }
                    if (answered.IsCompleted)
                    {
                        var isOpen = await answered.ConfigureAwait(false);
                        List<TransferAnswer> given = [];
                        while (answers!.TryRead(out var answer))
                        {
                            given.Add(answer);
                            settled.Add(answer.QuestionId);
                        }
                        if (given.Count != 0)
                            Send(AdministratorAct.Answer, [.. given]);
                        answered = isOpen ? WaitForAnswer() : never;
                    }

                    await Task.WhenAny(update, answered, isStopping ? never : stopped.Task, isStopping || observed is null ? never : observed.Value.Changed)
                        .ConfigureAwait(false);
                    if (!update.IsCompleted)
                        continue;
                    var told = await update.ConfigureAwait(false);
                    if (told.HasEnded)
                        return told;
                    if (settled.Count != 0 && told.Transfer is { } change)
                        told = told with { Transfer = change with { Questions = change.Questions.RemoveAll(question => settled.Contains(question.QuestionId)) } };
                    observe(told);
                    // It stands still only when it does so after the last command.
                    (isQuiet, asks) = (told.IsQuiet && told.Received == sent, told.Transfer is { Questions.IsEmpty: false });
                    // The drive that hangs goes to other operations. The process then goes on only after Resume.
                    if (told.Stalled is { } stalled)
                        queue.SetAside(turn, stalled);
                    update = Messages.ReadAsync<AdministratorUpdate>(_pipe);
                }

                void Send(AdministratorAct act, ImmutableArray<TransferAnswer> given = default)
                {
                    sent++;
                    sending = SendAfterAsync(sending, new(act, given.IsDefault ? [] : given));
                }

                async Task SendAfterAsync(Task before, AdministratorCommand command)
                {
                    await before.ConfigureAwait(false);
                    await Messages.SendAsync(_pipe, command).ConfigureAwait(false);
                }

                Task<bool> WaitForAnswer() => answers?.WaitToReadAsync(CancellationToken.None).AsTask() ?? never;
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                const int processAborted = 1067;
                if (!stop.IsCancellationRequested)
                    Lost = new EntryEditOutcome.Refused(Environment.ProcessPath!, processAborted);
                return null;
            }
            finally
            {
                // A command that a process no longer takes fails when the pipe closes, and the lost update already said so.
                _ = sending.ContinueWith(static command => command.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                if (isWorking)
                    queue.LeaveWork(turn);
            }
        }

        public ValueTask DisposeAsync() => _pipe.DisposeAsync();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetProcessMitigationPolicy(int MitigationPolicy, void* lpBuffer, nuint dwLength);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeClientProcessId(SafePipeHandle Pipe, out uint ClientProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(SafePipeHandle Pipe, out uint ServerProcessId);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial int GetTokenInformation(SafeAccessTokenHandle TokenHandle, int TokenInformationClass, void* TokenInformation,
        uint TokenInformationLength, uint* ReturnLength);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int SetTokenInformation(SafeAccessTokenHandle TokenHandle, int TokenInformationClass, void* TokenInformation,
        uint TokenInformationLength);
}

internal enum AdministratorAct { Pause, Resume, Stop, Answer }

/// <param name="Answers">For <see cref="AdministratorAct.Answer"/>; empty for the others.</param>
internal readonly record struct AdministratorCommand(AdministratorAct Act, ImmutableArray<TransferAnswer> Answers);

/// <summary>The entries that the process does again; one of the two.</summary>
internal sealed record AdministratorOrders(AdministratorOrders.TransferPart? Transfer, AdministratorOrders.DeletePart? Delete)
{
    /// <summary>The letters in the paths that only the person's session has.</summary>
    public ImmutableArray<SessionLetter> Letters { get; init; } = [];

    /// <summary>The links in the paths that the process may follow.</summary>
    public ImmutableArray<RealFolder> Links { get; init; } = [];

    /// <param name="Entries">The paths that the retry is for.</param>
    /// <param name="Items">What the earlier run reported for them.</param>
    /// <param name="Names">Which entry got which name at the destination.</param>
    internal sealed record TransferPart(ImmutableArray<Selection> Sources, string Destination, string? Name, ExistingFiles Policy,
        TransferAction Action, ImmutableArray<string> Entries, ImmutableArray<TransferItem> Items, ImmutableArray<OperationRecovery.SavedName> Names)
    {
        /// <inheritdoc cref="SelectedNames.IsContinued"/>
        public bool IsContinued { get; init; }

        /// <inheritdoc cref="AcceptedTransfer.IsLedByOthers"/>
        public bool IsLedByOthers { get; init; }

        internal AcceptedTransfer Accept()
        {
            TransferSource.Selection[] parts = [.. Sources.Select(static part => new TransferSource.Selection(part.Path, part.Entries, part.Identity)
            {
                Filter = part.Filter is { } filter ? NameMask.Parse(filter) : null, RelativeBase = part.RelativeBase, Verify = part.Verify, Match = part.Match
            })];
            TransferSource source = parts is [var only] ? only : new TransferSource.Selections([.. parts]);
            var names = new SelectedNames(source);
            names.Restore(Names, IsContinued);
            return new(source, Destination, Name, Policy, Action, names) { IsLedByOthers = IsLedByOthers };
        }
    }

    internal sealed record Selection(string Path, FileIdentity? Identity, ImmutableArray<FolderEntry> Entries, string? Filter, string? RelativeBase,
        bool Verify, FileMatch Match);

    internal sealed record DeletePart(ImmutableArray<SourceFolder> Folders, ImmutableArray<BlockedEntry> Entries);

    internal static AdministratorOrders For(AcceptedTransfer rest, IReadOnlyCollection<TransferItem> items)
    {
        string[] folders = [.. rest.Source.Parts.Select(static part => part.Path), rest.Destination];
        return new(PartOf(rest, items), null) { Letters = SessionLetter.Of(folders), Links = RealFolder.Of(folders) };
    }

    /// <summary>The orders without anything that a drive has to tell.</summary>
    internal static TransferPart PartOf(AcceptedTransfer rest, IReadOnlyCollection<TransferItem> items) =>
        new([.. rest.Source.Parts.Cast<TransferSource.Selection>()
            .Select(static part => new Selection(part.Path, part.Identity, part.Entries, part.Filter?.Text, part.RelativeBase, part.Verify, part.Match))],
            rest.Destination, rest.Name, rest.Policy, rest.Action, [.. items.Select(static item => item.Source)], [.. items], rest.Names)
        {
            IsContinued = rest.SelectedNames.IsContinued, IsLedByOthers = rest.IsLedByOthers
        };

    internal static AdministratorOrders For(ImmutableArray<SourceFolder> folders, IReadOnlyCollection<BlockedEntry> entries) =>
        new(null, new(folders, [.. entries]))
        {
            Letters = SessionLetter.Of(folders.Select(static folder => folder.Folder.Path)),
            Links = RealFolder.Of(folders.Select(static folder => folder.Folder.Path))
        };
}

/// <summary>What the process tells: how far it is, or how it ended.</summary>
internal sealed record AdministratorUpdate
{
    /// <summary>Nothing works in the process: it is paused, or waits for an answer.</summary>
    public bool IsQuiet { get; init; }
    /// <summary>Where the process waits for a drive that does not answer; null while it does not.</summary>
    public TransferLocations? Stalled { get; init; }
    /// <summary>How many commands the process had taken when it told this.</summary>
    public long Received { get; init; }
    public TransferChange? Transfer { get; init; }
    public DeleteProgress? Delete { get; init; }
    public TransferEnd? EndedTransfer { get; init; }
    public DeleteEnd? EndedDelete { get; init; }

    internal bool HasEnded => EndedTransfer is not null || EndedDelete is not null;

    /// <summary>The end of orders that the process cannot begin.</summary>
    internal static AdministratorUpdate Refuse(AdministratorOrders orders, EntryEditOutcome failure) => orders.Delete is not null
        ? new() { EndedDelete = new(0, 0, Stopped: false, [], failure, []) }
        : new() { EndedTransfer = new([], Stopped: false, failure, default, null, [], [], TransferChange.From(default, 0, 0)) };

    internal readonly record struct Failed(TransferItem Item, long? Size);

    /// <param name="Failures">Those since the last change, as <paramref name="Handled"/>.</param>
    internal sealed record TransferChange(TransferCounts Counts, ulong Transferred, ulong Settled, ulong InFlight, ulong Verified, bool Verifies,
        TransferEstimate? Estimate, TransferFileProgress? File, ImmutableArray<TransferQuestion> Questions, ImmutableArray<Failed> Failures,
        ImmutableArray<string> Handled)
    {
        /// <param name="failures">How many failures were told before, as <paramref name="handled"/>.</param>
        internal static TransferChange From(TransferProgress progress, int failures, int handled) => new(progress.Counts, progress.BytesTransferred,
            progress.BytesSettled, progress.BytesInFlight, progress.BytesVerified, progress.Verifies, progress.Estimate, progress.CurrentFile,
            [.. progress.Questions.Values], [.. progress.Failures.Skip(failures).Select(static failure => new Failed(failure.Item, failure.Size))],
            [.. progress.Handled.Skip(handled)]);

        internal TransferProgress ApplyTo(TransferProgress progress) => progress with
        {
            Counts = Counts,
            BytesTransferred = Transferred,
            BytesSettled = Settled,
            BytesInFlight = InFlight,
            BytesVerified = Verified,
            Verifies = Verifies,
            Estimate = Estimate,
            CurrentFile = File,
            PendingQuestions = Questions.IsEmpty ? null : Questions.ToImmutableDictionary(static question => question.QuestionId),
            FoundFailures = Failures.IsEmpty ? progress.FoundFailures
                : progress.Failures.AddRange(Failures.Select(static failure => new TransferFailure(failure.Item, failure.Size))),
            HandledEntries = Handled.IsEmpty ? progress.HandledEntries : progress.Handled.AddRange(Handled)
        };
    }

    internal sealed record TransferEnd(ImmutableArray<TransferItem> Details, bool Stopped, EntryEditOutcome? PreparationFailure, TransferCounts Counts,
        EntryEditOutcome.DestinationFull? DestinationFailure, ImmutableArray<string> Unreached, ImmutableArray<OperationRecovery.SavedName> Names,
        TransferChange Last)
    {
        internal TransferReport Report => new(Details, Stopped, PreparationFailure, Counts)
        {
            DestinationFailure = DestinationFailure, Unreached = Unreached
        };
    }

    internal sealed record DeleteEnd(ulong Items, ulong Bytes, bool Stopped, ImmutableArray<DeleteIssue> Issues, EntryEditOutcome? Failure,
        ImmutableArray<string> Finished)
    {
        internal DeleteReport Report => new(Items, Bytes, Stopped, Issues) { Failure = Failure, Finished = Finished };
    }
}
