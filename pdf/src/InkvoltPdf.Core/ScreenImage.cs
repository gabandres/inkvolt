using System.Runtime.InteropServices;

namespace InkvoltPdf.Core;

/// <summary>
/// A render for the screen: 32-bit BGRA, opaque (alpha 255 everywhere, so already premultiplied, the form WPF draws
/// without converting), stride <c>Width * 4</c>, in native memory. The view copies it once into its own bitmap and
/// disposes it, so no page picture sits on the managed heap (a 24-bit array per render filled the large object heap
/// until a full collection). Freed by <see cref="Dispose"/>; the finalizer is only a fallback.
/// </summary>
public sealed unsafe class ScreenImage : IDisposable
{
    private byte* _pixels;

    /// <exception cref="ArgumentOutOfRangeException">A side isn't positive or the image is over <see cref="PdfEngine.MaxPixels"/>.</exception>
    internal ScreenImage(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > PdfEngine.MaxPixels)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}x{height}");
        Width = width;
        Height = height;
        _pixels = (byte*)NativeMemory.Alloc((nuint)Length);
    }

    ~ScreenImage() => Free();

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public int Length => Stride * Height; // at most MaxPixels * 4, under 2 GB

    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public IntPtr Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_pixels is null, this);
            return (IntPtr)_pixels;
        }
    }

    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public Span<byte> Span => new((void*)Pixels, Length);

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        var p = _pixels;
        _pixels = null;
        if (p is not null) NativeMemory.Free(p);
    }

    /// <summary>
    /// Packed BGR24 rows (<paramref name="bgr"/>, from <paramref name="row"/> on, as many whole rows as it holds) written
    /// into this image as opaque BGRA.
    /// </summary>
    internal void WriteBgr(int row, ReadOnlySpan<byte> bgr)
    {
        var dst = Span[(row * Stride)..];
        var pixels = Math.Min(bgr.Length / 3, dst.Length / 4);
        for (int s = 0, d = 0, i = 0; i < pixels; i++, s += 3, d += 4)
        {
            dst[d] = bgr[s];
            dst[d + 1] = bgr[s + 1];
            dst[d + 2] = bgr[s + 2];
            dst[d + 3] = 255;
        }
    }

    /// <summary>
    /// The packed BGR24 picture in the first three quarters of the buffer (as a 24-bit render leaves it) widened in place
    /// to opaque BGRA. From the last pixel back: pixel i's four bytes start at 4i, past the three of every pixel before it
    /// (which end by 3i - 1), so nothing is overwritten before it is read.
    /// </summary>
    internal void WidenBgr()
    {
        var src = (byte*)Pixels;
        var dst = (uint*)src;
        for (long i = (long)Width * Height - 1; i >= 0; i--)
        {
            var s = src + i * 3;
            dst[i] = 0xFF000000u | (uint)s[2] << 16 | (uint)s[1] << 8 | s[0];
        }
    }

    /// <summary>The image as an opaque BGRA one.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The image is over <see cref="PdfEngine.MaxPixels"/>.</exception>
    public static ScreenImage From(RenderedImage bgr)
    {
        var image = new ScreenImage(bgr.Width, bgr.Height);
        image.WriteBgr(0, bgr.Pixels);
        return image;
    }

    /// <summary>The image as packed BGR24 (<see cref="RenderedImage"/>), for the callers that read pixels.</summary>
    public RenderedImage ToBgr()
    {
        var bgr = GC.AllocateUninitializedArray<byte>(checked(Width * Height * 3));
        var src = Span;
        for (int s = 0, d = 0; d < bgr.Length; s += 4, d += 3)
        {
            bgr[d] = src[s];
            bgr[d + 1] = src[s + 1];
            bgr[d + 2] = src[s + 2];
        }
        return new RenderedImage(Width, Height, bgr);
    }

    /// <summary>
    /// The image turned clockwise by <paramref name="rotation"/> (0, 90, 180 or 270): itself for 0, otherwise a new one,
    /// and this one is disposed (only one page-sized copy is held once it returns).
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> fired (checked every few rows); this one is disposed.</exception>
    public ScreenImage Rotated(int rotation, CancellationToken cancel = default)
    {
        rotation = RotatedView.Normalize(rotation);
        if (rotation == 0) return this;
        try
        {
            var (w, h) = rotation == 180 ? (Width, Height) : (Height, Width);
            var turned = new ScreenImage(w, h);
            try
            {
                var src = (uint*)Pixels;
                var dst = (uint*)turned.Pixels;
                int sw = Width, sh = Height;
                for (var y = 0; y < sh; y++)
                {
                    if ((y & 63) == 0) cancel.ThrowIfCancellationRequested();
                    var row = src + (long)y * sw;
                    for (var x = 0; x < sw; x++)
                    {
                        // Clockwise: 90 sends (x, y) to (h' - 1 - y, x); 180 to (w - 1 - x, h - 1 - y); 270 to (y, w - 1 - x).
                        var (dx, dy) = rotation switch
                        {
                            90 => (sh - 1 - y, x),
                            180 => (sw - 1 - x, sh - 1 - y),
                            _ => (y, sw - 1 - x),
                        };
                        dst[(long)dy * w + dx] = row[x];
                    }
                }
                return turned;
            }
            catch
            {
                turned.Dispose();
                throw;
            }
        }
        finally
        {
            Dispose();
        }
    }
}
