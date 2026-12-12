using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

/// <summary>The drive menu: what a drive's row says, and that a drive that does not answer delays only its own row.</summary>
static class DriveListChecks
{
    internal static async Task CheckAsync()
    {
        CheckCaptions();

        var deadReads = 0;
        // Not disposed: the blocked worker may still be leaving Wait after the gate opens.
        var gate = new ManualResetEventSlim();
        var drives = new DriveList(root =>
        {
            if (root != @"Z:\")
                return new DriveAnswer.Ready(DriveKind.Fixed, "System", new(1, 2));
            Interlocked.Increment(ref deadReads);
            gate.Wait();
            return new DriveAnswer.Ready(DriveKind.Network, "Share", null);
        }, TimeSpan.FromSeconds(1));
        try
        {
            var dead = drives.ReadAsync(@"Z:\");
            var healthy = drives.ReadAsync(@"C:\");
            var first = await Task.WhenAny(healthy, dead);
            Check(first == healthy && !dead.IsCompleted && healthy.Result is DriveAnswer.Ready { Label: "System" },
                "A network drive that does not answer held another drive's label and space in the drive menu.");
            Check(await dead is DriveAnswer.NotAvailable,
                "A drive that does not answer did not read Not available once the wait had passed.");

            var again = drives.ReadAsync(@"Z:\");
            // The first wait's timer can end some milliseconds early, and the second read then waits for the rest of it.
            Check(await Task.WhenAny(again, Task.Delay(500)) == again && again.Result is DriveAnswer.NotAvailable && Volatile.Read(ref deadReads) == 1,
                "Opening the drive menu again waited again on, or blocked a second worker on, a drive that does not answer.");
        }
        finally
        {
            gate.Set();
        }
    }

    private static void CheckCaptions()
    {
        const ulong free = 210UL << 30;
        const ulong total = 931UL << 30;
        var space = new DriveSpace(free, total);
        Check(DriveList.Letter(@"C:\") == "C:", "A drive's row before its answer did not show its letter.");
        Check(DriveList.Caption(@"C:\", new DriveAnswer.Ready(DriveKind.Fixed, "System", space)) ==
            $"C:  System · {ByteSize.Format(free)} free of {ByteSize.Format(total)}",
            "A drive's row did not show its letter, label, free space and size.");
        Check(DriveList.Caption(@"D:\", new DriveAnswer.Ready(DriveKind.Fixed, null, space)) ==
            $"D: · {ByteSize.Format(free)} free of {ByteSize.Format(total)}",
            "A drive without a label showed an empty gap before its space.");
        Check(DriveList.Caption(@"Z:\", new DriveAnswer.Ready(DriveKind.Network, "Data", null)) == "Z:  Data · Free space unknown",
            "A drive whose space Windows did not give lost its label or showed a made-up size.");
        Check(DriveList.Caption(@"Y:\", new DriveAnswer.Ready(DriveKind.Network, null, null)) == "Y: · Free space unknown",
            "A drive that gave neither label nor space did not say what is missing.");
        Check(DriveList.Caption(@"E:\", new DriveAnswer.NotAvailable(DriveKind.Removable)) == "E: · Not available",
            "A card reader without a card lost its letter or did not say it is not available.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
