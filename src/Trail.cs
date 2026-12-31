using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Hotspot;

/// <summary>One step of a guest on the way to the internet. Ok is false where the guest got stuck.</summary>
public sealed record Step(DateTime At, bool Ok, string? Site, string? Mac, string Text);

/// <summary>
/// The latest steps, for the panel's status page. In memory only: anyone on the internet can cause entries, so they must not
/// fill the disk. Refused requests have their own short list and cannot push out the steps of real guests.
/// </summary>
public sealed class Trail
{
    private readonly Queue<Step> _guests = new(), _refused = new();
    private readonly Dictionary<string, DateTime> _visits = [], _events = [];
    private readonly Lock _lock = new();

    public void Add(Visit visit, bool ok, string text) => Put(_guests, 300, new(DateTime.UtcNow, ok, visit.Site, Portal.Mac(visit.Mac), text));
    public void Refuse(string text) => Put(_refused, 30, new(DateTime.UtcNow, false, null, null, text.Length > 200 ? text[..200] : text));
    public void Opened(Visit visit)
    {
        Add(visit, true, "Giriş sayfası açıldı");
        lock (_lock) _visits[visit.Site!] = DateTime.UtcNow;
    }
    /// <summary>An event message of a FortiGate; host is a configured gateway.</summary>
    public void Event(string host, string? site, string? text)
    {
        lock (_lock) _events[host] = DateTime.UtcNow;
        if (text is not null) Put(_guests, 300, new(DateTime.UtcNow, true, site, null, text));
    }

    public List<Step> Steps() { lock (_lock) return [.. _guests, .. _refused]; }
    public DateTime? LastVisit(string site) { lock (_lock) return _visits.TryGetValue(site, out var at) ? at : null; }
    public DateTime? LastEvent(string host) { lock (_lock) return _events.TryGetValue(host, out var at) ? at : null; }

    private void Put(Queue<Step> queue, int max, Step step)
    {
        lock (_lock) { queue.Enqueue(step); if (queue.Count > max) queue.Dequeue(); }
    }
}

