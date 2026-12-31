using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hotspot;

/// <summary>Wording the venue can change: the SMS, and the terms with the privacy notice. Empty: the built-in text.</summary>
public sealed record Wording(string Sms = "", string Tr = "", string En = "", string Version = HotspotOptions.TermsVersion);

public sealed class Texts(Db db, HotspotOptions options)
{
    public sealed record Change(string? Sms, string? Tr, string? En);
    public const string Place = "#KOD#";
    public string DefaultSms => $"{options.SiteName} kodunuz: {Place}. Kod 3 dakika gecerlidir.";
    private Wording? _known;

    public async Task<Wording> Get() => _known ??= await db.Scalar<byte[]>("SELECT value FROM settings WHERE key = 'texts'") is { } json ? JsonSerializer.Deserialize<Wording>(json)! : new();
    public async Task<string> Code(string code) => ((await Get()).Sms is { Length: > 0 } own ? own : DefaultSms).Replace(Place, code);

    /// <summary>Returns what is wrong, or null after saving.</summary>
    public async Task<string?> Save(Change c)
    {
        string Clean(string? s) => (s ?? "").Replace("\r\n", "\n").Trim();
        string sms = Clean(c.Sms), tr = Clean(c.Tr), en = Clean(c.En);
        if (sms != "" && (!sms.Contains(Place) || sms.Any(char.IsControl) || sms.Replace(Place, "000000").Length > 150)) return "SMS metninde #KOD# bulunmalı, metin tek satır ve en fazla 150 karakter olmalı.";
        if (tr.Length > 20000 || en.Length > 20000) return "Koşullar en fazla 20.000 karakter olabilir.";
        if (en != "" && tr == "") return "Önce Türkçe koşulları yazın.";
        var old = await Get();
        var version = old.Version;
        if (tr != old.Tr || en != old.En)
        {
            // Each session names the version the guest accepted, so every version is kept.
            version = tr == "" ? HotspotOptions.TermsVersion : $"{TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Europe/Istanbul"):yyyy-MM-dd}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tr + "\0" + en)))[..8]}";
            if (tr != "") await Put("terms:" + version, new { tr, en });
        }
        await Put("texts", new Wording(sms, tr, en, version));
        _known = null;
        return null;
    }

    private Task Put(string key, object value) => db.Exec("INSERT INTO settings (key, value) VALUES (@k, @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()",
        ("k", key), ("v", JsonSerializer.SerializeToUtf8Bytes(value)));

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/texts", async (Texts texts) => await texts.Get() is var t ? Results.Ok(new { sms = t.Sms, tr = t.Tr, en = t.En, version = t.Version, defaultSms = texts.DefaultSms }) : null);
        api.MapPut("/texts", async (Change change, Texts texts) => await texts.Save(change) is { } wrong ? Results.BadRequest(new { error = wrong }) : Results.NoContent());
    }
}
