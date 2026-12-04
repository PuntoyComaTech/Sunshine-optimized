using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using static SunshineClipboard.Native;

namespace SunshineClipboard;

/// <summary>Win32 clipboard read/write. Call from the thread that owns the message window.</summary>
static class Board
{
    public static readonly uint PNG = RegisterClipboardFormatW("PNG");
    public static readonly uint HTML = RegisterClipboardFormatW("HTML Format");
    public static readonly uint RTF = RegisterClipboardFormatW("Rich Text Format");
    public static readonly uint Exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    public static readonly uint CanHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    public static readonly uint CanCloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    public static readonly uint ViewerIgnore = RegisterClipboardFormatW("Clipboard Viewer Ignore");

    /// <summary>Another app may hold the clipboard open for a moment (mid-copy): retry briefly instead of failing.</summary>
    public static bool Open(IntPtr hwnd)
    {
        for (int i = 0; i < 25; i++)
        {
            if (OpenClipboard(hwnd)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    static byte[] GetBytes(uint fmt)
    {
        var h = GetClipboardData(fmt);
        if (h == IntPtr.Zero) return null;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try
        {
            var n = (long)(ulong)GlobalSize(h);
            if (n <= 0 || n > int.MaxValue) return null;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, (int)n);
            return b;
        }
        finally { GlobalUnlock(h); }
    }

    static int Nul(byte[] b, int step)
    {
        for (int i = 0; i + step <= b.Length; i += step)
            if (b[i] == 0 && (step == 1 || b[i + 1] == 0)) return i;
        return b.Length - b.Length % step;
    }

    public static List<uint> Formats()
    {
        var l = new List<uint>();
        for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f)) l.Add(f);
        return l;
    }

    /// <summary>Reads the clipboard into a Clip. Returns null if it must not or cannot be synced.</summary>
    public static Clip Read(IntPtr hwnd, Config cfg)
    {
        string text = null; byte[] png = null, dib = null, html = null, rtf = null; bool concealed;
        if (!Open(hwnd)) { Log.Warn("clipboard busy (held by another app), copy not read"); return null; }
        try
        {
            var fmts = Formats();
            concealed = fmts.Contains(Exclude) || fmts.Contains(ViewerIgnore) ||
                        (fmts.Contains(CanHistory) && GetBytes(CanHistory) is { Length: >= 4 } ch && BinaryPrimitives.ReadInt32LittleEndian(ch) == 0);
            int ti = fmts.IndexOf(CF_UNICODETEXT);
            int ii = fmts.FindIndex(f => f == PNG || f == CF_DIBV5 || f == CF_DIB || f == CF_BITMAP);
            bool rich = fmts.Contains(HTML) || fmts.Contains(RTF);
            if (cfg.Text && ti >= 0 && GetBytes(CF_UNICODETEXT) is { } t)
                text = Encoding.Unicode.GetString(t, 0, Nul(t, 2));
            // An image counts only when it is the primary content: Office adds pictures of text and
            // cell selections, Explorer adds icons for files. Neither is what the user copied.
            if (cfg.Image && ii >= 0 && !fmts.Contains(CF_HDROP) && (ti < 0 || (ii < ti && !rich)))
            {
                if (fmts.Contains(PNG)) png = GetBytes(PNG);
                if (png == null) dib = GetBytes(fmts.Contains(CF_DIBV5) ? CF_DIBV5 : CF_DIB);
            }
            if (cfg.Html && fmts.Contains(HTML)) html = GetBytes(HTML);
            if (cfg.Rtf && fmts.Contains(RTF)) rtf = GetBytes(RTF);
        }
        finally { CloseClipboard(); }

        var c = new Clip { Concealed = concealed };
        if (!string.IsNullOrEmpty(text)) c.Items[Fmt.Text] = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"));
        if (png == null && dib != null)
        {
            try { png = Images.DibToPng(dib); } catch (Exception e) { Log.Warn("DIB -> PNG failed: " + e.Message); }
        }
        if (png != null) c.Items[Fmt.Png] = png;
        if (html != null && Html.FromCfHtml(html) is { Length: > 0 } h) c.Items[Fmt.Html] = h;
        if (rtf != null) { int n = Nul(rtf, 1); if (n > 0) c.Items[Fmt.Rtf] = rtf.AsSpan(0, n).ToArray(); }
        return c;
    }

