using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

internal sealed partial class Operations
{
    /// <summary>Asks Windows what drives are, and prepares to measure them.</summary>
    /// <returns>For each device in its order; null when the window is closing.</returns>
    internal async Task<ImmutableArray<(DeviceDescription Description, DriveMeter Meter)>?> DescribeDrivesAsync(ImmutableArray<DeviceId> devices)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested)
            return null;
        try
        {
            var session = (await RestoreSessionAsync()).Operations;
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
