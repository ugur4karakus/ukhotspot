namespace Hotspot;

/// <summary>Guests who proved their number and wait until somebody of the venue lets them in (rule "Approval").</summary>
public sealed class Approvals(Db db, Policies policies, Grants grants)
{
    public sealed record Answer(bool? Approve, int Minutes = 0);

    /// <summary>After a right SMS code: the credential at once, or the request the guest now waits for.</summary>
    public async Task<(Credential? Login, Guid? Waiting)> Open(Visit visit)
    {
        var rules = (await policies.Get(visit.Site)).Policy;
        var phone = visit.Phone!;
        if (!rules.Approval || await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM allowed_phones WHERE phone = @p)", ("p", phone)))
            return (await grants.Create(visit, phone, phone, visit.Person, rules.Minutes * 60), null);
        // Approved earlier and the time is not over: the same person does not have to ask again.
        if (await db.Scalar<Guid?>("""
                SELECT id FROM approvals WHERE phone = @p AND site = @s AND decision = 'approved' AND decided_at + make_interval(mins => minutes) > now() ORDER BY decided_at DESC LIMIT 1
                """, ("p", phone), ("s", visit.Site)) is { } approved && await Use(visit, approved, again: true) is { } login) return (login, null);
        if (await db.Scalar<Guid?>("""
                UPDATE approvals SET person = @n, reference = @r WHERE id = (SELECT id FROM approvals WHERE phone = @p AND site = @s AND decision IS NULL AND expires_at > now() ORDER BY created_at DESC LIMIT 1) RETURNING id
                """, ("p", phone), ("s", visit.Site), ("n", visit.Person), ("r", visit.Reference)) is { } open) return (null, open);
        var id = Guid.NewGuid();
        await db.Exec("INSERT INTO approvals (id, site, phone, person, reference, expires_at) VALUES (@id, @s, @p, @n, @r, now() + make_interval(mins => @w))",
            ("id", id), ("s", visit.Site), ("p", phone), ("n", visit.Person), ("r", visit.Reference), ("w", rules.Wait));
        return (null, id);
    }

    /// <summary>Where a waiting guest stands: the credential after a yes, else "waiting", "rejected" or "expired".</summary>
    public async Task<(Credential? Login, string State)> Check(Visit visit)
    {
        if (visit.Approval is not { } id) return (null, "expired");
        if (await Use(visit, id, again: false) is { } login) return (login, "approved");
        return (null, await db.Scalar<string>("SELECT CASE WHEN decision = 'rejected' THEN 'rejected' WHEN decision IS NULL AND expires_at > now() THEN 'waiting' ELSE 'expired' END FROM approvals WHERE id = @id", ("id", id)) ?? "expired");
    }

    private async Task<Credential?> Use(Visit visit, Guid id, bool again)
    {
        // The full time while the approval is fresh, then what is left of it.
        var rows = await db.Rows("""
            UPDATE approvals a SET used_at = coalesce(used_at, now()) WHERE id = @id AND decision = 'approved' AND (@again OR used_at IS NULL) AND decided_at + make_interval(mins => minutes) > now()
              AND NOT EXISTS (SELECT 1 FROM blocked_phones b WHERE b.phone = a.phone)
            RETURNING phone, person, reference, decided_by, CASE WHEN decided_at > now() - interval '15 minutes' THEN minutes * 60 ELSE ceil(extract(epoch FROM decided_at + make_interval(mins => minutes) - now()))::int END AS seconds
            """, ("id", id), ("again", again));
        return rows.Count == 0 ? null : await grants.Create(visit with { Reference = (string?)rows[0]["reference"] }, (string)rows[0]["phone"]!, (string)rows[0]["phone"]!, (string?)rows[0]["person"], (int)rows[0]["seconds"]!, (string?)rows[0]["decided_by"]);
    }

    public static void Map(RouteGroupBuilder branch)
    {
        branch.MapGet("/approvals", async (HttpContext http, Db db) => await db.Rows($"""
            SELECT id, site, phone, person, reference, created_at AS created, expires_at AS expires, minutes, decided_by AS "decidedBy", decided_at AS decided, used_at AS used,
                   CASE WHEN decision IS NOT NULL THEN decision WHEN expires_at > now() THEN 'waiting' ELSE 'expired' END AS state
            FROM approvals g WHERE {Admin.Mine} ORDER BY (decision IS NULL AND expires_at > now()) DESC, created_at DESC LIMIT 100
            """, ("sites", Staff.Sites(http))));
        branch.MapPost("/approvals/{id}", async (HttpContext http, Guid id, Answer answer, Db db) =>
        {
            if (answer.Approve is not { } yes || yes && !Grants.Limits.Contains(answer.Minutes)) return Results.BadRequest(new { error = "Süreyi listeden seçin." });
            var phone = await db.Scalar<string>($"""
                UPDATE approvals g SET decision = @d, minutes = @m, decided_by = @w, decided_at = now() WHERE id = @id AND decision IS NULL AND expires_at > now() AND {Admin.Mine} RETURNING phone
                """, ("d", yes ? "approved" : "rejected"), ("m", yes ? answer.Minutes : null), ("w", Staff.Who(http).Name), ("id", id), ("sites", Staff.Sites(http)));
            http.Items[Audit.Subject] = phone;
            return phone is not null ? Results.NoContent() : Results.BadRequest(new { error = "Bu istek zaten yanıtlanmış veya süresi dolmuş." });
        });
    }
}
