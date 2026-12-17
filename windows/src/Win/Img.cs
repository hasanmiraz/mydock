// MyDock for Windows: pictures. App and file icons come from the shell (IShellItemImageFactory, which knows Store apps,
// programs, files and folders) and are written as PNG by a small encoder here; photos and copied pictures are scaled
// and turned into JPEG or PNG by Windows' own codecs (Windows.Graphics.Imaging).

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyDock.Win;

public static class Img
{
    // ---------- icons ----------
    /// How big an app's icon is kept for the phone: sharp at the size a key shows it. Part of the files' names, so a change makes them anew.
    public const int IconPx = 256;
    static Guid iidImageFactory = typeof(IShellItemImageFactory).GUID;

    /// The icon of an app (shell:AppsFolder\<id>), a program, a file or a folder, as a PNG of px × px.
    /// Nothing for a program without one (the shell would give a blank window): the phone has its own symbols for those.
    public static byte[]? ShellIcon(string parsingName, int px)
    {
        if (AppIds.IsPath(parsingName) && parsingName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(parsingName)
            && ExtractIconEx(parsingName, -1, IntPtr.Zero, IntPtr.Zero, 0) == 0) return null;
        if (N.SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iidImageFactory, out var o) != 0 || o is not IShellItemImageFactory f) return null;
        try
        {
            const uint SIIGBF_BIGGERSIZEOK = 1, SIIGBF_ICONONLY = 4;
            if (f.GetImage((uint)px | ((long)px << 32), SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out var hb) != 0 || hb == IntPtr.Zero) return null;
            try { return BitmapPng(hb, px); } finally { N.DeleteObject(hb); }
        }
        finally { Marshal.ReleaseComObject(f); }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, IntPtr large, IntPtr small, uint n);

    /// An icon handle drawn at px × px, as PNG.
    public static byte[]? IconPng(IntPtr icon, int px)
    {
        var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = px, biHeight = -px, biPlanes = 1, biBitCount = 32 };
        var dc = N.CreateCompatibleDC(IntPtr.Zero);
        var bmp = N.CreateDIBSection(dc, ref bi, 0, out var bits, IntPtr.Zero, 0);
        if (bmp == IntPtr.Zero) { N.DeleteDC(dc); return null; }
        var old = N.SelectObject(dc, bmp);
        try
        {
            N.DrawIconEx(dc, 0, 0, icon, px, px, 0, IntPtr.Zero, 3 /* DI_NORMAL */);
            var px4 = new byte[px * px * 4];
            Marshal.Copy(bits, px4, 0, px4.Length);
            return Png(px4, px, px, premultiplied: true);
        }
        finally { N.SelectObject(dc, old); N.DeleteObject(bmp); N.DeleteDC(dc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    /// A 32-bit DIB section (what the shell hands out) as PNG, scaled down to px if it came bigger.
    static byte[]? BitmapPng(IntPtr hb, int px)
    {
        var buf = Marshal.AllocHGlobal(Marshal.SizeOf<BITMAP>());
        try
        {
            if (N.GetObject(hb, Marshal.SizeOf<BITMAP>(), buf) == 0) return null;
            var b = Marshal.PtrToStructure<BITMAP>(buf);
            if (b.bmBitsPixel != 32 || b.bmBits == IntPtr.Zero) return null;
            int w = b.bmWidth, h = Math.Abs(b.bmHeight);
            var data = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Marshal.Copy(b.bmBits + y * b.bmWidthBytes, data, y * w * 4, w * 4);
            // a DIB section's rows go bottom-up (positive height)
            if (b.bmHeight > 0) data = FlipRows(data, w, h);
            bool anyAlpha = false;
            for (int i = 3; i < data.Length; i += 4) if (data[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < data.Length; i += 4) data[i] = 255;
            if (w > px || h > px) (data, w, h) = Shrink(data, w, h, px);
            (data, w, h) = Trim(data, w, h);
            return Png(data, w, h, premultiplied: true);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static byte[] FlipRows(byte[] d, int w, int h)
    {
        var o = new byte[d.Length];
        for (int y = 0; y < h; y++) System.Buffer.BlockCopy(d, y * w * 4, o, (h - 1 - y) * w * 4, w * 4);
        return o;
    }

    /// The empty edge off, so every icon fills its place alike (Windows also centres a small icon in a big empty picture);
    /// what is left sits in the middle of a square.
    static (byte[], int, int) Trim(byte[] d, int w, int h)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (d[(y * w + x) * 4 + 3] > 12) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        if (x1 < 0) return (d, w, h);
        int iw = x1 - x0 + 1, ih = y1 - y0 + 1, s = Math.Max(iw, ih), ox = (s - iw) / 2, oy = (s - ih) / 2;
        if (s == w && s == h && ox == x0 && oy == y0) return (d, w, h);
        var o = new byte[s * s * 4];
        for (int y = 0; y < ih; y++) System.Buffer.BlockCopy(d, ((y0 + y) * w + x0) * 4, o, ((oy + y) * s + ox) * 4, iw * 4);
        return (o, s, s);
    }

    /// box filter down to fit px (premultiplied BGRA averages correctly)
    static (byte[], int, int) Shrink(byte[] d, int w, int h, int px)
    {
        double s = Math.Max(w, h) / (double)px;
        int nw = Math.Max(1, (int)Math.Round(w / s)), nh = Math.Max(1, (int)Math.Round(h / s));
        var o = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
            {
                int x0 = (int)(x * s), x1 = Math.Max(x0 + 1, (int)((x + 1) * s)), y0 = (int)(y * s), y1 = Math.Max(y0 + 1, (int)((y + 1) * s));
                long b = 0, g = 0, r = 0, a = 0; int n = 0;
                for (int yy = y0; yy < Math.Min(y1, h); yy++)
                    for (int xx = x0; xx < Math.Min(x1, w); xx++)
                    {
                        int i = (yy * w + xx) * 4;
                        b += d[i]; g += d[i + 1]; r += d[i + 2]; a += d[i + 3]; n++;
                    }
                int j = (y * nw + x) * 4;
                if (n == 0) continue;
                o[j] = (byte)(b / n); o[j + 1] = (byte)(g / n); o[j + 2] = (byte)(r / n); o[j + 3] = (byte)(a / n);
            }
        return (o, nw, nh);
    }

    // ---------- a minimal PNG encoder (RGBA, 8 bits, zlib) ----------
    static readonly uint[] crcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc(ReadOnlySpan<byte> d, uint c = 0xFFFFFFFF)
    {
        foreach (var b in d) c = crcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }

    /// BGRA pixels (top row first) to PNG
    public static byte[] Png(byte[] bgra, int w, int h, bool premultiplied)
    {
        var raw = new byte[(w * 4 + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int ro = y * (w * 4 + 1);
            raw[ro] = 0; // no filter
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, o = ro + 1 + x * 4;
                byte a = bgra[i + 3], b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                if (premultiplied && a != 0 && a != 255)
                {
                    r = (byte)Math.Min(255, r * 255 / a); g = (byte)Math.Min(255, g * 255 / a); b = (byte)Math.Min(255, b * 255 / a);
                }
                raw[o] = r; raw[o + 1] = g; raw[o + 2] = b; raw[o + 3] = a;
            }
        }
        var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BE(ihdr, 0, (uint)w); BE(ihdr, 4, (uint)h);
        ihdr[8] = 8; ihdr[9] = 6; // 8 bits, RGBA
        Chunk(ms, "IHDR", ihdr);
        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
        Chunk(ms, "IDAT", z.ToArray());
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }
    static void BE(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; BE(len, 0, (uint)data.Length);
        s.Write(len);
        var td = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(td, 0);
        data.CopyTo(td, 4);
        s.Write(td);
        var crc = new byte[4]; BE(crc, 0, Crc(td) ^ 0xFFFFFFFF);
        s.Write(crc);
    }

    // ---------- photos (Windows' codecs; call off the main loop) ----------
    static async Task<BitmapDecoder> Decoder(byte[] data)
    {
        var st = new InMemoryRandomAccessStream();
        await st.WriteAsync(data.AsBuffer());
        st.Seek(0);
        return await BitmapDecoder.CreateAsync(st);
    }

    /// "W × H" of a picture, or null if Windows cannot read it
    public static string? Dims(byte[] data)
    {
        try { var d = Decoder(data).GetAwaiter().GetResult(); return $"{d.OrientedPixelWidth} × {d.OrientedPixelHeight}"; }
        catch { return null; }
    }

    /// A JPEG no bigger than px on its long side (quality 0.72, on white where the picture is see-through), and the
    /// picture's own size.
    public static (byte[] jpg, string dims)? Thumb(byte[] data, int px)
    {
        try { return ThumbAsync(data, px).GetAwaiter().GetResult(); }
        catch (Exception e) { Log.W("picture: " + e.Message); return null; }
    }
    static async Task<(byte[], string)> ThumbAsync(byte[] data, int px)
    {
        var d = await Decoder(data);
        uint w = d.OrientedPixelWidth, h = d.OrientedPixelHeight;
        double s = Math.Min(1.0, px / (double)Math.Max(w, h));
        uint tw = Math.Max(1, (uint)Math.Round(w * s)), th = Math.Max(1, (uint)Math.Round(h * s));
        var t = new BitmapTransform { ScaledWidth = d.OrientedPixelWidth == d.PixelWidth ? tw : th, ScaledHeight = d.OrientedPixelWidth == d.PixelWidth ? th : tw,
            InterpolationMode = BitmapInterpolationMode.Fant };
        var pd = await d.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, t, ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        var px4 = pd.DetachPixelData();
        for (int i = 0; i < px4.Length; i += 4)
        {
            int ia = 255 - px4[i + 3];
            if (ia == 0) continue;
            px4[i] = (byte)Math.Min(255, px4[i] + ia); px4[i + 1] = (byte)Math.Min(255, px4[i + 1] + ia); px4[i + 2] = (byte)Math.Min(255, px4[i + 2] + ia); px4[i + 3] = 255;
        }
        var outSt = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.72f, Windows.Foundation.PropertyType.Single) };
        var e = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outSt, props);
        e.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, tw, th, 96, 96, px4);
        await e.FlushAsync();
        return (await ReadAll(outSt), $"{w} × {h}");
    }

    /// any picture Windows reads (a copied bitmap, BMP, TIFF…) as PNG
    public static byte[]? ToPng(byte[] data)
    {
        try { return ToPngAsync(data).GetAwaiter().GetResult(); }
        catch (Exception e) { Log.W("picture: " + e.Message); return null; }
    }
    static async Task<byte[]> ToPngAsync(byte[] data)
    {
        var d = await Decoder(data);
        var sb = await d.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var outSt = new InMemoryRandomAccessStream();
        var e = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outSt);
        e.SetSoftwareBitmap(sb);
        await e.FlushAsync();
        return await ReadAll(outSt);
    }

    static async Task<byte[]> ReadAll(IRandomAccessStream s)
    {
        s.Seek(0);
        var buf = new Windows.Storage.Streams.Buffer((uint)s.Size);
        var r = await s.ReadAsync(buf, (uint)s.Size, InputStreamOptions.None);
        return r.ToArray();
    }

    /// A clipboard DIB (CF_DIB) as a BMP file Windows' decoder can read: the 14-byte file header in front.
    public static byte[] DibToBmp(byte[] dib)
    {
        int hs = BitConverter.ToInt32(dib, 0), bits = BitConverter.ToInt16(dib, 14), comp = BitConverter.ToInt32(dib, 16), used = BitConverter.ToInt32(dib, 32);
        int colors = used != 0 ? used : bits <= 8 ? 1 << bits : 0;
        int masks = comp == 3 && hs == 40 ? 12 : 0; // BI_BITFIELDS after a plain header
        int off = 14 + hs + masks + colors * 4;
        var o = new byte[14 + dib.Length];
        o[0] = (byte)'B'; o[1] = (byte)'M';
        BitConverter.GetBytes(o.Length).CopyTo(o, 2);
        BitConverter.GetBytes(off).CopyTo(o, 10);
        dib.CopyTo(o, 14);
        return o;
    }
}
