using System.Buffers.Binary;
using Syno.Files;

/// <summary>What the drive cards say: how busy a drive is, and what is kept of it for the next session.</summary>
internal static class DriveChecks
{
    private const double MiB = 1024 * 1024;
    private static readonly DeviceId Disk = DeviceId.Disk(1);

    internal static void Run()
    {
        CheckLayouts();
        CheckLoad();
        CheckMemory();
        Console.WriteLine("PASS: how busy a drive is, against the most that it ever did, and what the next session knows of it.");
    }

    // The offsets of DISK_PERFORMANCE and STORAGE_DEVICE_DESCRIPTOR, which Windows defines.
    private static void CheckLayouts()
    {
        var performance = new byte[88];
        BinaryPrimitives.WriteInt64LittleEndian(performance, 1000);
        BinaryPrimitives.WriteInt64LittleEndian(performance.AsSpan(8), 200);
        BinaryPrimitives.WriteInt64LittleEndian(performance.AsSpan(32), TimeSpan.FromSeconds(3).Ticks);
        BinaryPrimitives.WriteInt32LittleEndian(performance.AsSpan(40), 30);
        BinaryPrimitives.WriteInt32LittleEndian(performance.AsSpan(44), 4);
        BinaryPrimitives.WriteInt64LittleEndian(performance.AsSpan(56), TimeSpan.FromSeconds(9).Ticks);
        Check(Devices.ReadCounters(performance) == new DeviceCounters(1200, 34, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9)),
            "The counters of a disk were read from the wrong places.");

