using System.Security.Cryptography;

namespace Hotspot;

public sealed class Vouchers(Db db, Grants grants)
{
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // No 0/O, 1/I/L.
    public const int UnusedDays = 90;

    public static string? Normalize(string? input)
    {
        var code = new string((input ?? "").ToUpperInvariant().Where(ch => ch is not (' ' or '-')).Take(9).ToArray());
        return code.Length == 8 && code.All(Alphabet.Contains) ? code : null;
    }

    public async Task<List<string>> Create(int count, string label, int minutes, int maxLogins, string? site)
    {
        var codes = new List<string>();
        while (codes.Count < count)
        {
            var code = RandomNumberGenerator.GetString(Alphabet, 8);
            if (await db.Exec("INSERT INTO vouchers (code, label, minutes, max_logins, site) VALUES (@c, @l, @m, @x, @s) ON CONFLICT DO NOTHING",
                    ("c", code), ("l", label), ("m", minutes), ("x", maxLogins), ("s", site)) == 1) codes.Add(code);
        }
        return codes;
    }

    public async Task<Credential?> SignIn(Visit visit, string? input)
    {
        if (Normalize(input) is not { } code) return null;
        // One statement, so parallel logins cannot exceed the number allowed.
        var rows = await db.Rows("""
            UPDATE vouchers SET first_used = coalesce(first_used, now()), logins = logins + 1
            WHERE code = @c AND NOT cancelled AND logins < max_logins AND (site IS NULL OR site = @site)
              AND CASE WHEN first_used IS NULL THEN created_at > now() - make_interval(days => @days) ELSE first_used + make_interval(mins => minutes) > now() END
            RETURNING label, ceil(extract(epoch FROM first_used + make_interval(mins => minutes) - now()))::int AS seconds
            """, ("c", code), ("days", UnusedDays), ("site", visit.Site));
        return rows.Count == 0 ? null
            : await grants.Create(visit, "bilet-" + code.ToLowerInvariant(), null, $"Bilet {code[..4]}-{code[4..]}: {rows[0]["label"]}", (int)rows[0]["seconds"]!);
    }
}
