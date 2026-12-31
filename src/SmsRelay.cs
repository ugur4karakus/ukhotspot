using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Hotspot;

/// <summary>
/// Netgsm accepts requests only from addresses it knows, and a portal on Cloudflare Workers has no fixed one.
/// It sends its Netgsm requests through here, so they leave from the office's address. Off while secrets/sms_relay_key is empty.
/// </summary>
public static class SmsRelay
{
    private sealed record Request(string? Path, string? Authorization, string? Body);
    private static readonly string[] Paths = ["/auth/v3/token", "/auth/v3/token/refresh", "/sms/v3/send/otp", "/sms/v3/send"]; // Nothing else can be reached through here.

    public static void Map(WebApplication app)
    {
        var key = HotspotOptions.Secret("sms_relay_key");
        if (key.Length < 32) return;
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var host = app.Configuration["SMS_MOCK_URL"] is { Length: > 0 } mock ? mock : "https://ext-api.netgsm.com.tr";
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 64 * 1024 };
        app.MapPost("/relay/netgsm", async (HttpContext context, ILogger<Sms> log) =>
        {
            // The key before the body: strangers cannot make the server read or send anything.
            if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers["X-Relay-Key"].ToString())))) return Results.NotFound();
            Request? r;
            try { r = await context.Request.ReadFromJsonAsync<Request>(context.RequestAborted); }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return Results.BadRequest(); }
            if (r?.Body is null || !Paths.Contains(r.Path)) return Results.BadRequest();
            using var message = new HttpRequestMessage(HttpMethod.Post, host + r.Path) { Content = new StringContent(r.Body, Encoding.UTF8, "application/json") };
            if (r.Authorization is { } a)
            {
                if (!AuthenticationHeaderValue.TryParse(a, out var value) || value.Scheme != "Bearer") return Results.BadRequest();
                message.Headers.Authorization = value;
            }
            try
            {
                using var response = await http.SendAsync(message, context.RequestAborted);
                context.Response.Headers["X-Relay"] = "netgsm"; // Tells an answer of Netgsm from one of this server or the tunnel.
                return Results.Text(await response.Content.ReadAsStringAsync(context.RequestAborted), "application/json", Encoding.UTF8, (int)response.StatusCode);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                log.LogWarning("Netgsm relay: {Error}", e.Message);
                return Results.StatusCode((int)HttpStatusCode.BadGateway);
            }
        });
    }
}