/// <summary>What the panel's status page shows: checks, gateways and the steps of the last day.</summary>
public sealed class Status(Db db, HotspotOptions options, Trail trail, Sms sms, TrafficLog traffic, Stamps stamps, Texts texts, GuestDisconnect disconnect, Entry entry)
{
    private const string PortalCertificate = "/certs/portal/tls.crt";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    // The portal's name exists only in the guests' network: ask our own guest port under that name, with the usual check of the certificate.
    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.Zero, // A renewed certificate has to be seen.
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(IPAddress.Loopback, Ports.Guest, ct); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        },
    }) { Timeout = TimeSpan.FromSeconds(6) };

    private sealed record Check(string Name, bool Ok, string Text);

    /// <param name="Tab">The panel's page on which the step is done.</param>
    private sealed record Stage(string Name, bool Ok, string Tab, string Text);

    public async Task<object> Read()
    {
        Check[] checks = [LocalPortal() is { } own ? await GuestPortal(own) : await PublicPortal(), await SmsState(), .. await LocalChecks(), .. LoginCertificate(), TrafficState(), StampState(), DisconnectState(), .. await Backups()];
        var steps = await Steps();
        var seen = await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM radacct)");
        Stage[] setup = [
            new(checks[0].Name, checks[0].Ok, "status", checks[0].Text),
            new("Ağ geçidi misafiri portala gönderiyor", seen || options.Gateways.Any(g => trail.LastVisit(g.Name) is not null), "status", "Misafir WiFi ağına bir telefon bağlayın."),
            new("İlk misafir bağlandı", seen, "sessions", "Telefonla deneyin."),
            new("SMS sağlayıcısı", checks[1].Ok, "sms", "Sağlayıcıyı seçip hesabı yazın."),
            new("Giriş ekranı", await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM settings WHERE key = 'brand')"), "brand", "Ad, renk ve logoyu ayarlayın."),
            new("Koşullar ve KVKK metni", (await texts.Get()).Tr != "", "texts", "Şu an taslak metin gösteriliyor; onaylı metninizi yazın."),
            new("Trafik kaydı", TrafficState().Ok, "traffic", "Bağlanılan adresler henüz kaydedilmiyor."),
            new("Zaman damgası", StampState().Ok, "status", "Günlük dosyalara dışarıdan damga alınmıyor."),
            new(Copy, checks.First(c => c.Name == Copy).Ok, "status", "Yedekler ve 5651 kayıtları yalnızca bu sunucuda; disk bozulursa hepsi gider."),
            new("Oturum kapatma", disconnect.Ready, "status", "FortiGate'te RADIUS ile giriş veya sınırlı bir API hesabı gerekiyor.")];
        return new { setup, checks, gateways = await Gateways(), steps };
    }

    private const string Copy = "Yedeğin ikinci kopyası";

    /// <summary>What deploy/backup.sh reports: the newest dump, and the copy on another disk.</summary>
    private async Task<Check[]> Backups()
    {
        var rows = (await db.Rows("SELECT key, convert_from(value, 'UTF8') AS text, extract(epoch FROM now() - updated_at)::float8 / 3600 AS hours FROM settings WHERE key IN ('backup', 'backup_copy', 'backup_problem')"))
            .ToDictionary(r => (string)r["key"]!, r => (Text: (string)r["text"]!, Hours: (double)r["hours"]!));
        static string Ago(double hours) => hours < 1 ? "1 saatten kısa süre önce" : hours < 48 ? $"{(int)hours} saat önce" : $"{(int)(hours / 24)} gün önce";
        var dump = rows.TryGetValue("backup", out var b) ? new Check("Yedek", b.Hours < 26, "Son yedek " + Ago(b.Hours)) : new("Yedek", false, "Henüz yedek alınmadı.");
        var last = rows.TryGetValue("backup_copy", out var c) ? "Son kopya " + Ago(c.Hours) : null;
        return [dump, rows.TryGetValue("backup_problem", out var p) ? new(Copy, false, p.Text.Trim() + (last is null ? "" : $" {last}."))
            : last is null ? new(Copy, false, "Kurulmadı. NAS veya USB diski sunucuya bağlayıp scripts/backup-copy.sh çalıştırın.") : new(Copy, c.Hours < 3, last)];
    }

    private Check DisconnectState() => new("Oturum kapatma", disconnect.Ready, disconnect.Ready ? "Panel FortiGate'teki misafir oturumlarını kapatabiliyor" : "Kurulmadı. Panelden oturum kapatılamaz, FortiGate'te cihaz (MAC) engeli çalışmaz.");

    /// <summary>The certificate of the portal in the local network, or null when guests come through the tunnel (docs/on-premise.md).</summary>
    private X509Certificate2? LocalPortal()
    {
        if (!File.Exists(PortalCertificate)) return null;
        var c = X509Certificate2.CreateFromPem(File.ReadAllText(PortalCertificate));
        if (c.MatchesHostname(new Uri(options.PublicUrl).Host)) return c;
        c.Dispose();
        return null;
    }

    private async Task<Check> GuestPortal(X509Certificate2 certificate)
    {
        const string name = "Portal yerel ağda açılıyor";
        using var _ = certificate;
        var until = certificate.NotAfter.ToUniversalTime();
        try
        {
            using var answer = await Local.GetAsync(options.PublicUrl + "/health");
            if (!answer.IsSuccessStatusCode) return new(name, false, $"{options.PublicUrl} {(int)answer.StatusCode} yanıtı verdi. Veritabanını kontrol edin.");
        }
        catch (HttpRequestException e) when (e.InnerException is AuthenticationException) { return new(name, false, $"{options.PublicUrl} sertifikası geçerli değil ({until:dd.MM.yyyy}); telefonlar uyarı gösterir."); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return new(name, false, $"{options.PublicUrl} yanıt vermiyor. Uygulamayı yeniden başlatın."); }
        return until < DateTime.UtcNow.AddDays(14) ? new(name, false, $"Sertifika {until:dd.MM.yyyy} tarihinde bitiyor ve yenilenmedi; yenileme için sunucunun internete çıkması gerekir.")
            : new(name, true, $"{options.PublicUrl}, sertifika {until:dd.MM.yyyy} tarihine kadar geçerli");
    }

    private async Task<Check[]> LocalChecks()
    {
        var checks = new List<Check>();
        if (LocalPortal() is { } own)
        {
            own.Dispose();
            checks.Add(await entry.Plain() ? new("Giriş şifrelemesi", false, "Portal HTTP'de: misafirin parolası ve SMS kodu aynı WiFi'dakiler tarafından okunabilir. Hotspot ayarları sayfasından HTTPS'e alın.")
                : new("Giriş şifrelemesi", true, "Misafirler HTTPS ile giriş yapıyor"));
        }
        if (await disconnect.Answers() is { } answers) checks.Add(new("FortiGate bağlantısı", answers,
            answers ? "FortiGate sunucuya yanıt veriyor" : "FortiGate yanıt vermiyor. Kablosunu, elektriğini ve RADIUS sunucusu ayarını kontrol edin; misafirler giriş yapamıyor olabilir."));
        return [.. checks];
    }

    private async Task<Check> PublicPortal()
    {
        const string name = "Portal internetten açılıyor";
        try
        {
            using var answer = await Http.GetAsync(options.PublicUrl + "/health");
            return new(name, answer.IsSuccessStatusCode, answer.IsSuccessStatusCode ? options.PublicUrl : $"{options.PublicUrl} {(int)answer.StatusCode} yanıtı verdi. Cloudflare tünelini kontrol edin.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return new(name, false, $"{options.PublicUrl} yanıt vermiyor. Cloudflare tünelini ve sunucunun internetini kontrol edin."); }
    }

    private async Task<Check> SmsState() => await sms.Config() is { } c
        ? new("SMS", true, $"Sağlayıcı: {c.Provider}") : new("SMS", false, "Test modunda. Misafirler yalnızca kullanıcı adı veya bilet ile girebilir.");

    private Check TrafficState()
    {
        const string name = "Trafik kaydı";
        if (traffic.Full) return new(name, false, "Diskte 1 GB'tan az yer kaldı, kayıtlar YAZILMIYOR.");
        if (!traffic.Ready) return new(name, false, "Kurulmadı. FortiGate'in trafik kaydı gelmiyor; bağlanılan adresler kaydedilmiyor.");
        return traffic.Latest is not { } last ? new(name, false, "Sunucu dinliyor, ama yeniden başladığından beri kayıt gönderen cihaz yok.")
            : new(name, last > DateTime.UtcNow.AddHours(-24), "Son 24 saatte gönderenler: " + string.Join(", ", traffic.Senders(24)));
    }

    private Check StampState() => new("Zaman damgası", stamps.Active && stamps.Problem is null,
        !stamps.Active ? "Kurulmadı. Günlük dosyalar yalnızca özet zinciriyle korunuyor." : stamps.Problem is { } p ? "Damga alınamadı: " + p : "Kapatılan günlere damga alınıyor");

    /// <summary>The test gateway's certificate; other gateways keep theirs to themselves.</summary>
    private Check[] LoginCertificate()
    {
        const string path = "/certs/gateway/tls.crt", name = "Test ağ geçidinin sertifikası";
        if (!File.Exists(path)) return [];
        using var c = X509Certificate2.CreateFromPem(File.ReadAllText(path));
        if (!options.Gateways.Any(g => c.MatchesHostname(g.Host))) return [];
        var until = c.NotAfter.ToUniversalTime();
        return [c.Subject == c.Issuer ? new(name, false, "Geçici sertifika: telefonlar güvenlik uyarısı gösterir, giriş penceresi açılmayabilir.")
            : until < DateTime.UtcNow.AddDays(14) ? new(name, false, $"{until:dd.MM.yyyy} tarihinde bitiyor. Yenileyin.") : new(name, true, $"{until:dd.MM.yyyy} tarihine kadar geçerli")];
    }

    private async Task<object> Gateways()
    {
        var last = (await db.Rows("""
            SELECT g.site, max(a.acctstarttime) AS login FROM radacct a JOIN access_grants g ON g.username = a.username
            WHERE a.acctstarttime > now() - interval '30 days' AND g.site IS NOT NULL GROUP BY g.site
            """)).ToDictionary(r => (string)r["site"]!, r => r["login"]);
        return options.Gateways.Select(g => new { name = g.Name, kind = g.Kind, address = g.Origin, visit = trail.LastVisit(g.Name), login = last.GetValueOrDefault(g.Name), notice = trail.LastEvent(g.Host) });
    }

    private async Task<IEnumerable<Step>> Steps()
    {
        // The RADIUS server writes to the database itself. SAML and WatchGuard sessions are opened by the portal, which has its own step for that.
        var rows = await db.Rows("""
            (SELECT p.authdate AS at, p.reply = 'Access-Accept' AS ok, g.site, coalesce(p.callingstationid, g.client_mac) AS mac,
                    CASE WHEN p.reply = 'Access-Accept' THEN 'RADIUS onayladı' ELSE 'RADIUS reddetti' END AS text
             FROM radpostauth p LEFT JOIN access_grants g ON g.username = p.username WHERE p.authdate > now() - interval '1 day' ORDER BY p.authdate DESC LIMIT 100)
            UNION ALL
            (SELECT a.acctstarttime, true, g.site, a.callingstationid, 'İnternet açıldı' FROM radacct a LEFT JOIN access_grants g ON g.username = a.username
             WHERE a.acctstarttime > now() - interval '1 day' AND coalesce(a.nasporttype, '') NOT IN ('SAML', 'WatchGuard') ORDER BY a.acctstarttime DESC LIMIT 100)
            UNION ALL
            (SELECT a.acctstoptime, true, g.site, a.callingstationid, 'Oturum bitti' || coalesce(' (' || nullif(a.acctterminatecause, '') || ')', '')
             FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE a.acctstoptime > now() - interval '1 day' ORDER BY a.acctstoptime DESC LIMIT 100)
            """);
        return rows.Select(r => new Step((DateTime)r["at"]!, (bool)r["ok"]!, (string?)r["site"], Portal.Mac((string?)r["mac"]), (string)r["text"]!))
            .Concat(trail.Steps()).OrderByDescending(s => s.At).Take(150);
    }
}
