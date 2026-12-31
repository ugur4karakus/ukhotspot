using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hotspot;

/// <summary>
/// Ends guest sessions on the FortiGate: for this panel, and for the portal on Cloudflare Workers, which cannot reach a FortiGate itself.
/// Guests who logged in over RADIUS are ended with a RADIUS Disconnect-Request (RFC 5176) to RADIUS_DISCONNECT; that needs no account on the FortiGate.
/// secrets/fortigate_api, for SAML guests: {"url": "https://ADDRESS", "token": API key, "sha256": fingerprint of the FortiGate's certificate}. Empty: off.
/// </summary>
public sealed class GuestDisconnect
{
    private sealed record Device(string Url, string Token, string Sha256);
    private sealed record Request(string[]? Users, bool All);
    public sealed record Choice(string[]? Usernames, bool All = false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient? _http;
    private readonly (string Host, int Port)? _radius;
    private readonly byte[] _secret = Encoding.UTF8.GetBytes(HotspotOptions.Secret("radius_secret"));

    public GuestDisconnect()
    {
        if (Environment.GetEnvironmentVariable("RADIUS_DISCONNECT") is { Length: > 0 } address && _secret.Length > 0)
        {
            var parts = address.Split(':');
            _radius = (parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 3799);
        }
        var text = HotspotOptions.Secret("fortigate_api");
        if (text == "" || JsonSerializer.Deserialize<Device>(text, Json) is not { } device) return;
        // The FortiGate has a certificate of its own making: exactly this one is accepted.
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && c.GetCertHashString(HashAlgorithmName.SHA256).Equals(device.Sha256, StringComparison.OrdinalIgnoreCase);
        _http = new HttpClient(handler) { BaseAddress = new Uri(device.Url), Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", device.Token);
    }

    public bool Ready => _http is not null || _radius is not null;
    /// <summary>SQL: can this session (radacct a, access_grants g) be ended from here?</summary>
    public string Closable => $"""
        coalesce(CASE WHEN a.nasporttype = 'SAML' THEN {(_http is null ? "false" : "true")} ELSE {(_radius is null ? "false" : "true")} AND g.gateway LIKE '%/fgtauth' END, false)
        """;

    private async Task<bool> Radius(string user, string? ip)
    {
        List<(byte, byte[])> attributes = [(1, Encoding.UTF8.GetBytes(user)), (55, Hotspot.Radius.UInt((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()))];
        if (System.Net.IPAddress.TryParse(ip, out var address)) attributes.Insert(1, (8, address.GetAddressBytes()));
        var packet = Hotspot.Radius.Packet(40, new byte[16], attributes);
        var authenticator = MD5.HashData([.. packet, .. _secret]);
        authenticator.CopyTo(packet, 4);
        try { return (await Hotspot.Radius.Exchange(_radius!.Value.Port, packet, _secret, authenticator, _radius.Value.Host))[0] == 41; }
        catch (Exception e) when (e is OperationCanceledException or SocketException) { throw new HttpRequestException("No answer to the RADIUS Disconnect-Request", e); }
    }
    /// <summary>Does the FortiGate answer? Asked for a guest who does not exist, so nothing is ended. Null: no RADIUS way to it.</summary>
    public async Task<bool?> Answers()
    {
        if (_radius is null) return null;
        try { await Radius("durum-kontrol", null); return true; }
        catch (HttpRequestException) { return false; }
    }
    public static bool Unreachable(Exception e) => e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException;

    /// <summary>Ends the sessions of these users, or of every guest with null. Open: those the FortiGate still has afterwards.</summary>
    private async Task<(string[] Dropped, string[] Open)> Drop(string[]? users, CancellationToken ct)
    {
        var dropped = new List<string>();
        foreach (var (name, id, ip) in await Guests(_http!, ct))
        {
            if (users is not null && !users.Contains(name)) continue;
            var one = new { user_type = "firewall", id, ip, ip_version = "ip4", method = "firewall" };
            using var answer = await _http!.PostAsJsonAsync("/api/v2/monitor/user/firewall/deauth", new { one.user_type, one.id, one.ip, one.ip_version, one.method, users = new[] { one } }, ct);
            answer.EnsureSuccessStatusCode();
            dropped.Add(name);
        }
        // Read again: the panel must not call a session closed that is still open.
        string[] open = dropped.Count == 0 ? [] : [.. (await Guests(_http!, ct)).Select(g => g.Name).Where(dropped.Contains)];
        return ([.. dropped.Except(open)], open);
    }

    /// <summary>Ends these sessions on the FortiGate and in the records. Returns how many could not be ended.</summary>
    public async Task<int> Close(Db db, string[] users, CancellationToken ct, string cause = "Panel")
    {
        var rows = await db.Rows("""
            SELECT username, coalesce(nasporttype = 'SAML', false) AS saml, host(framedipaddress) AS ip,
                   coalesce(acctupdatetime, acctstarttime) < now() - interval '30 minutes' AS silent
            FROM radacct WHERE username = ANY(@users) AND acctstoptime IS NULL
            """, ("users", users));
        var open = new List<string>();
        string[] saml = [.. rows.Where(r => (bool)r["saml"]!).Select(r => (string)r["username"]!)];
        if (saml.Length > 0) open.AddRange(_http is null ? saml : (await Drop(saml, ct)).Open);
        foreach (var r in rows.Where(r => !(bool)r["saml"]!))
        {
            var user = (string)r["username"]!;
            // Refused, and no report for three intervals: the gateway has lost the session (restart, power cut). Only the record is still open.
            if (_radius is null || !await Radius(user, r["ip"] as string) && !(bool)r["silent"]!) { open.Add(user); continue; }
            // At once: with many guests a later one can fail.
            await Ended(db, [user], cause);
        }
        await Ended(db, [.. saml.Except(open)], cause);
        return open.Count;
    }

    private static Task Ended(Db db, string[] users, string cause) => db.Exec("""
        UPDATE radacct SET acctstoptime = now(), acctsessiontime = extract(epoch FROM now() - acctstarttime)::bigint, acctterminatecause = @cause
        WHERE username = ANY(@users) AND acctstoptime IS NULL
        """, ("users", users), ("cause", cause));

    /// <summary>The panel's buttons: the named sessions, or every open one of the caller's branches.</summary>
    public static void Map(RouteGroupBuilder branch) => branch.MapPost("/sessions/disconnect", async (Choice choice, HttpContext http, Db db, GuestDisconnect disconnect, ILogger<GuestDisconnect> log) =>
    {
        if (!disconnect.Ready) return Results.BadRequest(new { error = "Oturum kapatma kurulmadı." });
        if (choice.Usernames is not { Length: > 0 and <= 200 } && !choice.All) return Results.BadRequest(new { error = "Oturum seçilmedi." });
        var users = (await db.Rows($"""
            SELECT a.username FROM radacct a LEFT JOIN access_grants g ON g.username = a.username
            WHERE {disconnect.Closable} AND a.acctstoptime IS NULL AND {Admin.Mine} AND (@names::text[] IS NULL OR a.username = ANY(@names::text[])) LIMIT 2000
            """, ("sites", Staff.Sites(http)), ("names", choice.All ? null : choice.Usernames))).Select(r => (string)r["username"]!).ToArray();
        if (users.Length == 0) return Results.BadRequest(new { error = "Kapatılacak açık oturum yok." });
        try
        {
            var open = await disconnect.Close(db, users, http.RequestAborted);
            return open == 0 ? Results.Ok(new { closed = users.Length }) : Results.BadRequest(new { error = $"{open} oturum kapatılamadı." });
        }
        catch (Exception e) when (Unreachable(e))
        {
            log.LogWarning("Disconnect: {Error}", e.Message);
            return Results.BadRequest(new { error = "FortiGate'e ulaşılamadı, oturumlar açık kaldı." });
        }
    });

    /// <summary>The same for the portal on Cloudflare Workers.</summary>
    public static void MapRelay(WebApplication app)
    {
        var key = HotspotOptions.Secret("sms_relay_key");
        if (key.Length < 32 || app.Services.GetRequiredService<GuestDisconnect>()._http is null) return;
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        app.MapPost("/relay/disconnect", async (HttpContext context, GuestDisconnect disconnect, ILogger<GuestDisconnect> log) =>
        {
            if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers["X-Relay-Key"].ToString())))) return Results.NotFound();
            Request? r;
            try { r = await context.Request.ReadFromJsonAsync<Request>(context.RequestAborted); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return Results.BadRequest(); }
            if (r is null || !r.All && r.Users is not { Length: > 0 and <= 500 }) return Results.BadRequest();
            try
            {
                var (dropped, open) = await disconnect.Drop(r.All ? null : r.Users, context.RequestAborted);
                context.Response.Headers["X-Relay"] = "fortigate";
                return Results.Json(new { dropped, open });
            }
            catch (Exception e) when (Unreachable(e))
            {
                log.LogWarning("Disconnect: {Error}", e.Message);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });
    }

