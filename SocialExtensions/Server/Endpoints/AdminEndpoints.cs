using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using SocialExtensions.Server.Services;

namespace SocialExtensions.Server.Endpoints;

/// <summary>
/// Moderation panel. Server-rendered HTML, no JavaScript. Every dynamic value goes through H() (HTML-encode).
/// Login: shared admin password + the moderator's name (recorded in the audit log).
/// Every POST carries a per-session CSRF token; the session cookie is HttpOnly + SameSite=Strict.
/// </summary>
public static class AdminEndpoints
{
    private const string Cookie = "sx_admin";
    private const int SessionHours = 12;

    private sealed record AdminSession(string Actor, string Csrf);

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string Time(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC";

    private static AdminSession? GetSession(HttpContext ctx, Db db, TimeProvider time)
    {
        var token = ctx.Request.Cookies[Cookie];
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        using var c = db.Open();
        using var cmd = Db.Cmd(c, "SELECT actor, csrf FROM admin_sessions WHERE token_hash=@h AND expires_at>@now",
            ("@h", Util.Sha256Hex(token)), ("@now", Util.Now(time)));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new AdminSession(r.GetString(0), r.GetString(1)) : null;
    }

    private static IResult Page(HttpContext ctx, string title, string body, AdminSession? s)
    {
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers.CacheControl = "no-store";
        var nav = s == null ? "" : $"""
            <nav><a href="/admin">Report queue</a> · <a href="/admin/users">Users</a> · <a href="/admin/audit">Audit log</a>
            <form method="post" action="/admin/logout" class="inline">{Csrf(s)}<button>Log out ({H(s.Actor)})</button></form></nav>
            """;
        var html = $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><title>{{H(title)}} · Social Extensions</title>
            <style>
            body{font-family:system-ui,sans-serif;background:#16161a;color:#e8e8ec;margin:0;padding:20px 28px;max-width:1200px}
            a{color:#7fb6ff} h1{font-size:1.4em} nav{margin-bottom:18px;display:flex;gap:10px;align-items:center}
            .card{background:#202027;border:1px solid #33333d;border-radius:8px;padding:14px;margin:12px 0}
            .row{display:flex;gap:16px;align-items:flex-start;flex-wrap:wrap}
            img.preview{max-width:420px;max-height:220px;background:#000;border-radius:4px}
            table{border-collapse:collapse;width:100%} td,th{border-bottom:1px solid #33333d;padding:6px;text-align:left;vertical-align:top}
            button{background:#2e2e38;color:#fff;border:1px solid #4a4a58;border-radius:5px;padding:5px 10px;cursor:pointer}
            button.danger{background:#6a1d1d;border-color:#a33} input,select{background:#111;color:#eee;border:1px solid #444;border-radius:4px;padding:5px}
            form.inline{display:inline} .muted{color:#9a9aa6;font-size:.9em} .tag{padding:2px 6px;border-radius:4px;background:#33333d;font-size:.85em}
            .tag.banned{background:#6a1d1d} .tag.hidden{background:#6a501d} .err{color:#ff8a8a}
            </style></head><body>{{nav}}<h1>{{H(title)}}</h1>{{body}}</body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static string Csrf(AdminSession s) => $"<input type=\"hidden\" name=\"csrf\" value=\"{H(s.Csrf)}\">";

    /// <summary>Validates session + CSRF for a POST. Returns the session or null.</summary>
    private static async Task<(AdminSession? Session, IFormCollection? Form)> Post(HttpContext ctx, Db db, TimeProvider time)
    {
        var s = GetSession(ctx, db, time);
        if (s == null || !ctx.Request.HasFormContentType) return (null, null);
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var csrf = form["csrf"].ToString();
        if (csrf.Length == 0 || !Util.FixedTimeEquals(csrf, s.Csrf)) return (null, null);
        return (s, form);
    }

    private static IResult Back(string to) => Results.Redirect(to);

    private static bool SafeId(string id) => id.Length is > 0 and <= 64 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public static void Map(WebApplication app)
    {
        var admin = app.MapGroup("/admin");

        admin.MapGet("/login", (HttpContext ctx) => Page(ctx, "Moderator login", LoginForm(null), null));

        admin.MapPost("/login", async (HttpContext ctx, Db db, IOptions<SxOptions> o, TimeProvider time) =>
        {
            if (!ctx.Request.HasFormContentType) return Page(ctx, "Moderator login", LoginForm("Bad request."), null);
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            var name = form["name"].ToString().Trim();
            var pw = form["password"].ToString();
            if (name.Length is 0 or > 40) return Page(ctx, "Moderator login", LoginForm("Enter your name (max 40 characters)."), null);
            if (!Util.FixedTimeEquals(pw, o.Value.AdminPassword))
                return Page(ctx, "Moderator login", LoginForm("Wrong password."), null);

            var token = Util.RandomId(32);
            long now = Util.Now(time);
            using (var c = db.Open())
                Db.Exec(c, "INSERT INTO admin_sessions(token_hash, csrf, actor, created_at, expires_at) VALUES(@h, @c, @a, @now, @exp)",
                    ("@h", Util.Sha256Hex(token)), ("@c", Util.RandomId(24)), ("@a", name), ("@now", now), ("@exp", now + SessionHours * 3600L));
            ctx.Response.Cookies.Append(Cookie, token, new CookieOptions
            {
                HttpOnly = true,
                // Behind a TLS-terminating proxy the request itself may be plain HTTP; an https PublicBaseUrl
                // means browsers always reach us over TLS, so the cookie must never travel without it.
                Secure = ctx.Request.IsHttps
                    || ctx.RequestServices.GetRequiredService<IOptions<SxOptions>>().Value.PublicBaseUrl.StartsWith("https://", StringComparison.Ordinal),
                SameSite = SameSiteMode.Strict,
                Path = "/admin",
                MaxAge = TimeSpan.FromHours(SessionHours),
            });
            return Back("/admin");
        }).RequireRateLimiting("admin-login");

        admin.MapPost("/logout", async (HttpContext ctx, Db db, TimeProvider time) =>
        {
            var (s, _) = await Post(ctx, db, time);
            if (s != null)
            {
                using var c = db.Open();
                Db.Exec(c, "DELETE FROM admin_sessions WHERE token_hash=@h", ("@h", Util.Sha256Hex(ctx.Request.Cookies[Cookie]!)));
            }
            ctx.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/admin" });
            return Back("/admin/login");
        });

        // ---------- Report queue ----------

        admin.MapGet("", (HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var s = GetSession(ctx, db, time);
            if (s == null) return Back("/admin/login");
            var queue = mod.ReportQueue();
            var sb = new StringBuilder();
            if (queue.Count == 0) sb.Append("<p class=\"muted\">No open reports. 🎉</p>");
            foreach (var q in queue)
            {
                var img = q.Image;
                sb.Append("<div class=\"card\"><div class=\"row\">");
                sb.Append(img.Status is "removed" or "purged"
                    ? "<div class=\"muted\">[image file deleted]</div>"
                    : $"<img class=\"preview\" src=\"/admin/img/{H(img.Id)}\" alt=\"\">");
                sb.Append("<div>");
                sb.Append($"<div><b>Owner:</b> <a href=\"/admin/users/{H(img.OwnerId)}\">{H(q.OwnerName == "" ? img.OwnerId : q.OwnerName)}</a> ");
                if (q.OwnerBanned) sb.Append("<span class=\"tag banned\">banned</span> ");
                sb.Append($"<span class=\"tag {H(img.Status)}\">{H(img.Status)}</span></div>");
                sb.Append($"<div class=\"muted\">{img.Width}×{img.Height}, {img.Frames} frame(s), {img.Bytes / 1024} KiB, uploaded {Time(img.CreatedAt)}</div>");
                sb.Append($"<p><b>{q.OpenReports} open report(s):</b></p><table><tr><th>Reporter</th><th>Reason</th><th>Note</th><th>When</th></tr>");
                foreach (var r in q.Reports)
                    sb.Append($"<tr><td><a href=\"/admin/users/{H(r.ReporterId)}\">{H(r.ReporterName == "" ? r.ReporterId : r.ReporterName)}</a> <span class=\"muted\">({r.ReporterTotal} filed, {r.ReporterDismissed} dismissed)</span></td><td>{H(r.Reason)}</td><td>{H(r.Note)}</td><td>{Time(r.At)}</td></tr>");
                sb.Append("</table><p>");
                sb.Append($"<form method=\"post\" action=\"/admin/images/{H(img.Id)}/dismiss\" class=\"inline\">{Csrf(s)}<button>Dismiss (image is fine)</button></form> ");
                sb.Append($"<form method=\"post\" action=\"/admin/images/{H(img.Id)}/remove\" class=\"inline\">{Csrf(s)}<input name=\"reason\" placeholder=\"reason\" maxlength=\"200\"> <button class=\"danger\">Remove image</button></form> ");
                if (!q.OwnerBanned)
                    sb.Append($"<form method=\"post\" action=\"/admin/users/{H(img.OwnerId)}/ban\" class=\"inline\">{Csrf(s)}<input name=\"reason\" placeholder=\"ban reason\" maxlength=\"200\" required> <button class=\"danger\">Ban owner</button></form>");
                sb.Append("</p></div></div></div>");
            }
            return Page(ctx, "Report queue", sb.ToString(), s);
        });

        // Admin-only preview: serves images in any state (hidden, replaced) as long as the file exists.
        admin.MapGet("/img/{id}", (string id, HttpContext ctx, Db db, TimeProvider time, SocialService social) =>
        {
            if (GetSession(ctx, db, time) == null || !SafeId(id)) return Results.NotFound();
            using var c = db.Open();
            var img = SocialService.GetImage(c, id);
            if (img == null) return Results.NotFound();
            var path = social.ImagePath(img.Id, img.Ext);
            if (!File.Exists(path)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            return Results.File(path, img.ContentType);
        });

        admin.MapPost("/images/{id}/dismiss", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, _) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            if (SafeId(id)) mod.Dismiss(id, s.Actor);
            return Back("/admin");
        });

        admin.MapPost("/images/{id}/remove", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, form) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            if (SafeId(id)) mod.RemoveImage(id, s.Actor, Trunc(form!["reason"].ToString(), 200));
            return Back(Return(form!, "/admin"));
        });

        // ---------- Users ----------

        admin.MapGet("/users", (HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var s = GetSession(ctx, db, time);
            if (s == null) return Back("/admin/login");
            var q = ctx.Request.Query["q"].ToString();
            var sb = new StringBuilder();
            sb.Append($"<form method=\"get\" action=\"/admin/users\"><input name=\"q\" value=\"{H(q)}\" placeholder=\"username or user id\" maxlength=\"64\"> <button>Search</button></form>");
            sb.Append("<p class=\"muted\">To ban someone who never used the mod, open <code>/admin/users/&lt;their CVR user id&gt;</code>.</p>");
            var trustedList = mod.TrustedReporters();
            sb.Append("<h2>Trusted reporters</h2>");
            if (trustedList.Count == 0)
                sb.Append("<p class=\"muted\">None. Open a user's page to make them one: when they see someone without the New User tag, that clears them.</p>");
            else
            {
                sb.Append("<p>");
                foreach (var t in trustedList)
                    sb.Append($"<a href=\"/admin/users/{H(t.UserId)}\">{H(t.Username == "" ? t.UserId : t.Username)}</a> ");
                sb.Append("</p>");
            }
            if (q.Trim().Length > 0)
            {
                var users = mod.SearchUsers(q.Length > 64 ? q[..64] : q);
                sb.Append("<table><tr><th>User</th><th>Id</th><th>Status</th></tr>");
                foreach (var u in users)
                    sb.Append($"<tr><td><a href=\"/admin/users/{H(u.UserId)}\">{H(u.Username)}</a></td><td class=\"muted\">{H(u.UserId)}</td><td>{(u.Banned ? "<span class=\"tag banned\">banned</span>" : "")}</td></tr>");
                sb.Append("</table>");
                if (users.Count == 0) sb.Append("<p class=\"muted\">No matches.</p>");
            }
            return Page(ctx, "Users", sb.ToString(), s);
        });

        admin.MapGet("/users/{id}", (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod, SocialService social) =>
        {
            var s = GetSession(ctx, db, time);
            if (s == null) return Back("/admin/login");
            var userId = Util.NormalizeUserId(id);
            if (userId == null) return Page(ctx, "User", "<p class=\"err\">Not a valid CVR user id.</p>", s);
            var self = $"/admin/users/{userId}";
            var sb = new StringBuilder();
            UserRow? u;
            UploadEligibility? elig = null;
            using (var c = db.Open())
            {
                u = SocialService.GetUser(c, userId);
                if (u != null) elig = social.GetUploadEligibility(c, u);
            }
            if (u == null)
            {
                sb.Append($"<p>No Social Extensions account for <code>{H(userId)}</code>.</p>");
                sb.Append($"<form method=\"post\" action=\"{self}/ban\">{Csrf(s)}<input type=\"hidden\" name=\"return\" value=\"{self}\"><input name=\"reason\" placeholder=\"ban reason\" maxlength=\"200\" required> <button class=\"danger\">Ban pre-emptively</button></form>");
                return Page(ctx, "User", sb.ToString(), s);
            }

            sb.Append("<div class=\"card\">");
            sb.Append($"<div><b>{H(u.Username)}</b> <span class=\"muted\">{H(u.UserId)}</span></div>");
            sb.Append($"<div class=\"muted\">First verified {Time(u.FirstVerifiedAt)}</div>");
            if (u.Banned) sb.Append($"<p><span class=\"tag banned\">banned</span> {H(u.BanReason)}</p>");
            sb.Append($"<p>Uploads: {(elig!.Allowed ? "allowed" : H(elig.Reason) + (elig.UnlockAt is long t ? " until " + Time(t) : ""))}</p>");
            using (var c2 = db.Open()) u = SocialService.GetUser(c2, userId) ?? u; // eligibility may have just recorded the proof
            sb.Append(u.ConfirmedNotNewAt is long cn
                ? $"<p class=\"muted\">Seen without the New User tag (confirmed {Time(cn)}).</p>"
                : "<p class=\"muted\">Not yet seen without the New User tag by another mod user. Set New-user status to <i>Never new</i> to vouch for them yourself.</p>");
            var ov = u.NewUserOverride switch { null => "auto", 0 => "not_new", _ => "new" };
            sb.Append($"""
                <form method="post" action="{self}/override">{Csrf(s)}New-user status:
                <select name="value">
                <option value="auto"{(ov == "auto" ? " selected" : "")}>Automatic (peer sightings + wait period)</option>
                <option value="not_new"{(ov == "not_new" ? " selected" : "")}>Never new (bypasses wait period)</option>
                <option value="new"{(ov == "new" ? " selected" : "")}>Always new (blocks uploads)</option>
                </select> <button>Save</button></form>
                """);
            sb.Append(u.TrustedReporter
                ? $"<p><span class=\"tag\">trusted reporter</span> When they see someone without the New User tag, that clears them. <form method=\"post\" action=\"{self}/trusted\" class=\"inline\">{Csrf(s)}<input type=\"hidden\" name=\"value\" value=\"no\"><button>Remove trusted reporter</button></form></p>"
                : $"<p><form method=\"post\" action=\"{self}/trusted\">{Csrf(s)}<input type=\"hidden\" name=\"value\" value=\"yes\"><button>Make trusted reporter</button> <span class=\"muted\">When they see someone without the New User tag, that clears them straight away, whatever other players report. Their New User sightings count like anyone else's.</span></form></p>");
            sb.Append(u.ReportBlocked
                ? $"<p><span class=\"tag banned\">blocked from reporting</span> Their reports are silently ignored. <form method=\"post\" action=\"{self}/report-block\" class=\"inline\">{Csrf(s)}<input type=\"hidden\" name=\"value\" value=\"unblock\"><button>Allow reporting again</button></form></p>"
                : $"<p><form method=\"post\" action=\"{self}/report-block\">{Csrf(s)}<input type=\"hidden\" name=\"value\" value=\"block\"><button class=\"danger\">Block from reporting</button> <span class=\"muted\">Their reports get silently ignored, and their open reports are thrown out (un-hiding banners hidden only because of them).</span></form></p>");
            sb.Append(u.Banned
                ? $"<p><form method=\"post\" action=\"{self}/unban\">{Csrf(s)}<button>Unban</button></form></p>"
                : $"<p><form method=\"post\" action=\"{self}/ban\">{Csrf(s)}<input type=\"hidden\" name=\"return\" value=\"{self}\"><input name=\"reason\" placeholder=\"ban reason\" maxlength=\"200\" required> <button class=\"danger\">Ban (deletes all their images)</button></form></p>");
            sb.Append("</div>");

            sb.Append("<h2>Images</h2><div class=\"row\">");
            var images = mod.UserImages(userId);
            if (images.Count == 0) sb.Append("<p class=\"muted\">None.</p>");
            foreach (var img in images)
            {
                sb.Append("<div class=\"card\">");
                sb.Append(img.Status is "removed" or "purged" ? "<div class=\"muted\">[deleted]</div>" : $"<img class=\"preview\" src=\"/admin/img/{H(img.Id)}\" alt=\"\">");
                sb.Append($"<div><span class=\"tag {H(img.Status)}\">{H(img.Status)}</span> <span class=\"muted\">{Time(img.CreatedAt)}</span></div>");
                if (img.Status is not ("removed" or "purged"))
                    sb.Append($"<form method=\"post\" action=\"/admin/images/{H(img.Id)}/remove\">{Csrf(s)}<input type=\"hidden\" name=\"return\" value=\"{self}\"><input name=\"reason\" placeholder=\"reason\" maxlength=\"200\"> <button class=\"danger\">Remove</button></form>");
                sb.Append("</div>");
            }
            sb.Append("</div><h2>Reports filed by this user</h2>");
            var filed = mod.ReportsFiledBy(userId);
            if (filed.Count == 0) sb.Append("<p class=\"muted\">None.</p>");
            else
            {
                sb.Append("<table><tr><th>Image</th><th>Reason</th><th>When</th><th>Outcome</th></tr>");
                foreach (var f in filed)
                    sb.Append($"<tr><td class=\"muted\">{H(f.ImageId)}</td><td>{H(f.Reason)}</td><td>{Time(f.At)}</td><td>{H(f.Resolution ?? "open")}</td></tr>");
                sb.Append("</table>");
            }
            return Page(ctx, u.Username == "" ? "User" : u.Username, sb.ToString(), s);
        });

        admin.MapPost("/users/{id}/ban", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, form) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            var userId = Util.NormalizeUserId(id);
            var reason = Trunc(form!["reason"].ToString().Trim(), 200);
            if (userId != null && reason.Length > 0) mod.Ban(userId, s.Actor, reason);
            return Back(Return(form, "/admin"));
        });

        admin.MapPost("/users/{id}/unban", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, _) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            var userId = Util.NormalizeUserId(id);
            if (userId != null) mod.Unban(userId, s.Actor);
            return Back($"/admin/users/{userId}");
        });

        admin.MapPost("/users/{id}/override", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, form) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            var userId = Util.NormalizeUserId(id);
            int? value = form!["value"].ToString() switch { "not_new" => 0, "new" => 1, _ => null };
            if (userId != null) mod.SetNewUserOverride(userId, value, s.Actor);
            return Back($"/admin/users/{userId}");
        });

        admin.MapPost("/users/{id}/trusted", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, form) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            var userId = Util.NormalizeUserId(id);
            var value = form!["value"].ToString();
            if (userId != null && value is "yes" or "no") mod.SetTrustedReporter(userId, value == "yes", s.Actor);
            return Back($"/admin/users/{userId}");
        });

