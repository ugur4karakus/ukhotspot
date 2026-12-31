using System.Text;

namespace Hotspot;

/// <summary>Usage figures for the panel and the session list as a file for Excel.</summary>
public static class Reports
{
    private const string Range = "a.acctstarttime >= @from::date::timestamp AT TIME ZONE 'Europe/Istanbul' AND a.acctstarttime < (@to::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul' AND " + Admin.Mine
        + " AND (@site::text IS NULL OR g.site = @site::text) AND (@method::text IS NULL OR " + Admin.Method + " = @method::text)";
    private const string Figures = """
        count(*) AS sessions, count(DISTINCT a.callingstationid) AS devices, coalesce(sum(coalesce(a.acctinputoctets, 0) + coalesce(a.acctoutputoctets, 0)), 0)::bigint AS bytes,
        coalesce(round(avg(extract(epoch FROM a.acctstoptime - a.acctstarttime)) / 60), 0)::int AS minutes
        """;

    public static void Map(RouteGroupBuilder branch)
    {
        branch.MapGet("/report", async (HttpContext http, Db db, DateOnly from, DateOnly to, string? site, string? method) =>
        {
            if (to < from || to.DayNumber - from.DayNumber > 366) return Results.BadRequest(new { error = "En fazla bir yıllık bir aralık seçin." });
            (string, object?)[] range = [("from", from.ToString("yyyy-MM-dd")), ("to", to.ToString("yyyy-MM-dd")), ("sites", Staff.Sites(http)), ("site", site is "" ? null : site), ("method", method is "" ? null : method)];
            Task<List<Dictionary<string, object?>>> By(string label, string order, string more = "", string also = "") => db.Rows($"""
                SELECT {label} AS label, {Figures}{more} FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE {Range}{also} GROUP BY 1 ORDER BY {order} LIMIT {(more == "" ? 400 : 100)}
                """, range);
            // Codes are asked for before the guest belongs to a session, so they have no branch.
            var sms = Staff.Sites(http) is not null || !string.IsNullOrEmpty(site) || !string.IsNullOrEmpty(method) ? null : await db.Rows("""
                SELECT to_char(created_at AT TIME ZONE 'Europe/Istanbul', 'YYYY-MM-DD') AS label, count(*) AS asked, count(*) FILTER (WHERE sms_status = 'sent') AS sent,
                       count(*) FILTER (WHERE sms_status = 'failed') AS failed, count(verified_at) AS verified
                FROM otp_challenges WHERE created_at >= @from::date::timestamp AT TIME ZONE 'Europe/Istanbul' AND created_at < (@to::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul' GROUP BY 1 ORDER BY 1 DESC
                """, range[..2]);
            const string last = ", max(a.acctstarttime) AS last";
            const string local = "a.acctstarttime AT TIME ZONE 'Europe/Istanbul'";
            return Results.Ok(new
            {
                total = (await db.Rows($"SELECT {Figures}, count(DISTINCT coalesce(g.phone, g.person, a.username)) AS people FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE {Range}", range))[0],
                days = await By($"to_char({local}, 'YYYY-MM-DD')", "1 DESC"),
                hours = await By($"to_char({local}, 'HH24')", "1"),
                sites = await By("coalesce(g.site, 'Bilinmiyor')", "2 DESC"),
                methods = await By(Admin.Method, "2 DESC"),
                people = await By("coalesce(g.phone, g.person, a.username)", "2 DESC, 1", last + ", max(g.person) FILTER (WHERE g.phone IS NOT NULL) AS name"),
                devices = await By("a.callingstationid", "2 DESC, 1", last, " AND a.callingstationid IS NOT NULL"),
                sms,
            });
        });

        branch.MapGet("/report.csv", async (HttpContext http, Db db, DateOnly from, DateOnly to, string? site, string? method) =>
        {
            if (to < from || to.DayNumber - from.DayNumber > 366) return Results.BadRequest();
            var rows = await db.Rows($"""
                SELECT to_char(a.acctstarttime AT TIME ZONE 'Europe/Istanbul', 'YYYY-MM-DD HH24:MI:SS') AS "Başladı", to_char(a.acctstoptime AT TIME ZONE 'Europe/Istanbul', 'YYYY-MM-DD HH24:MI:SS') AS "Bitti",
                       g.phone AS "Telefon", g.person AS "Ad soyad", a.username AS "Kullanıcı", a.callingstationid AS "MAC", host(a.framedipaddress) AS "IP", g.site AS "Şube", g.ssid AS "Ağ", {Admin.Method} AS "Yöntem", g.reference AS "Kimi ziyaret etti", g.approved_by AS "Onaylayan",
                       a.acctinputoctets AS "Giden bayt", a.acctoutputoctets AS "Gelen bayt"
                FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE {Range} ORDER BY a.acctstarttime LIMIT 100000
                """, ("from", from.ToString("yyyy-MM-dd")), ("to", to.ToString("yyyy-MM-dd")), ("sites", Staff.Sites(http)), ("site", site is "" ? null : site), ("method", method is "" ? null : method));
            // Semicolons and the byte order mark: a Turkish Excel opens the file in columns with the right letters.
            var csv = new StringBuilder("\uFEFF");
            if (rows.Count == 0) csv.Append("\"Bu aralıkta oturum yok\"\r\n"); else csv.AppendJoin(';', rows[0].Keys.Select(Cell)).Append("\r\n");
            foreach (var row in rows) csv.AppendJoin(';', row.Values.Select(Cell)).Append("\r\n");
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"oturumlar-{from:yyyy-MM-dd}-{to:yyyy-MM-dd}.csv");
        });
    }

    private static string Cell(object? value)
    {
        var text = value?.ToString() ?? "";
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text; // Would run as a formula.
        return $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