    // Only logins of the guest network; other firewall users (VPN, office) are never touched.
    private static async Task<List<(string Name, long Id, string Ip)>> Guests(HttpClient http, CancellationToken ct)
    {
        using var list = JsonDocument.Parse(await http.GetStringAsync("/api/v2/monitor/user/firewall", ct));
        return [.. list.RootElement.GetProperty("results").EnumerateArray()
            .Where(u => u.TryGetProperty("usergroup", out var groups) && groups.ValueKind == JsonValueKind.Array && groups.EnumerateArray().Any(g => g.GetProperty("name").GetString()!.StartsWith("misafir-", StringComparison.Ordinal)))
            .Select(u => (u.GetProperty("username").GetString()!, u.TryGetProperty("id", out var id) ? id.GetInt64() : 0, u.GetProperty("ipaddr").GetString()!))];
    }
}

/// <summary>Ends sessions whose daily quota is used up. A FortiGate has no quota of its own and reports the traffic every ten minutes, so a guest can go over by that much.</summary>
public sealed class QuotaGuard(Db db, GuestDisconnect disconnect, ILogger<QuotaGuard> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!disconnect.Ready) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stop))
            try
            {
                var users = (await db.Rows($"""
                    SELECT a.username FROM radacct a JOIN access_grants g ON g.username = a.username
                    WHERE a.nasporttype IS DISTINCT FROM 'SAML' AND {disconnect.Closable} AND a.acctstoptime IS NULL AND a.acctupdatetime > now() - interval '30 minutes'
                      AND coalesce(a.acctinputoctets, 0) + coalesce(a.acctoutputoctets, 0) >= g.quota_bytes LIMIT 200
                    """)).Select(r => (string)r["username"]!).ToArray();
                if (users.Length > 0 && await disconnect.Close(db, users, stop, "Quota") is > 0 and var open) log.LogWarning("{Open} sessions over their quota could not be ended", open);
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning("Quota check failed: {Error}", e.Message); }
    }
}
