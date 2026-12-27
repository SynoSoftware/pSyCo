using System.Collections.Immutable;
using System.ComponentModel;
using Kit.Controls;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The drives and servers that the operations work on or wait for, each with how busy it is, so the person sees whether a slow
/// copy can go faster. It reads a disk once a second, only while the page is open and an operation uses the disk. The UI thread
/// owns it.
/// </summary>
internal sealed class DriveCards(Operations operations) : INotifyPropertyChanged
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private readonly Dictionary<OperationId, ImmutableArray<DriveUse>> _uses = [];
    private ReadCancellation? _reading;

    /// <summary>The drives in use, then those that an operation waits for, each group by letter. A drive that nothing uses any more
    /// keeps its card and its place until the page opens again.</summary>
    internal ImmutableArray<DriveCard> Cards { get; private set; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Attach()
    {
        if (_reading is not null)
            return;
        operations.PropertyChanged += OnOperationsChanged;
        var reading = _reading = new ReadCancellation();
        Follow();
        _ = Work.ObserveAsync(MeasureAsync(reading));
    }

    internal void Detach()
    {
        if (_reading is not { } reading)
            return;
        operations.PropertyChanged -= OnOperationsChanged;
        reading.Cancel();
        _reading = null;
        _uses.Clear();
        Publish([]);
    }

    internal void RefreshText()
    {
        foreach (var card in Cards)
            card.Show();
    }

    /// <summary>The drives of an operation whose number of files at once the person can choose.</summary>
    internal ImmutableArray<DriveCard> Of(OperationId operation) => _uses.TryGetValue(operation, out var uses)
        ? [.. Cards.Where(card => card.AtOnce is not null && uses.Any(use => use.Device == card.Device))] : [];

    private void OnOperationsChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(Operations.Queue))
            Follow();
    }

    private async Task MeasureAsync(ReadCancellation reading)
    {
        await using var owned = reading;
        using var timer = new PeriodicTimer(Second);
        try
        {
            while (await timer.WaitForNextTickAsync(reading.Token))
            {
                Follow();
                foreach (var card in Cards)
                    _ = Work.ObserveAsync(card.MeasureAsync());
            }
        }
        catch (OperationCanceledException) when (reading.Token.IsCancellationRequested)
        {
        }
    }

    /// <summary>Reads what each operation needs of each drive.</summary>
    private void Follow()
    {
        var cards = Cards.ToList();
        foreach (var card in cards)
            card.BeginNeeds();
        foreach (var operation in operations.Items)
        {
            if (operation.HasEnded)
            {
                _uses.Remove(operation.Id);
                continue;
            }
            // An operation whose drive went away has no turn until it is back.
            if (operation.Turn is { Drives.IsDefaultOrEmpty: false } turn)
                _uses[operation.Id] = turn.Drives;
            if (!_uses.TryGetValue(operation.Id, out var uses))
                continue;
            var hasServer = uses.Any(static use => use.Device.Server is not null);
            foreach (var use in uses)
            {
                var card = cards.Find(known => known.Device == use.Device);
                if (card is null)
                    cards.Add(card = new(use.Device, operations));
                card.Add(operation, use, operation.Turn switch
                {
                    null => operation.Unreachable is { } location && card.Holds(location) ? DriveNeed.Silent : DriveNeed.Awaited,
                    // A call that does not return hangs at the server when there is one.
                    { StalledTransfer: not null } => use.Device.Server is not null || !hasServer ? DriveNeed.Silent : DriveNeed.Awaited,
                    { Mode: TurnMode.Running or TurnMode.Yielding or TurnMode.Stopping } => DriveNeed.Used,
                    _ => DriveNeed.Awaited
                });
            }
        }
        foreach (var card in cards)
            card.EndNeeds();
        Publish(cards);
        var unknown = cards.Where(static card => !card.IsAsked).ToImmutableArray();
        if (!unknown.IsEmpty)
            _ = Work.ObserveAsync(DescribeAsync(unknown));
    }

    private async Task DescribeAsync(ImmutableArray<DriveCard> cards)
    {
        foreach (var card in cards)
            card.IsAsked = true;
        if (await operations.DescribeDrivesAsync([.. cards.Select(static card => card.Device)]) is not { } described || _reading is null)
            return;
        foreach (var (card, (description, meter)) in cards.Zip(described))
            card.Describe(description, meter);
        Publish(Cards);
    }

    private void Publish(IEnumerable<DriveCard> cards)
    {
        ImmutableArray<DriveCard> ordered = [.. cards.OrderBy(static card => card.IsAwaited).ThenBy(static card => card.Letters.Length == 0)
            .ThenBy(static card => card.Letters, StringComparer.Ordinal).ThenBy(static card => card.Device.Value, StringComparer.Ordinal)];
        if (ordered.SequenceEqual(Cards))
            return;
        Cards = ordered;
        PropertyChanged?.Invoke(this, new(nameof(Cards)));
    }
}

