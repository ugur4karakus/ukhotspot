using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hotspot;

/// <summary>
/// Writes each finished day's connection starts and stops to a CSV file and records its SHA-256. Every file
/// begins with the hash of the previous one, so a later change breaks the chain. Also deletes expired data.
/// </summary>
public sealed class DailyLogs(Db db, HotspotOptions options, ILogger<DailyLogs> log) : BackgroundService
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");

    public static string PathFor(DateOnly day) => $"/logs/hotspot-{day:yyyy-MM-dd}.csv";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try { await Clean(); await SealFinishedDays(); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Daily log job failed; it runs again in ten minutes."); }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task SealFinishedDays()
    {
        // Ten minutes of slack, so that the day's last accounting packets are in.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(-10), Zone).DateTime);
        var last = await db.Rows("SELECT day, sha256 FROM log_seals ORDER BY day DESC LIMIT 1");
        DateOnly next;
        var previous = new string('0', 64);
        if (last.Count > 0) (next, previous) = (Day(last[0]["day"]!).AddDays(1), (string)last[0]["sha256"]!);
        else
        {
            var first = await db.Rows("SELECT (min(acctstarttime) AT TIME ZONE 'Europe/Istanbul')::date AS day FROM radacct");
            if (first[0]["day"] is not { } day) return;
            next = Day(day);
        }
        for (; next < today; next = next.AddDays(1)) previous = await Seal(next, previous);
    }

    private async Task<string> Seal(DateOnly day, string previous)
    {
        var rows = await db.Rows("""
            WITH bounds AS (SELECT @day::date::timestamp AT TIME ZONE 'Europe/Istanbul' AS a, (@day::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul' AS b),
            events AS (
              SELECT r.acctstarttime AS at, 'BASLADI' AS event, r.* FROM radacct r, bounds WHERE r.acctstarttime >= a AND r.acctstarttime < b
              UNION ALL
              SELECT r.acctstoptime, 'BITTI', r.* FROM radacct r, bounds WHERE r.acctstoptime >= a AND r.acctstoptime < b)
            SELECT e.at, e.event, g.phone, g.person, e.username, e.callingstationid, host(e.framedipaddress) AS ip, host(e.nasipaddress) AS nas, g.ssid,
                   e.acctuniqueid, e.acctsessiontime, e.acctinputoctets, e.acctoutputoctets, e.acctterminatecause, g.site
            FROM events e LEFT JOIN access_grants g ON g.username = e.username ORDER BY e.at, e.acctuniqueid, e.event
            """, ("day", day.ToString("yyyy-MM-dd")));
        var csv = new StringBuilder($"# onceki_sha256={previous}\n")
            .Append("zaman,olay,telefon,ad_soyad,kullanici,mac,ic_ip,ag_gecidi,ssid,oturum,sure_sn,gelen_bayt,giden_bayt,bitis_nedeni,sube\n");
        foreach (var row in rows)
        {
            var ended = (string)row["event"]! == "BITTI";
            csv.AppendJoin(',', row.Select(c => c.Key.StartsWith("acct") && c.Key != "acctuniqueid" && !ended ? "" : Field(c.Value))).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(csv.ToString());
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = PathFor(day);
        await File.WriteAllBytesAsync(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true); // Only unsealed days get here.
        await File.WriteAllTextAsync(path + ".sha256", $"{hash}  {Path.GetFileName(path)}\n");
        await db.Exec("INSERT INTO log_seals (day, row_count, prev_sha256, sha256) VALUES (@day::date, @rows, @prev, @hash)",
            ("day", day.ToString("yyyy-MM-dd")), ("rows", rows.Count), ("prev", previous), ("hash", hash));
        log.LogInformation("Sealed {Day}: {Rows} rows.", day, rows.Count);
        return hash;
    }

    /// <summary>Compares a finished day's file with the hash taken when it was closed and with the day before it.</summary>
    public static async Task<(bool Ok, string Text)?> Verify(Db db, DateOnly day)
    {
        var rows = await db.Rows("SELECT sha256, prev_sha256 AS previous, (SELECT p.sha256 FROM log_seals p WHERE p.day < s.day ORDER BY p.day DESC LIMIT 1) AS before FROM log_seals s WHERE day = @day::date", ("day", day.ToString("yyyy-MM-dd")));
        if (rows.Count == 0) return null;
        var path = PathFor(day);
        if (!File.Exists(path)) return (false, "Dosya yok.");
        var bytes = await File.ReadAllBytesAsync(path);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != (string)rows[0]["sha256"]!) return (false, "Dosya kapatıldıktan sonra değişmiş.");
        var previous = (string)rows[0]["previous"]!;
        if (rows[0]["before"] is string before && before != previous || !Encoding.UTF8.GetString(bytes).StartsWith($"# onceki_sha256={previous}\n", StringComparison.Ordinal)) return (false, "Önceki günle bağı kopuk.");
        return (true, "Özet ve önceki günle bağ doğru.");
    }

    private async Task Clean()
    {
        // No logout event arrived: the gateway's own time limit has ended these sessions by now.
        await db.Exec("""
            UPDATE radacct a SET acctstoptime = a.acctstarttime + make_interval(secs => g.session_seconds), acctsessiontime = g.session_seconds, acctterminatecause = 'Assumed-Timeout'
            FROM access_grants g WHERE g.username = a.username AND a.nasporttype IN ('SAML', 'WatchGuard') AND a.acctstoptime IS NULL
              AND a.acctstarttime + make_interval(secs => g.session_seconds) < now() - interval '10 minutes'
            """);
        // The same after a power cut or restart of a gateway with RADIUS. One that goes on reporting after the limit has not ended the session.
        await db.Exec("""
            UPDATE radacct a SET acctstoptime = a.acctstarttime + make_interval(secs => g.session_seconds), acctsessiontime = g.session_seconds, acctterminatecause = 'Assumed-Timeout'
            FROM access_grants g WHERE g.username = a.username AND a.nasporttype IS DISTINCT FROM 'SAML' AND a.nasporttype IS DISTINCT FROM 'WatchGuard' AND a.acctstoptime IS NULL
              AND a.acctstarttime + make_interval(secs => g.session_seconds) < now() - interval '10 minutes'
              AND (coalesce(a.acctupdatetime, a.acctstarttime) < a.acctstarttime + make_interval(secs => g.session_seconds + 60) OR a.acctupdatetime < now() - interval '30 minutes')
            """);
        await db.Exec("DELETE FROM vouchers WHERE created_at < now() - interval '180 days'");
        await db.Exec("DELETE FROM dhcp_leases WHERE seen_at < now() - interval '30 days'");
        await db.Exec("UPDATE access_grants SET password = NULL WHERE password IS NOT NULL AND expires_at < now()");
        await db.Exec("DELETE FROM otp_challenges WHERE created_at < now() - interval '30 days'");
        await db.Exec("DELETE FROM approvals WHERE created_at < now() - interval '30 days'");
        foreach (var (table, column) in new[] { ("radacct", "coalesce(acctstoptime, acctupdatetime, acctstarttime)"), ("radpostauth", "authdate"), ("access_grants", "created_at"), ("audit", "at") })
            await db.Exec($"DELETE FROM {table} WHERE {column} < now() - make_interval(days => @days)", ("days", options.RetentionDays + 1));
        var oldest = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-options.RetentionDays - 1);
        foreach (var file in Directory.GetFiles("/logs", "hotspot-*.csv*"))
            if (DateOnly.TryParseExact(Path.GetFileName(file).Substring(8, 10), "yyyy-MM-dd", out var day) && day < oldest) File.Delete(file);
    }

    private static DateOnly Day(object value) => value is DateOnly d ? d : DateOnly.FromDateTime((DateTime)value);

    internal static string Field(object? value)
    {
        var text = value switch
        {
            null => "",
            DateTime t => TimeZoneInfo.ConvertTime(new DateTimeOffset(t), Zone).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };
        // The network name comes from outside; a leading formula character would run in a spreadsheet.
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
        return text.AsSpan().ContainsAny("\",\r\n") ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }
}