    /// <summary>Writes a clip; returns false if the clipboard could not be opened.</summary>
    public static bool Write(IntPtr hwnd, Clip c)
    {
        // Convert everything before opening the clipboard so it is held for as short a time as possible.
        var data = new List<(uint, byte[])>();
        var textBytes = c.Get(Fmt.Text);
        if (c.Get(Fmt.Html) is { } h) data.Add((HTML, Z(Html.ToCfHtml(h), 1)));
        if (c.Get(Fmt.Rtf) is { } r) data.Add((RTF, Z(r, 1)));
        if (textBytes != null)
        {
            var s = Encoding.UTF8.GetString(textBytes).Replace("\r\n", "\n").Replace("\n", "\r\n");
            data.Add((CF_UNICODETEXT, Z(Encoding.Unicode.GetBytes(s), 2)));
        }
        if (c.Get(Fmt.Png) is { } png)
        {
            data.Add((PNG, png));
            try { data.Add((CF_DIB, Images.PngToDib(png))); } catch (Exception e) { Log.Warn("PNG -> DIB failed: " + e.Message); }
        }
        if (c.Concealed)
        {
            data.Add((Exclude, new byte[4]));
            data.Add((CanHistory, new byte[4]));  // DWORD 0
            data.Add((CanCloud, new byte[4]));
        }
        if (!Open(hwnd)) return false;
        try
        {
            EmptyClipboard();
            foreach (var (f, b) in data) Set(f, b);
        }
        finally { CloseClipboard(); }
        return true;
    }

    static byte[] Z(byte[] b, int nul) { var r = new byte[b.Length + nul]; b.CopyTo(r, 0); return r; }

    static void Set(uint fmt, byte[] b)
    {
        var h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)Math.Max(b.Length, 1));
        if (h == IntPtr.Zero) { Log.Warn($"GlobalAlloc({b.Length}) failed"); return; }
        var p = GlobalLock(h);
        Marshal.Copy(b, 0, p, b.Length);
        GlobalUnlock(h);
        if (SetClipboardData(fmt, h) == IntPtr.Zero) { GlobalFree(h); Log.Warn($"SetClipboardData({fmt}) failed: {Marshal.GetLastWin32Error()}"); }
    }

    public static string FormatName(uint f)
    {
        switch (f)
        {
            case 1: return "CF_TEXT"; case 2: return "CF_BITMAP"; case 7: return "CF_OEMTEXT"; case 8: return "CF_DIB";
            case 13: return "CF_UNICODETEXT"; case 15: return "CF_HDROP"; case 16: return "CF_LOCALE"; case 17: return "CF_DIBV5";
        }
        var sb = new StringBuilder(256);
        return GetClipboardFormatNameW(f, sb, sb.Capacity) > 0 ? sb.ToString() : "#" + f;
    }
}