/// <summary>What an operation needs of a drive now, the strongest need last.</summary>
internal enum DriveNeed { None, Awaited, Used, Silent }

/// <summary>A line of a card: a number with its unit and its part of the most that the drive did.</summary>
/// <param name="Share">Empty while the drive has shown no peak.</param>
internal readonly record struct DriveLine(string Number, string Unit, string Share);

/// <summary>All that a card shows.</summary>
/// <param name="Word">Stands in the place of the lines while the drive has no work or does not answer.</param>
/// <param name="Requests">Null when nothing counts them, as for a server.</param>
/// <param name="IsLimitedByRequests">The share of <paramref name="Requests"/> is the higher one. The arrow and the higher share have
/// the colour of <paramref name="Tone"/>.</param>
internal sealed record DriveFace(string Title, string Letters, string Glyph, string Arrow, Tone Tone, string Word, DriveLine? Speed,
    DriveLine? Requests, bool IsLimitedByRequests, string ToolTip);

/// <summary>One drive or server.</summary>
internal sealed class DriveCard(DeviceId device, Operations operations) : INotifyPropertyChanged
{
    private static readonly ImmutableArray<int> Offered = [1, 2, 4, 8, 16, 32];
    // Windows answers within milliseconds, so a disk that has not answered after this many seconds hangs.
    private const int PatientSeconds = 3;
    private readonly List<string> _users = [];
    private DeviceDescription? _description;
    private DriveMeter? _meter;
    private DriveNeed _need;
    private bool _reads;
    private bool _writes;
    private double _copied;
    private DriveLoad? _load;
    // How many seconds the question to Windows is open; null while none is.
    private int? _asking;

    internal DeviceId Device => device;

    /// <summary>Windows was asked what the drive is.</summary>
    internal bool IsAsked { get; set; }

    /// <summary>The operations only wait for the drive, or did so when they last needed it.</summary>
    internal bool IsAwaited { get; private set; }

    /// <summary>The drive's name with its letters.</summary>
    internal string Name => $"{Face.Title} {Face.Letters}".Trim();

    /// <summary>How many files the drive copies at once; null when no copy uses it, as for a drive that only a Delete uses.</summary>
    internal AtOnce? AtOnce => operations.ReadAtOnce(device);

    /// <summary>The numbers that the person can choose, with the one in use and the default.</summary>
    internal static ImmutableArray<int> Choices(AtOnce now) => [.. Offered.Append(now.Number).Append(now.Default ?? now.Number).Distinct().Order()];

    /// <param name="files">Null finds the fastest number again.</param>
    internal async Task ChooseAsync(int? files)
    {
        await operations.SetAtOnceAsync(device, files);
        Show();
    }

    /// <summary>Such as "C: G:".</summary>
    internal string Letters => _description is { } drive ? string.Join(' ', drive.Letters.Select(static letter => letter + ":")) : string.Empty;

