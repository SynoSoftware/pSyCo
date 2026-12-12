using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using Syno.SyCo.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Syno.SyCo.Views;

/// <summary>What a picture decode gave: the bitmap, or why there is none.</summary>
internal abstract record PictureDecode
{
    private PictureDecode() { }

    /// <param name="Width">The picture's own width in pixels, after its orientation.</param>
    internal sealed record Decoded(BitmapImage Bitmap, uint Width, uint Height) : PictureDecode;

    /// <param name="Reason">Windows' message.</param>
    /// <param name="DecodeError">The decoder's error; null when the file could not be opened.</param>
    internal sealed record Failed(string Reason, int? DecodeError) : PictureDecode;
}

/// <summary>
/// The one decoder of picture files and rendered PDF pages for the views that show them, Quick View and the Viewer.
/// The decoder's work runs off the window's thread; the bitmap is made on it, as XAML requires.
/// </summary>
internal static class PictureDecoding
{
    /// <summary>
    /// The most pixels the Viewer decodes: 2^25, about 33.5 million, so the largest decode holds 128 MiB at 4 bytes a
    /// pixel. A 24-megapixel photo decodes whole, and so does a maximized window on a 7680 by 4320 screen.
    /// </summary>
    internal const long MaxPixels = 1L << 25;

    /// <summary>The longest side the Viewer decodes, the largest texture side of Direct3D 11.</summary>
    internal const uint MaxSide = 16384;

    /// <summary>Decodes the picture at most <paramref name="logicalWidth"/> logical pixels wide, as Quick View shows it, and reads its own size.</summary>
    /// <param name="isWanted">False once the picture no longer shows; the decode then does not start.</param>
    /// <returns>Null when the picture was no longer wanted.</returns>
    internal static Task<PictureDecode?> DecodeAsync(string path, int logicalWidth, Func<bool> isWanted) =>
        DecodeCoreAsync(path, logicalWidth, isWanted);

    /// <summary>Decodes the picture at its own size within <see cref="MaxPixels"/> and <see cref="MaxSide"/>, and reads
    /// that size, as the Viewer shows it.</summary>
    /// <inheritdoc cref="DecodeAsync(string, int, Func{bool})"/>
    internal static Task<PictureDecode?> DecodeWholeAsync(string path, Func<bool> isWanted) =>
        DecodeCoreAsync(path, logicalWidth: null, isWanted);

    /// <summary>A rendered PDF page, as <see cref="PdfPages.RenderAsync"/> gives it, as a bitmap.</summary>
    internal static async Task<BitmapImage> FromPngAsync(byte[] png)
    {
        var bitmap = new BitmapImage();
        using var stream = new MemoryStream(png, writable: false).AsRandomAccessStream();
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    /// <summary>The scale that brings a picture within <see cref="MaxPixels"/> and <see cref="MaxSide"/>; 1 or less.</summary>
    private static double ScaleWithinCap(uint width, uint height)
    {
        if (width == 0 || height == 0)
            return 1;
        var byPixels = Math.Sqrt((double)MaxPixels / ((double)width * height));
        var bySide = (double)MaxSide / Math.Max(width, height);
        return Math.Min(1, Math.Min(byPixels, bySide));
    }

    private static async Task<PictureDecode?> DecodeCoreAsync(string path, int? logicalWidth, Func<bool> isWanted)
    {
        IRandomAccessStreamWithContentType stream;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            stream = await file.OpenReadAsync();
        }
        catch (Exception error) when (IsFailure(error))
        {
            return new PictureDecode.Failed(ViewerDocument.Describe(error), DecodeError: null);
        }
        using (stream)
        {
            if (!isWanted())
                return null;
            var bitmap = new BitmapImage();
            uint width = 0, height = 0;
            try
            {
                // The header alone gives the size, so a large picture is decoded smaller, never whole first.
                var decoder = await BitmapDecoder.CreateAsync(stream);
                (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
                if (logicalWidth is { } logical)
                {
                    if (logical < width)
                    {
                        bitmap.DecodePixelType = DecodePixelType.Logical;
                        bitmap.DecodePixelWidth = logical;
                    }
                }
                else if (ScaleWithinCap(width, height) is < 1 and var scale)
                {
                    bitmap.DecodePixelWidth = (int)Math.Max(1, Math.Floor(width * scale));
                }
                stream.Seek(0);
                if (!isWanted())
                    return null;
                await bitmap.SetSourceAsync(stream);
            }
            catch (Exception error) when (IsFailure(error))
            {
                return new PictureDecode.Failed(ViewerDocument.Describe(error), error is COMException ? error.HResult : null);
            }
            return new PictureDecode.Decoded(bitmap, width, height);
        }
    }

    private static bool IsFailure(Exception error) =>
        error is COMException or IOException or UnauthorizedAccessException or ArgumentException;
}
