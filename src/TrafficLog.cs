using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace Hotspot;

/// <summary>
/// Receives the FortiGates' traffic log (which guest reached which address, and through which public address and port) as syslog
/// over TLS. Only devices with a certificate of the own CA may send (scripts/radsec-cert.sh, the same as for RadSec).
/// One file per day; finished days are compressed and sealed in a hash chain.
/// </summary>
public sealed class TrafficLog(Db db, HotspotOptions options, Stamps stamps, ILogger<TrafficLog> log) : BackgroundService
{
    private const string Pki = "/certs/radsec", Header = "bitis,cihaz,kullanici,mac,ic_ip,ic_port,hedef_ip,hedef_port,nat_ip,nat_port,protokol,sure_sn,giden_bayt,gelen_bayt\n";
    private const int MaxLine = 16 * 1024, MaxConnections = 200;
    private const long MinFree = 1L << 30; // The database shares the disk and must keep room.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
    // Ports of the guest networks (TRAFFIC_INTERFACES, comma separated). Empty: every port. An office behind the same device must not be recorded.
    private static readonly string[] Interfaces = (Environment.GetEnvironmentVariable("TRAFFIC_INTERFACES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    // Bounded: when the disk is slow, the senders have to wait and keep their queue.
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(20_000);
    private readonly ConcurrentDictionary<string, DateTime> _devices = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections);
    private volatile bool _full;

    public static string PathFor(DateOnly day) => $"/logs/trafik-{day:yyyy-MM-dd}.csv";
    public bool Ready => File.Exists(Pki + "/server.key");
    public bool Full => _full;
    public IEnumerable<string> Senders(int hours) => _devices.Where(d => d.Value > DateTime.UtcNow.AddHours(-hours)).Select(d => d.Key).Order();
    public DateTime? Latest => _devices.IsEmpty ? null : _devices.Values.Max();

    protected override Task ExecuteAsync(CancellationToken stop) => Task.WhenAll(Listen(stop), Write(stop), Daily(stop));

    // --- Receiving ---
    private async Task Listen(CancellationToken stop)
    {
        while (!Ready) await Task.Delay(TimeSpan.FromSeconds(20), stop);
        using var listener = new TcpListener(IPAddress.Any, 6514);
        listener.Start();
        log.LogInformation("Traffic log: listening for syslog over TLS.");
        while (!stop.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stop);
            if (_slots.Wait(0, stop)) _ = Serve(client, stop); else client.Dispose();
        }
    }

