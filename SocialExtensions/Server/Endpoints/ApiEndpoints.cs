using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using SocialExtensions.Server.Services;

namespace SocialExtensions.Server.Endpoints;

public static partial class ApiEndpoints
{
    public const string UserIdItem = "sx.userId";

    // Request bodies. Unknown fields are ignored; everything is validated by hand.
    public sealed record ChallengeRequest(string? UserId);
    public sealed record VerifyRequest(string? ChallengeId);
    public sealed record IdsRequest(List<string?>? UserIds);
    public sealed record PresenceRequest(string? InviteStatus);
    public sealed record FriendsRequest(List<string?>? FriendIds);
    public sealed record ReportRequest(string? ImageId, string? Reason, string? Note);
    public sealed record Sighting(string? UserId, bool IsNewUser);
    public sealed record SightingsRequest(List<Sighting?>? Players);

    [GeneratedRegex("^([A-Za-z0-9_-]{22})\\.(png|jpg)\\z")]
    private static partial Regex ImageNameRegex();

    private static IResult Error(int status, string code, string? message = null) =>
        Results.Json(new { error = code, message = message ?? code }, statusCode: status);

    private static string Me(HttpContext ctx) => (string)ctx.Items[UserIdItem]!;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        // ---------- Auth (anonymous) ----------

        api.MapPost("/auth/challenge", (ChallengeRequest req, AuthService auth) =>
        {
            var userId = Util.NormalizeUserId(req.UserId);
            if (userId == null) return Error(400, "invalid_user_id");
            var ch = auth.CreateChallenge(userId);
            return Results.Ok(new { challengeId = ch.ChallengeId, code = ch.Code, expiresAt = ch.ExpiresAt });
        }).RequireRateLimiting("auth");

