using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

/// <summary>
/// 2.1.1: wygląd kursora (strzałka, łapka, kreska tekstu…) do dorysowania w nagraniu okna. Windows rysuje kursor w nagraniu
/// okna także wtedy, gdy kursor jest nad innym oknem, które je zasłania – więc nagrywamy bez kursora i dorysowujemy go sami
/// tylko tam, gdzie naprawdę był nad widoczną częścią nagrywanego okna.
/// </summary>
public sealed class CursorShapes
{
    public sealed record Shape(int Width, int Height, int HotX, int HotY, byte[] Bgra);

    private readonly Dictionary<IntPtr, int> _byHandle = new();
    private readonly List<Shape> _shapes = new();
    private readonly object _lock = new();

    public IReadOnlyList<Shape> All { get { lock (_lock) return _shapes.ToList(); } }

    /// <summary>Numer kształtu dla uchwytu kursora (−1 = nie udało się odczytać).</summary>
    public int IdFor(IntPtr hCursor)
    {
        lock (_lock)
        {
            if (_byHandle.TryGetValue(hCursor, out var id)) return id;
            var s = Read(hCursor);
            id = s == null ? -1 : _shapes.Count;
            if (s != null) _shapes.Add(s);
            _byHandle[hCursor] = id;
            return id;
        }
    }

    internal int TestAdd(Shape s) { lock (_lock) { _shapes.Add(s); return _shapes.Count - 1; } }

    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr h, out ICONINFO info);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern int GetBitmapBits(IntPtr h, int count, byte[] bits);

    private static Shape? Read(IntPtr h)
    {
        if (h == IntPtr.Zero || !GetIconInfo(h, out var ii)) return null;
        try
        {
            if (ii.hbmColor != IntPtr.Zero)
            {
                // kolorowy kursor (z kanałem alfa albo z maską)
                var src = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                int w = conv.PixelWidth, hh = conv.PixelHeight;
                var px = new byte[w * hh * 4];
                conv.CopyPixels(px, w * 4, 0);
                return new Shape(w, hh, ii.xHotspot, ii.yHotspot, px);
            }
            // czarno-biały kursor (np. kreska tekstu): maska AND nad maską XOR, 1 bit na piksel
            if (GetObject(ii.hbmMask, Marshal.SizeOf<BITMAP>(), out var bm) == 0) return null;
            int mw = bm.bmWidth, mh = bm.bmHeight / 2, stride = bm.bmWidthBytes;
            var bits = new byte[stride * bm.bmHeight];
            if (GetBitmapBits(ii.hbmMask, bits.Length, bits) == 0) return null;
            bool Bit(int x, int y) => (bits[y * stride + (x >> 3)] & (0x80 >> (x & 7))) != 0;
            var outPx = new byte[mw * mh * 4];
            var on = new bool[mw, mh];
            for (int y = 0; y < mh; y++)
                for (int x = 0; x < mw; x++)
                {
                    bool and = Bit(x, y), xor = Bit(x, y + mh);
                    int o = (y * mw + x) * 4;
                    if (!and) { byte v = xor ? (byte)255 : (byte)0; outPx[o] = outPx[o + 1] = outPx[o + 2] = v; outPx[o + 3] = 255; }
                    else if (xor) { on[x, y] = true; outPx[o + 3] = 255; } // odwrócenie tła → czarny piksel (z białą obwódką niżej)
                }
            // białe obramowanie wokół „odwracanych” pikseli, żeby kreska tekstu była widoczna także na ciemnym tle
            for (int y = 0; y < mh; y++)
                for (int x = 0; x < mw; x++)
                {
                    int o = (y * mw + x) * 4;
                    if (outPx[o + 3] != 0) continue;
                    bool near = false;
                    for (int dy = -1; dy <= 1 && !near; dy++)
                        for (int dx = -1; dx <= 1 && !near; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            near = nx >= 0 && ny >= 0 && nx < mw && ny < mh && on[nx, ny];
                        }
                    if (near) { outPx[o] = outPx[o + 1] = outPx[o + 2] = 255; outPx[o + 3] = 200; }
                }
            return new Shape(mw, mh, ii.xHotspot, ii.yHotspot, outPx);
        }
        catch { return null; }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }
}