    private async Task Serve(TcpClient client, CancellationToken stop)
    {
        string? name = null;
        try
        {
            using var _ = client;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            await using var tls = new SslStream(client.GetStream());
            using var certificate = Load();
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck, // Checked by Trusted against the own list.
                    RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && Trusted(X509CertificateLoader.LoadCertificate(c.GetRawCertData())),
                }, limit.Token);
            }
            using var peer = X509CertificateLoader.LoadCertificate(tls.RemoteCertificate!.GetRawCertData());
            name = peer.GetNameInfo(X509NameType.SimpleName, false);
            await Read(tls, peer, name, stop);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or SocketException or InvalidDataException or CryptographicException)
        {
            if (!stop.IsCancellationRequested) log.LogInformation("Traffic log: connection of {Name} ended: {Reason}", name ?? "an unknown device", e.Message);
        }
        finally { _slots.Release(); }
    }

    /// <summary>Messages come with their length in front (RFC 6587, FortiOS) or end with a line feed.</summary>
    private async Task Read(SslStream tls, X509Certificate2 peer, string name, CancellationToken stop)
    {
        var buffer = new byte[64 * 1024];
        int have = 0; var check = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            var read = await tls.ReadAsync(buffer.AsMemory(have), stop);
            if (read == 0) return;
            have += read;
            if (DateTime.UtcNow > check)
            {
                if (!Trusted(peer)) throw new AuthenticationException("the certificate was revoked");
                check = DateTime.UtcNow.AddMinutes(1);
            }
            var at = 0;
            while (at < have && Next(buffer.AsSpan(at, have - at), out var start, out var length, out var used))
            {
                if (Row(name, Encoding.UTF8.GetString(buffer, at + start, length)) is { } row)
                {
                    _devices[name] = DateTime.UtcNow;
                    await _lines.Writer.WriteAsync(row, stop);
                }
                at += used;
            }
            buffer.AsSpan(at, have - at).CopyTo(buffer);
            have -= at;
            if (have == buffer.Length) throw new InvalidDataException("a message is too long");
        }
    }

    private static bool Next(ReadOnlySpan<byte> data, out int start, out int length, out int used)
    {
        start = length = used = 0;
        if (data[0] is >= (byte)'1' and <= (byte)'9')
        {
            var space = data.IndexOf((byte)' ');
            if (space < 0 && data.Length <= 6) return false;
            if (space is < 0 or > 6 || !int.TryParse(data[..space], NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > MaxLine) throw new InvalidDataException("not a syslog message");
            start = space + 1; used = start + length;
            return data.Length >= used;
        }
        length = data.IndexOf((byte)'\n');
        if (length > MaxLine) throw new InvalidDataException("a message is too long");
        used = length + 1;
        return length >= 0;
    }

    /// <summary>One line of the file, or null for anything that is not a guest's finished connection.</summary>
    public static string? Row(string device, string message)
    {
        if (!message.Contains("type=\"traffic\"") || !message.Contains("subtype=\"forward\"")) return null;
        var f = GatewayEvents.Parse(message);
        string Get(string key) => f.GetValueOrDefault(key, "");
        if (Interfaces.Length > 0 && !Interfaces.Contains(Get("srcintf"))) return null;
        // "start" comes while the connection is still open; its end follows as a line of its own.
        if (Get("action") is "deny" or "start" || !IPAddress.TryParse(Get("srcip"), out var source) || !IPAddress.TryParse(Get("dstip"), out var target)) return null;
        var end = DateTimeOffset.UtcNow;
        // Nanoseconds since FortiOS 6.2. A device with a wrong clock does not get to move its records.
        if (long.TryParse(Get("eventtime"), out var ns) && DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ns / 1_000_000, 0, 9_999_999_999_999)) is var t && Math.Abs((t - end).TotalHours) < 24) end = t;
        string Number(string key) => ulong.TryParse(Get(key), out var n) ? n.ToString(CultureInfo.InvariantCulture) : "";
        return string.Join(',', TimeZoneInfo.ConvertTime(end, Zone).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture), DailyLogs.Field(device), DailyLogs.Field(Get("user")),
            Portal.Mac(Get("srcmac")) ?? "", source, Number("srcport"), target, Number("dstport"), IPAddress.TryParse(Get("transip"), out var nat) ? nat : "", Number("transport"), Number("proto"),
            Number("duration"), Number("sentbyte"), Number("rcvdbyte")) + "\n";
    }

    private static X509Certificate2 Load()
    {
        using var c = X509Certificate2.CreateFromPemFile(Pki + "/server.crt", Pki + "/server.key");
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
    }

    private static bool Trusted(X509Certificate2 c)
    {
        var pem = File.ReadAllText(Pki + "/ca-and-crl.pem");
        using var ca = X509Certificate2.CreateFromPem(pem);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2")); // Client; the server's own certificate does not count.
        if (!chain.Build(c)) return false;
        var list = CertificateRevocationListBuilder.LoadPem(pem[pem.IndexOf("-----BEGIN X509 CRL", StringComparison.Ordinal)..], out _);
        return !list.RemoveEntry(c.SerialNumberBytes.Span); // True means that it was on the list.
    }

    // --- Writing ---
    private static DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);

    private async Task Write(CancellationToken stop)
    {
        FileStream? file = null; DateOnly day = default;
        try
        {
            while (await _lines.Reader.WaitToReadAsync(stop))
            {
                try
                {
                    var text = new StringBuilder();
                    while (text.Length < 256 * 1024 && _lines.Reader.TryRead(out var line)) text.Append(line);
                    _full = new DriveInfo("/logs").AvailableFreeSpace < MinFree;
                    if (_full) { log.LogError("Traffic log: less than 1 GB free on the disk, records are being LOST."); await Task.Delay(1000, stop); continue; }
                    if (file is null || day != Today())
                    {
                        if (file is not null) await file.DisposeAsync();
                        day = Today();
                        file = new FileStream(PathFor(day), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        if (file.Length == 0) await file.WriteAsync(Encoding.UTF8.GetBytes(Header), stop);
                    }
                    await file.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()), CancellationToken.None);
                    await file.FlushAsync(CancellationToken.None);
                }
                catch (IOException e) { log.LogError(e, "Traffic log: could not write; records were lost."); if (file is not null) await file.DisposeAsync(); file = null; }
                await Task.Delay(200, stop); // Gathers lines into fewer writes.
            }
        }
        finally { if (file is not null) await file.DisposeAsync(); }
    }

    // --- Sealing ---
    private async Task Daily(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try { await Seal(stop); await stamps.Run(stop); Clean(); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Traffic log job failed; it runs again in ten minutes."); }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task Seal(CancellationToken stop)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(-10), Zone).DateTime);
        foreach (var path in Directory.GetFiles("/logs", "trafik-*.csv").Order())
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path)[7..], "yyyy-MM-dd", out var day) || day >= today) continue;
            var key = day.ToString("yyyy-MM-dd");
            if (await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM traffic_seals WHERE day = @d::date)", ("d", key))) { File.Delete(path); continue; } // Was sealed, but not yet removed.
            var previous = await db.Scalar<string>("SELECT sha256 FROM traffic_seals ORDER BY day DESC LIMIT 1") ?? new string('0', 64);
            long rows = -1; // Without the header.
            await using (var source = File.OpenRead(path))
            await using (var target = File.Create(path + ".gz.tmp"))
            await using (var zip = new GZipStream(target, CompressionLevel.Optimal))
            {
                var buffer = new byte[128 * 1024]; int n;
                while ((n = await source.ReadAsync(buffer, stop)) > 0) { rows += buffer.AsSpan(0, n).Count((byte)'\n'); await zip.WriteAsync(buffer.AsMemory(0, n), stop); }
            }
            File.Move(path + ".gz.tmp", path + ".gz", overwrite: true);
            string hash; await using (var packed = File.OpenRead(path + ".gz")) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(packed, stop));
            var seal = $"onceki_sha256={previous}\ndosya={Path.GetFileName(path)}.gz\ndosya_sha256={hash}\nsatir={rows}\n";
            await File.WriteAllTextAsync($"/logs/trafik-{key}.muhur.txt", seal, stop);
            await db.Exec("INSERT INTO traffic_seals (day, row_count, prev_sha256, file_sha256, sha256) VALUES (@d::date, @r, @p, @f, @s)",
                ("d", key), ("r", rows), ("p", previous), ("f", hash), ("s", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seal)))));
            File.Delete(path);
            log.LogInformation("Traffic log: sealed {Day}, {Rows} rows.", key, rows);
        }
    }

    private void Clean()
    {
        var oldest = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-options.RetentionDays - 1);
        foreach (var file in Directory.GetFiles("/logs", "trafik-*"))
            if (DateOnly.TryParseExact(Path.GetFileName(file).Substring(7, 10), "yyyy-MM-dd", out var day) && day < oldest) File.Delete(file);
    }

    // --- Looking up ---
    private readonly SemaphoreSlim _search = new(1); // Reading a whole day takes a while on a small server: one at a time.
    public async Task<(List<string[]> Rows, bool More)?> Find(DateOnly day, string text, CancellationToken ct)
    {
        var path = PathFor(day); var packed = File.Exists(path + ".gz") && !File.Exists(path);
        if (!packed && !File.Exists(path)) return null;
        await _search.WaitAsync(ct);
        try
        {
            await using var file = new FileStream(packed ? path + ".gz" : path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using Stream content = packed ? new GZipStream(file, CompressionMode.Decompress) : file;
            using var reader = new StreamReader(content);
            await reader.ReadLineAsync(ct);
            var found = new List<string[]>();
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                if (found.Count == 500) return (found, true);
                found.Add(line.Split(','));
            }
            return (found, false);
        }
        finally { _search.Release(); }
    }

    public static void Map(RouteGroupBuilder office)
    {
        office.MapGet("/traffic", async (DateOnly day, string? q, TrafficLog traffic, CancellationToken ct) =>
        {
            var text = (q ?? "").Trim();
            if (text.Length is < 3 or > 60 || text.Contains(',')) return Results.BadRequest(new { error = "Aramak için IP, MAC, telefon veya kullanıcı adından en az 3 karakter yazın." });
            if (text[0] == '0' && Otp.NormalizePhone(text) is { } phone) text = phone;
            return await traffic.Find(day, text, ct) is { } r ? Results.Ok(new { rows = r.Rows, more = r.More }) : Results.Ok(new { rows = Array.Empty<string[]>(), more = false });
        });
        office.MapGet("/traffic/days", async (Db db) => (await db.Rows("SELECT day, row_count AS rows, sha256 FROM traffic_seals ORDER BY day DESC LIMIT 1000"))
            .Select(r => new { day = r["day"], rows = r["rows"], sha256 = r["sha256"], stamped = File.Exists($"/logs/trafik-{r["day"]:yyyy-MM-dd}.muhur.txt.tsr") }));
        office.MapGet("/traffic/{day}/{part}", (DateOnly day, string part) =>
        {
            var path = part switch { "dosya" => PathFor(day) + ".gz", "muhur" => $"/logs/trafik-{day:yyyy-MM-dd}.muhur.txt", "damga" => $"/logs/trafik-{day:yyyy-MM-dd}.muhur.txt.tsr", _ => "" };
            return File.Exists(path) ? Results.File(path, "application/octet-stream", Path.GetFileName(path)) : Results.NotFound();
        });
    }
}
