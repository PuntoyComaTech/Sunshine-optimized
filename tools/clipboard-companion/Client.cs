using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace SunshineClipboard;

/// <summary>
/// The push channel to one Sunshine host: TLS with Moonlight's client certificate on the host's GameStream HTTPS
/// port, the host's certificate pinned to the one Moonlight stored while pairing, then
/// "GET /actions/clipboard" upgraded to "sunshine-clipboard/1". Reconnects until stopped.
/// </summary>
sealed class Client
{
    public const string UpgradeProtocol = "sunshine-clipboard/1";

    readonly Config _cfg;
    readonly Daemon _d;
    readonly IReadOnlyList<PairedHost> _hosts;
    readonly X509Certificate2 _clientCert;
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly Dictionary<ulong, long> _sentAt = new();
    Channel<byte[]> _out;
    long _lastRx;
    volatile bool _connected;
    Action _dropNow;
    (string Host, int Port, PairedHost Paired)? _lastGood;

    public bool Connected => _connected;
    public string Label { get; private set; } = "";

    public Client(Config cfg, Daemon d, IReadOnlyList<PairedHost> hosts, X509Certificate2 clientCert)
    {
        _cfg = cfg; _d = d; _hosts = hosts; _clientCert = clientCert;
    }

    public void Start() => Task.Run(Loop);

    public void Stop()
    {
        _cts.Cancel();
        _dropNow?.Invoke();
    }

    /// <summary>After resume or a network change: retry now if disconnected, verify the link if connected.</summary>
    public void Kick()
    {
        if (_connected) { Enqueue(FrameType.Ping, Ping()); return; }
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    static byte[] Ping() { var b = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, Stopwatch.GetTimestamp()); return b; }

    /// <summary>A refusal from the host, with how long to wait before asking again.</summary>
    sealed class RefusedException : Exception
    {
        public readonly int RetryMs;
        public readonly int Code;
        public RefusedException(string message, int retryMs, int code) : base(message) { RetryMs = retryMs; Code = code; }
    }

    async Task Loop()
    {
        int backoff = 1000, failures = 0;
        string lastErr = null;
        var ct = _cts.Token;
        // The stream window appears before Sunshine has registered the stream; give it a moment.
        try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            int wait;
            try
            {
                await Session(ct);
                backoff = 1000; failures = 0; lastErr = null;
                wait = backoff;
            }
            catch (RefusedException e) when (!ct.IsCancellationRequested)
            {
                failures++;
                if (e.Message != lastErr || failures % 30 == 0) Log.Info($"{e.Message} (attempt {failures})");
                lastErr = e.Message;
                wait = e.RetryMs;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var msg = e is AggregateException a ? a.InnerException?.Message : e.Message;
                failures++;
                if (msg != lastErr || failures % 30 == 0) Log.Warn($"connect: {msg} (attempt {failures})");
                lastErr = msg;
                wait = backoff;
                backoff = Math.Min(backoff * 2, 10_000);
            }
            catch { break; }
            if (ct.IsCancellationRequested) break;
            try { await _wake.WaitAsync(wait, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Connects to every known address of the matching hosts at once and keeps the first TCP connection.</summary>
    async Task<(TcpClient Tcp, string Host, int Port, PairedHost Paired)> Connect(CancellationToken ct)
    {
        var candidates = new List<(string Host, int Port, PairedHost Paired)>();
        if (_lastGood is { } g) candidates.Add(g);
        foreach (var h in _hosts)
            foreach (var (host, port) in h.Addresses)
                if (!candidates.Any(c => c.Host == host && c.Port == port)) candidates.Add((host, port, h));

        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        all.CancelAfter(5000);
        var pending = candidates.Select(async c =>
        {
            var tcp = new TcpClient(c.Host.Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork) { NoDelay = true };
            try { await tcp.ConnectAsync(c.Host, c.Port, all.Token); return (tcp, c); }
            catch { tcp.Dispose(); throw; }
        }).ToList();
        Exception last = null;
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            try
            {
                var (tcp, c) = await done;
                all.Cancel();
                // Close the losers once they finish.
                foreach (var p in pending) _ = p.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.tcp.Dispose(); }, TaskScheduler.Default);
                return (tcp, c.Host, c.Port, c.Paired);
            }
            catch (Exception e) { last = e; }
        }
        throw new IOException("no address of the host answered" + (last != null ? $" ({last.Message})" : ""));
    }