        var descriptor = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(16), 40);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(24), 50);
        "Disk X  "u8.CopyTo(descriptor.AsSpan(40));
        " 42A"u8.CopyTo(descriptor.AsSpan(50));
        Check(Devices.ReadDescriptor(descriptor) == ("Disk X", "42A"), "The model or the serial number of a disk was read wrongly.");
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(24), 4096);
        Check(Devices.ReadDescriptor(descriptor) == ("Disk X", null) && Devices.ReadDescriptor(descriptor.AsSpan(0, 12)) == default,
            "A text that lies outside a disk's answer was read.");
    }

    private static void CheckLoad()
    {
        var ssd = new Counted(seeks: false);
        Check(ssd.Second(100, 200, idle: 0.5) is { ByteShare: null, RequestShare: null, State: DriveState.HasRoom } && ssd.Meter.Peak == default,
            "A second in which the drive rested said what it can do.");
        Check(ssd.Second(1, 9000, idle: 0) is { State: DriveState.HasRoom, IsLimitedByRequests: true } && ssd.Meter.Peak is { Bytes: 0, Requests: 9000 },
            "Small requests said how many bytes the drive can do.");
        Check(ssd.Second(400, 400, idle: 0) is { State: DriveState.Full, ByteShare: 1, IsLimitedByRequests: false } && ssd.Meter.Peak.Bytes == 400 * MiB,
            "A drive at its best speed was not full.");
        Check(ssd.Second(330, 400, idle: 0.15) is { State: DriveState.Full } && ssd.Second(300, 400, idle: 0.15) is { State: DriveState.HasRoom } &&
              ssd.Second(330, 400, idle: 0) is { State: DriveState.HasRoom },
            "The state of a drive near its limit flickered, or one busy stream filled an SSD.");
        Check(ssd.Second(10, 8800, idle: 0) is { State: DriveState.Overloaded, IsLimitedByRequests: true }, "Small files did not overload a drive.");

        var disk = new Counted(seeks: true);
        disk.Second(200, 300, idle: 0);
        Check(disk.Second(5, 90, idle: 0.05) is { State: DriveState.Overloaded }, "A hard disk without rest had room left.");
        disk.At += TimeSpan.FromHours(1);
        Check(disk.Second(9000, 9000, idle: 0) is null && disk.Meter.Peak.Bytes == 200 * MiB, "The time that a PC slept made a peak.");
        disk.Restart();
        Check(disk.Second(1, 1, idle: 0) is null && disk.Second(1, 1, idle: 0) is not null, "Counters that started again were compared with those before.");

        var server = new DriveMeter(new("server:nas"), seeks: false, Devices.NameOf(new("server:nas")), new());
        server.Measure(100 * MiB);
        Check(server.Measure(50 * MiB) is { ByteShare: 0.5, Requests: null, State: DriveState.HasRoom }, "A server did not compare its speed with its best one.");
    }

    private static void CheckMemory()
    {
        var file = Path.Join(Path.GetTempPath(), $"pSyCo-drives-{Guid.NewGuid():N}.json");
        try
        {
            var (kept, other) = (Devices.NameOf(Disk, "Disk X", "42A"), Devices.NameOf(Disk, "Disk X", serial: null));
            var memory = DriveMemory.Load(file);
            foreach (var name in new[] { kept, other })
            {
                memory.Keep(name, CopyLane.Small, 32);
                memory.Keep(name, new DrivePeak(400 * MiB, 9000));
            }
            memory.Save();
            memory = DriveMemory.Load(file);
            Check(memory.Find(kept, CopyLane.Small) == 32 && memory.Find(kept, CopyLane.Large) is null && memory.PeakOf(kept) == new DrivePeak(400 * MiB, 9000) &&
                  memory.Find(other, CopyLane.Small) is null, "The next session did not know a drive, or took one without a serial number for another one.");

            // The person's number holds in the next session, the default is not kept, and Detect forgets what was found.
            var ssd = new OperationVolume(new("x"), [Disk], storage: StorageClass.Ssd);
            var usual = CopyNumbers.SmallOf(StorageClass.Ssd);
            var chosen = usual == 3 ? 5 : 3;
            memory.Choose(Disk, chosen);
            Check(memory.AtOnceOf(Disk) is null, "A drive that no copy uses got a number.");
            var drives = memory.Meet([ssd]);
            var disk = drives[0].Name;
            Check(memory.AtOnceOf(Disk) == new AtOnce(usual, usual, AtOnceOrigin.Set), "A drive did not start with the number of its kind.");
            memory.Choose(Disk, chosen);
            memory.Keep(disk, CopyLane.Small, 12);
            Check(memory.AtOnceOf(Disk) == new AtOnce(chosen, usual, AtOnceOrigin.Set) && memory.IsChosen(disk), "A copy replaced the person's number.");
            memory.Choose(Disk, usual);
            Check(memory.Find(disk, CopyLane.Small) is null, "The default was kept as the person's number.");
            var before = memory.RequestsOf(drives);
            memory.Detect(Disk);
            memory.KeepFound([disk], CopyLane.Small, 12, drives, before);
            Check(memory.AtOnceOf(Disk) is { Origin: AtOnceOrigin.Detecting } && memory.IsWanted(disk), "Detect did not ask for a measurement, or took the number of an earlier one.");
            memory.KeepFound([disk], CopyLane.Small, 12, drives, memory.RequestsOf(drives));
            Check(memory.AtOnceOf(Disk) == new AtOnce(12, usual, AtOnceOrigin.Detected), "The number that a copy found does not show.");

            File.WriteAllText(file, """{"Disk X 42A": {"small": 8, "chosen": true}, "Disk Y": {"wanted": true}}""");
            memory = DriveMemory.Load(file);
            memory.Keep(kept, new DrivePeak(1, 1));
            memory.Save();
            memory = DriveMemory.Load(file);
            Check(memory.IsChosen(kept) && memory.Find(kept, CopyLane.Small) == 8 && memory.IsWanted(new("Disk Y", IsLasting: true)),
                "The next session forgot what the person chose.");

            File.WriteAllText(file, """{"Bad": 3, "Disk X 42A": {"small": 900, "large": 2, "bytesPerSecond": -1, "requestsPerSecond": "x"}}""");
            memory = DriveMemory.Load(file);
            Check(memory.Find(kept, CopyLane.Small) is null && memory.Find(kept, CopyLane.Large) == 2 && memory.PeakOf(kept) == default,
                "A damaged value was used, or it took the good ones with it.");
            File.WriteAllText(file, "{");
            Check(DriveMemory.Load(file).Find(kept, CopyLane.Large) is null, "A damaged file was used.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A disk whose counters the check sets.</summary>
    private sealed class Counted
    {
        private DeviceCounters _counters = new(1000, uint.MaxValue - 100, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(100));

        internal Counted(bool seeks)
        {
            Meter = new(Disk, seeks, Devices.NameOf(Disk, "Disk X", "42A"), new());
            Meter.Measure(_counters);
        }

        internal DriveMeter Meter { get; }
        internal TimeSpan At { get; set; } = TimeSpan.FromSeconds(100);

        internal void Restart() => _counters = default;

        internal DriveLoad? Second(double mebibytes, uint requests, double idle)
        {
            At += TimeSpan.FromSeconds(1);
            _counters = new(_counters.Bytes + (ulong)(mebibytes * MiB), unchecked(_counters.Requests + requests),
                _counters.Idle + TimeSpan.FromSeconds(idle), At);
            return Meter.Measure(_counters);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
