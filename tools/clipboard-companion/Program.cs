using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using static SunshineClipboard.Native;

namespace SunshineClipboard;

static class Program
{
    public static string Version => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    // WinExe: no console window in any mode.
    //   SunshineClipboard.exe                     install for the current user (asks nothing, confirms with a message box)
    //   SunshineClipboard.exe --install [--quiet] install or update; --quiet shows nothing (for scripts and SSH)
    //   SunshineClipboard.exe --uninstall [--quiet]
    //   SunshineClipboard.exe --run               the background sync (started by the logon task)
    //   SunshineClipboard.exe --hosts <out.json>  write what was found in Moonlight's settings (no secrets)
    //   SunshineClipboard.exe --probe <out.json> [host:port]   open the channel to each paired host and ping it
    //   SunshineClipboard.exe --dump <out.json> | --set-text <file> | --set-html <file> | --set-image <png>   clipboard diagnostics
    // Clipboard diagnostics must run in the user's desktop session (e.g. a one-shot scheduled task), not over SSH.
    [STAThread]
    static int Main(string[] args)
    {
        bool quiet = args.Contains("--quiet");
        var mode = args.FirstOrDefault(a => a != "--quiet") ?? "--install-interactive";
        try
        {
            switch (mode)
            {
                case "--run": return Run();
                case "--install" or "--install-interactive":
                    {
                        var message = Installer.Install();
                        if (!quiet && mode == "--install-interactive")
                            MessageBoxW(IntPtr.Zero, message, "Sunshine clipboard companion", 0x40 /* MB_ICONINFORMATION */);
                        Console.Out.WriteLine(message);
                        return 0;
                    }
                case "--uninstall":
                    {
                        var message = Installer.Uninstall();
                        if (!quiet) MessageBoxW(IntPtr.Zero, message, "Sunshine clipboard companion", 0x40);
                        Console.Out.WriteLine(message);
                        return 0;
                    }
                case "--hosts" when args.Length >= 2: return Hosts(args[1]);
                case "--probe" when args.Length >= 2: return Probe(args[1], args.Length >= 3 && args[2] != "--quiet" ? args[2] : null);
                case "--dump" when args.Length >= 2: return Dump(args[1]);
                case "--set-text" when args.Length >= 2: return SetText(args[1]);
                case "--set-image" when args.Length >= 2: return SetImage(args[1]);
                case "--set-html" when args.Length >= 2: return SetHtml(args[1]);
                case "--version": Console.Out.WriteLine(Version); return 0;
                default: return 2;
            }
        }
        catch (Exception e)
        {
            if (mode is "--install" or "--install-interactive" or "--uninstall" && !quiet)
                MessageBoxW(IntPtr.Zero, e.Message, "Sunshine clipboard companion", 0x10 /* MB_ICONERROR */);
            if (args.Length >= 2 && mode is "--hosts" or "--probe" or "--dump" or "--set-text" or "--set-image" or "--set-html")
                File.WriteAllText(args[1] + ".err", e.ToString());
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static int Run()
    {
        using var mutex = new Mutex(true, @"Local\SunshineClipboard.daemon", out bool first);
        if (!first) return 0;
        Directory.CreateDirectory(Installer.DataDir);
        Log.Open(Installer.DataDir);
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SunshineClipboard.stop");
        try
        {
            new Daemon(Installer.DataDir).Run(stop);
            return 0;
        }
        catch (Exception e)
        {
            Log.Error("fatal: " + e);
            return 1;
        }
    }

    static int Hosts(string outPath)
    {
        var id = MoonlightIdentity.Load(PortableDir());
        var o = new Dictionary<string, object>
        {
            ["source"] = id.Source,
            ["client_certificate"] = id.CertPem.Contains("BEGIN CERTIFICATE"),
            ["client_key"] = id.KeyPem.Contains("PRIVATE KEY"),
            ["paired_hosts"] = id.Hosts.Select(h => new Dictionary<string, object>
            {
                ["name"] = h.Name,
                ["addresses"] = h.Addresses.Select(a => $"{a.Host}:{a.Port}").ToArray(),
                ["server_cert_bytes"] = h.ServerCert?.Length ?? 0,
            }).ToArray(),
        };
        File.WriteAllText(outPath, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;

        // A portable Moonlight keeps its settings next to Moonlight.exe; its folder can be given in MOONLIGHT_DIR.
        static string PortableDir() => Environment.GetEnvironmentVariable("MOONLIGHT_DIR") ?? "";
    }

    /// <summary>
    /// Opens the clipboard channel to every paired host (or to one address given as host:port, checked against each
    /// paired host's pinned certificate), exchanges a PING and closes. Shows whether the host accepts this PC.
    /// </summary>
    static int Probe(string outPath, string address)
    {
        var id = MoonlightIdentity.Load(Environment.GetEnvironmentVariable("MOONLIGHT_DIR") ?? "");
        using var pem = X509Certificate2.CreateFromPem(id.CertPem, id.KeyPem);
        using var cert = new X509Certificate2(pem.Export(X509ContentType.Pkcs12));
        var results = new List<Dictionary<string, object>>();
        foreach (var h in id.Hosts)
        {
            if (address != null)
            {
                int colon = address.LastIndexOf(':');
                results.Add(Client.Probe(h, address[..colon].Trim('[', ']'), int.Parse(address[(colon + 1)..]), cert).GetAwaiter().GetResult());
            }
            else
            {
                foreach (var (host, port) in h.Addresses) results.Add(Client.Probe(h, host, port, cert).GetAwaiter().GetResult());
            }
        }
        File.WriteAllText(outPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;
    }

    static int Dump(string outPath)
    {
        var hwnd = CreateMessageWindow("SunshineClipboardTool", (h, m, w, l) => DefWindowProcW(h, m, w, l));
        var o = new Dictionary<string, object> { ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), ["seq"] = GetClipboardSequenceNumber() };
        if (!Board.Open(hwnd)) throw new IOException("clipboard busy");
        List<uint> fmts;
        try { fmts = Board.Formats(); }
        finally { CloseClipboard(); }
        o["formats"] = fmts.Select(Board.FormatName).ToArray();
        var clip = Board.Read(hwnd, new Config());
        if (clip != null)
        {
            if (clip.Get(Fmt.Text) is { } t) o["text"] = Encoding.UTF8.GetString(t);
            if (clip.Get(Fmt.Html) is { } h) o["html"] = Encoding.UTF8.GetString(h);
            if (clip.Get(Fmt.Rtf) is { } r) o["rtf_bytes"] = r.Length;
            if (clip.Get(Fmt.Png) is { } p)
            {
                File.WriteAllBytes(outPath + ".png", p);
                o["png_bytes"] = p.Length;
                o["image"] = Images.Size(p);
            }
            o["concealed"] = clip.Concealed;
        }
        File.WriteAllText(outPath, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;
    }

    static int SetText(string file) => Set(file, new[] { (CF_UNICODETEXT, Unicode(File.ReadAllText(file, Encoding.UTF8))) });

    static int SetImage(string file)
    {
        var dib = Images.PngToDib(File.ReadAllBytes(file));
        return Set(file, new[] { (CF_DIB, dib) });
    }

    /// <summary>Puts the file's HTML on the clipboard (CF_HTML), with the same file's text as the plain-text form.</summary>
    static int SetHtml(string file)
    {
        var html = File.ReadAllBytes(file);
        var clip = new Clip();
        clip.Items[Fmt.Html] = html;
        clip.Items[Fmt.Text] = Encoding.UTF8.GetBytes(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(Encoding.UTF8.GetString(html), "<[^>]*>", "")));
        var hwnd = CreateMessageWindow("SunshineClipboardTool", (h, m, w, l) => DefWindowProcW(h, m, w, l));
        if (!Board.Write(hwnd, clip)) throw new IOException("writing the clipboard failed");
        File.WriteAllText(file + ".time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        return 0;
    }

    static byte[] Unicode(string s) { var b = Encoding.Unicode.GetBytes(s); Array.Resize(ref b, b.Length + 2); return b; }

    static int Set(string file, (uint fmt, byte[] data)[] items)
    {
        var hwnd = CreateMessageWindow("SunshineClipboardTool", (h, m, w, l) => DefWindowProcW(h, m, w, l));
        if (!Board.Open(hwnd)) throw new IOException("clipboard busy");
        try
        {
            EmptyClipboard();
            foreach (var (fmt, data) in items)
            {
                var g = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
                var p = GlobalLock(g);
                Marshal.Copy(data, 0, p, data.Length);
                GlobalUnlock(g);
                if (SetClipboardData(fmt, g) == IntPtr.Zero) throw new IOException("SetClipboardData failed");
            }
        }
        finally { CloseClipboard(); }
        File.WriteAllText(file + ".time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        return 0;
    }
}
