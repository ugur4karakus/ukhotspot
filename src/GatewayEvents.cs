using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hotspot;

/// <summary>
/// Receives FortiOS event logs (automation stitch, webhook action, body %%log%%):
/// 43039 authentication logon, 43040 authentication logout, 26001 DHCP ack.
/// </summary>
public static partial class GatewayEvents
{
    public static void Map(WebApplication app)
    {
        var secret = SHA256.HashData(Encoding.UTF8.GetBytes(HotspotOptions.Secret("webhook_secret")));
        app.MapPost("/gateway/event", async (HttpContext http, Db db, HotspotOptions options, Trail trail, GuestDisconnect disconnect, ILogger<GuestDisconnect> warn) =>
        {
            if (!CryptographicOperations.FixedTimeEquals(secret, SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers["X-Hotspot-Key"].ToString()))))
            {
                trail.Refuse("Olay bildirimi reddedildi: X-Hotspot-Key anahtarı yanlış.");
                return Results.Unauthorized();
            }
            var name = http.Request.Headers["X-Hotspot-Gateway"].ToString();
            if (options.Gateways.FirstOrDefault(g => g.Host.Equals(name, StringComparison.OrdinalIgnoreCase))?.Host is not { } gateway)
            {
                trail.Refuse($"Olay bildirimi reddedildi: {name} adlı ağ geçidi GATEWAY_ORIGINS ayarında yok.");
                return Results.BadRequest();
            }
            using var reader = new StreamReader(http.Request.Body);
            var log = Parse(await reader.ReadToEndAsync(http.RequestAborted));
            string? Get(string key) => log.TryGetValue(key, out var value) && value != "" ? value : null;
            string? Ip(string key) => IPAddress.TryParse(Get(key), out var ip) ? ip.ToString() : null;

            var kind = Get("logid") is { Length: >= 5 } number ? number[^5..] : "";
            trail.Event(gateway, options.Gateways.First(g => g.Host == gateway).Name, kind switch { "43039" => $"FortiGate oturumu açtı ({Ip("srcip")})", "43040" => $"FortiGate oturumu kapattı ({Ip("srcip")})", _ => null });
            switch (kind)
            {
                case "26001" when Ip("ip") is { } ip && Get("mac") is { Length: <= 32 } mac:
                    var host = Get("hostname");
                    await db.Exec("""
                        INSERT INTO dhcp_leases (gateway, ip, mac, hostname) VALUES (@gateway, @ip::inet, @mac, @host)
                        ON CONFLICT (gateway, ip) DO UPDATE SET mac = excluded.mac, hostname = excluded.hostname, seen_at = now()
                        """, ("ip", ip), ("mac", mac.ToLowerInvariant()), ("host", host?.Length > 100 ? host[..100] : host), ("gateway", gateway));
                    break;
                case "43039" when Ip("srcip") is { } ip:
                    await db.Exec("""
                        UPDATE radacct SET framedipaddress = @ip::inet, acctupdatetime = now(), callingstationid = coalesce((SELECT mac FROM dhcp_leases WHERE gateway = @gateway AND ip = @ip::inet), callingstationid)
                        WHERE acctuniqueid = @user AND nasporttype = 'SAML' AND acctstoptime IS NULL
                        """, ("ip", ip), ("gateway", gateway), ("user", Get("user")));
                    // The device's address is only known now.
                    if (disconnect.Ready && Get("user") is { } user && await db.Scalar<bool>("""
                            SELECT EXISTS (SELECT 1 FROM radacct a JOIN blocked_macs b ON b.mac = lower(a.callingstationid) WHERE a.acctuniqueid = @user AND a.nasporttype = 'SAML' AND a.acctstoptime IS NULL)
                            """, ("user", user)))
                    {
                        try { if (await disconnect.Close(db, [user], http.RequestAborted) == 0) trail.Event(gateway, options.Gateways.First(g => g.Host == gateway).Name, "Kara listedeki cihazın oturumu kapatıldı"); }
                        catch (Exception e) when (GuestDisconnect.Unreachable(e)) { warn.LogWarning("Blocked device stays online: {Error}", e.Message); }
                    }
                    break;
                case "43040":
                    await db.Exec("""
                        UPDATE radacct SET acctstoptime = now(), acctsessiontime = extract(epoch FROM now() - acctstarttime)::bigint, acctterminatecause = 'Gateway-Logout'
                        WHERE acctuniqueid = @user AND nasporttype = 'SAML' AND acctstoptime IS NULL
                        """, ("user", Get("user")));
                    break;
            }
            return Results.NoContent(); // Other users' and other kinds of events are ignored.
        });
    }

    internal static Dictionary<string, string> Parse(string line)
    {
        var values = new Dictionary<string, string>();
        foreach (Match m in Pair().Matches(line)) values[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
        return values;
    }

    [GeneratedRegex("""(\w+)=(?:"([^"]*)"|(\S*))""")] private static partial Regex Pair();
}
