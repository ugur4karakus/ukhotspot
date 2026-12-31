using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Hotspot;

public sealed record HotspotOptions(string SiteName, Gateway[] Gateways, int SessionMinutes, int SmsDailyLimit,
    int RetentionDays, byte[] OtpKey, string AdminPassword, string PublicUrl)
{
    public const string TermsVersion = "2026-12";

    public static string Secret(string name) => File.ReadAllText($"/run/secrets/{name}").Trim();

    public static HotspotOptions Load(IConfiguration c)
    {
        var gateways = (c["GATEWAY_ORIGINS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('|', 3, StringSplitOptions.TrimEntries))
            .Select(p => new Gateway(new Uri(p[0]).GetLeftPart(UriPartial.Authority), p.Length > 1 && p[1] != "" ? p[1] : new Uri(p[0]).Host,
                p.Length > 2 && p[2] != "" ? p[2].ToLowerInvariant() : Gateway.FortiGate)).ToArray();
        if (gateways.FirstOrDefault(g => !Gateway.Kinds.Contains(g.Kind)) is { } unknown) throw new InvalidOperationException($"GATEWAY_ORIGINS: unknown kind {unknown.Kind}.");
        if (gateways.Length == 0) throw new InvalidOperationException("GATEWAY_ORIGINS is empty.");
        var admin = Secret("admin_password");
        if (admin.Length < 12) throw new InvalidOperationException("secrets/admin_password must have at least 12 characters.");
        return new(c["SITE_NAME"] ?? "Misafir WiFi", gateways, c.GetValue("SESSION_MINUTES", 480), c.GetValue("SMS_DAILY_LIMIT", 500),
            Math.Max(730, c.GetValue("LOG_RETENTION_DAYS", 730)), Encoding.UTF8.GetBytes(Secret("otp_key")), admin,
            new Uri(c["PUBLIC_URL"]!).GetLeftPart(UriPartial.Authority));
    }
}

/// <summary>A gateway: the address of its login page, the name shown in panel and logs, and its make.</summary>
public sealed record Gateway(string Origin, string Name, string Kind)
{
    public const string FortiGate = "fortigate", MikroTik = "mikrotik", PfSense = "pfsense", WatchGuard = "watchguard";
    public static readonly string[] Kinds = [FortiGate, MikroTik, PfSense, WatchGuard];
    public string Host => new Uri(Origin).Host;
}

/// <param name="Group">The gateway's user group, which carries the time limit.</param>
/// <param name="Seconds">How long the guest may stay online.</param>
/// <param name="Redirect">Page to open afterwards, or empty.</param>
public sealed record Credential(string User, string Password, string Group, int Seconds, string Redirect = "");

public sealed class Db(NpgsqlDataSource source)
{
    public async Task<int> Exec(string sql, params (string, object?)[] p)
    {
        await using var cmd = Command(sql, p);
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T?> Scalar<T>(string sql, params (string, object?)[] p)
    {
        await using var cmd = Command(sql, p);
        return await cmd.ExecuteScalarAsync() is T value ? value : default;
    }

    public async Task<List<Dictionary<string, object?>>> Rows(string sql, params (string, object?)[] p)
    {
        await using var cmd = Command(sql, p);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
            rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i)));
        return rows;
    }

    public NpgsqlDataSource Source => source;

    private NpgsqlCommand Command(string sql, (string Name, object? Value)[] p)
    {
        var cmd = source.CreateCommand(sql);
        foreach (var (name, value) in p) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}

/// <summary>
/// One guest at the login page. With SAML (Audience set), Post is the gateway's SAML login address and Magic the request ID.
/// Person and Reference are what an SMS guest typed; Approval is the request a guest waits for.
/// With other makes, Relay is the page the guest wanted; with WatchGuard, Magic is the request's time and Serial the Firebox.
/// </summary>
public sealed record Visit(string Post, string Magic, string? Mac, string? Ip, string? Ssid, Guid? Challenge = null, string? Phone = null,
    string? Audience = null, string? Relay = null, string? Nas = null, string? Site = null,
    string Kind = Gateway.FortiGate, string? Serial = null, string? Person = null, string? Reference = null, Guid? Approval = null);

public sealed class Otp(Db db, Sms sms, Texts texts, HotspotOptions options, ILogger<Otp> log)
{
    private const int CodeMinutes = 3, MaxAttempts = 5, ResendSeconds = 60, MaxPerHour = 5;

    /// <summary>Turkish mobile numbers only, as 905XXXXXXXXX.</summary>
    public static string? NormalizePhone(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length > 25 || text.Any(ch => !char.IsAsciiDigit(ch) && " +-()".IndexOf(ch) < 0)) return null;
        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("0090")) digits = digits[4..];
        else if (digits.Length == 12 && digits.StartsWith("90")) digits = digits[2..];
        else if (digits.Length == 11 && digits[0] == '0') digits = digits[1..];
        return digits.Length == 10 && digits[0] == '5' ? "90" + digits : null;
    }

    public async Task<(Guid? Id, string? Error)> Start(string phone, Visit visit, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        var version = (await texts.Get()).Version;
        await using (var connection = await db.Source.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            // One lock for all sends, so that parallel requests cannot pass the phone or the daily limit.
            await using var cmd = new NpgsqlCommand("""
                SELECT pg_advisory_xact_lock(5651);
                SELECT EXISTS (SELECT 1 FROM blocked_phones WHERE phone=@phone),
                       count(*) FILTER (WHERE phone=@phone AND created_at > now() - make_interval(secs => @resend)),
                       count(*) FILTER (WHERE phone=@phone AND created_at > now() - interval '1 hour'),
                       count(*)
                FROM otp_challenges WHERE created_at > now() - interval '1 day'
                """, connection, tx);
            cmd.Parameters.AddWithValue("phone", phone);
            cmd.Parameters.AddWithValue("resend", (double)ResendSeconds);
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                await r.NextResultAsync(ct);
                await r.ReadAsync(ct);
                if (r.GetBoolean(0)) return (null, "Bu numara ile bağlantı kurulamıyor. Lütfen işletmeye başvurun.");
                if (r.GetInt64(1) > 0) return (null, "Az önce bir kod gönderildi. Yeni kod için 1 dakika bekleyin.");
                if (r.GetInt64(2) >= MaxPerHour) return (null, "Çok fazla kod istendi. Lütfen bir saat sonra tekrar deneyin.");
                if (r.GetInt64(3) >= options.SmsDailyLimit)
                {
                    log.LogError("Daily SMS limit of {Limit} reached.", options.SmsDailyLimit);
                    return (null, "Şu anda kod gönderilemiyor. Lütfen işletmeye başvurun.");
                }
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO otp_challenges (id, phone, code_hash, client_mac, client_ip, ssid, terms_version, expires_at)
                VALUES (@id, @phone, @hash, @mac, @ip::inet, @ssid, @terms, now() + make_interval(mins => @minutes))
                """, connection, tx);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("phone", phone);
            insert.Parameters.AddWithValue("hash", Hash(id, code));
            insert.Parameters.AddWithValue("mac", (object?)visit.Mac ?? DBNull.Value);
            insert.Parameters.AddWithValue("ip", (object?)visit.Ip ?? DBNull.Value);
            insert.Parameters.AddWithValue("ssid", (object?)visit.Ssid ?? DBNull.Value);
            insert.Parameters.AddWithValue("terms", version);
            insert.Parameters.AddWithValue("minutes", CodeMinutes);
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        try
        {
            await sms.Send(phone, await texts.Code(code), ct);
            await db.Exec("UPDATE otp_challenges SET sms_status='sent' WHERE id=@id", ("id", id));
            return (id, null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogError(e, "SMS could not be sent.");
            await db.Exec("UPDATE otp_challenges SET sms_status='failed' WHERE id=@id", ("id", id));
            return (null, "SMS gönderilemedi. Lütfen biraz sonra tekrar deneyin.");
        }
    }

    /// <summary>True once for a correct code.</summary>
    public async Task<bool> Verify(Visit visit, string code)
    {
        var id = visit.Challenge!.Value;
        // The attempt is counted before the comparison, so parallel guesses cannot exceed the limit.
        var hash = await db.Scalar<byte[]>("""
            UPDATE otp_challenges SET attempts = attempts + 1
            WHERE id=@id AND verified_at IS NULL AND expires_at > now() AND attempts < @max RETURNING code_hash
            """, ("id", id), ("max", MaxAttempts));
        if (hash is null || !CryptographicOperations.FixedTimeEquals(hash, Hash(id, code))) return false;
        return await db.Exec("UPDATE otp_challenges SET verified_at=now() WHERE id=@id AND verified_at IS NULL", ("id", id)) == 1;
    }

    private byte[] Hash(Guid id, string code) => HMACSHA256.HashData(options.OtpKey, Encoding.UTF8.GetBytes($"{id:N}:{code}"));
}
