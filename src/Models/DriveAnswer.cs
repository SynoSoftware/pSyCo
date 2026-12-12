namespace Syno.SyCo.Models;

/// <summary>What one drive told the drive menu.</summary>
internal abstract record DriveAnswer(DriveKind Kind)
{
    /// <summary>The drive has no medium, such as a card reader without a card, or it did not answer within the menu's wait.</summary>
    internal sealed record NotAvailable(DriveKind Kind) : DriveAnswer(Kind);

    /// <summary>The drive answered. A label or a space that Windows did not give is null.</summary>
    internal sealed record Ready(DriveKind Kind, string? Label, DriveSpace? Space) : DriveAnswer(Kind);
}

/// <summary>The bytes this person can still write on a volume, and the volume's size.</summary>
internal readonly record struct DriveSpace(ulong Free, ulong Total);
