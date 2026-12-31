using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hotspot;

/// <param name="User">Netgsm subscriber number, İleti Merkezi API key, Verimor user name, user name in the telephone's app.</param>
/// <param name="Sender">Approved sender name; for a telephone its address in the network.</param>
public sealed record SmsConfig(string Provider, string User, string Password, string Sender);

public sealed class SmsException(string message) : Exception(message);

/// <summary>Sends through the provider chosen in the panel. Without one, messages go to the container log (test mode).</summary>
public sealed class Sms(Db db, IConfiguration configuration, ILogger<Sms> log)
{
    public static readonly string[] Providers = ["netgsm", "iletimerkezi", "verimor", "telefon"];
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string? _mock = configuration["SMS_MOCK_URL"] is { Length: > 0 } url ? url : null; // Only the end-to-end test sets this.
    private (string Account, string Value, DateTime Expires)? _netgsmToken;

    public async Task<SmsConfig?> Config()
    {
        var sealedValue = await db.Scalar<byte[]>("SELECT value FROM settings WHERE key = 'sms'");
        return sealedValue is null ? null : JsonSerializer.Deserialize<SmsConfig>(Vault.Open(sealedValue));
    }

    public async Task Save(SmsConfig? config)
    {
        if (config is null) { await db.Exec("DELETE FROM settings WHERE key = 'sms'"); return; }
        var value = Vault.Seal(JsonSerializer.SerializeToUtf8Bytes(config));
        await db.Exec("INSERT INTO settings (key, value) VALUES ('sms', @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()", ("v", value));
    }

    public async Task Send(string phone, string text, CancellationToken ct)
    {
        text = Ascii(text);
        switch (await Config())
        {
            case null: log.LogWarning("TEST SMS {Phone}: {Text}", phone, text); break;
            case { Provider: "netgsm" } c: await Netgsm(c, phone, text, ct); break;
            case { Provider: "iletimerkezi" } c: await IletiMerkezi(c, phone, text, ct); break;
            case { Provider: "verimor" } c: await Verimor(c, phone, text, ct); break;
            case { Provider: "telefon" } c: await Telephone(c, phone, text, ct); break;
            case var c: throw new SmsException($"Bilinmeyen SMS sağlayıcısı: {c.Provider}");
        }
    }

    private static bool IsKey(SmsConfig c) => Guid.TryParseExact(c.Password, "D", out _);

    // With an API key: Netgsm SMS API v3, OTP channel. With a password: the older API, which most products use and which works without v3 access.
    private async Task Netgsm(SmsConfig c, string phone, string text, CancellationToken ct)
    {
        if (!IsKey(c))
        {
            var no = phone[2..]; // 5XXXXXXXXX
            var (code, refusal) = await NetgsmClassic(c, "/sms/rest/v2/otp", new { msgheader = c.Sender, msg = text, no }, ct);
            if (code == "00") return;
            if (code != "60") throw new SmsException("Netgsm: " + refusal); // 60: the account has no OTP package, nothing was sent.
            (code, refusal) = await NetgsmClassic(c, "/sms/rest/v2/send", new { msgheader = c.Sender, messages = new[] { new { msg = text, no } }, iysfilter = "0" }, ct);
            if (code is "00" or "01" or "02") return;
            throw new SmsException("Netgsm, OTP paketi yok, normal SMS: " + refusal);
        }
        for (var retry = false; ; retry = true)
        {
            var token = await NetgsmToken(c, ct);
            var (status, otp) = await NetgsmSend("/sms/v3/send/otp", token, new { sender = c.Sender, text, recipient = "+" + phone }, ct);
            if (status == 202) return;
            if (status == 401 && !retry)
            {
                _netgsmToken = null; c = await Config() ?? c; // The key may have been exchanged meanwhile.
                continue;
            }
            // No OTP service or credit: Netgsm says nothing was sent, so an ordinary message cannot be a second one.
            if (status != 403 && !otp.Contains("INSUFFICIENT_CREDIT")) throw new SmsException($"Netgsm {status}: {otp}");
            (status, var ordinary) = await NetgsmSend("/sms/v3/send", token, new { sender = c.Sender, messages = new[] { new { text, recipient = "+" + phone } } }, ct);
            if (status is >= 200 and < 300) return;
            throw new SmsException($"Netgsm OTP: {otp} | Normal SMS {status}: {ordinary}");
        }
    }

