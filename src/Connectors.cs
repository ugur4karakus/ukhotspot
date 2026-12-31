using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hotspot;

/// <summary>
/// Login requests of gateways other than FortiGate. MikroTik and pfSense get a one-time RADIUS credential through the guest's
/// browser; WatchGuard gets a signed link and needs no RADIUS. Only configured gateways are accepted.
/// </summary>
public static partial class Connectors
{
    /// <summary>From connectors/mikrotik/login.html: login=$(link-login-only), mac, ip, dst=$(link-orig).</summary>
    public static Visit? MikroTik(IQueryCollection q, HotspotOptions options) =>
        Target(q["login"], Gateway.MikroTik, options) is { AbsolutePath: "/login" } uri
            ? new Visit(uri.GetLeftPart(UriPartial.Path), "", Portal.Mac(q["mac"]), Portal.Ip(q["ip"]), null, Relay: Web(q["dst"]), Kind: Gateway.MikroTik) : null;

    /// <summary>From connectors/pfsense/portal.html: action=$PORTAL_ACTION$ (.../index.php?zone=NAME), mac, ip, redirurl.</summary>
    public static Visit? PfSense(IQueryCollection q, HotspotOptions options)
    {
        if (Target(q["action"], Gateway.PfSense, options) is not { AbsolutePath: "/" or "/index.php" } uri) return null;
        var zone = ZonePattern().Match(uri.Query);
        return !zone.Success ? null : new Visit($"{uri.GetLeftPart(UriPartial.Authority)}/index.php?zone={zone.Groups[1].Value}", "",
            Portal.Mac(q["mac"]), Portal.Ip(q["ip"]), null, Relay: Web(q["redirurl"]), Kind: Gateway.PfSense);
    }

    /// <summary>Sent by the Firebox itself: xtm, action, ts, sn, mac, redirect.</summary>
    public static Visit? WatchGuard(IQueryCollection q, HotspotOptions options, string? address)
    {
        string ts = q["ts"].ToString(), sn = q["sn"].ToString();
        if (Target(q["xtm"], Gateway.WatchGuard, options) is not { AbsolutePath: "/wgcgi.cgi" } uri || q["action"] != "hotspot_auth"
            || !TimePattern().IsMatch(ts) || !SerialPattern().IsMatch(sn) || Portal.Mac(q["mac"]) is null) return null;
        // The MAC address stays as written, because it is part of the checksum.
        return new Visit(uri.GetLeftPart(UriPartial.Path), ts, q["mac"].ToString(), null, null, Relay: Web(q["redirect"]), Nas: address, Kind: Gateway.WatchGuard, Serial: sn);
    }

    public static (string, string)[] Fields(Visit visit, Credential credential) => visit.Kind == Gateway.MikroTik
        ? [("username", credential.User), ("password", credential.Password), ("dst", visit.Relay ?? ""), ("popup", "false")]
        : [("auth_user", credential.User), ("auth_pass", credential.Password), ("accept", "1"), ("zone", visit.Post[(visit.Post.IndexOf('=') + 1)..]), ("redirurl", visit.Relay ?? "")];

    /// <summary>
    /// sig = SHA1(ts + sn + mac + success + sess_timeout + idle_timeout + secret), as WatchGuard documents it. Nothing separates the values;
    /// idle_timeout -1 (the Firebox's own setting) keeps a guest from moving its digits into the session time.
    /// </summary>
    public static string WatchGuardLink(Visit visit, int seconds, string secret)
    {
        const string idle = "-1";
        var time = Math.Max(2, seconds); // 1 would mean the Firebox's own limit and 0 none.
        var sig = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{visit.Magic}{visit.Serial}{visit.Mac}1{time}{idle}{secret}")));
        return $"{visit.Post}?action=hotspot_auth&ts={visit.Magic}&success=1&sess_timeout={time}&idle_timeout={idle}&sig={sig}&redirect={Uri.EscapeDataString(visit.Relay ?? "http://www.google.com/")}";
    }

    private static Uri? Target(string? text, string kind, HotspotOptions options) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.UserInfo == "" && Portal.Known(uri, kind, options) ? uri : null;
    private static string? Web(string? text) =>
        text is { Length: < 2000 } && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") ? text : null;

    [GeneratedRegex(@"\A\?zone=([A-Za-z0-9_]{1,64})\z")] private static partial Regex ZonePattern();
    [GeneratedRegex(@"\A[0-9]{1,20}\z")] private static partial Regex TimePattern();
    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,40}\z")] private static partial Regex SerialPattern();
}
