using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

internal sealed partial class Operations
{
    // Null until the first drive is described.
    private FileOperations? _drivesOf;

    /// <summary>How many files a drive copies at once.</summary>
    /// <returns>Null when no copy of this session uses the drive.</returns>
    internal AtOnce? ReadAtOnce(DeviceId device) => _drivesOf?.ReadAtOnce(device);

    /// <param name="files">Null finds the fastest number again.</param>
    internal async Task SetAtOnceAsync(DeviceId device, int? files) =>
        await (await RestoreSessionAsync()).Operations.SetAtOnceAsync(device, files);

    /// <summary>Asks Windows what drives are, and prepares to measure them.</summary>
    /// <returns>For each device in its order; null when the window is closing.</returns>
    internal async Task<ImmutableArray<(DeviceDescription Description, DriveMeter Meter)>?> DescribeDrivesAsync(ImmutableArray<DeviceId> devices)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested)
            return null;
        try
        {
            var session = _drivesOf = (await RestoreSessionAsync()).Operations;
            return await Task.Run(async () =>
            {
                var described = await Devices.DescribeAsync(devices);
                return ImmutableArray.CreateRange(devices, device => (described[device], session.Meter(device, described[device])));
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }
}
