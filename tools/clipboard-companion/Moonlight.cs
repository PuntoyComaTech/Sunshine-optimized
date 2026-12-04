using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;

namespace SunshineClipboard;

/// <summary>A host Moonlight has paired with, as stored in Moonlight's settings.</summary>
sealed class PairedHost
{
    public string Name = "";
    public string Uuid = "";
    public byte[] ServerCert;                       // DER of the certificate pinned while pairing
    public readonly List<(string Host, int Port)> Addresses = new();   // HTTPS endpoints to try, best first
}

/// <summary>Moonlight's own pairing identity and paired hosts.</summary>
sealed class MoonlightIdentity
{
    public string CertPem = "";
    public string KeyPem = "";
    public readonly List<PairedHost> Hosts = new();
    public string Source = "";

    /// <summary>
    /// Reads Moonlight-qt's settings: the registry key HKCU\Software\Moonlight Game Streaming Project\Moonlight,
    /// or, for a portable install (portable.dat next to Moonlight.exe), the INI file Moonlight writes there.
    /// Values are QSettings-encoded; byte arrays look like "@ByteArray(...)".
    /// </summary>
    public static MoonlightIdentity Load(string moonlightDir)
    {
        ISettings s = null;
        if (!string.IsNullOrEmpty(moonlightDir) && File.Exists(Path.Combine(moonlightDir, "portable.dat")))
        {
            var ini = Path.Combine(moonlightDir, "Moonlight Game Streaming Project", "Moonlight.ini");
            if (File.Exists(ini)) s = new IniSettings(ini);
        }
        s ??= new RegistrySettings(@"Software\Moonlight Game Streaming Project\Moonlight");

        var id = new MoonlightIdentity { Source = s.Description };
        id.CertPem = QtValue.Bytes(s.Get("", "certificate")) ?? "";
        id.KeyPem = QtValue.Bytes(s.Get("", "key")) ?? "";
        // Moonlight writes "hostsbackup" first and deletes it after "hosts" was rewritten; prefer it when present.
        var group = QtValue.Int(s.Get("hostsbackup", "size")) > 0 ? "hostsbackup" : "hosts";
        int n = QtValue.Int(s.Get(group, "size"));
        for (int i = 1; i <= n; i++)
        {
            string G(string k) => s.Get(group + "/" + i, k);
            var pem = QtValue.Bytes(G("srvcert"));
            if (string.IsNullOrEmpty(pem)) continue;   // not paired
            var h = new PairedHost { Name = QtValue.Str(G("hostname")) ?? "", Uuid = QtValue.Str(G("uuid")) ?? "" };
            try { h.ServerCert = X509Certificate2.CreateFromPem(pem).RawData; } catch { continue; }
            foreach (var kind in new[] { "manual", "local", "ipv6", "remote" })
            {
                var addr = QtValue.Str(G(kind + "address"));
                if (string.IsNullOrWhiteSpace(addr)) continue;
                int httpPort = QtValue.Int(G(kind + "port"));
                // Sunshine (like GameStream) serves HTTPS 5 ports below its HTTP port.
                int https = httpPort > 5 ? httpPort - 5 : 47984;
                if (!h.Addresses.Contains((addr, https))) h.Addresses.Add((addr, https));
            }
            if (h.Addresses.Count > 0) id.Hosts.Add(h);
        }
        return id;
    }
}

interface ISettings
{
    string Description { get; }
    /// <summary>Raw string form of a value; group uses '/' separators ("" = top level).</summary>
    string Get(string group, string key);
}

sealed class RegistrySettings : ISettings
{
    readonly string _path;
    public RegistrySettings(string path) => _path = path;
    public string Description => @"HKCU\" + _path;

    public string Get(string group, string key)
    {
        var sub = group.Length == 0 ? _path : _path + "\\" + group.Replace('/', '\\');
        using var k = Registry.CurrentUser.OpenSubKey(sub);
        var v = k?.GetValue(key);
        return v switch
        {
            null => null,
            byte[] b => Encoding.Unicode.GetString(b).TrimEnd('\0'),   // QSettings stores strings with NULs as REG_BINARY UTF-16
            _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>Minimal reader for QSettings' INI format (sections, "1\key" array keys, escaped values).</summary>
sealed class IniSettings : ISettings
{
    readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    readonly string _file;
    public string Description => _file;

    public IniSettings(string file)
    {
        _file = file;
        string section = "";
        foreach (var raw in File.ReadAllLines(file, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == ';') continue;
            if (line[0] == '[' && line[^1] == ']') { section = UnescapeKey(line[1..^1]); if (section == "General") section = ""; continue; }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = UnescapeKey(line[..eq].Trim()).Replace('\\', '/');
            var full = section.Length == 0 ? key : section + "/" + key;
            _values[full] = Unescape(line[(eq + 1)..].Trim());
        }
    }

    public string Get(string group, string key) =>
        _values.TryGetValue(group.Length == 0 ? key : group + "/" + key, out var v) ? v : null;

    /// <summary>Undo QSettings' key escaping (%XX, and %UXXXX for non-Latin-1 characters).</summary>
    public static string UnescapeKey(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 5 < s.Length && s[i + 1] == 'U' && IsHex(s, i + 2, 4)) { sb.Append((char)Convert.ToInt32(s.Substring(i + 2, 4), 16)); i += 5; }
            else if (s[i] == '%' && i + 2 < s.Length && IsHex(s, i + 1, 2)) { sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 2), 16)); i += 2; }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    static bool IsHex(string s, int start, int count)
    {
        for (int i = start; i < start + count; i++) if (!Uri.IsHexDigit(s[i])) return false;
        return true;
    }

