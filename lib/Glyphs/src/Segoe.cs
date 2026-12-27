using Microsoft.UI.Xaml.Media;

namespace Syno;

/// <summary>
/// The icon font Windows provides, and each glyph the product draws from it.
/// </summary>
/// <remarks>
/// Windows 11 has Segoe Fluent Icons. Windows 10 has only Segoe MDL2 Assets, which draws most of
/// the same code points in its older style; Microsoft offers Segoe Fluent Icons as a download for
/// design and development only, so the product cannot ship it. A glyph Windows 10 lacks therefore
/// names a second code point for it. A name says what the icon means where the product uses it,
/// not what Microsoft calls the glyph.
/// </remarks>
public static class Segoe
{
    // Windows 11 is build 22000 and later, and every build of it has Segoe Fluent Icons.
    private static readonly bool Windows11 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    private static FontFamily? _font;

    /// <summary>
    /// The installed icon font, for a <c>FontIcon</c> that draws these glyphs. It is made at first
    /// use, so code that runs without WinUI can still read the glyph names.
    /// </summary>
    public static FontFamily Font => _font ??= new(Windows11 ? "Segoe Fluent Icons" : "Segoe MDL2 Assets");

    public const string Activity = "\uE9D9";
    public const string AppWindow = "\uECAA";
    public const string ArrowDown = "\uE74B";
    public const string ArrowLeft = "\uE72B";
    public const string ArrowLeftRight = "\uE8AB";
    public const string ArrowRight = "\uE72A";
    public const string ArrowUp = "\uE74A";
    public const string ArrowUpDown = "\uE8CB";
    public const string ArrowUpToLine = "\uE898";
    public static readonly string Ban = Windows11 ? "\uE733" : "\uF140";
    public const string CalendarClock = "\uEC92";
    public const string Check = "\uE73E";
    public const string ChevronDown = "\uE70D";
    public const string ChevronRight = "\uE76C";
    public const string CircleCheck = "\uE930";
    public const string CircleOff = "\uECE4";
    public const string CircleQuestionMark = "\uE9CE";
    public const string CircleX = "\uEA39";
    public static readonly string Clock = Windows11 ? "\uE917" : "\uE823";
    public const string Columns2 = "\uE89A";
    public const string Copy = "\uE8C8";
    public const string Database = "\uE8F1";
    public const string Disc = "\uE93C";
    public const string Download = "\uE896";
    public const string Eraser = "\uE75C";
    public const string ExternalLink = "\uE8A7";
    public const string Eye = "\uE890";
    public const string File = "\uE7C3";
    public static readonly string FileArchive = Windows11 ? "\uF012" : "\uE7B8";
    public const string FileImage = "\uE91B";
    public const string FilePlus = "\uE8E5";
    public const string FileSearch = "\uE773";
    public const string FileText = "\uE8A5";
    public const string Files = "\uEC50";
    public const string Folder = "\uE8B7";
    public const string FolderDown = "\uE896";
    public const string FolderInput = "\uE8DE";
    public const string FolderOpen = "\uE838";
    public const string Funnel = "\uE71C";
    public const string FunnelX = "\uE71C";
    public const string Gauge = "\uEC4A";
    public const string Globe = "\uE774";
    public const string HardDrive = "\uEDA2";
    public const string Hash = "\uE928";
    public const string History = "\uE81C";
    public const string Hourglass = "\uE916";
    public const string Info = "\uE946";
    public const string KeyRound = "\uE8D7";
    public const string Languages = "\uF2B7";
    public const string Lightbulb = "\uE706";
    public const string LightbulbOff = "\uE708";
    public const string Link = "\uE71B";
    public const string List = "\uEA37";
    public const string ListChecks = "\uE9D5";
    public const string ListOrdered = "\uE8FD";
    public const string ListX = "\uECC9";
    public const string LocateFixed = "\uE81D";
    public const string Lock = "\uE72E";
    public const string Maximize = "\uE740";
    public static readonly string MemoryStick = Windows11 ? "\uEEA0" : "\uE950";
    public const string Minus = "\uE738";
    public const string Monitor = "\uE7F4";
    public const string Network = "\uE968";
    public const string Palette = "\uE790";
    public const string PanelBottom = "\uE90E";
    public const string PanelTop = "\uE737";
    public const string Pause = "\uE769";
    public const string Pencil = "\uE70F";
    public const string Pin = "\uE718";
    public const string Play = "\uE768";
    public const string Plus = "\uE710";
    public const string Power = "\uE7E8";
    public const string RotateCcw = "\uE777";
    public const string RotateCw = "\uE72C";
    public const string Save = "\uE74E";
    public const string Scale = "\uE799";
    public const string Search = "\uE721";
    public const string Settings = "\uE713";
    public const string Shield = "\uEA18";
    public const string SlidersHorizontal = "\uE9E9";
    public const string SolidStateDrive = "\uE964";
    public const string Square = "\uE739";
    public const string SquareCheck = "\uE73A";
    public const string Star = "\uE734";
    public const string Tag = "\uE8EC";
    public const string Trash2 = "\uE74D";
    public const string TriangleAlert = "\uE7BA";
    public const string Undo2 = "\uE7A7";
    public const string Upload = "\uE898";
    public const string Usb = "\uE88E";
    public const string X = "\uE711";
}
