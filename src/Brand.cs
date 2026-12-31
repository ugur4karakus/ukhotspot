using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hotspot;

/// <summary>How the guest pages look. Logo and background picture are stored on their own.</summary>
/// <param name="Background">Version of the background picture, empty without one.</param>
public sealed record Brand(string Name, string Color, string Welcome, bool Logo, bool Own = false, string Theme = "modern", string LogoSize = "orta", string Background = "");

/// <summary>A look as the panel sends it, not checked yet.</summary>
public sealed record Look(string? Name, string? Color, string? Welcome, string? Site, string? Theme, string? LogoSize);

public sealed partial class Brands(Db db, HotspotOptions options)
{
    public const int MaxLogo = 200 * 1024, MaxBackground = 600 * 1024;
    public const string LogoKind = "logo", BackgroundKind = "background";
    public static readonly string[] Themes = ["modern", "sade", "renkli", "koyu", "foto"], LogoSizes = ["kucuk", "orta", "buyuk"];
    private sealed record Stored(string Name, string Color, string Welcome, string Theme = "sade", string LogoSize = "orta");
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Brand> _known = new();

    // The general look has the bare key; a branch adds its name. Only configured names, so requests cannot fill the memory.
    private string Site(string? site) => site is { Length: > 0 } && options.Gateways.Any(g => g.Name == site) ? site : "";
    private static string Key(string kind, string site) => site == "" ? kind : $"{kind}:{site}";

    /// <summary>The look of a branch; without its own, the general one.</summary>
    public async Task<Brand> Get(string? of = null)
    {
        var site = Site(of);
        if (_known.TryGetValue(site, out var known)) return known;
        var saved = await db.Scalar<byte[]>("SELECT value FROM settings WHERE key = @k", ("k", Key("brand", site))) is { } json ? JsonSerializer.Deserialize<Stored>(json) : null;
        var logo = await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM settings WHERE key = @k)", ("k", Key("logo", site)));
        var background = await db.Scalar<string>("SELECT left(encode(sha256(value), 'hex'), 12) FROM settings WHERE key = @k", ("k", Key(BackgroundKind, site))) ?? "";
        if (site != "" && await Get() is var general)
            return _known[site] = new(saved?.Name ?? general.Name, saved?.Color ?? general.Color, saved?.Welcome ?? general.Welcome, logo || general.Logo, saved is not null || logo || background != "",
                saved?.Theme ?? general.Theme, saved?.LogoSize ?? general.LogoSize, background != "" ? background : general.Background);
        return _known[site] = new(saved?.Name ?? options.SiteName, saved?.Color ?? "", saved?.Welcome ?? "", logo, false, saved?.Theme ?? "modern", saved?.LogoSize ?? "orta", background);
    }

    /// <summary>Returns what is wrong, or null after saving.</summary>
    public async Task<string?> Save(Look look)
    {
        if (Clean(look) is not { } s) return "Ad 2-60, karşılama yazısı en fazla 200 karakter olmalı; renk #0b6b5d biçiminde yazılmalı, tema ve logo boyutu listeden seçilmeli.";
        await Put(Key("brand", Site(look.Site)), JsonSerializer.SerializeToUtf8Bytes(s));
        return null;
    }

    /// <summary>The look as it would be after saving; what cannot be saved yet is left as it was.</summary>
    public async Task<Brand> Draft(Look look) => await Get(look.Site) is var now && Clean(look) is { } s
        ? now with { Name = s.Name, Color = s.Color, Welcome = s.Welcome, Theme = s.Theme, LogoSize = s.LogoSize } : now;

    private static Stored? Clean(Look look)
    {
        string name = (look.Name ?? "").Trim(), color = (look.Color ?? "").Trim().ToLowerInvariant(), welcome = (look.Welcome ?? "").Trim(), theme = look.Theme ?? "sade", size = look.LogoSize ?? "orta";
        return name.Length is < 2 or > 60 || welcome.Length > 200 || (color != "" && !IsColor(color)) || !Themes.Contains(theme) || !LogoSizes.Contains(size) ? null : new(name, color, welcome, theme, size);
    }
    public static bool IsColor(string text) => ColorPattern().IsMatch(text);

    public async Task<string?> SaveImage(string kind, byte[] image, string? site)
    {
        if (image.Length > Max(kind) || Type(image) is null) return TooLarge(kind);
        await Put(Key(kind, Site(site)), image);
        return null;
    }
    public static int Max(string kind) => kind == LogoKind ? MaxLogo : MaxBackground;
    public static string TooLarge(string kind) => $"{(kind == LogoKind ? "Logo" : "Arka plan resmi")} PNG veya JPEG olmalı ve {Max(kind) / 1024} KB'ı geçmemeli.";

    public async Task RemoveImage(string kind, string? site) { await db.Exec("DELETE FROM settings WHERE key = @k", ("k", Key(kind, Site(site)))); _known.Clear(); }

    /// <summary>The branch goes back to the general look.</summary>
    public async Task Reset(string name)
    {
        if (Site(name) is not { Length: > 0 } site) return;
        await db.Exec("DELETE FROM settings WHERE key IN (@b, @l, @p)", ("b", Key("brand", site)), ("l", Key(LogoKind, site)), ("p", Key(BackgroundKind, site))); _known.Clear();
    }

    public async Task<(byte[] Image, string Type)?> Image(string kind, string? site) =>
        await db.Scalar<byte[]>("SELECT value FROM settings WHERE key IN (@k, @g) ORDER BY key = @g LIMIT 1", ("k", Key(kind, Site(site))), ("g", kind)) is { } image && Type(image) is { } type ? (image, type) : null;

    /// <summary>The button colour with black or white text, whichever is easier to read on it.</summary>
    public static string Css(string color)
    {
        if (color == "") return "";
        double Part(int at)
        {
            var c = int.Parse(color.AsSpan(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        var light = 0.2126 * Part(1) + 0.7152 * Part(3) + 0.0722 * Part(5);
        // The waves of the modern theme go away from the text colour, so that text stays readable on them. Very pale colours only get a little darker.
        var waves = light > 0.6 ? "--deep:.3" : light > 0.179 ? "--shade:255,255,255" : "";
        // A button in the colour of the page would not be seen: a pale one on white, a very dark one at night.
        var button = light > 0.8 ? "@media not all and (prefers-color-scheme:dark){:root{--act:#141c1f;--onact:#fff}}"
            : light < 0.03 ? "@media (prefers-color-scheme:dark){:root{--act:#edf2f2;--onact:#141c1f}}" : "";
        return $":root{{--brand:{color};--onbrand:{(light > 0.179 ? "#000" : "#fff")};{waves}}}{button}";
    }

    private async Task Put(string key, byte[] value)
    {
        await db.Exec("INSERT INTO settings (key, value) VALUES (@k, @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()", ("k", key), ("v", value));
        _known.Clear();
    }

    // By content, not by name. No SVG: it can carry scripts.
    private static string? Type(byte[] b) => b.AsSpan().StartsWith(Png) ? "image/png" : b.AsSpan().StartsWith(Jpeg) ? "image/jpeg" : null;
    private static ReadOnlySpan<byte> Png => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> Jpeg => [0xFF, 0xD8, 0xFF];
    [GeneratedRegex(@"\A#[0-9a-f]{6}\z")] private static partial Regex ColorPattern();
}
