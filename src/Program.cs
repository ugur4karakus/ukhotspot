using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Hotspot;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = 64 * 1024;
    // The certificate is read again when it is renewed on disk.
    var certificate = new ReloadingCertificate("/certs/tls.crt", "/certs/tls.key");
    kestrel.Listen(IPAddress.Any, Ports.Private, o => o.UseHttps(h => h.ServerCertificateSelector = (_, _) => certificate.Current));
    kestrel.Listen(IPAddress.Any, Ports.Public);
    // Guests in the local network come here directly. Without a certificate for the portal's name there is no such port.
    if (File.Exists("/certs/portal/tls.crt"))
    {
        var portal = new ReloadingCertificate("/certs/portal/tls.crt", "/certs/portal/tls.key");
        kestrel.Listen(IPAddress.Any, Ports.Guest, o => o.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = portal.Chain }) }));
        kestrel.Listen(IPAddress.Any, Ports.GuestPlain);
    }
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

if (args.FirstOrDefault() == "sim")
{
    var sim = builder.Build();
    GatewaySimulator.Map(sim);
    sim.Run();
    return;
}

var options = HotspotOptions.Load(builder.Configuration);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
{
    Host = "db", Database = "hotspot", Username = "hotspot_app", Password = HotspotOptions.Secret("db_app_password"),
    MaxPoolSize = 20, Timezone = "UTC",
}.ConnectionString));
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<Sms>();
builder.Services.AddSingleton<Trail>();
builder.Services.AddSingleton<Stamps>();
builder.Services.AddSingleton<TrafficLog>();
builder.Services.AddHostedService(s => s.GetRequiredService<TrafficLog>());
builder.Services.AddSingleton<Brands>();
builder.Services.AddSingleton<Policies>();
builder.Services.AddSingleton<Texts>();
builder.Services.AddSingleton<Entry>();
builder.Services.AddSingleton<Grants>();
builder.Services.AddSingleton<Approvals>();
builder.Services.AddSingleton<Audit>();
builder.Services.AddSingleton<GuestDisconnect>();
builder.Services.AddHostedService<QuotaGuard>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Status>();
builder.Services.AddSingleton<Saml>();
builder.Services.AddSingleton<Otp>();
builder.Services.AddSingleton<Users>();
builder.Services.AddSingleton<Vouchers>();
builder.Services.AddSingleton<DailyLogs>();
builder.Services.AddHostedService(s => s.GetRequiredService<DailyLogs>());
// Keys are kept in the database, sealed: an update neither signs administrators out nor breaks a guest's half-finished login.
builder.Services.AddDataProtection().SetApplicationName("hotspot");
builder.Services.AddOptions<KeyManagementOptions>().Configure<Db>((o, db) => o.XmlRepository = new KeyStore(db));
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error); // It cannot see that KeyStore encrypts.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "__Host-hotspot-admin";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.Path = "/";
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    Admin.AddLoginLimit(o);
    // Password hashing is expensive on purpose; this keeps a flood from taking the whole CPU.
    o.AddPolicy("hashing", _ => RateLimitPartition.GetConcurrencyLimiter("hashing",
        _ => new ConcurrencyLimiterOptions { PermitLimit = 2, QueueLimit = 40 }));
});

var app = builder.Build();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers.CacheControl = "no-store";
    headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self'; font-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    // The tunnel port and the guests' port serve the portal only; the panel exists on the private port.
    if (context.Connection.LocalPort != Ports.Private)
    {
        // By prefix, so that admin.html and its script are covered too.
        if (context.Request.Path.Value!.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = 404;
            return;
        }
        if (context.Connection.LocalPort is Ports.Guest or Ports.GuestPlain && context.Request.Path.StartsWithSegments("/relay")
            || context.Connection.LocalPort == Ports.GuestPlain && context.Request.Path.StartsWithSegments("/gateway"))
        {
            context.Response.StatusCode = 404;
            return;
        }
        // Not permanent: the panel can switch between the two at any time.
        if (context.Connection.LocalPort == Ports.GuestPlain && !await context.RequestServices.GetRequiredService<Entry>().Plain())
        {
            context.Response.Redirect(options.PublicUrl + context.Request.Path + context.Request.QueryString, permanent: false, preserveMethod: true);
            return;
        }
        if (context.Connection.LocalPort == Ports.Public && context.Request.Headers["X-Forwarded-Proto"] == "http")
        {
            context.Response.Redirect(options.PublicUrl + context.Request.Path + context.Request.QueryString, permanent: true, preserveMethod: true);
            return;
        }
        if (context.Connection.LocalPort != Ports.GuestPlain) headers.StrictTransportSecurity = "max-age=31536000";
    }
    await next();
});
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", async (Db db) => Results.Text((await db.Scalar<int>("SELECT 1")).ToString()));
Portal.Map(app);
GatewayEvents.Map(app);
SmsRelay.Map(app);
GuestDisconnect.MapRelay(app);
Admin.Map(app);
app.Run();

static class Ports
{
    public const int Public = 8080;
    public const int Private = 8443;
    public const int Guest = 8444;
    public const int GuestPlain = 8082;
}

sealed class ReloadingCertificate(string cert, string key)
{
    private X509Certificate2? _current;
    private SslStreamCertificateContext? _chain;
    private DateTime _stamp;
    private readonly Lock _lock = new();

    /// <summary>With every intermediate certificate of the file: telephones do not fetch missing ones, and offline nobody can.</summary>
    public SslStreamCertificateContext Chain
    {
        get
        {
            lock (_lock)
            {
                var before = _current;
                var current = Current;
                if (_chain is null || before != current)
                {
                    var all = new X509Certificate2Collection();
                    all.ImportFromPemFile(cert);
                    _chain = SslStreamCertificateContext.Create(current, all, offline: true);
                }
                return _chain;
            }
        }
    }

    public X509Certificate2 Current
    {
        get
        {
            lock (_lock)
            {
                var stamp = File.GetLastWriteTimeUtc(cert);
                if (_current is null || stamp != _stamp)
                {
                    try { _current = X509Certificate2.CreateFromPemFile(cert, key); _stamp = stamp; }
                    catch when (_current is not null) { } // Half-written renewal: keep the old one, try again next time.
                }
                return _current;
            }
        }
    }
}