    private async Task<(int Status, string Detail)> NetgsmSend(string path, string token, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("https://ext-api.netgsm.com.tr", path)) { Content = Body(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _http.SendAsync(request, ct);
        return ((int)response.StatusCode, response.IsSuccessStatusCode ? "" : Explained(await Detail(response, ct)));
    }

    private async Task<(string Code, string Refusal)> NetgsmClassic(SmsConfig c, string path, object? body, CancellationToken ct)
    {
        var (code, answer) = await NetgsmClassicAnswer(c, path, body, ct);
        return (code, code == "00" ? "" : ClassicHints.GetValueOrDefault(code) is { } hint ? $"{hint} (kod {code})" : answer);
    }

    private async Task<(string Code, string Answer)> NetgsmClassicAnswer(SmsConfig c, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, Url("https://api.netgsm.com.tr", path)) { Content = body is null ? null : Body(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.User}:{c.Password}")));
        using var response = await _http.SendAsync(request, ct);
        var answer = await response.Content.ReadAsStringAsync(ct);
        try { if (JsonSerializer.Deserialize<JsonElement>(answer) is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("code", out var code)) return (code.ToString(), answer); }
        catch (JsonException) { }
        return ("", $"{(int)response.StatusCode}: {await Detail(response, ct)}");
    }

    private static readonly Dictionary<string, string> ClassicHints = new()
    {
        ["20"] = "Mesaj metni uygun değil veya çok uzun.", ["30"] = "Abone numarası veya parola yanlış, API izni yok ya da bu sunucunun IP adresi izinli listede değil.",
        ["40"] = "SMS başlığı bu hesapta kayıtlı değil.", ["41"] = "SMS başlığı bu hesapta kayıtlı değil.", ["70"] = "İstekte eksik veya yanlış alan var.",
        ["80"] = "Gönderim sınırı aşıldı.", ["85"] = "Aynı numaraya çok sık gönderildi.",
    };

    /// <summary>Tests the saved account without sending anything; returns the sender names it may use.</summary>
    public async Task<string[]> Headers(CancellationToken ct)
    {
        if (await Config() is not { Provider: "netgsm" } c || IsKey(c)) throw new SmsException("Bu denetim yalnızca parola ile kayıtlı Netgsm hesabında çalışır. Deneme SMS'i gönderin.");
        var (code, answer) = await NetgsmClassicAnswer(c, "/sms/rest/v2/msgheader", null, ct);
        if (code != "00") throw new SmsException("Netgsm: " + (ClassicHints.GetValueOrDefault(code) is { } hint ? $"{hint} (kod {code})" : answer));
        return JsonSerializer.Deserialize<JsonElement>(answer).TryGetProperty("msgheaders", out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(x => x.ToString())] : [];
    }

    private string NetgsmAccount(SmsConfig c) => Convert.ToHexString(HMACSHA256.HashData(Vault.Key, Encoding.UTF8.GetBytes($"{c.User}\n{c.Password}")));

    private async Task<string> NetgsmToken(SmsConfig c, CancellationToken ct)
    {
        if (_netgsmToken is { } cached && cached.Account == NetgsmAccount(c) && cached.Expires > DateTime.UtcNow) return cached.Value;
        using var response = await _http.PostAsync(Url("https://ext-api.netgsm.com.tr", "/auth/v3/token/refresh"), Body(new { refresh_token = c.Password }), ct);
        if (!response.IsSuccessStatusCode) throw new SmsException($"Netgsm girişi {(int)response.StatusCode}: {Explained(await Detail(response, ct))}");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var token = json.GetProperty("access_token").GetString()!;
        // Netgsm may hand out the next key; the old one would stop working.
        if (json.TryGetProperty("refresh_token", out var next) && next.GetString() is { Length: > 0 } value && value != c.Password) await Save(c = c with { Password = value });
        _netgsmToken = (NetgsmAccount(c), token, DateTime.UtcNow.AddSeconds((json.TryGetProperty("expires_in", out var seconds) ? seconds.GetInt32() : 600) * 0.9));
        return token;
    }

    /// <summary>Netgsm's error codes, in words that say what to do.</summary>
    private static string Explained(string detail) => new (string Code, string Text)[]
    {
        ("invalid_refresh_token", "API anahtarı geçersiz, portaldan yenisini alın."), 
        ("ip_not_allowed", "Bu sunucunun dış IP adresi Netgsm'deki izinli IP listesinde yok."), ("sub_user_not_permitted", "Alt kullanıcının API/SMS yetkisi yok."),
        ("api_access_denied", "Hesapta yeni API (v3) erişimi yok; API anahtarı yerine abone parolanızı yazın."), ("service_not_activated", "Hesapta SMS hizmeti açık değil."),
        ("REJECTED_HEADER", "SMS başlığı bu hesapta onaylı değil."), ("INSUFFICIENT_CREDIT", "SMS paketi veya kredisi yok."), ("not activated", "Hesapta OTP SMS hizmeti açık değil."),
    }.FirstOrDefault(h => detail.Contains(h.Code)) is { Text: { } text } ? $"{text} ({detail})" : detail;

    // https://www.iletimerkezi.com/en/docs/api/send-sms ("receipents" is their spelling; iys 0 = not commercial)
    private async Task IletiMerkezi(SmsConfig c, string phone, string text, CancellationToken ct)
    {
        using var response = await _http.PostAsync(Url("https://api.iletimerkezi.com", "/v1/send-sms/json"), Body(new
        {
            request = new
            {
                authentication = new { key = c.User, hash = c.Password },
                order = new { sender = c.Sender, iys = "0", message = new { text, receipents = new { number = new[] { phone } } } },
            },
        }), ct);
        if (!response.IsSuccessStatusCode) throw new SmsException($"İleti Merkezi {(int)response.StatusCode}: {await Detail(response, ct)}");
    }

    // https://github.com/verimor/SMS-API/blob/master/user_guide.md
    private async Task Verimor(SmsConfig c, string phone, string text, CancellationToken ct)
    {
        using var response = await _http.PostAsync(Url("https://sms.verimor.com.tr", "/v2/send.json"), Body(new
        {
            username = c.User, password = c.Password, source_addr = c.Sender, valid_for = "00:03", datacoding = "0",
            messages = new[] { new { msg = text, dest = phone } },
        }), ct);
        if (!response.IsSuccessStatusCode) throw new SmsException($"Verimor {(int)response.StatusCode}: {await Detail(response, ct)}");
    }

    private const string TelephoneCloud = "api.sms-gate.app"; // The app's own server, for a telephone that is not in the office network.

    /// <summary>An IPv4 address with an optional port, as the app shows it; 8080 is the app's own default. Empty: the app's cloud server.</summary>
    public static string? TelephoneAddress(string text) =>
        text is "" or TelephoneCloud ? TelephoneCloud : System.Net.IPEndPoint.TryParse(text, out var e) && e.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && text.Count(x => x == '.') == 3
            && !System.Net.IPAddress.IsLoopback(e.Address) && !e.Address.Equals(System.Net.IPAddress.Any) ? $"{e.Address}:{(e.Port == 0 ? 8080 : e.Port)}" : null;

    // An Android telephone in the office network with the app "SMS Gateway for Android": https://docs.sms-gate.app/getting-started/local-server/
    private async Task Telephone(SmsConfig c, string phone, string text, CancellationToken ct)
    {
        var cloud = c.Sender == TelephoneCloud;
        using var request = new HttpRequestMessage(HttpMethod.Post, cloud ? Url("https://" + TelephoneCloud, "/3rdparty/v1/messages") : Url("http://" + c.Sender, "/message")) { Content = Body(new { textMessage = new { text }, phoneNumbers = new[] { "+" + phone }, withDeliveryReport = false, ttl = 180 }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.User}:{c.Password}")));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await _http.SendAsync(request, limit.Token);
            if ((int)response.StatusCode == 401) throw new SmsException("Telefon: kullanıcı adı veya parola yanlış. Uygulamanın ana ekranında yazanları girin.");
            if (!response.IsSuccessStatusCode) throw new SmsException($"Telefon {(int)response.StatusCode}: {await Detail(response, ct)}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new SmsException(cloud ? "Uygulamanın bulut sunucusuna ulaşılamadı." : $"Telefona ulaşılamadı ({c.Sender}). Telefon ofis ağında ve uygulamadaki sunucu açık olmalı.");
        }
    }

    private string Url(string host, string path) => (_mock ?? host) + path;

    // Buffered, with a Content-Length: some SMS gateways do not accept chunked requests.
    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<string> Detail(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            var root = JsonSerializer.Deserialize<JsonElement>(text);
            if (root.TryGetProperty("response", out var inner) && inner.TryGetProperty("status", out var status)) root = status;
            text = string.Join(' ', new[] { "code", "message", "detail" }.Select(k => root.TryGetProperty(k, out var v) ? v.ToString() : "").Where(v => v != ""));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        text = new string(text.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return text.Length > 200 ? text[..200] : text;
    }

    /// <summary>Turkish letters would halve the message length and are not accepted on every OTP channel.</summary>
    internal static string Ascii(string text)
    {
        const string from = "çÇğĞıİöÖşŞüÜ", to = "cCgGiIoOsSuU";
        return new string(text.Select(ch => from.IndexOf(ch) is >= 0 and var i ? to[i] : ch < 128 ? ch : '?').ToArray());
    }
}
