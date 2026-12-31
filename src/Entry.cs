using System.Text;

namespace Hotspot;

/// <summary>
/// Whether guests in the local network use the portal over HTTPS or plain HTTP (panel, Hotspot ayarları). The gateway sends them to the plain
/// port in both cases; with HTTPS, the normal setting, that port only leads on. Plain HTTP shows passwords and codes to anyone who listens to the WiFi.
/// </summary>
public sealed class Entry(Db db)
{
    public sealed record Change(string? Scheme);
    private bool? _plain;

    public async Task<bool> Plain()
    {
        if (_plain is { } known) return known;
        try { return (_plain = await db.Scalar<byte[]>("SELECT value FROM settings WHERE key = 'entry'") is { } v && Encoding.UTF8.GetString(v) == "http").Value; }
        catch (Npgsql.NpgsqlException) { return false; }
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/entry", async (Entry entry) => Results.Ok(new { scheme = await entry.Plain() ? "http" : "https" }));
        api.MapPut("/entry", async (Change change, Entry entry) =>
        {
            if (change.Scheme is not ("http" or "https")) return Results.BadRequest(new { error = "HTTPS veya HTTP seçin." });
            await entry.Save(change.Scheme);
            return Results.NoContent();
        });
    }

    private async Task Save(string scheme)
    {
        await db.Exec("INSERT INTO settings (key, value) VALUES ('entry', @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()", ("v", Encoding.UTF8.GetBytes(scheme)));
        _plain = null;
    }
}
