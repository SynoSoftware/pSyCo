namespace Syno.SyCo.ViewModels;

/// <summary>The tooltip of pSyCo's notification icon: the product's name, then the work that runs.</summary>
internal static class NotificationTip
{
    /// <summary>The most characters a notification icon's tooltip shows.</summary>
    internal const int MaxLength = 127;

    /// <param name="unfinished">The operations that run or wait.</param>
    /// <param name="status">The status of the operation the status bar shows first; null when none is unfinished.</param>
    internal static string For(int unfinished, string? status)
    {
        var tip = (unfinished, status) switch
        {
            (_, null) or (<= 0, _) => "pSyCo",
            (1, _) => Strings.Format("presence", "tip_single", status),
            _ => Strings.Format("presence", "tip_several", unfinished, status)
        };
        return tip.Length <= MaxLength ? tip : string.Concat(tip.AsSpan(0, MaxLength - 1), "…");
    }
}