        api.MapPost("/auth/verify", async (VerifyRequest req, AuthService auth, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.ChallengeId)) return Error(400, "invalid_challenge");
            var (session, err) = await auth.VerifyAsync(req.ChallengeId, ct);
            return err switch
            {
                VerifyError.None => Results.Ok(new { token = session!.Token, userId = session.UserId, username = session.Username, expiresAt = session.ExpiresAt }),
                VerifyError.NotFound => Error(404, "challenge_not_found"),
                VerifyError.Expired => Error(410, "challenge_expired"),
                VerifyError.BioMismatch => Error(403, "bio_mismatch", "The code was not found in the account's bio."),
                _ => Error(503, "cvr_unavailable", "Couldn't reach the ChilloutVR API. Try again later."),
            };
        }).RequireRateLimiting("auth");

        // ---------- Authenticated ----------

        var authed = api.MapGroup("").AddEndpointFilter(async (ctx, next) =>
        {
            var auth = ctx.HttpContext.RequestServices.GetRequiredService<AuthService>();
            var userId = auth.Authenticate(ctx.HttpContext.Request.Headers.Authorization.ToString());
            if (userId == null) return Error(401, "unauthorized");
            ctx.HttpContext.Items[UserIdItem] = userId;
            return await next(ctx);
        }).RequireRateLimiting("user");

        authed.MapPost("/auth/logout", (HttpContext ctx, AuthService auth) =>
        {
            auth.Logout(ctx.Request.Headers.Authorization.ToString());
            return Results.NoContent();
        });

        authed.MapGet("/me", (HttpContext ctx, SocialService s) => Results.Ok(s.GetMe(Me(ctx))));

        authed.MapDelete("/me", (HttpContext ctx, SocialService s) =>
        {
            s.DeleteAccount(Me(ctx));
            return Results.NoContent();
        });

        authed.MapPost("/me/banner", async (HttpContext ctx, SocialService s, IOptions<SxOptions> o) =>
        {
            var max = o.Value.MaxUploadBytes;
            var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = max + 64 * 1024;
            if (ctx.Request.ContentLength > max + 64 * 1024) return Error(413, "too_large");
            if (!ctx.Request.HasFormContentType) return Error(400, "expected_multipart");

            IFormFile? file;
            try
            {
                var form = await ctx.Request.ReadFormAsync(new FormOptions
                {
                    MultipartBodyLengthLimit = max,
                    ValueCountLimit = 8,
                    KeyLengthLimit = 64,
                }, ctx.RequestAborted);
                file = form.Files.GetFile("file");
            }
            catch (InvalidDataException) { return Error(413, "too_large"); }
            catch (BadHttpRequestException) { return Error(413, "too_large"); }

            if (file == null || file.Length == 0) return Error(400, "missing_file");
            if (file.Length > max) return Error(413, "too_large");

            byte[] data;
            using (var ms = new MemoryStream((int)file.Length))
            {
                await file.CopyToAsync(ms, ctx.RequestAborted);
                data = ms.ToArray();
            }

            var (img, err, detail) = s.UploadBanner(Me(ctx), data);
            return err switch
            {
                UploadError.None => Results.Ok(new { imageId = img!.Id, url = s.ImageUrl(img.Id, img.Ext), width = img.Width, height = img.Height, frames = img.Frames }),
                UploadError.Blocked => Error(403, detail),
                UploadError.RateLimited => Error(429, detail),
                _ => Error(422, "invalid_image", detail),
            };
        }).RequireRateLimiting("upload");

        authed.MapDelete("/me/banner", (HttpContext ctx, SocialService s) =>
        {
            s.RemoveBanner(Me(ctx));
            return Results.NoContent();
        });

        authed.MapPut("/me/presence", (HttpContext ctx, PresenceRequest req, SocialService s) =>
        {
            string? status = req.InviteStatus;
            if (status != null && !InviteStatuses.All.Contains(status)) return Error(400, "invalid_status");
            s.SetPresence(Me(ctx), status);
            return Results.NoContent();
        });

        authed.MapPut("/me/friends", (HttpContext ctx, FriendsRequest req, SocialService s) =>
        {
            if (req.FriendIds == null) return Error(400, "missing_friend_ids");
            if (req.FriendIds.Count > 5000) return Error(400, "too_many_friends");
            s.SetFriends(Me(ctx), Util.NormalizeUserIds(req.FriendIds, 5000));
            return Results.NoContent();
        });

        authed.MapPost("/presence/query", (HttpContext ctx, IdsRequest req, SocialService s) =>
        {
            if (req.UserIds == null || req.UserIds.Count > 500) return Error(400, "invalid_user_ids");
            return Results.Ok(new { statuses = s.QueryPresence(Me(ctx), Util.NormalizeUserIds(req.UserIds, 500)) });
        });

        authed.MapPost("/decorations/query", (IdsRequest req, SocialService s) =>
        {
            if (req.UserIds == null || req.UserIds.Count > 200) return Error(400, "invalid_user_ids");
            return Results.Ok(new { users = s.QueryDecorations(Util.NormalizeUserIds(req.UserIds, 200)) });
        });

        authed.MapPost("/sightings", (HttpContext ctx, SightingsRequest req, SocialService s) =>
        {
            if (req.Players == null || req.Players.Count > 100) return Error(400, "invalid_players");
            var list = new List<(string, bool)>();
            var seen = new HashSet<string>();
            foreach (var p in req.Players)
            {
                var id = Util.NormalizeUserId(p?.UserId);
                if (id != null && seen.Add(id)) list.Add((id, p!.IsNewUser));
            }
            return s.RecordSightings(Me(ctx), list) ? Results.NoContent() : Error(403, "banned");
        });

        authed.MapPost("/reports", (HttpContext ctx, ReportRequest req, SocialService s) =>
        {
            if (string.IsNullOrEmpty(req.ImageId) || req.ImageId.Length > 64) return Error(400, "invalid_image_id");
            if (req.Reason == null || !ReportReasons.All.Contains(req.Reason)) return Error(400, "invalid_reason");
            var note = (req.Note ?? "").Trim();
            if (note.Length > 300) note = note[..300];
            return s.Report(Me(ctx), req.ImageId, req.Reason, note) switch
            {
                ReportError.None => Results.Ok(new { status = "reported" }),
                ReportError.AlreadyReported => Results.Ok(new { status = "already_reported" }),
                ReportError.NotFound => Error(404, "image_not_found"),
                ReportError.OwnImage => Error(400, "own_image"),
                _ => Error(403, "banned"),
            };
        });

        // ---------- Public image serving ----------

        app.MapGet("/i/{name}", (string name, HttpContext ctx, Db db, SocialService s) =>
        {
            var m = ImageNameRegex().Match(name);
            if (!m.Success) return Results.NotFound();
            using var c = db.Open();
            var img = SocialService.GetImage(c, m.Groups[1].Value);
            if (img == null || img.Status != "active" || img.Ext != m.Groups[2].Value) return Results.NotFound();
            var path = s.ImagePath(img.Id, img.Ext);
            if (!File.Exists(path)) return Results.NotFound();
            // Short cache so moderation removals propagate through a CDN quickly.
            ctx.Response.Headers.CacheControl = "public, max-age=300";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            return Results.File(path, img.ContentType);
        }).RequireRateLimiting("images");

        app.MapGet("/health", () => Results.Ok(new { ok = true }));
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}
