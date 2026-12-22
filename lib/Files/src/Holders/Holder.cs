using System.Collections.Immutable;
using Syno.Index;

namespace Syno.Files;

public enum HolderKind
{
    App,

    /// <summary>The program that draws the desktop and the taskbar, usually File Explorer.</summary>
    Shell,

    /// <summary>It runs only services, and each of them can be stopped.</summary>
    Service,

    /// <summary>Windows itself, or a part of it that must keep running.</summary>
    Windows,

    /// <summary>This process.</summary>
    Own
}

/// <summary>How a program uses an item, from the use that is easiest to end to the hardest.</summary>
public enum HoldUse
{
    /// <summary>The program only stands in the folder, as a terminal does.</summary>
    CurrentFolder,
    Open,

    /// <summary>A library that the program loaded.</summary>
    Loaded,

    /// <summary>The program that runs.</summary>
    Runs,

    /// <summary>A disk image that Windows has mounted as a disk.</summary>
    Mounted
}

/// <param name="Value">The handle's value in the program that has it.</param>
/// <param name="Access">The rights it was opened with, a Windows access mask.</param>
public readonly record struct HeldHandle(ulong Value, uint Access);

/// <param name="DevicePath">The NT path, which names the file the same way in every process.</param>
/// <param name="Handles">Empty when it is only known that the program uses the file.</param>
public sealed record HeldFile(string DevicePath, ImmutableArray<HeldHandle> Handles);

/// <summary>One file or folder that a program uses.</summary>
/// <param name="Item">The place in the search's items of the one that is this path or lies closest above it.</param>
/// <param name="MayWrite">Also true when it is not known what the program does with the file.</param>
public sealed record Hold(int Item, string Path, bool IsFolder, HoldUse Use, bool MayWrite, HeldFile File);

/// <summary>A running program that uses at least one of the items.</summary>
/// <param name="Path">Null when Windows does not say where the program is.</param>
public sealed record Holder(ProgramProcess Process, string Name, string? Path, HolderKind Kind, ImmutableArray<Hold> Holds)
{
    /// <summary>Whether it has a window that a person can close.</summary>
    public bool HasWindow { get; init; }

    /// <summary>The names of the services it runs, for <see cref="ReleaseOrder.Services"/>.</summary>
    public ImmutableArray<string> Services { get; init; } = [];

    /// <summary>Whether Windows lets only an administrator change this program.</summary>
    public bool NeedsAdministrator { get; init; }

    /// <summary>Whether closing its files is enough and it can keep running.</summary>
    public bool CanUnlock => Kind is HolderKind.App or HolderKind.Shell &&
        Holds.All(static hold => hold.Use is HoldUse.Open or HoldUse.CurrentFolder);

    public bool CanClose => Kind == HolderKind.App && HasWindow;

    public bool CanEnd => Kind is HolderKind.App or HolderKind.Shell;
}

/// <param name="Unseen">How many programs could not be looked into. More of the items can be in use by them.</param>
/// <param name="IsLate">Whether some open files were left out because their names did not come in time.</param>
/// <param name="IndexFailure">Why the index service did not help, so programs of an administrator stay unseen; null when it did.</param>
public sealed record HolderReport(ImmutableArray<Holder> Holders, int Unseen, bool IsLate, IndexFailureKind? IndexFailure)
{
    /// <summary>Whether no other program uses the items.</summary>
    public bool IsComplete => Unseen == 0 && !IsLate;
}
