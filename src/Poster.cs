using System.Text;
using QRCoder;

namespace Hotspot;

/// <summary>A sheet to print for the wall: how to join the WiFi and how to open the login page. The WiFi password is not kept.</summary>
public static class Poster
{
    public static void Map(RouteGroupBuilder office) => office.MapGet("/poster", (string? ssid, string? password, HotspotOptions options, HttpContext http) =>
    {
        http.Response.Headers.CacheControl = "no-store";
        ssid = (ssid ?? "").Trim(); password ??= "";
        if (Encoding.UTF8.GetByteCount(ssid) > 32) return Results.BadRequest(new { error = "WiFi adı en çok 32 karakter olabilir." });
        if (password != "" && password.Length is < 8 or > 63) return Results.BadRequest(new { error = "WiFi parolası 8 ile 63 karakter arasında olmalı. Parolasız ağda boş bırakın." });
        return Results.Ok(new { address = options.PublicUrl.Replace("https://", ""), portal = Code(options.PublicUrl), wifi = ssid == "" ? null : Code(Wifi(ssid, password)) });
    });

    internal static string Wifi(string ssid, string password) => password == "" ? $"WIFI:T:nopass;S:{Escape(ssid)};;" : $"WIFI:T:WPA;S:{Escape(ssid)};P:{Escape(password)};;";
    private static string Escape(string text) => string.Concat(text.Select(c => "\\;,:\"".Contains(c) ? "\\" + c : c.ToString()));

    /// <summary>The code as an SVG path, one unit per module; the quiet zone of four modules is included.</summary>
    private static object Code(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M, forceUtf8: true, eciMode: text.All(char.IsAscii) ? QRCodeGenerator.EciMode.Default : QRCodeGenerator.EciMode.Utf8);
        var path = new StringBuilder();
        for (var y = 0; y < data.ModuleMatrix.Count; y++)
            for (var x = 0; x < data.ModuleMatrix[y].Count; x++)
                if (data.ModuleMatrix[y][x]) path.Append($"M{x} {y}h1v1h-1z");
        return new { size = data.ModuleMatrix.Count, path = path.ToString() };
    }
}
