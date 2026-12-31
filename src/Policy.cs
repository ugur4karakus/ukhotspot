using System.Text.Json;

namespace Hotspot;

/// <summary>How long and how fast guests may be online, and where they land after the login.</summary>
/// <param name="Redirect">Address opened after the login; empty: what the gateway does by itself.</param>
/// <param name="DownMbps">Per device; 0 for no limit, as with the other two.</param>
/// <param name="QuotaMb">Per person and day, both directions together.</param>
/// <param name="Methods">Ways to log in, the one that opens first at the start; null: all.</param>
/// <param name="Word">Asked before a code is sent, so that passers-by cannot use up the SMS. Empty: not asked.</param>
/// <param name="Approval">An SMS guest waits until somebody of the venue says yes, for Wait minutes at most.</param>
public sealed record Policy(int Minutes, string Redirect = "", int DownMbps = 0, int UpMbps = 0, int QuotaMb = 0,
    string[]? Methods = null, bool AskName = false, bool AskReference = false, string Word = "", bool Approval = false, int Wait = 15)
{
    public const string Sms = "sms", Account = "kullanici", Voucher = "bilet";
    public static readonly string[] AllMethods = [Sms, Account, Voucher];
    public static readonly int[] Waits = [5, 15, 30, 60];
    private static readonly System.Globalization.CompareInfo Turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR").CompareInfo;

    /// <summary>What guests can really use: SMS needs a provider, and a page without any way in would help nobody.</summary>
    public string[] Usable(bool sms) => (Methods ?? AllMethods).Where(m => m != Sms || sms).ToArray() is { Length: > 0 } some ? some : [Account];
    public bool Knows(string? word) => Word == "" || Turkish.Compare(Word, (word ?? "").Trim(), System.Globalization.CompareOptions.IgnoreCase) == 0;
}

public sealed class QuotaReached : Exception;

public sealed class Policies(Db db, HotspotOptions options)
{
    public sealed record Change(string? Site, int Minutes, string? Redirect, int DownMbps, int UpMbps, int QuotaMb,
        string[]? Methods = null, bool AskName = false, bool AskReference = false, string? Word = null, bool Approval = false, int Wait = 15);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Policy Policy, bool Own)> _known = new();
    private string Site(string? site) => site is { Length: > 0 } && options.Gateways.Any(g => g.Name == site) ? site : "";
    private static string Key(string site) => site == "" ? "policy" : "policy:" + site;

    /// <summary>The rules of a branch; without its own, the general ones.</summary>
    public async Task<(Policy Policy, bool Own)> Get(string? of)
    {
        var site = Site(of);
        if (_known.TryGetValue(site, out var known)) return known;
        var saved = await db.Scalar<byte[]>("SELECT value FROM settings WHERE key = @k", ("k", Key(site))) is { } json ? JsonSerializer.Deserialize<Policy>(json) : null;
        return _known[site] = saved is not null ? (saved, site != "") : site != "" ? ((await Get(null)).Policy, false) : (new Policy(options.SessionMinutes), false);
    }

    /// <summary>Returns what is wrong, or null after saving.</summary>
    public async Task<string?> Save(Change c)
    {
        var redirect = (c.Redirect ?? "").Trim();
        if (redirect != "" && !redirect.Contains("://")) redirect = "https://" + redirect;
        if (!Grants.Limits.Contains(c.Minutes)) return "Süreyi listeden seçin.";
        if (redirect != "" && !(redirect.Length <= 500 && Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Contains('.') && uri.UserInfo == ""))
            return "Yönlendirme adresi https://www.ornek.com biçiminde olmalı.";
        if (c.DownMbps is < 0 or > 1000 || c.UpMbps is < 0 or > 1000 || c.QuotaMb is < 0 or > 1_000_000 or (> 0 and < 10)) return "Hız 0-1000 Mbps, günlük kota 0 veya en az 10 MB olmalı. 0 sınırsız demektir.";
        var word = (c.Word ?? "").Trim();
        if (c.Methods is not null && (c.Methods.Length == 0 || c.Methods.Distinct().Count() != c.Methods.Length || c.Methods.Except(Policy.AllMethods).Any())) return "En az bir giriş yöntemi açık olmalı.";
        if (word.Length > 40 || word.Any(char.IsControl)) return "Gizli kelime en fazla 40 karakter olabilir.";
        if (!Policy.Waits.Contains(c.Wait)) return "Bekleme süresini listeden seçin.";
        var policy = new Policy(c.Minutes, redirect == "" ? "" : new Uri(redirect).AbsoluteUri, c.DownMbps, c.UpMbps, c.QuotaMb, c.Methods, c.AskName, c.AskReference, word, c.Approval, c.Wait);
        await db.Exec("INSERT INTO settings (key, value) VALUES (@k, @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()",
            ("k", Key(Site(c.Site))), ("v", JsonSerializer.SerializeToUtf8Bytes(policy)));
        _known.Clear();
        return null;
    }

    /// <summary>The branch goes back to the general rules.</summary>
    public async Task Reset(string name)
    {
        if (Site(name) is not { Length: > 0 } site) return;
        await db.Exec("DELETE FROM settings WHERE key = @k", ("k", Key(site))); _known.Clear();
    }

    /// <summary>What this person may still use today, null without a quota. Traffic counts on the day its session began.</summary>
    public async Task<long?> Left(Policy policy, string identity)
    {
        if (policy.QuotaMb == 0) return null;
        // Every login has its own user name: the identity and nine more characters.
        var used = await db.Scalar<long>("""
            SELECT coalesce(sum(coalesce(acctinputoctets, 0) + coalesce(acctoutputoctets, 0)), 0)::bigint FROM radacct
            WHERE acctstarttime >= date_trunc('day', now(), 'Europe/Istanbul') AND left(username, -9) = @i
            """, ("i", identity));
        var left = policy.QuotaMb * 1_000_000L - used;
        return left >= 1_000_000 ? left : throw new QuotaReached();
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/policy", async (string? site, Policies policies) => await policies.Get(site) is var (p, own)
            ? Results.Ok(new { minutes = p.Minutes, redirect = p.Redirect, downMbps = p.DownMbps, upMbps = p.UpMbps, quotaMb = p.QuotaMb, own,
                methods = p.Methods ?? Policy.AllMethods, askName = p.AskName, askReference = p.AskReference, word = p.Word, approval = p.Approval, wait = p.Wait }) : null);
        api.MapPut("/policy", async (Change change, Policies policies) => await policies.Save(change) is { } wrong ? Results.BadRequest(new { error = wrong }) : Results.NoContent());
        api.MapDelete("/policy", async (string site, Policies policies) => { await policies.Reset(site); return Results.NoContent(); });
    }
}
