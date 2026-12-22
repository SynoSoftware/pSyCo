using System.ComponentModel;
using Syno.Index;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>A physical drive on the Drives and service page. A figure that the drive does not give has its reason instead.</summary>
/// <param name="Letters">The drive letters, or the folders its volumes are mounted in.</param>
public sealed record DriveHealthRow(string? Model, string Letters, byte? Used, ulong? Written, DriveUnread? Unread, int? Bus,
    uint? ErrorCode)
{
    internal static DriveHealthRow Of(IndexedDrive drive) => new(drive.Model, string.Join(", ", LettersOf(drive.Mounts)), drive.Used,
        drive.Written, drive.Unread, drive.Bus, drive.ErrorCode);

    internal static IReadOnlyList<string> LettersOf(IReadOnlyList<string> mounts) =>
        mounts.Select(static mount => mount.TrimEnd('\\')).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public string Name => Model ?? Strings.Get("index", "a_drive");

    /// <summary>The drive passed the life that its maker rated.</summary>
    public bool IsPastRating => Used > 100;

    public string UsedText => Used is { } used
        ? (used == byte.MaxValue ? "≥" : string.Empty) + Strings.Format("status", "percent", used) : Strings.Get("drive_health", "not_reported");

    public string WrittenText => Written is { } written ? ByteSize.Format(written) : Strings.Get("drive_health", "not_reported");

    /// <summary>What the icon before the used life says; empty while no icon shows.</summary>
    public string RatingText => IsPastRating ? Strings.Get("drive_health", "past_rating") : string.Empty;

    /// <summary>Null when the figure needs no more words.</summary>
    public string? UsedTip => IsPastRating ? RatingText : Used is null ? Reason : null;

    public string? WrittenTip => Written is null ? Reason : null;

    private string Reason => Unread switch
    {
        DriveUnread.NoRights => Strings.Get("drive_health", "no_rights"),
        DriveUnread.UnsupportedBus when NameOfBus(Bus) is { } bus => Strings.Format("drive_health", "other_bus", bus),
        DriveUnread.UnsupportedBus => Strings.Get("drive_health", "unknown_bus"),
        DriveUnread.Failed => Strings.Format("drive_health", "read_failed", ErrorCode),
        _ => Strings.Get("drive_health", "drive_reports_none")
    };

    // Windows' STORAGE_BUS_TYPE.
    private static string? NameOfBus(int? bus) => bus switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        _ => null
    };
}

/// <summary>
/// The health that the physical drives report, for the Drives and service page. It is read once a minute while the page
/// shows and the index service answers.
/// </summary>
internal sealed class DriveHealth : INotifyPropertyChanged
{
    private static readonly TimeSpan ReadInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly IndexHealth _index;
    private readonly Func<CancellationToken, Task<IndexOutcome<IReadOnlyList<IndexedDrive>>>> _read;
    private CancellationTokenSource? _viewing;
    private bool _isReading;
    private long? _readAt;
    private IndexFailure? _failure;

    internal DriveHealth(IndexHealth index, IndexClient client)
        : this(index, token => client.ReadDriveHealthAsync(ReadTimeout, token)) { }

    internal DriveHealth(IndexHealth index, Func<CancellationToken, Task<IndexOutcome<IReadOnlyList<IndexedDrive>>>> read)
    {
        _index = index;
        _read = read;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<DriveHealthRow> Drives { get; private set; } = [];

    /// <summary>Why the page shows no drive; empty while the first read runs.</summary>
    public string Message => _index.Health switch
    {
        IndexServiceHealth.Checking => string.Empty,
        IndexServiceHealth.Stopped or IndexServiceHealth.Disabled or IndexServiceHealth.NotInstalled
            or IndexServiceHealth.NotAnswering => Strings.Get("drive_health", "service_off"),
        not IndexServiceHealth.Answering => _index.Headline,
        _ when _failure is { Kind: IndexFailureKind.UnknownRequest } => Strings.Get("drive_health", "older_service"),
        _ when _failure is { } failure => Strings.Format("drive_health", "unreadable", failure.Message),
        _ when _readAt is null => string.Empty,
        _ => Strings.Get("drive_health", "no_drives")
    };

    /// <summary>The page starts or stops showing the drives.</summary>
    internal void SetViewing(bool viewing)
    {
        if (viewing == _viewing is not null)
            return;
        if (viewing)
        {
            _viewing = new CancellationTokenSource();
            _index.PropertyChanged += OnIndexRead;
            Follow();
            return;
        }
        _index.PropertyChanged -= OnIndexRead;
        _viewing!.Cancel();
        _viewing.Dispose();
        _viewing = null;
        _readAt = null;
    }

    // The index state raises this after each of its reads, every 2 seconds while the page shows.
    private void OnIndexRead(object? sender, PropertyChangedEventArgs args) => Follow();

    private void Follow()
    {
        if (_index.Health == IndexServiceHealth.Answering)
        {
            if (!_isReading && (_readAt is not { } readAt || TimeProvider.System.GetElapsedTime(readAt) >= ReadInterval))
                _ = Work.ObserveAsync(ReadAsync(_viewing!.Token));
        }
        else if (_index.Health != IndexServiceHealth.Checking)
        {
            // The next answer of the service is read at once.
            _readAt = null;
            _failure = null;
            Drives = [];
        }
        Raise();
    }

    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        _isReading = true;
        try
        {
            var outcome = await _read(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _readAt = TimeProvider.System.GetTimestamp();
            if (outcome is IndexOutcome<IReadOnlyList<IndexedDrive>>.Available { Value: var drives })
            {
                _failure = null;
                var rows = drives.Select(DriveHealthRow.Of).ToArray();
                // The same rows keep the table's selection.
                if (!rows.SequenceEqual(Drives))
                    Drives = rows;
            }
            else
            {
                _failure = ((IndexOutcome<IReadOnlyList<IndexedDrive>>.Failed)outcome).Failure;
                Drives = [];
            }
            Raise();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _isReading = false;
        }
    }

    private void Raise()
    {
        PropertyChanged?.Invoke(this, new(nameof(Drives)));
        PropertyChanged?.Invoke(this, new(nameof(Message)));
    }
}