    internal DriveFace Face { get; private set; } = new(string.Empty, string.Empty, string.Empty, string.Empty, Tone.Neutral, string.Empty,
        Speed: null, Requests: null, IsLimitedByRequests: false, string.Empty);

    /// <summary>Announces <see cref="Face"/>.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BeginNeeds()
    {
        (_need, _reads, _writes, _copied) = (DriveNeed.None, false, false, 0);
        _users.Clear();
    }

    internal void Add(OperationActivity operation, DriveUse use, DriveNeed need)
    {
        _need = (DriveNeed)Math.Max((int)_need, (int)need);
        if (need == DriveNeed.Awaited)
            return;
        _users.Add(OperationText.Title(operation));
        if (need != DriveNeed.Used)
            return;
        _reads |= use.Reads;
        _writes |= use.Writes;
        if (operation.Speed is { Unit: ProgressUnit.Bytes } speed)
            _copied += speed.PerSecond;
    }

    internal void EndNeeds()
    {
        if (_need != DriveNeed.None)
            IsAwaited = _need == DriveNeed.Awaited;
        if (_need != DriveNeed.Used)
        {
            _load = null;
            // The thread that waits for the disk uses the meter.
            if (_asking is null)
                _meter?.Rest();
        }
        Show();
    }

    /// <summary>Whether a location such as "E:\" or "\\nas\files" lies on the drive.</summary>
    internal bool Holds(string location) => device.Server is { } server
        ? location.StartsWith(@"\\" + server + @"\", StringComparison.OrdinalIgnoreCase) || HasLetterOf(location)
        : HasLetterOf(location);

    private bool HasLetterOf(string location) => location is [var letter, ':', ..] &&
        _description?.Letters.Contains(char.ToUpperInvariant(letter)) == true;

    internal void Describe(DeviceDescription description, DriveMeter meter)
    {
        (_description, _meter) = (description, meter);
        Show();
    }

    /// <summary>Takes in the last second. A disk that hangs keeps one thread waiting and no other card.</summary>
    internal async Task MeasureAsync()
    {
        if (_asking is { } seconds)
        {
            _asking = seconds + 1;
            Show();
            return;
        }
        if (_need != DriveNeed.Used || _meter is not { } meter)
            return;
        _asking = 0;
        try
        {
            var (isCounted, load) = await Task.Run(() => (meter.TryMeasure(out var measured), measured));
            if (_need == DriveNeed.Used)
                _load = isCounted ? load ?? _load : meter.Measure(_copied);
        }
        finally
        {
            _asking = null;
        }
        Show();
    }

    /// <summary>Words the card, and announces it when that changed something.</summary>
    internal void Show()
    {
        var face = Read();
        if (face == Face)
            return;
        Face = face;
        PropertyChanged?.Invoke(this, new(nameof(Face)));
    }

    private DriveFace Read()
    {
        var isSilent = _need == DriveNeed.Silent || _asking >= PatientSeconds;
        var isUsed = !isSilent && _need == DriveNeed.Used;
        var (title, letters) = (TitleText(), Letters);
        // Only its letters name a volume whose disk Windows does not name.
        if (title.Length == 0)
            (title, letters) = (letters, string.Empty);
        var load = isUsed ? _load : null;
        return new(title, letters, Glyph(),
            isSilent ? Segoe.TriangleAlert : !isUsed ? string.Empty
                : (_reads, _writes) switch { (true, true) => Segoe.ArrowUpDown, (true, _) => Segoe.ArrowUp, (_, true) => Segoe.ArrowDown, _ => string.Empty },
            isSilent ? Tone.Caution : load?.State switch { DriveState.Full => Tone.Success, DriveState.Overloaded => Tone.Critical, _ => Tone.Neutral },
            isSilent ? Strings.Get("drive_cards", "silent") : isUsed ? string.Empty : Strings.Get("drive_cards", "idle"),
            load is { } bytes ? new DriveLine(Speed(bytes.Bytes), SpeedUnit, Percent(bytes.ByteShare)) : null,
            load is { Requests: { } requests } counted ? new DriveLine(Count(requests), RequestUnit, Percent(counted.RequestShare)) : null,
            load?.IsLimitedByRequests == true, ToolTip(title, letters, isSilent, isUsed, load));
    }

    private string TitleText() => device.Server is { } server ? @"\\" + server : _description switch
    {
        { Number: { } number } drive => drive.Kind switch
        {
            DeviceKind.Ssd => $"SSD {number}",
            DeviceKind.HardDisk => $"HDD {number}",
            DeviceKind.Usb => $"USB {number}",
            _ => Strings.Format("drive_cards", "disk", number)
        },
        _ => string.Empty
    };

    private string Glyph() => device.Server is not null ? Segoe.Network
        : _description?.Kind switch
        {
            null => string.Empty,
            DeviceKind.Ssd => Segoe.SolidStateDrive,
            DeviceKind.Usb => Segoe.Usb,
            _ => Segoe.HardDrive
        };

    private string ToolTip(string title, string letters, bool isSilent, bool isUsed, DriveLoad? load)
    {
        var name = letters.Length == 0 ? title : $"{title} {letters}";
        List<string> lines =
        [
            _description?.Model is { } model ? OperationText.Join(name, model) : name,
            isSilent ? Strings.Get("drive_cards", "silent_tip") : isUsed ? Doing(load) : Strings.Get("drive_cards", "idle")
        ];
        var peak = _meter?.Peak ?? default;
        if (peak.Bytes > 0)
            lines.Add(OfPeak(load is { } speed ? Speed(speed.Bytes) : null, Speed(peak.Bytes), SpeedUnit));
        if (peak.Requests > 0)
            lines.Add(OfPeak(load is { Requests: { } requests } ? Count(requests) : null, Count(peak.Requests), RequestUnit));
        if (AtOnce is { } atOnce)
        {
            var files = Strings.FormatCount("drive_cards", "at_once", atOnce.Number);
            lines.Add(atOnce.Origin switch
            {
                AtOnceOrigin.Detected => Strings.Format("drive_cards", "detected", files),
                AtOnceOrigin.Detecting => Strings.Format("drive_cards", "detecting", files),
                _ => files
            });
        }
        lines.AddRange(_users);
        return string.Join('\n', lines);

        static string OfPeak(string? now, string most, string unit) => now is null
            ? Strings.Format("drive_cards", "peak", most, unit) : Strings.Format("drive_cards", "of_peak", now, most, unit);
    }

    private string Doing(DriveLoad? load)
    {
        var does = (_reads, _writes) switch
        {
            (true, true) => Strings.Get("drive_cards", "reading_writing"),
            (true, _) => Strings.Get("drive_cards", "reading"),
            (_, true) => Strings.Get("drive_cards", "writing"),
            _ => Strings.Get("drive_cards", "in_use")
        };
        return load switch
        {
            { State: DriveState.Overloaded, IsLimitedByRequests: true } small =>
                Strings.Format("drive_cards", "limited", does, Percent(small.RequestShare), Percent(small.ByteShare)),
            { IsLimitedByRequests: true } small => Strings.Format("drive_cards", "at_requests", does, Percent(small.RequestShare)),
            { ByteShare: { } share } => Strings.Format("drive_cards", "at_speed", does, Percent(share)),
            _ => does
        };
    }

    private static string SpeedUnit => Strings.Get("drive_cards", "speed_unit");
    private static string RequestUnit => Strings.Get("drive_cards", "request_unit");

    private static string Speed(double bytes)
    {
        var mebibytes = bytes / (1 << 20);
        return mebibytes < 1000 ? Strings.Format("drive_cards", "tenths", mebibytes) : Count(mebibytes);
    }

    private static string Count(double number) => Strings.Format("drive_cards", "whole", number);

    private static string Percent(double? share) => share switch
    {
        null => string.Empty,
        > 0 and < 0.01 => Strings.Get("transfer", "under_one_percent"),
        { } known => OperationText.Percent(known)
    };
}
