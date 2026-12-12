using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Syno.SyCo.ViewModels;

// Microsoft's "WinRT APIs not supported in desktop apps" lists the Windows.Data.Pdf classes as needing package
// identity, yet an unpackaged process opened and rendered a PDF with them on 2026-12-11; pSyCo runs unpackaged.
/// <summary>
/// A PDF file that Quick View or the Viewer shows one page at a time. It holds the file open until <see cref="Dispose"/>, and keeps
/// the last <see cref="KeptPages"/> rendered pages, so stepping back and forth renders nothing again and a long file
/// holds no more than that.
/// </summary>
internal sealed class PdfPages : IDisposable
{
    /// <summary>The rendered pages kept: the shown one and the two before it.</summary>
    internal const int KeptPages = 3;

    /// <summary>The longest side of a rendered page in pixels, so a large pane never holds a poster-sized bitmap.</summary>
    internal const uint MaxSide = 2048;

    private readonly IRandomAccessStream _file;
    private readonly PdfDocument _document;
    // One render at a time; the holder also closes the file once the pages are disposed.
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The most recent first.
    private readonly LinkedList<Rendered> _kept = [];
    private volatile bool _isDisposed;
    private bool _isClosed;

    private PdfPages(IRandomAccessStream file, PdfDocument document)
    {
        _file = file;
        _document = document;
        Count = (int)Math.Min(document.PageCount, int.MaxValue);
    }

    internal int Count { get; }

    /// <summary>The rendered pages kept now.</summary>
    internal int KeptCount
    {
        get
        {
            lock (_kept)
                return _kept.Count;
        }
    }

    /// <summary>Opens the file and reads its page list; nothing is rendered yet.</summary>
    /// <exception cref="System.Runtime.InteropServices.COMException">Windows could not read the file as a PDF, or it
    /// needs a password (<see cref="WrongPassword"/>).</exception>
    internal static async Task<PdfPages> OpenAsync(string path, CancellationToken token)
    {
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
        var stream = await file.OpenReadAsync().AsTask(token);
        try
        {
            var document = await PdfDocument.LoadFromStreamAsync(stream).AsTask(token);
            token.ThrowIfCancellationRequested();
            return new(stream, document);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>The error Windows gives for a PDF whose password was not given: ERROR_WRONG_PASSWORD.</summary>
    internal const int WrongPassword = unchecked((int)0x8007052B);

    /// <summary>
    /// The page at <paramref name="index"/> as a PNG that fits a box of <paramref name="boxWidth"/> by
    /// <paramref name="boxHeight"/> pixels, at most <see cref="MaxSide"/> on its longest side. Runs off the window's thread.
    /// </summary>
    /// <returns>Null once the pages are disposed.</returns>
    internal async Task<byte[]?> RenderAsync(int index, double boxWidth, double boxHeight, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_isDisposed)
                return null;
            using var page = _document.GetPage((uint)index);
            var (width, height) = PixelSize(page.Size, boxWidth, boxHeight);
            if (Kept(index, width, height) is { } kept)
                return kept;
            using var output = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(output, new PdfPageRenderOptions { DestinationWidth = width, DestinationHeight = height })
                .AsTask(token);
            var png = new byte[output.Size];
            using (var read = output.GetInputStreamAt(0).AsStreamForRead())
                await read.ReadExactlyAsync(png, token);
            Keep(new(index, width, height, png));
            return png;
        }
        finally
        {
            _gate.Release();
            CloseIfDisposed();
        }
    }

    /// <summary>The pixel size that fits <paramref name="page"/> in the box, keeping its shape, with the longest side
    /// at most <see cref="MaxSide"/> and each side at least 1.</summary>
    internal static (uint Width, uint Height) PixelSize(Size page, double boxWidth, double boxHeight)
    {
        if (page.Width <= 0 || page.Height <= 0)
            return (1, 1);
        var scale = Math.Min(Math.Max(boxWidth, 1) / page.Width, Math.Max(boxHeight, 1) / page.Height);
        scale = Math.Min(scale, MaxSide / Math.Max(page.Width, page.Height));
        return ((uint)Math.Clamp(Math.Round(page.Width * scale), 1, MaxSide),
            (uint)Math.Clamp(Math.Round(page.Height * scale), 1, MaxSide));
    }

    /// <summary>Closes the file now, or when the render in progress ends; later renders return null.</summary>
    public void Dispose()
    {
        _isDisposed = true;
        CloseIfDisposed();
    }

    private void CloseIfDisposed()
    {
        // Whoever holds the gate after the flag is set closes the file, so a render in progress never loses it.
        if (!_isDisposed || !_gate.Wait(0))
            return;
        try
        {
            if (_isClosed)
                return;
            _isClosed = true;
            _file.Dispose();
            lock (_kept)
                _kept.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private byte[]? Kept(int index, uint width, uint height)
    {
        lock (_kept)
        {
            for (var node = _kept.First; node is not null; node = node.Next)
            {
                if (node.Value.Index != index || node.Value.Width != width || node.Value.Height != height)
                    continue;
                _kept.Remove(node);
                _kept.AddFirst(node);
                return node.Value.Png;
            }
            return null;
        }
    }

    private void Keep(Rendered page)
    {
        lock (_kept)
        {
            _kept.AddFirst(page);
            while (_kept.Count > KeptPages)
                _kept.RemoveLast();
        }
    }

    private sealed record Rendered(int Index, uint Width, uint Height, byte[] Png);
}