static class Images
{
    /// <summary>Packed DIB (CF_DIB / CF_DIBV5) to PNG.</summary>
    public static byte[] DibToPng(byte[] dib)
    {
        int hdr = BinaryPrimitives.ReadInt32LittleEndian(dib);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16));
        int clrUsed = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32));
        int masks = hdr == 40 && compression == 3 ? 12 : 0;   // BI_BITFIELDS masks follow a BITMAPINFOHEADER
        int palette = clrUsed != 0 ? clrUsed * 4 : bits <= 8 ? (1 << bits) * 4 : 0;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B'; file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), 14 + hdr + masks + palette);
        dib.CopyTo(file, 14);
        using var ms = new MemoryStream(file);
        using var bmp = new Bitmap(ms);
        using var outMs = new MemoryStream();
        bmp.Save(outMs, ImageFormat.Png);
        return outMs.ToArray();
    }

    /// <summary>PNG to a 24-bit packed DIB on white (fallback for apps that do not read the PNG format).</summary>
    public static byte[] PngToDib(byte[] png)
    {
        using var ms = new MemoryStream(png);
        using var src = new Bitmap(ms);
        using var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.Clear(Color.White);
            g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
        }
        using var outMs = new MemoryStream();
        dst.Save(outMs, ImageFormat.Bmp);
        return outMs.ToArray().AsSpan(14).ToArray();   // drop BITMAPFILEHEADER
    }

    public static string Size(byte[] png)
    {
        using var ms = new MemoryStream(png);
        using var img = Image.FromStream(ms);
        return $"{img.Width}x{img.Height}";
    }
}

static class Html
{
    /// <summary>CF_HTML (header with byte offsets) to a standalone UTF-8 HTML document holding the fragment.</summary>
    public static byte[] FromCfHtml(byte[] cf)
    {
        int len = Array.IndexOf(cf, (byte)0); if (len < 0) len = cf.Length;
        var head = Encoding.ASCII.GetString(cf, 0, Math.Min(len, 512));
        int Off(string key)
        {
            int i = head.IndexOf(key + ":", StringComparison.Ordinal);
            if (i < 0) return -1;
            i += key.Length + 1;
            int j = i; while (j < head.Length && char.IsDigit(head[j])) j++;
            return int.TryParse(head.AsSpan(i, j - i), out var v) ? v : -1;
        }
        int sf = Off("StartFragment"), ef = Off("EndFragment"), sh = Off("StartHTML"), eh = Off("EndHTML");
        string frag;
        if (sf >= 0 && ef > sf && ef <= len) frag = Encoding.UTF8.GetString(cf, sf, ef - sf);
        else if (sh >= 0 && eh > sh && eh <= len) return cf.AsSpan(sh, eh - sh).ToArray();
        else return null;
        return Encoding.UTF8.GetBytes("<html><head><meta charset=\"utf-8\"></head><body>" + frag + "</body></html>");
    }

    /// <summary>UTF-8 HTML (document or fragment) to CF_HTML.</summary>
    public static byte[] ToCfHtml(byte[] htmlBytes)
    {
        var html = Encoding.UTF8.GetString(htmlBytes);
        var frag = html;
        int b = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (b >= 0)
        {
            int gt = html.IndexOf('>', b);
            int e = html.LastIndexOf("</body", StringComparison.OrdinalIgnoreCase);
            if (gt > 0) frag = e > gt ? html[(gt + 1)..e] : html[(gt + 1)..];
        }
        else if (html.StartsWith("<meta", StringComparison.OrdinalIgnoreCase) && html.IndexOf('>') is var m and > 0)
        {
            frag = html[(m + 1)..];   // Chrome on macOS prefixes fragments with <meta charset='utf-8'>
        }
        const string hdrFmt = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        int hdrLen = string.Format(hdrFmt, 0, 0, 0, 0).Length;
        var pre = "<html><body>\r\n<!--StartFragment-->";
        var post = "<!--EndFragment-->\r\n</body>\r\n</html>";
        int fragBytes = Encoding.UTF8.GetByteCount(frag);
        int startHtml = hdrLen, startFrag = hdrLen + Encoding.UTF8.GetByteCount(pre);
        int endFrag = startFrag + fragBytes, endHtml = endFrag + Encoding.UTF8.GetByteCount(post);
        return Encoding.UTF8.GetBytes(string.Format(hdrFmt, startHtml, endHtml, startFrag, endFrag) + pre + frag + post);
    }
}