    async Task Session(CancellationToken ct)
    {
        var (tcp, host, port, paired) = await Connect(ct);
        using var _tcp = tcp;
        var s = tcp.Client;
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 20);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _dropNow = () => { try { sessionCts.Cancel(); } catch { } };
        using var reg = sessionCts.Token.Register(() => { try { tcp.Close(); } catch { } });
        var label = $"\"{paired.Name}\" at {host}:{port}";
        var (ssl, reader) = await Open(tcp, host, port, paired, _clientCert, label, sessionCts.Token);
        using var _ssl = ssl;
        _lastGood = (host, port, paired);
        Label = label;
        Log.Info($"connected to {label} ({ssl.SslProtocol}, {ssl.NegotiatedCipherSuite})");
        _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        _lastRx = Environment.TickCount64;
        _connected = true;
        _d.Post(() => _d.OnConnected(this));
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var f in _out.Reader.ReadAllAsync(sessionCts.Token))
                    await ssl.WriteAsync(f, sessionCts.Token);
            }
            catch (Exception e) when (!sessionCts.IsCancellationRequested) { Log.Warn("send: " + e.Message); sessionCts.Cancel(); }
            catch { }
        });
        var pinger = Task.Run(async () =>
        {
            try
            {
                while (!sessionCts.IsCancellationRequested)
                {
                    await Task.Delay(15_000, sessionCts.Token);
                    if (Environment.TickCount64 - _lastRx > 40_000) { Log.Warn("host silent for 40 s, reconnecting"); sessionCts.Cancel(); break; }
                    Enqueue(FrameType.Ping, Ping());
                }
            }
            catch { }
        });
        try
        {
            while (true)
            {
                var (t, body) = await reader.ReadFrame((int)Math.Min(_cfg.MaxBytes + 65536, int.MaxValue - 16), sessionCts.Token);
                _lastRx = Environment.TickCount64;
                switch ((FrameType)t)
                {
                    case FrameType.Ping: Enqueue(FrameType.Pong, body); break;
                    case FrameType.Clip:
                        Clip clip;
                        try { clip = Clip.Decode(body); } catch (Exception e) { Log.Warn("bad CLIP: " + e.Message); break; }
                        _d.Post(() =>
                        {
                            byte status = _d.Apply(clip);
                            var a = new byte[9];
                            BinaryPrimitives.WriteUInt64BigEndian(a, clip.Id);
                            a[8] = status;
                            Enqueue(FrameType.Ack, a);
                        });
                        break;
                    case FrameType.Ack when body.Length >= 9:
                        var id = BinaryPrimitives.ReadUInt64BigEndian(body);
                        string rtt;
                        lock (_sentAt) rtt = _sentAt.Remove(id, out var t0) ? $"{Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0.0} ms" : "?";
                        var what = body[8] switch { 0 => "applied", 1 => "already present", 2 => "skipped (newer copy on the host)", _ => "failed" };
                        Log.Info($"clip #{id} {what} on the host, send->ack {rtt}");
                        break;
                }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Info($"disconnected from {label}: " + (sessionCts.IsCancellationRequested ? "link check failed or stopped" : e.Message));
        }
        finally
        {
            _connected = false;
            _out.Writer.TryComplete();
            sessionCts.Cancel();
            _dropNow = null;
            _d.Post(() => _d.OnDisconnected(this));
            try { await Task.WhenAll(writer, pinger); } catch { }
        }
    }

    /// <summary>
    /// TLS with Moonlight's client certificate and the pinned host certificate, then the upgrade request.
    /// Returns the open channel or throws <see cref="RefusedException"/> with the host's answer.
    /// </summary>
    static async Task<(SslStream, FrameReader)> Open(TcpClient tcp, string host, int port, PairedHost paired, X509Certificate2 clientCert, string label, CancellationToken ct)
    {
        var ssl = new SslStream(tcp.GetStream(), false);
        try
        {
            var reader = new FrameReader(ssl);
            using var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
            c.CancelAfter(10_000);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "Sunshine",
                ClientCertificates = new X509CertificateCollection { clientCert },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCert,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Exactly the certificate Moonlight pinned while pairing, like Moonlight itself checks it.
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert != null && CryptographicOperations.FixedTimeEquals(cert.GetRawCertData(), paired.ServerCert),
            }, c.Token);
            var request = $"GET /actions/clipboard HTTP/1.1\r\nHost: {(host.Contains(':') ? "[" + host + "]" : host)}:{port}\r\n" +
                          $"Connection: Upgrade\r\nUpgrade: {UpgradeProtocol}\r\nUser-Agent: SunshineClipboard/{Program.Version}\r\n\r\n";
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(request), c.Token);
            var head = await reader.ReadHead(c.Token);
            var status = head.Split(' ', 3);
            int code = status.Length >= 2 && int.TryParse(status[1], out var n) ? n : 0;
            if (code != 101)
            {
                var body = await reader.ReadSome(c.Token);
                var why = body.Length > 0 && body.Length < 200 ? body.Trim() : "";
                throw code switch
                {
                    409 => new RefusedException($"{label}: waiting for the stream to start", 2000, code),
                    403 => new RefusedException($"{label}: clipboard sharing is turned off on the host", 30_000, code),
                    401 => new RefusedException($"{label}: the host does not accept this client as paired", 30_000, code),
                    // Sunshine answers a client it does not trust with 200 and an XML error.
                    200 when body.Contains("401") => new RefusedException($"{label}: the host does not accept this client as paired", 30_000, 401),
                    404 or 400 or 200 => new RefusedException($"{label}: the host has no clipboard support (needs a Sunshine build with clipboard sharing)", 60_000, code),
                    _ => new RefusedException($"{label}: refused with HTTP {code} {why}", 10_000, code),
                };
            }
            return (ssl, reader);
        }
        catch
        {
            ssl.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Diagnostic: open the channel to one address, exchange a PING, close. Touches no clipboard.
    /// </summary>
    public static async Task<Dictionary<string, object>> Probe(PairedHost paired, string host, int port, X509Certificate2 clientCert)
    {
        var r = new Dictionary<string, object> { ["host"] = paired.Name, ["address"] = $"{host}:{port}" };
        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient(host.Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork) { NoDelay = true };
        using var cts = new CancellationTokenSource(15_000);
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token);
            r["tcp_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            var (ssl, reader) = await Open(tcp, host, port, paired, clientCert, paired.Name, cts.Token);
            using var _ssl = ssl;
            r["tls"] = $"{ssl.SslProtocol} {ssl.NegotiatedCipherSuite}";
            r["result"] = "channel open (101)";
            r["open_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            var ping = Ping();
            var t0 = Stopwatch.GetTimestamp();
            await ssl.WriteAsync(Frame(FrameType.Ping, ping), cts.Token);
            while (true)
            {
                var (t, body) = await reader.ReadFrame(1 << 20, cts.Token);
                if (t == (byte)FrameType.Pong && body.AsSpan().SequenceEqual(ping)) break;
            }
            r["ping_ms"] = Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 2);
        }
        catch (RefusedException e) { r["result"] = $"HTTP {e.Code}: {e.Message}"; }
        catch (Exception e) { r["result"] = "error: " + (e is AggregateException a ? a.InnerException?.Message : e.Message); }
        return r;
    }

    public void SendClip(Clip c)
    {
        lock (_sentAt)
        {
            if (_sentAt.Count > 64) _sentAt.Clear();
            _sentAt[c.Id] = Stopwatch.GetTimestamp();
        }
        Enqueue(FrameType.Clip, c.Encode());
    }

    void Enqueue(FrameType t, byte[] body)
    {
        if (!_connected) return;
        _out?.Writer.TryWrite(Frame(t, body));
    }

    static byte[] Frame(FrameType t, byte[] body)
    {
        var f = new byte[5 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(f, (uint)(body.Length + 1));
        f[4] = (byte)t;
        body.CopyTo(f, 5);
        return f;
    }

    /// <summary>Reads the HTTP response head, then frames, from one buffered stream.</summary>
    sealed class FrameReader
    {
        readonly Stream _s;
        readonly byte[] _buf = new byte[16384];
        int _start, _end;

        public FrameReader(Stream s) => _s = s;

        async Task<bool> Fill(CancellationToken ct)
        {
            if (_start > 0 && _start == _end) { _start = _end = 0; }
            if (_end == _buf.Length)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start; _start = 0;
            }
            int n = await _s.ReadAsync(_buf.AsMemory(_end), ct);
            if (n == 0) return false;
            _end += n;
            return true;
        }

        public async Task<string> ReadHead(CancellationToken ct)
        {
            while (true)
            {
                if (TakeHead() is { } head) return head;
                if (_end - _start >= 8192) throw new InvalidDataException("response head too long");
                if (!await Fill(ct)) throw new EndOfStreamException("the host closed the connection");
            }
        }

        string TakeHead()
        {
            int i = _buf.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8);
            if (i < 0) return null;
            var head = Encoding.ASCII.GetString(_buf, _start, i);
            _start += i + 4;
            return head;
        }

        /// <summary>Whatever body bytes are already buffered or arrive next (for error messages).</summary>
        public async Task<string> ReadSome(CancellationToken ct)
        {
            try
            {
                if (_end == _start)
                {
                    using var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    c.CancelAfter(1000);
                    await Fill(c.Token);
                }
            }
            catch { }
            return Encoding.UTF8.GetString(_buf, _start, _end - _start);
        }

        async Task ReadExactly(Memory<byte> dst, CancellationToken ct)
        {
            int got = Math.Min(dst.Length, _end - _start);
            _buf.AsMemory(_start, got).CopyTo(dst);
            _start += got;
            if (got < dst.Length) await _s.ReadExactlyAsync(dst[got..], ct);
        }

        public async Task<(byte, byte[])> ReadFrame(int limit, CancellationToken ct)
        {
            var h = new byte[5];
            await ReadExactly(h, ct);
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(h);
            if (len < 1 || len > limit) throw new InvalidDataException($"frame of {len} bytes exceeds limit");
            var body = new byte[len - 1];
            if (body.Length > 0) await ReadExactly(body, ct);
            return (h[4], body);
        }
    }
}