    /// <summary>Undo QSettings' INI value escaping (double quotes and backslash escapes).</summary>
    public static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') continue;
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
            char e = s[++i];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case '0': sb.Append('\0'); break;
                case 'x':
                    int j = i + 1;
                    while (j < s.Length && j < i + 5 && Uri.IsHexDigit(s[j])) j++;
                    if (j > i + 1) { sb.Append((char)Convert.ToInt32(s[(i + 1)..j], 16)); i = j - 1; }
                    else sb.Append('x');
                    break;
                default: sb.Append(e); break;   // \\ \" \' \? and anything else
            }
        }
        return sb.ToString();
    }
}

static class QtValue
{
    /// <summary>"@ByteArray(...)" to its content (Latin-1); a plain string is returned as is.</summary>
    public static string Bytes(string v)
    {
        if (v == null) return null;
        if (v.StartsWith("@ByteArray(", StringComparison.Ordinal) && v.EndsWith(")", StringComparison.Ordinal)) return v[11..^1];
        return v;
    }

    public static string Str(string v) => v != null && v.StartsWith("@@", StringComparison.Ordinal) ? v[1..] : v;

    public static int Int(string v) => int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
}

/// <summary>
/// Finds Moonlight's stream window. Moonlight-qt titles it "&lt;host name&gt; - Moonlight" (its main window is just
/// "Moonlight"), so the title also tells which paired host is being streamed. The window belongs to an SDL window
/// class, which makes the regular lookup a handful of FindWindowEx calls; a full EnumWindows walk runs on every
/// third check as a fallback. A candidate is confirmed by its process image name (Moonlight.exe).
/// </summary>
sealed class StreamWatch
{
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32")] static extern bool IsWindow(IntPtr hwnd);
    delegate bool EnumProc(IntPtr hwnd, IntPtr lp);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextLengthW(IntPtr hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder sb, ref int size);

    public sealed record Stream(string HostName, string MoonlightDir, uint Pid);

    const string Suffix = " - Moonlight";
    const string Exe = "Moonlight.exe";
    static readonly string[] Classes = { "SDL_app", "SDL_App" };

    readonly StringBuilder _sb = new(512);
    readonly EnumProc _enum;
    IntPtr _hwnd;
    Stream _last;
    Stream _found;
    int _calls;

    public StreamWatch()
    {
        _enum = (h, _) => { if (Match(h) is { } s) { _found = s; _hwnd = h; return false; } return true; };
    }

    public Stream Find()
    {
        // Fast path: the window found last time still exists, belongs to the same process and has the same title.
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd) && Match(_hwnd) is { } same && same == _last) return _last;
        _hwnd = IntPtr.Zero;
        foreach (var cls in Classes)
            for (var h = FindWindowExW(IntPtr.Zero, IntPtr.Zero, cls, null); h != IntPtr.Zero; h = FindWindowExW(IntPtr.Zero, h, cls, null))
                if (Match(h) is { } s) { _hwnd = h; return _last = s; }
        if (_calls++ % 3 == 0)
        {
            _found = null;
            EnumWindows(_enum, IntPtr.Zero);
            if (_found != null) return _last = _found;
        }
        return _last = null;
    }

    Stream Match(IntPtr h)
    {
        int len = GetWindowTextLengthW(h);
        if (len <= Suffix.Length || len > 500) return null;
        _sb.Clear();
        GetWindowTextW(h, _sb, _sb.Capacity);
        var title = _sb.ToString();
        if (!title.EndsWith(Suffix, StringComparison.Ordinal)) return null;
        if (GetWindowThreadProcessId(h, out var pid) == 0) return null;
        var image = Image(pid);
        if (image == null || !string.Equals(Path.GetFileName(image), Exe, StringComparison.OrdinalIgnoreCase)) return null;
        return new Stream(title[..^Suffix.Length], Path.GetDirectoryName(image), pid);
    }

    /// <summary>Image path of a process. Only called for windows whose title already matched.</summary>
    static string Image(uint pid)
    {
        string path = null;
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h != IntPtr.Zero)
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref size)) path = sb.ToString();
            Native.CloseHandle(h);
        }
        return path;
    }
}
