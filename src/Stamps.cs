using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;

namespace Hotspot;

/// <summary>
/// Gets an RFC 3161 time stamp for every sealed day from the authority in TSA_URL. Only the file's hash leaves the server.
/// The answer is kept next to the file as .tsr. Without TSA_URL nothing happens.
/// </summary>
public sealed class Stamps(IConfiguration configuration, ILogger<Stamps> log)
{
    private readonly string? _url = configuration["TSA_URL"] is { Length: > 0 } url ? url : null;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public bool Active => _url is not null;
    /// <summary>The last failure, or null when everything is stamped.</summary>
    public string? Problem { get; private set; }

    public async Task Run(CancellationToken stop)
    {
        if (_url is null) return;
        // Also catches up on days on which the authority did not answer.
        foreach (var path in Directory.GetFiles("/logs", "hotspot-*.csv").Concat(Directory.GetFiles("/logs", "trafik-*.muhur.txt")).Where(p => !File.Exists(p + ".tsr")).Order())
        {
            try { await Stamp(path, stop); Problem = null; }
            catch (Exception e) when (!stop.IsCancellationRequested && e is HttpRequestException or CryptographicException or TaskCanceledException)
            {
                Problem = e.Message; log.LogError("No time stamp for {File}: {Reason}. Next try in ten minutes.", Path.GetFileName(path), e.Message);
                return;
            }
        }
    }

    private async Task Stamp(string path, CancellationToken stop)
    {
        var hash = SHA256.HashData(await File.ReadAllBytesAsync(path, stop));
        var request = Rfc3161TimestampRequest.CreateFromHash(hash, HashAlgorithmName.SHA256, nonce: RandomNumberGenerator.GetBytes(8), requestSignerCertificates: true);
        using var message = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new ByteArrayContent(request.Encode()) };
        message.Content.Headers.ContentType = new("application/timestamp-query");
        if (HotspotOptions.Secret("tsa_login") is { Length: > 0 } login) message.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(login)));
        using var answer = await _http.SendAsync(message, stop);
        answer.EnsureSuccessStatusCode();
        var bytes = await answer.Content.ReadAsByteArrayAsync(stop);
        var token = request.ProcessResponse(bytes, out _); // Also compares the hash and the nonce.
        if (!token.VerifySignatureForHash(hash, HashAlgorithmName.SHA256, out _)) throw new CryptographicException("the signature of the stamp is wrong");
        if (Math.Abs((token.TokenInfo.Timestamp - DateTimeOffset.UtcNow).TotalHours) > 1) throw new CryptographicException("the time of the stamp is wrong");
        await File.WriteAllBytesAsync(path + ".tmp", bytes, stop);
        File.Move(path + ".tmp", path + ".tsr");
        log.LogInformation("Time stamp for {File}: {Time:u}", Path.GetFileName(path), token.TokenInfo.Timestamp);
    }
}
