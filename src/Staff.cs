using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Hotspot;

/// <param name="Sites">The caller's branches, or null for all.</param>
public sealed record Caller(string Name, string Role, string[]? Sites);

/// <summary>Accounts of the panel. The administrator of secrets/admin_password always has every right; the others have a role.</summary>
public static class Staff
{
    /// <summary>Super: everything. Office: every branch, but no settings and no panel accounts. Branch: the own branches only.</summary>
    public const string Root = "admin", Super = "super", Office = "ofis", Branch = "hotspot";
    private static readonly string[] Roles = [Super, Office, Branch];
    public sealed record NewStaff(string? Username, string? FullName, string[]? Sites, string? Role = null);
    public sealed record NewOwnPassword(string? Old, string? Password);
    private const string Key = "caller", Mark = "mark";
    private static readonly byte[] Nobody = Users.Protect(Guid.NewGuid().ToString());

    /// <summary>Signs in with the stored password hash as a mark: a new password ends the sessions opened with the old one.</summary>
    public static Task SignIn(HttpContext http, string name, byte[]? stored) =>
        http.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(Mark, MarkOf(stored))], CookieAuthenticationDefaults.AuthenticationScheme)));
    private static string MarkOf(byte[]? stored) => stored is null ? "" : Convert.ToHexString(SHA256.HashData(stored)[..8]);
    /// <summary>What takes the place of the stored hash for the main administrator, whose password is a file.</summary>
    public static byte[] RootHash(HotspotOptions options) => SHA256.HashData(Encoding.UTF8.GetBytes("panel:" + options.AdminPassword));

    /// <summary>The stored hash when the password is right, else null.</summary>
    public static async Task<byte[]?> Check(Db db, string name, string password)
    {
        var stored = await db.Scalar<byte[]>("SELECT password_hash FROM panel_users WHERE username = @u", ("u", name));
        return password.Length is > 0 and <= 128 & Users.Matches(password, stored ?? Nobody) & stored is not null ? stored : null; // The same work for unknown names.
    }

    public static Caller Who(HttpContext http) => (Caller)http.Items[Key]!;
    public static string[]? Sites(HttpContext http) => Who(http).Sites;

    /// <summary>Lets only these roles through. Accounts are read on every request, so a removed account, role or branch counts at once.</summary>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Only(params string[] roles) => async (context, next) =>
    {
        var http = context.HttpContext;
        var name = http.User.Identity!.Name!;
        var caller = new Caller(Root, Super, null);
        if (name != Root)
        {
            var rows = await http.RequestServices.GetRequiredService<Db>().Rows("SELECT role, sites, password_hash FROM panel_users WHERE username = @u", ("u", name));
            if (rows.Count == 0 || MarkOf((byte[])rows[0]["password_hash"]!) != http.User.FindFirstValue(Mark)) return Results.Unauthorized();
            var role = (string)rows[0]["role"]!;
            caller = new(name, role, role == Branch ? (string[])rows[0]["sites"]! : null);
        }
        else if (MarkOf(RootHash(http.RequestServices.GetRequiredService<HotspotOptions>())) != http.User.FindFirstValue(Mark)) return Results.Unauthorized();
        if (!roles.Contains(caller.Role)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        http.Items[Key] = caller;
        return await next(context);
    };

    public static void Map(RouteGroupBuilder api, RouteGroupBuilder branch)
    {
        api.MapGet("/staff", async (Db db) => await db.Rows("""SELECT username, full_name AS "fullName", role, sites, created_at AS created FROM panel_users ORDER BY username"""));
        api.MapPost("/staff", async (NewStaff person, Db db, HotspotOptions options) =>
        {
            var name = Users.NormalizeName(person.Username); var fullName = (person.FullName ?? "").Trim(); var role = person.Role ?? Branch;
            var sites = role == Branch ? (person.Sites ?? []).Distinct().ToArray() : [];
            if (name is null || name == Root || fullName.Length is < 3 or > 100 || !Roles.Contains(role) || role == Branch && sites.Length == 0 || sites.Any(s => options.Gateways.All(g => g.Name != s)))
                return Results.BadRequest(new { error = "Ad soyad ve 3-32 karakterlik kullanıcı adı yazın; Hotspot yetkilisi için en az bir şube seçin." });
            var password = NewPassword();
            return await db.Exec("INSERT INTO panel_users (username, full_name, password_hash, sites, role) VALUES (@u, @n, @h, @s, @r) ON CONFLICT DO NOTHING",
                ("u", name), ("n", fullName), ("h", Users.Protect(password)), ("s", sites), ("r", role)) == 1 ? Results.Ok(new { username = name, password }) : Results.Conflict(new { error = "Bu kullanıcı adı zaten var." });
        });
        api.MapPost("/staff/{name}/password", async (string name, Db db) =>
        {
            var password = NewPassword();
            return await db.Exec("UPDATE panel_users SET password_hash = @h WHERE username = @u", ("h", Users.Protect(password)), ("u", name)) == 1 ? Results.Ok(new { username = name, password }) : Results.NotFound();
        });
        api.MapDelete("/staff/{name}", async (string name, Db db) => { await db.Exec("DELETE FROM panel_users WHERE username = @u", ("u", name)); return Results.NoContent(); });

        branch.MapPost("/account/password", async (NewOwnPassword change, HttpContext http, Db db) =>
        {
            var name = Who(http).Name; var next = change.Password ?? "";
            if (name == Root) return Results.BadRequest(new { error = "Ana yöneticinin parolası sunucudaki gizli dosyadadır, buradan değişmez." });
            if (await Check(db, name, change.Old ?? "") is null) return Results.BadRequest(new { error = "Şimdiki parola yanlış." });
            if (next.Length is < 10 or > 128) return Results.BadRequest(new { error = "Yeni parola en az 10 karakter olmalı." });
            await db.Exec("UPDATE panel_users SET password_hash = @h WHERE username = @u", ("h", Users.Protect(next)), ("u", name));
            return Results.NoContent();
        }).RequireRateLimiting("login");
    }

    // Longer than a guest's: it opens the panel.
    private static string NewPassword() => RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 14);
}