        admin.MapPost("/users/{id}/report-block", async (string id, HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var (s, form) = await Post(ctx, db, time);
            if (s == null) return Results.StatusCode(403);
            var userId = Util.NormalizeUserId(id);
            var value = form!["value"].ToString();
            if (userId != null && value is "block" or "unblock") mod.SetReportBlocked(userId, value == "block", s.Actor);
            return Back($"/admin/users/{userId}");
        });

        admin.MapGet("/audit", (HttpContext ctx, Db db, TimeProvider time, ModerationService mod) =>
        {
            var s = GetSession(ctx, db, time);
            if (s == null) return Back("/admin/login");
            var sb = new StringBuilder("<table><tr><th>When</th><th>Moderator</th><th>Action</th><th>Target</th><th>Detail</th></tr>");
            foreach (var e in mod.AuditLog())
                sb.Append($"<tr><td>{Time(e.At)}</td><td>{H(e.Actor)}</td><td>{H(e.Action)}</td><td class=\"muted\">{H(e.Target)}</td><td>{H(e.Detail)}</td></tr>");
            sb.Append("</table>");
            return Page(ctx, "Audit log", sb.ToString(), s);
        });
    }

    private static string LoginForm(string? error) => $"""
        {(error == null ? "" : $"<p class=\"err\">{H(error)}</p>")}
        <form method="post" action="/admin/login" class="card">
        <p><input name="name" placeholder="Your name (for the audit log)" maxlength="40" required></p>
        <p><input name="password" type="password" placeholder="Admin password" required></p>
        <p><button>Log in</button></p></form>
        """;

    private static string Trunc(string s, int max) => s.Length > max ? s[..max] : s;

    /// <summary>Only same-panel relative redirects are allowed (no open redirect).</summary>
    private static string Return(IFormCollection form, string fallback)
    {
        var r = form["return"].ToString();
        return r.StartsWith("/admin/", StringComparison.Ordinal) && !r.Contains("//") && !r.Contains('\\') && r.Length < 200 ? r : fallback;
    }
}
