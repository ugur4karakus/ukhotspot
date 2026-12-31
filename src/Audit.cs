using System.Collections;

namespace Hotspot;

/// <summary>The administrators' own log: who did what in the panel, from where, and whether it worked.</summary>
public sealed class Audit(Db db)
{
    // What a call is named in the log. Reads are not logged, except those that take guests' records out of the system.
    private static readonly Dictionary<string, string> Actions = new()
    {
        ["POST logout"] = "Panelden çıkış", ["POST account/password"] = "Kendi parolasını değiştirme", ["POST sessions/disconnect"] = "Oturum kapatma", ["POST approvals/{id}"] = "Misafir onayı",
        ["GET report.csv"] = "Oturum dosyası indirme", ["GET logs/{day}"] = "5651 dosyası indirme", ["GET traffic"] = "Trafik kaydında arama", ["GET traffic/{day}/{part}"] = "Trafik dosyası indirme",
        ["POST vouchers"] = "Bilet üretme", ["DELETE vouchers/{code}"] = "Bilet iptali", ["PUT policy"] = "Hotspot ayarları", ["DELETE policy"] = "Hotspot ayarları: genele dönüş", ["PUT texts"] = "Metinler", ["PUT entry"] = "Giriş sayfası bağlantısı",
        ["PUT brand"] = "Giriş ekranı", ["DELETE brand"] = "Giriş ekranı: genele dönüş", ["PUT logo"] = "Logo yükleme", ["DELETE logo"] = "Logo kaldırma", ["PUT background"] = "Fotoğraf yükleme", ["DELETE background"] = "Fotoğraf kaldırma",
        ["PUT sms"] = "SMS ayarları", ["POST sms/test"] = "Deneme SMS'i", ["POST blocked"] = "Kara listeye ekleme", ["DELETE blocked/{key}"] = "Kara listeden çıkarma", ["POST allowed"] = "Beyaz listeye ekleme", ["DELETE allowed/{phone}"] = "Beyaz listeden çıkarma",
        ["POST users"] = "Misafir hesabı açma", ["PUT users/{name}"] = "Misafir hesabı durumu", ["DELETE users/{name}"] = "Misafir hesabı silme", ["POST users/{name}/password"] = "Misafir hesabına yeni parola",
        ["POST staff"] = "Panel kullanıcısı ekleme", ["POST staff/{name}/password"] = "Panel kullanıcısına yeni parola", ["DELETE staff/{name}"] = "Panel kullanıcısı silme",
    };
    // Only the fields named here are written, so a password can never get into the log.
    private static readonly Dictionary<string, string> Fields = new()
    {
        ["Username"] = "kullanıcı", ["Usernames"] = "oturumlar", ["All"] = "hepsi", ["Phone"] = "telefon", ["Mac"] = "MAC", ["Reason"] = "neden", ["Note"] = "not", ["Label"] = "açıklama", ["Count"] = "adet", ["Site"] = "şube", ["Sites"] = "şubeler",
        ["Role"] = "rol", ["Minutes"] = "dakika", ["Approve"] = "onay", ["Enabled"] = "açık", ["Methods"] = "yöntemler", ["AskName"] = "ad soyad", ["AskReference"] = "ziyaret", ["Approval"] = "onay şartı", ["Wait"] = "bekleme", ["Redirect"] = "yönlendirme",
        ["DownMbps"] = "indirme", ["UpMbps"] = "yükleme", ["QuotaMb"] = "kota", ["Provider"] = "sağlayıcı", ["Sender"] = "başlık", ["Theme"] = "tema", ["Scheme"] = "bağlantı", ["Name"] = "ad",
    };
    /// <summary>Key of HttpContext.Items: names whom a call was about, where its address only has a number.</summary>
    public const string Subject = "audit";
    private static readonly Dictionary<string, string> Queries = new() { ["site"] = "şube", ["from"] = "başlangıç", ["to"] = "bitiş", ["day"] = "gün", ["q"] = "aranan" };

    /// <summary>Wrong logins can come from anybody who reaches the panel, so only 30 of them are kept per hour.</summary>
    public Task Write(string who, HttpContext http, bool ok, string action, string detail = "") => db.Exec("""
        INSERT INTO audit (who, ip, ok, action, detail) SELECT @who, @ip, @ok, @action, @detail
        WHERE @ok OR @action <> 'Panele giriş' OR (SELECT count(*) FROM audit WHERE NOT ok AND action = 'Panele giriş' AND at > now() - interval '1 hour') < 30
        """, ("who", Cut(who, 40)), ("ip", http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null), ("ok", ok), ("action", action), ("detail", Cut(detail, 300)));

    public static async ValueTask<object?> Filter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        var http = context.HttpContext;
        var key = $"{http.Request.Method} {((RouteEndpoint)http.GetEndpoint()!).RoutePattern.RawText!.Replace("/admin/api/", "")}";
        if (!Actions.TryGetValue(key, out var action))
        {
            if (HttpMethods.IsGet(http.Request.Method)) return result;
            action = key; // A new address without a name still leaves its line.
        }
        var ok = result is not IStatusCodeHttpResult { StatusCode: >= 400 };
        var parts = http.Items[Subject] is string subject ? [subject] : http.Request.RouteValues.Values.Select(v => v?.ToString()).ToList();
        foreach (var argument in context.Arguments)
            if (argument?.GetType() is { IsNested: true } or { Name: nameof(Look) })
                parts.AddRange(argument.GetType().GetProperties().Where(p => Fields.ContainsKey(p.Name)).Select(p => Line(Fields[p.Name], p.GetValue(argument))));
        if (!HttpMethods.IsPost(http.Request.Method)) parts.AddRange(Queries.Select(q => Line(q.Value, http.Request.Query[q.Key].ToString())));
        if (!ok && result is IValueHttpResult { Value: { } value } && value.GetType().GetProperty("error")?.GetValue(value) is string error) parts.Add(error);
        await http.RequestServices.GetRequiredService<Audit>().Write(Staff.Who(http).Name, http, ok, action, string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p))));
        return result;
    }

    public static void Map(RouteGroupBuilder api) => api.MapGet("/audit", async (Db db, string? q, DateOnly? from, DateOnly? to) => await db.Rows("""
        SELECT at, who, ip, ok, action, detail FROM audit
        WHERE (@q = '' OR strpos(lower(who || ' ' || coalesce(ip, '') || ' ' || action || ' ' || detail), lower(@q)) > 0)
          AND (@from::date IS NULL OR at >= @from::date::timestamp AT TIME ZONE 'Europe/Istanbul') AND (@to::date IS NULL OR at < (@to::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul')
        ORDER BY at DESC, id DESC LIMIT 300
        """, ("q", (q ?? "").Trim()), ("from", from?.ToString("yyyy-MM-dd")), ("to", to?.ToString("yyyy-MM-dd"))));

    private static string? Line(string name, object? value) => value switch
    {
        null or "" => null,
        bool b => $"{name}: {(b ? "evet" : "hayır")}",
        IEnumerable list and not string => string.Join(" ", list.Cast<object>()) is { Length: > 0 } text ? $"{name}: {text}" : null,
        _ => $"{name}: {value}",
    };
    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
