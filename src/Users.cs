using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Hotspot;

/// <summary>Accounts that the administrator opens by hand.</summary>
public sealed partial class Users(Db db, Policies policies, Grants grants)
{
    private const int Iterations = 210_000, MaxFailures = 5;
    private static readonly byte[] Unknown = Hash("unknown", new byte[16]);

    public static string? NormalizeName(string? name)
    {
        var text = (name ?? "").Trim().ToLowerInvariant();
        return NamePattern().IsMatch(text) ? text : null;
    }

    public static string NewPassword() => RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 10);

    public static byte[] Protect(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return [.. salt, .. Hash(password, salt)];
    }

    public static bool Matches(string password, byte[] stored) => CryptographicOperations.FixedTimeEquals(Hash(password, stored[..16]), stored[16..]);

    public async Task<Credential?> SignIn(Visit visit, string? name, string? password)
    {
        if (NormalizeName(name) is not { } user || password is not { Length: > 0 and <= 128 }) return null;
        // Counted as a failure up front and cleared on success, so parallel guesses cannot exceed the limit.
        // A lock ends five minutes after the last counted attempt.
        var rows = await db.Rows("""
            UPDATE local_users SET failures = CASE WHEN last_attempt < now() - interval '5 minutes' THEN 1 ELSE failures + 1 END, last_attempt = now()
            WHERE username = @u AND enabled AND (valid_until IS NULL OR valid_until > now())
              AND (failures < @max OR last_attempt < now() - interval '5 minutes')
            RETURNING password_hash, full_name, valid_until
            """, ("u", user), ("max", MaxFailures));
        var stored = rows.Count == 0 ? null : (byte[])rows[0]["password_hash"]!;
        // The same work for unknown names, so the answer time does not reveal which accounts exist.
        var matches = CryptographicOperations.FixedTimeEquals(Hash(password, stored?[..16] ?? new byte[16]), stored?[16..] ?? Unknown);
        if (stored is null || !matches) return null;
        await db.Exec("UPDATE local_users SET failures = 0 WHERE username = @u", ("u", user));
        var seconds = (await policies.Get(visit.Site)).Policy.Minutes * 60;
        if (rows[0]["valid_until"] is DateTime until) seconds = Math.Clamp((int)Math.Min(int.MaxValue, (until - DateTime.UtcNow).TotalSeconds), 60, seconds);
        return await grants.Create(visit, user, null, (string)rows[0]["full_name"]!, seconds);
    }

    private static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._]{2,31}\z")] private static partial Regex NamePattern();
}

/// <summary>The device is on the black list.</summary>
public sealed class DeviceBlocked : Exception;

public sealed class Grants(Db db, Policies policies, Texts texts)
{
    /// <summary>
    /// Time limits in minutes. SAML cannot carry a session time, so the gateway has one group per limit
    /// (misafir-30 ...) with its own authtimeout, and the portal names the group.
    /// </summary>
    public static readonly int[] Limits = [30, 60, 120, 240, 480, 720, 1440];

    /// <summary>Creates the one-time RADIUS credential; the random suffix makes every login unique.</summary>
    public async Task<Credential> Create(Visit visit, string identity, string? phone, string? person, int seconds, string? approvedBy = null)
    {
        if (await Blocked(visit)) throw new DeviceBlocked();
        var terms = (await texts.Get()).Version;
        var reference = phone is null ? null : visit.Reference;
        var policy = (await policies.Get(visit.Site)).Policy;
        var quota = await policies.Left(policy, identity);
        var user = $"{identity}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
        var password = RandomNumberGenerator.GetHexString(32, lowercase: true);
        if (visit.Audience is not null)
        {
            // The longest limit that fits; half an hour is the shortest there is.
            var limit = Limits.LastOrDefault(l => l * 60 <= seconds + 5, Limits[0]);
            seconds = limit * 60;
            // SAML: the signed response is the credential. The session is recorded now; the gateway's events add address and end.
            await db.Exec("""
                WITH g AS (
                  INSERT INTO access_grants (reference, approved_by, username, phone, person, gateway, site, terms_version, session_seconds, expires_at, used_at)
                  VALUES (@reference, @approved, @user, @phone, @person, @gateway, @site, @terms, @seconds, now(), now()))
                INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, nasporttype, acctstarttime)
                VALUES (@user, @user, @user, @nas::inet, 'SAML', now())
                """, ("user", user), ("phone", phone), ("person", person), ("gateway", visit.Post), ("terms", terms), ("reference", reference), ("approved", approvedBy),
                ("seconds", seconds), ("site", visit.Site), ("nas", visit.Nas ?? "0.0.0.0"));
            return new(user, "", $"misafir-{limit}", seconds, policy.Redirect);
        }
        if (visit.Kind == Gateway.WatchGuard)
        {
            // The signed link is the credential, and the Firebox reports nothing back: the end is assumed from the time limit.
            await db.Exec("""
                WITH g AS (
                  INSERT INTO access_grants (reference, approved_by, username, phone, person, client_mac, gateway, site, terms_version, session_seconds, expires_at, used_at)
                  VALUES (@reference, @approved, @user, @phone, @person, @mac, @gateway, @site, @terms, @seconds, now(), now()))
                INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, nasporttype, acctstarttime, callingstationid)
                VALUES (@user, @user, @user, @nas::inet, 'WatchGuard', now(), lower(@mac))
                """, ("user", user), ("phone", phone), ("person", person), ("mac", visit.Mac), ("gateway", visit.Post), ("terms", terms), ("reference", reference), ("approved", approvedBy),
                ("seconds", seconds), ("site", visit.Site), ("nas", visit.Nas ?? "0.0.0.0"));
            return new(user, "", "", seconds, policy.Redirect);
        }
        await db.Exec("""
            INSERT INTO access_grants (reference, approved_by, username, password, phone, person, client_mac, client_ip, ssid, gateway, site, terms_version, session_seconds, expires_at, down_kbps, up_kbps, quota_bytes)
            VALUES (@reference, @approved, @user, @password, @phone, @person, @mac, @ip::inet, @ssid, @gateway, @site, @terms, @seconds, now() + interval '2 minutes', nullif(@down, 0), nullif(@up, 0), @quota::bigint)
            """, ("user", user), ("password", password), ("phone", phone), ("person", person), ("mac", visit.Mac), ("ip", visit.Ip), ("ssid", visit.Ssid),
            ("gateway", visit.Post), ("site", visit.Site), ("terms", terms), ("reference", reference), ("approved", approvedBy), ("seconds", seconds),
            ("down", policy.DownMbps * 1000), ("up", policy.UpMbps * 1000), ("quota", quota));
        return new(user, password, "misafir", seconds, policy.Redirect);
    }

    /// <summary>A FortiGate does not tell the portal the device's address; there the check follows with its login event (GatewayEvents).</summary>
    public async Task<bool> Blocked(Visit visit) => Portal.Mac(visit.Mac) is { } mac && await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM blocked_macs WHERE mac = @m)", ("m", mac));
}
