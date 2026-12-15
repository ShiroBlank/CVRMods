using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ImageMagick;
using SocialExtensions.Server.Services;
using Xunit;

namespace SocialExtensions.Server.Tests;

public class AuthTests
{
    [Fact]
    public async Task Verify_with_code_in_bio_issues_working_session()
    {
        using var f = new SxFactory();
        var u = await f.Login("Alice");
        var me = await (await u.Client.GetAsync("/api/v1/me")).Json();
        Assert.Equal(u.Id, me.GetProperty("userId").GetString());
        Assert.Equal("Alice", me.GetProperty("username").GetString());
    }

    [Fact]
    public async Task Verify_fails_when_code_not_in_bio()
    {
        using var f = new SxFactory();
        var id = Guid.NewGuid().ToString();
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id })).Json();
        f.Cvr.Profiles[id] = new CvrProfile(id, "Mallory", "no code here");
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Verify_fails_when_profile_id_differs()
    {
        // Attacker requests a challenge for the victim but the API answers with a different account.
        using var f = new SxFactory();
        var victim = Guid.NewGuid().ToString();
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = victim })).Json();
        f.Cvr.Profiles[victim] = new CvrProfile(Guid.NewGuid().ToString(), "Other", ch.GetProperty("code").GetString()!);
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Challenge_cannot_be_replayed()
    {
        using var f = new SxFactory();
        var id = Guid.NewGuid().ToString();
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id })).Json();
        f.Cvr.Profiles[id] = new CvrProfile(id, "A", ch.GetProperty("code").GetString()!);
        var body = new { challengeId = ch.GetProperty("challengeId").GetString() };
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/api/v1/auth/verify", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/v1/auth/verify", body)).StatusCode);
    }

    [Fact]
    public async Task Expired_challenge_is_rejected()
    {
        using var f = new SxFactory();
        var id = Guid.NewGuid().ToString();
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id })).Json();
        f.Cvr.Profiles[id] = new CvrProfile(id, "A", ch.GetProperty("code").GetString()!);
        f.Time.Advance(TimeSpan.FromMinutes(6));
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.Gone, r.StatusCode);
    }

    [Fact]
    public async Task Cvr_api_down_returns_503_not_403()
    {
        using var f = new SxFactory();
        f.Cvr.Down = true;
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = Guid.NewGuid().ToString() })).Json();
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
    }

    [Fact]
    public async Task Invalid_user_id_and_missing_or_bad_tokens_are_rejected()
    {
        using var f = new SxFactory();
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = "../../etc" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);
        c.DefaultRequestHeaders.Authorization = new("Bearer", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Session_expires_after_configured_days()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        f.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(HttpStatusCode.Unauthorized, (await u.Client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_token()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        Assert.Equal(HttpStatusCode.NoContent, (await u.Client.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await u.Client.GetAsync("/api/v1/me")).StatusCode);
    }
}

public class UploadTests
{
    [Fact]
    public async Task Png_upload_is_served_and_listed()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var r = await u.Client.Upload(Images.Png());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await r.Json();
        var url = j.GetProperty("url").GetString()!;
        Assert.StartsWith("https://sx.test/i/", url);
        Assert.EndsWith(".png", url);

        var img = await f.CreateClient().GetAsync(new Uri(url).AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Equal("image/png", img.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", img.Headers.GetValues("X-Content-Type-Options").Single());

        var deco = await (await u.Client.PostAsJsonAsync("/api/v1/decorations/query", new { userIds = new[] { u.Id } })).Json();
        Assert.Equal(url, deco.GetProperty("users").GetProperty(u.Id).GetProperty("banner").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Jpeg_metadata_is_stripped()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var input = Images.JpegWithGps();
        Assert.Contains("SECRET-ARTIST", Encoding.Latin1.GetString(input)); // sanity: the input really has it
        var j = await (await u.Client.Upload(input, "a.jpg")).Json();
        var bytes = await f.CreateClient().GetByteArrayAsync(new Uri(j.GetProperty("url").GetString()!).AbsolutePath);
        var text = Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain("SECRET-ARTIST", text);
        Assert.DoesNotContain("SECRET-COMMENT", text);
        using var img = new MagickImage(bytes);
        Assert.Null(img.GetExifProfile());
    }

    [Fact]
    public async Task Gif_uploads_are_rejected()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var r = await u.Client.Upload(Images.Gif(3), "a.gif");
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var j = await r.Json();
        Assert.Equal("invalid_image", j.GetProperty("error").GetString());
        Assert.Equal("UnsupportedFormat", j.GetProperty("message").GetString());
        var me = await (await u.Client.GetAsync("/api/v1/me")).Json();
        Assert.Equal(JsonValueKind.Null, me.GetProperty("banner").ValueKind);
    }

    [Fact]
    public async Task Gif_urls_are_not_served()
    {
        using var f = new SxFactory();
        Assert.Equal(HttpStatusCode.NotFound, (await f.CreateClient().GetAsync("/i/AAAAAAAAAAAAAAAAAAAAAA.gif")).StatusCode);
    }

    [Theory]
    [InlineData("not an image at all")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    public async Task Non_images_are_rejected(string content)
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var r = await u.Client.Upload(Encoding.UTF8.GetBytes(content), "evil.png");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("UnsupportedFormat", (await r.Json()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Oversized_dimensions_are_rejected()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var r = await u.Client.Upload(Images.Png(4000, 100));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("TooManyPixels", (await r.Json()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Oversized_file_is_rejected()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var big = new byte[9 * 1024 * 1024];
        Images.Png().CopyTo(big, 0);
        var r = await u.Client.Upload(big);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
    }

    [Fact]
    public async Task Truncated_image_is_rejected_cleanly()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var png = Images.Png();
        var r = await u.Client.Upload(png[..40]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [Fact]
    public async Task Replacing_banner_stops_serving_the_old_one()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var a = (await (await u.Client.Upload(Images.Png())).Json()).GetProperty("url").GetString()!;
        var b = (await (await u.Client.Upload(Images.Png())).Json()).GetProperty("url").GetString()!;
        var anon = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(new Uri(a).AbsolutePath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(new Uri(b).AbsolutePath)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await u.Client.DeleteAsync("/api/v1/me/banner")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(new Uri(b).AbsolutePath)).StatusCode);
    }

    [Fact]
    public async Task Upload_endpoint_limits_bursts_per_minute()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await u.Client.Upload(Images.Png(50 + i, 50))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await u.Client.Upload(Images.Png(60, 60))).StatusCode);
    }

    [Fact]
    public async Task Uploads_are_capped_per_hour()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var s = f.Svc<SocialService>();
        for (int i = 0; i < 10; i++)
            Assert.Equal(UploadError.None, s.UploadBanner(u.Id, Images.Png(50 + i, 50)).Error);
        Assert.Equal(UploadError.RateLimited, s.UploadBanner(u.Id, Images.Png(70, 50)).Error);
        f.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(UploadError.None, s.UploadBanner(u.Id, Images.Png(71, 50)).Error);
    }
}

public class NewUserGateTests
{
    private static async Task<HttpResponseMessage> Sight(SxFactory.User reporter, string subject, bool isNew) =>
        await reporter.Client.PostAsJsonAsync("/api/v1/sightings", new { players = new[] { new { userId = subject, isNewUser = isNew } } });

    private static async Task<string?> UploadBlockReason(SxFactory.User u)
    {
        var me = await (await u.Client.GetAsync("/api/v1/me")).Json();
        var up = me.GetProperty("upload");
        return up.GetProperty("allowed").GetBoolean() ? null : up.GetProperty("reason").GetString();
    }

    [Fact]
    public async Task No_wait_period_by_default()
    {
        using var f = new SxFactory();
        var u = await f.Login(skipWait: false);
        Assert.Null(await UploadBlockReason(u));
        Assert.Equal(HttpStatusCode.OK, (await u.Client.Upload(Images.Png())).StatusCode);
    }

    [Fact]
    public async Task Optional_wait_period_applies_after_first_verification()
    {
        using var f = new SxFactory();
        f.Extra["SX:NewUserWaitDays"] = "3";
        var u = await f.Login(skipWait: false);
        Assert.Equal("wait_period", await UploadBlockReason(u));
        Assert.Equal(HttpStatusCode.Forbidden, (await u.Client.Upload(Images.Png())).StatusCode);
        f.Time.Advance(TimeSpan.FromDays(3) + TimeSpan.FromSeconds(1));
        Assert.Null(await UploadBlockReason(u));
    }

    [Fact]
    public async Task One_reporter_cannot_flag_but_two_can_and_two_later_clear_it()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        f.Time.Advance(TimeSpan.FromDays(4));
        var r1 = await f.Login();
        var r2 = await f.Login();
        var r3 = await f.Login();
        var r4 = await f.Login();

        await Sight(r1, target.Id, true);
        Assert.Null(await UploadBlockReason(target));

        await Sight(r2, target.Id, true);
        Assert.Equal("new_user", await UploadBlockReason(target));

        f.Time.Advance(TimeSpan.FromMinutes(1));
        await Sight(r3, target.Id, false);
        Assert.Equal("new_user", await UploadBlockReason(target));
        await Sight(r4, target.Id, false);
        Assert.Null(await UploadBlockReason(target));
    }

    [Fact]
    public async Task Unflagged_sightings_of_unflagged_users_are_not_stored()
    {
        using var f = new SxFactory();
        var reporter = await f.Login();
        var someone = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.NoContent, (await Sight(reporter, someone, false)).StatusCode);
        using var c = f.Svc<Db>().Open();
        Assert.Equal(0L, (long)Db.Scalar(c, "SELECT COUNT(*) FROM sightings")!);
        await Sight(reporter, someone, true);
        Assert.Equal(1L, (long)Db.Scalar(c, "SELECT COUNT(*) FROM sightings")!);
    }

    [Fact]
    public async Task Sightings_expire_after_window()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        f.Time.Advance(TimeSpan.FromDays(4));
        await Sight(await f.Login(), target.Id, true);
        await Sight(await f.Login(), target.Id, true);
        Assert.Equal("new_user", await UploadBlockReason(target));
        f.Time.Advance(TimeSpan.FromDays(8));
        // The reporters' sessions are still valid (30 days); the sightings are now outside the 7-day window.
        Assert.Null(await UploadBlockReason(target));
    }

    [Fact]
    public async Task Banned_reporters_and_self_reports_do_not_count()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        f.Time.Advance(TimeSpan.FromDays(4));
        var r1 = await f.Login();
        var r2 = await f.Login();
        await Sight(r1, target.Id, true);
        await Sight(target, target.Id, true); // self: ignored
        Assert.Null(await UploadBlockReason(target));
        await Sight(r2, target.Id, true);
        Assert.Equal("new_user", await UploadBlockReason(target));
        f.Svc<ModerationService>().Ban(r2.Id, "test", "false reports");
        Assert.Null(await UploadBlockReason(target));
        Assert.Equal(HttpStatusCode.Forbidden, (await Sight(r2, target.Id, true)).StatusCode);
    }

    [Fact]
    public async Task Admin_override_wins_both_ways()
    {
        using var f = new SxFactory();
        f.Extra["SX:NewUserWaitDays"] = "3";
        var target = await f.Login(skipWait: false);
        var mod = f.Svc<ModerationService>();
        mod.SetNewUserOverride(target.Id, 0, "test");
        Assert.Null(await UploadBlockReason(target)); // bypasses wait period
        mod.SetNewUserOverride(target.Id, 1, "test");
        Assert.Equal("new_user", await UploadBlockReason(target));
        mod.SetNewUserOverride(target.Id, null, "test");
        Assert.Equal("wait_period", await UploadBlockReason(target));
    }
}

public class PresenceTests
{
    [Fact]
    public async Task Status_only_visible_to_mutual_friends()
    {
        using var f = new SxFactory();
        var a = await f.Login();
        var b = await f.Login();
        var stranger = await f.Login();

        Assert.Equal(HttpStatusCode.NoContent, (await a.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = "dnd" })).StatusCode);
        await a.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { b.Id } });

        async Task<JsonElement> Query(SxFactory.User who) =>
            (await (await who.Client.PostAsJsonAsync("/api/v1/presence/query", new { userIds = new[] { a.Id } })).Json()).GetProperty("statuses");

        // b hasn't listed a back yet: one-sided friendship reveals nothing.
        Assert.False((await Query(b)).TryGetProperty(a.Id, out _));
        await b.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { a.Id } });
        Assert.Equal("dnd", (await Query(b)).GetProperty(a.Id).GetString());

        // A stranger claiming friendship one-way gets nothing.
        await stranger.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { a.Id } });
        Assert.False((await Query(stranger)).TryGetProperty(a.Id, out _));

        // a unfriends b -> b loses access.
        await a.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = Array.Empty<string>() });
        Assert.False((await Query(b)).TryGetProperty(a.Id, out _));
    }

    [Fact]
    public async Task Away_status_reaches_mutual_friends_only()
    {
        using var f = new SxFactory();
        var a = await f.Login();
        var b = await f.Login();
        var stranger = await f.Login();
        await a.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { b.Id } });
        await b.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { a.Id } });
        Assert.Equal(HttpStatusCode.NoContent, (await a.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = "away" })).StatusCode);
        var s = (await (await b.Client.PostAsJsonAsync("/api/v1/presence/query", new { userIds = new[] { a.Id } })).Json()).GetProperty("statuses");
        Assert.Equal("away", s.GetProperty(a.Id).GetString());
        var s2 = (await (await stranger.Client.PostAsJsonAsync("/api/v1/presence/query", new { userIds = new[] { a.Id } })).Json()).GetProperty("statuses");
        Assert.False(s2.TryGetProperty(a.Id, out _));
    }

    [Fact]
    public async Task Stale_status_is_hidden_and_invalid_status_rejected()
    {
        using var f = new SxFactory();
        var a = await f.Login();
        var b = await f.Login();
        await a.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { b.Id } });
        await b.Client.PutAsJsonAsync("/api/v1/me/friends", new { friendIds = new[] { a.Id } });
        await a.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = "ask" });
        f.Time.Advance(TimeSpan.FromMinutes(16));
        var s = (await (await b.Client.PostAsJsonAsync("/api/v1/presence/query", new { userIds = new[] { a.Id } })).Json()).GetProperty("statuses");
        Assert.False(s.TryGetProperty(a.Id, out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = "busy" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = (string?)null })).StatusCode);
    }

    [Fact]
    public async Task Presence_query_requires_auth()
    {
        using var f = new SxFactory();
        var r = await f.CreateClient().PostAsJsonAsync("/api/v1/presence/query", new { userIds = new[] { Guid.NewGuid().ToString() } });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}

public class ModerationTests
{
    private static async Task<(SxFactory.User Owner, string ImageId, string Path)> OwnerWithBanner(SxFactory f)
    {
        var owner = await f.Login();
        var j = await (await owner.Client.Upload(Images.Png())).Json();
        return (owner, j.GetProperty("imageId").GetString()!, new Uri(j.GetProperty("url").GetString()!).AbsolutePath);
    }

    private static Task<HttpResponseMessage> ReportImg(SxFactory.User u, string imageId, string reason = "hate") =>
        u.Client.PostAsJsonAsync("/api/v1/reports", new { imageId, reason, note = "test" });

    [Fact]
    public async Task Image_auto_hides_after_three_distinct_reports()
    {
        using var f = new SxFactory();
        var (owner, img, path) = await OwnerWithBanner(f);
        var anon = f.CreateClient();
        for (int i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await ReportImg(await f.Login(), img)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(path)).StatusCode);

        var r3 = await f.Login();
        Assert.Equal(HttpStatusCode.OK, (await ReportImg(r3, img)).StatusCode);
        Assert.Equal("already_reported", (await (await ReportImg(r3, img)).Json()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(path)).StatusCode);
        var deco = await (await r3.Client.PostAsJsonAsync("/api/v1/decorations/query", new { userIds = new[] { owner.Id } })).Json();
        Assert.False(deco.GetProperty("users").TryGetProperty(owner.Id, out _));

        // Dismissing restores it.
        f.Svc<ModerationService>().Dismiss(img, "mod");
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Cannot_report_own_image_or_bad_input()
    {
        using var f = new SxFactory();
        var (owner, img, _) = await OwnerWithBanner(f);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReportImg(owner, img)).StatusCode);
        var other = await f.Login();
        Assert.Equal(HttpStatusCode.BadRequest, (await ReportImg(other, img, "not-a-reason")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReportImg(other, "AAAAAAAAAAAAAAAAAAAAAA")).StatusCode);
    }

    [Fact]
    public async Task Ban_deletes_images_and_blocks_uploads_and_reports()
    {
        using var f = new SxFactory();
        var (owner, img, path) = await OwnerWithBanner(f);
        var file = Path.Combine(f.DataDir, "images", Path.GetFileName(path));
        Assert.True(File.Exists(file));

        f.Svc<ModerationService>().Ban(owner.Id, "mod", "abuse");

        Assert.False(File.Exists(file));
        Assert.Equal(HttpStatusCode.NotFound, (await f.CreateClient().GetAsync(path)).StatusCode);
        var up = await owner.Client.Upload(Images.Png());
        Assert.Equal(HttpStatusCode.Forbidden, up.StatusCode);
        Assert.Equal("banned", (await up.Json()).GetProperty("error").GetString());

        var (_, otherImg, _) = await OwnerWithBanner(f);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReportImg(owner, otherImg)).StatusCode);
    }

    [Fact]
    public async Task Deleting_account_does_not_lift_a_ban()
    {
        using var f = new SxFactory();
        var owner = await f.Login("Evader");
        f.Svc<ModerationService>().Ban(owner.Id, "mod", "abuse");
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.DeleteAsync("/api/v1/me")).StatusCode);

        // Verify again as the same CVR account.
        var c = f.CreateClient();
        var ch = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = owner.Id })).Json();
        f.Cvr.Profiles[owner.Id] = new CvrProfile(owner.Id, "Evader", ch.GetProperty("code").GetString()!);
        var v = await (await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() })).Json();
        c.DefaultRequestHeaders.Authorization = new("Bearer", v.GetProperty("token").GetString());
        var me = await (await c.GetAsync("/api/v1/me")).Json();
        Assert.True(me.GetProperty("banned").GetBoolean());
    }

    [Fact]
    public async Task Deleting_account_wipes_data()
    {
        using var f = new SxFactory();
        var (owner, _, path) = await OwnerWithBanner(f);
        await owner.Client.PutAsJsonAsync("/api/v1/me/presence", new { inviteStatus = "all" });
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.Client.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.CreateClient().GetAsync(path)).StatusCode);
        Assert.Null(f.Svc<SocialService>().GetUser(owner.Id));
    }

    [Fact]
    public async Task Cleanup_purges_replaced_images_after_retention_unless_reported()
    {
        using var f = new SxFactory();
        var owner = await f.Login();
        var reporter = await f.Login();
        var a = await (await owner.Client.Upload(Images.Png())).Json();
        var b = await (await owner.Client.Upload(Images.Png(60, 60))).Json();
        await ReportImg(reporter, b.GetProperty("imageId").GetString()!);
        await owner.Client.Upload(Images.Png(70, 70)); // b now replaced, but with an open report
        string FileOf(JsonElement j) => Path.Combine(f.DataDir, "images", Path.GetFileName(new Uri(j.GetProperty("url").GetString()!).AbsolutePath));

        f.Time.Advance(TimeSpan.FromDays(8));
        new CleanupService(f.Svc<Db>(), f.Services.GetService(typeof(Microsoft.Extensions.Options.IOptions<SxOptions>)) as Microsoft.Extensions.Options.IOptions<SxOptions> ?? throw new(),
            f.Time, f.Svc<SocialService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CleanupService>.Instance).RunOnce();
        Assert.False(File.Exists(FileOf(a)));
        Assert.True(File.Exists(FileOf(b)));
    }
}

public class AdminTests
{
    private static async Task<(HttpClient Client, string Csrf)> LoginAdmin(SxFactory f)
    {
        var c = f.Admin();
        var r = await c.PostAsync("/admin/login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["name"] = "Kneesox", ["password"] = SxFactory.AdminPassword }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var page = await (await c.GetAsync("/admin/users")).Content.ReadAsStringAsync();
        var m = System.Text.RegularExpressions.Regex.Match(page, "name=\"csrf\" value=\"([^\"]+)\"");
        Assert.True(m.Success);
        return (c, m.Groups[1].Value);
    }

    [Fact]
    public async Task Wrong_password_and_anonymous_access_are_refused()
    {
        using var f = new SxFactory();
        var c = f.Admin();
        var r = await c.PostAsync("/admin/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "x", ["password"] = "nope" }));
        Assert.Contains("Wrong password", await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await c.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/admin/img/AAAAAAAAAAAAAAAAAAAAAA")).StatusCode);
    }

    [Fact]
    public async Task Post_without_csrf_is_refused_and_with_csrf_works()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var (c, csrf) = await LoginAdmin(f);
        var noCsrf = await c.PostAsync($"/admin/users/{u.Id}/ban", new FormUrlEncodedContent(new Dictionary<string, string> { ["reason"] = "x" }));
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        Assert.False(f.Svc<SocialService>().GetUser(u.Id)!.Banned);

        var ok = await c.PostAsync($"/admin/users/{u.Id}/ban", new FormUrlEncodedContent(new Dictionary<string, string> { ["reason"] = "abuse", ["csrf"] = csrf }));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.True(f.Svc<SocialService>().GetUser(u.Id)!.Banned);
        var audit = await (await c.GetAsync("/admin/audit")).Content.ReadAsStringAsync();
        Assert.Contains("Kneesox", audit);
    }

    [Fact]
    public async Task Usernames_are_html_encoded()
    {
        using var f = new SxFactory();
        var u = await f.Login("<script>alert(1)</script>");
        var (c, _) = await LoginAdmin(f);
        var page = await (await c.GetAsync($"/admin/users/{u.Id}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>alert(1)</script>", page);
        Assert.Contains("&lt;script&gt;", page);
    }

    [Fact]
    public async Task Open_redirect_is_blocked()
    {
        using var f = new SxFactory();
        var u = await f.Login();
        var (c, csrf) = await LoginAdmin(f);
        var r = await c.PostAsync($"/admin/users/{u.Id}/ban", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["reason"] = "x", ["csrf"] = csrf, ["return"] = "//evil.example/" }));
        Assert.Equal("/admin", r.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Report_queue_shows_reported_images()
    {
        using var f = new SxFactory();
        var owner = await f.Login("Owner");
        var img = (await (await owner.Client.Upload(Images.Png())).Json()).GetProperty("imageId").GetString()!;
        var rep = await f.Login("Reporter");
        await rep.Client.PostAsJsonAsync("/api/v1/reports", new { imageId = img, reason = "spam", note = "<b>bold</b>" });
        var (c, _) = await LoginAdmin(f);
        var page = await (await c.GetAsync("/admin")).Content.ReadAsStringAsync();
        Assert.Contains($"/admin/img/{img}", page);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", page);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/admin/img/{img}")).StatusCode);
    }
}

public class DevModeTests
{
    private static SxOptions Opts(string url) => new() { PublicBaseUrl = url, AdminPassword = "correct-horse-battery-staple", DevSkipCvrVerification = true };

    [Theory]
    [InlineData("https://sx.example.com")]
    [InlineData("http://192.168.1.5:5080")]
    [InlineData("http://0.0.0.0:5080")]
    public void Dev_mode_is_refused_for_non_local_urls(string url) =>
        Assert.Throws<InvalidOperationException>(() => Opts(url).Validate());

    [Theory]
    [InlineData("http://127.0.0.1:5080")]
    [InlineData("http://localhost:5080")]
    public void Dev_mode_is_allowed_on_loopback_without_service_account(string url) => Opts(url).Validate();

    [Fact]
    public async Task Dev_source_echoes_latest_challenge_code()
    {
        using var f = new SxFactory();
        var auth = f.Svc<AuthService>();
        var id = Guid.NewGuid().ToString();
        using var c = f.CreateClient();
        await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id });
        var second = await (await c.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id })).Json();
        var dev = new DevProfileSource(f.Svc<Db>());
        var p = await dev.GetProfileAsync(id, default);
        Assert.NotNull(p);
        Assert.Equal(id, p!.Id);
        Assert.Equal(second.GetProperty("code").GetString(), p.Bio);
        Assert.Null(await dev.GetProfileAsync(Guid.NewGuid().ToString(), default));
    }
}

public class DeploymentTests
{
    private static SxOptions Opts(string proxies) => new()
    {
        PublicBaseUrl = "https://sx.example.com", AdminPassword = "correct-horse-battery-staple",
        CvrServiceUsername = "svc", CvrServiceAccessKey = "key", TrustedProxies = proxies,
    };

    [Theory]
    [InlineData("")]
    [InlineData("10.0.0.5")]
    [InlineData("10.0.0.0/24, 192.168.1.10")]
    [InlineData("fd00::/8")]
    public void Valid_trusted_proxies_are_accepted(string v) => Opts(v).Validate();

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/8/8")]
    [InlineData("socialext.kneesox.moe")]
    public void Invalid_trusted_proxies_are_rejected(string v) =>
        Assert.Throws<InvalidOperationException>(() => Opts(v).Validate());

    [Fact]
    public void Trusted_proxies_parse_into_addresses_and_ranges()
    {
        var p = Opts("10.0.0.5,10.0.0.0/24").ParseTrustedProxies();
        Assert.Equal(2, p.Count);
        Assert.Null(p[0].PrefixLength);
        Assert.Equal(24, p[1].PrefixLength);
    }

    [Fact]
    public async Task Admin_cookie_is_secure_with_https_base_url_even_over_plain_http()
    {
        using var f = new SxFactory(); // PublicBaseUrl https://sx.test, TestServer speaks plain http
        var c = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("http://sx.test") });
        var page = await c.GetStringAsync("/admin/login");
        var csrf = System.Text.RegularExpressions.Regex.Match(page, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        var form = new Dictionary<string, string> { ["name"] = "mod", ["password"] = SxFactory.AdminPassword };
        if (csrf.Length > 0) form["csrf"] = csrf;
        var r = await c.PostAsync("/admin/login", new FormUrlEncodedContent(form));
        var cookie = Assert.Single(r.Headers.GetValues("Set-Cookie"), h => h.StartsWith("sx_admin="));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }
}

public class HardeningTests
{
    private static async Task<HttpResponseMessage> Challenge(HttpClient c, string id, string? cfIp = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/challenge") { Content = JsonContent.Create(new { userId = id }) };
        if (cfIp != null) req.Headers.Add("CF-Connecting-IP", cfIp);
        return await c.SendAsync(req);
    }

    [Fact]
    public async Task Strangers_cannot_lock_an_account_out_of_verifying()
    {
        using var f = new SxFactory();
        var victim = Guid.NewGuid().ToString();
        var auth = f.Svc<AuthService>();
        for (int i = 0; i < 50; i++) auth.CreateChallenge(victim); // a griefer spamming challenges for the victim
        var c = f.CreateClient();
        var ch = await (await Challenge(c, victim)).Content.ReadFromJsonAsync<JsonElement>();
        f.Cvr.Profiles[victim] = new CvrProfile(victim, "victim", ch.GetProperty("code").GetString()!);
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task Cvr_api_calls_have_a_global_budget()
    {
        using var f = new SxFactory();
        f.Extra["SX:MaxCvrCallsPerMinute"] = "3";
        for (int i = 0; i < 3; i++) await f.Login();
        Assert.Equal(3, f.Cvr.Calls);
        var c = f.CreateClient();
        var id = Guid.NewGuid().ToString();
        var ch = await (await Challenge(c, id)).Content.ReadFromJsonAsync<JsonElement>();
        f.Cvr.Profiles[id] = new CvrProfile(id, "x", ch.GetProperty("code").GetString()!);
        var r = await c.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal(3, f.Cvr.Calls);
    }

    [Fact]
    public async Task Cloudflare_header_from_an_untrusted_connection_is_ignored()
    {
        using var f = new SxFactory(); // TestServer connections have no address, so they're not a trusted proxy
        f.Extra["SX:TrustCloudflareHeaders"] = "true";
        var c = f.CreateClient();
        var codes = new List<int>();
        for (int i = 0; i < 11; i++)
            codes.Add((int)(await Challenge(c, Guid.NewGuid().ToString(), $"203.0.113.{i + 1}")).StatusCode);
        Assert.Equal(429, codes[^1]); // spoofed per-request IPs didn't get fresh rate-limit buckets
    }

    [Fact]
    public async Task Image_names_with_trailing_newline_are_rejected()
    {
        using var f = new SxFactory();
        var r = await f.CreateClient().GetAsync("/i/AAAAAAAAAAAAAAAAAAAAAA.png%0A");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Null(SocialExtensions.Server.Services.Util.NormalizeUserId("12345678-1234-1234-1234-123456789abc\n"));
    }
}

public class ReportBlockAndDiscordTests
{
    private static async Task<(SxFactory.User Owner, string ImageId, string Path)> OwnerWithBanner(SxFactory f, string? name = null)
    {
        var owner = await f.Login(name);
        var j = await (await owner.Client.Upload(Images.Png())).Json();
        return (owner, j.GetProperty("imageId").GetString()!, new Uri(j.GetProperty("url").GetString()!).AbsolutePath);
    }

    private static Task<HttpResponseMessage> ReportImg(SxFactory.User u, string imageId, string note = "test") =>
        u.Client.PostAsJsonAsync("/api/v1/reports", new { imageId, reason = "hate", note });

    private static long OpenReports(SxFactory f, string imageId)
    {
        using var c = f.Svc<Db>().Open();
        return (long)Db.Scalar(c, "SELECT COUNT(*) FROM reports WHERE image_id=@i AND resolved_at IS NULL", ("@i", imageId))!;
    }

    [Fact]
    public async Task Blocking_a_reporter_drops_their_reports_and_unhides_what_they_hid()
    {
        using var f = new SxFactory();
        var (_, img, path) = await OwnerWithBanner(f);
        var honest = await f.Login();
        var abuser = await f.Login();
        var abuser2 = await f.Login();
        await ReportImg(honest, img);
        await ReportImg(abuser, img);
        await ReportImg(abuser2, img);
        var anon = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(path)).StatusCode); // auto-hidden at 3

        var mod = f.Svc<ModerationService>();
        Assert.True(mod.SetReportBlocked(abuser.Id, true, "mod"));
        Assert.False(mod.SetReportBlocked(abuser.Id, true, "mod")); // already blocked
        Assert.Equal(2, OpenReports(f, img));
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(path)).StatusCode); // back below the threshold

        // Blocked reports look fine to the abuser but store nothing.
        var (_, img2, _) = await OwnerWithBanner(f);
        var r = await ReportImg(abuser, img2);
        Assert.Equal("reported", (await r.Json()).GetProperty("status").GetString());
        Assert.Equal(0, OpenReports(f, img2));

        Assert.True(mod.SetReportBlocked(abuser.Id, false, "mod"));
        await ReportImg(abuser, img2);
        Assert.Equal(1, OpenReports(f, img2));
        Assert.Contains(mod.AuditLog(), a => a.Action == "block_reporting" && a.Target == abuser.Id);
    }

    [Fact]
    public async Task Reports_and_actions_notify_moderators_without_markdown_or_pings()
    {
        using var f = new SxFactory();
        var (owner, img, _) = await OwnerWithBanner(f, "Own*er");
        var rep = await f.Login("Rep");
        await ReportImg(rep, img, "@everyone [click](https://evil.example) **bold**");
        var e = Assert.Single(f.Notes.Events);
        Assert.Equal("New report", e.Title);
        var note = e.Fields.Single(x => x.Name == "Note").Value;
        Assert.DoesNotContain("[click]", note);
        Assert.False(note.Contains("https://", StringComparison.Ordinal));
        Assert.Contains("\\@everyone", note);
        Assert.Contains("Own\\*er", e.Fields.Single(x => x.Name == "Owner").Value);

        var payload = DiscordNotifier.BuildPayload(e, "https://sx.test");
        using var doc = JsonDocument.Parse(payload);
        Assert.Equal(0, doc.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        Assert.Equal("https://sx.test/admin", doc.RootElement.GetProperty("embeds")[0].GetProperty("url").GetString());

        f.Svc<ModerationService>().Ban(owner.Id, "mod", "bad");
        f.Svc<ModerationService>().SetReportBlocked(rep.Id, true, "mod");
        Assert.Contains(f.Notes.Events, x => x.Title == "User banned");
        Assert.Contains(f.Notes.Events, x => x.Title == "Blocked from reporting");
    }

    [Fact]
    public async Task Admin_panel_can_block_reporting()
    {
        using var f = new SxFactory();
        var u = await f.Login("Spammy");
        var c = f.Admin();
        await c.PostAsync("/admin/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "Kneesox", ["password"] = SxFactory.AdminPassword }));
        var page = await (await c.GetAsync($"/admin/users/{u.Id}")).Content.ReadAsStringAsync();
        var csrf = System.Text.RegularExpressions.Regex.Match(page, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains("Block from reporting", page);
        var noCsrf = await c.PostAsync($"/admin/users/{u.Id}/report-block", new FormUrlEncodedContent(new Dictionary<string, string> { ["value"] = "block" }));
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        await c.PostAsync($"/admin/users/{u.Id}/report-block", new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["value"] = "block" }));
        Assert.True(f.Svc<SocialService>().GetUser(u.Id)!.ReportBlocked);
        page = await (await c.GetAsync($"/admin/users/{u.Id}")).Content.ReadAsStringAsync();
        Assert.Contains("blocked from reporting", page);
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz_-ABC", true)]
    [InlineData("https://discordapp.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz", true)]
    [InlineData("http://discord.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz", false)]
    [InlineData("https://discord.com.evil.example/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz", false)]
    [InlineData("https://evil.example/?https://discord.com/api/webhooks/1/abc", false)]
    public void Webhook_urls_are_validated(string url, bool ok)
    {
        Assert.Equal(ok, DiscordNotifier.IsValidWebhookUrl(url));
        var o = new SxOptions { PublicBaseUrl = "https://sx.example.com", AdminPassword = "correct-horse-battery-staple",
            CvrServiceUsername = "svc", CvrServiceAccessKey = "key", DiscordWebhookUrl = url };
        if (ok) o.Validate(); else Assert.Throws<InvalidOperationException>(() => o.Validate());
    }

    private sealed class FakeDiscord : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Bodies = new();
        public int RateLimitFirst;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (RateLimitFirst-- > 0)
                return new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{\"retry_after\":0.5}") };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task Discord_sender_waits_out_rate_limits()
    {
        var fake = new FakeDiscord { RateLimitFirst = 1 };
        var opts = Microsoft.Extensions.Options.Options.Create(new SxOptions { PublicBaseUrl = "https://sx.test",
            DiscordWebhookUrl = "https://discord.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz" });
        var n = new DiscordNotifier(fake, opts, Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscordNotifier>.Instance);
        Assert.True(await n.SendAsync(new ModEvent("New report", "", ModColors.Report, new List<(string, string)> { ("Reason", "spam") }), CancellationToken.None));
        Assert.Equal(2, fake.Bodies.Count);
        Assert.Contains("\"title\":\"New report\"", fake.Bodies[1]);
    }
}

public class TrustedReporterTests
{
    private static Task<HttpResponseMessage> Sight(SxFactory.User reporter, string subject, bool isNew) =>
        reporter.Client.PostAsJsonAsync("/api/v1/sightings", new { players = new[] { new { userId = subject, isNewUser = isNew } } });

    private static async Task<string?> Reason(SxFactory.User u)
    {
        var me = await (await u.Client.GetAsync("/api/v1/me")).Json();
        var up = me.GetProperty("upload");
        return up.GetProperty("allowed").GetBoolean() ? null : up.GetProperty("reason").GetString();
    }

    [Fact]
    public async Task Trusted_new_sighting_counts_like_anyone_elses()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        var r1 = await f.Login(skipWait: false);
        f.Svc<ModerationService>().SetTrustedReporter(admin.Id, true, "mod");
        await Sight(admin, target.Id, true);
        Assert.Null(await Reason(target)); // no special weight: one sighting isn't enough
        await Sight(r1, target.Id, true);
        Assert.Equal("new_user", await Reason(target)); // but it does count as one of the two
    }

    [Fact]
    public async Task Trusted_not_new_clears_whatever_ordinary_reporters_say()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        var r1 = await f.Login(skipWait: false);
        var r2 = await f.Login(skipWait: false);
        var mod = f.Svc<ModerationService>();
        mod.SetTrustedReporter(admin.Id, true, "mod");

        await Sight(r1, target.Id, true);
        await Sight(r2, target.Id, true);
        Assert.Equal("new_user", await Reason(target));
        f.Time.Advance(TimeSpan.FromMinutes(5));
        await Sight(admin, target.Id, false);
        Assert.Null(await Reason(target));

        // Later ordinary "new" sightings don't overturn it.
        f.Time.Advance(TimeSpan.FromMinutes(5));
        await Sight(r1, target.Id, true);
        await Sight(r2, target.Id, true);
        Assert.Null(await Reason(target));

        // Untrusting (or banning) them puts the ordinary rule back.
        mod.SetTrustedReporter(admin.Id, false, "mod");
        Assert.Equal("new_user", await Reason(target));
        Assert.Contains(mod.AuditLog(), a => a.Action == "untrust_reporter");
        Assert.Contains(f.Notes.Events, e => e.Title == "Trusted reporter added");
    }

    [Fact]
    public async Task Banned_trusted_reporter_is_ignored()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        var r1 = await f.Login(skipWait: false);
        var r2 = await f.Login(skipWait: false);
        var mod = f.Svc<ModerationService>();
        mod.SetTrustedReporter(admin.Id, true, "mod");
        await Sight(r1, target.Id, true);
        await Sight(r2, target.Id, true);
        f.Time.Advance(TimeSpan.FromMinutes(5));
        await Sight(admin, target.Id, false);
        Assert.Null(await Reason(target));
        mod.Ban(admin.Id, "mod", "compromised");
        Assert.Equal("new_user", await Reason(target));
    }

    [Fact]
    public async Task Trusted_not_new_of_unflagged_user_stores_nothing()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        f.Svc<ModerationService>().SetTrustedReporter(admin.Id, true, "mod");
        await Sight(admin, target.Id, false);
        using var c = f.Svc<Db>().Open();
        Assert.Equal(0L, (long)Db.Scalar(c, "SELECT COUNT(*) FROM sightings WHERE subject_id=@s", ("@s", target.Id))!);
    }

    [Fact]
    public async Task Admin_panel_toggles_trusted_reporter()
    {
        using var f = new SxFactory();
        var u = await f.Login("Helper");
        var c = f.Admin();
        await c.PostAsync("/admin/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "Kneesox", ["password"] = SxFactory.AdminPassword }));
        var page = await (await c.GetAsync($"/admin/users/{u.Id}")).Content.ReadAsStringAsync();
        var csrf = System.Text.RegularExpressions.Regex.Match(page, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains("Make trusted reporter", page);
        var bad = await c.PostAsync($"/admin/users/{u.Id}/trusted", new FormUrlEncodedContent(new Dictionary<string, string> { ["value"] = "yes" }));
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
        await c.PostAsync($"/admin/users/{u.Id}/trusted", new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["value"] = "yes" }));
        Assert.True(f.Svc<SocialService>().GetUser(u.Id)!.TrustedReporter);
        var users = await (await c.GetAsync("/admin/users")).Content.ReadAsStringAsync();
        Assert.Contains("Helper", users);
    }
}

public class NotNewConfirmationTests
{
    private static Task<HttpResponseMessage> Sight(SxFactory.User reporter, string subject, bool isNew) =>
        reporter.Client.PostAsJsonAsync("/api/v1/sightings", new { players = new[] { new { userId = subject, isNewUser = isNew } } });

    private static async Task<string?> Reason(SxFactory.User u)
    {
        var me = await (await u.Client.GetAsync("/api/v1/me")).Json();
        var up = me.GetProperty("upload");
        return up.GetProperty("allowed").GetBoolean() ? null : up.GetProperty("reason").GetString();
    }

    private static void RunCleanup(SxFactory f) =>
        new CleanupService(f.Svc<Db>(), f.Svc<Microsoft.Extensions.Options.IOptions<SxOptions>>(), f.Time, f.Svc<SocialService>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CleanupService>.Instance).RunOnce();

    private static SxFactory Factory()
    {
        var f = new SxFactory();
        f.Extra["SX:RequireNotNewConfirmation"] = "true";
        return f;
    }

    private static long StoredSightings(SxFactory f, string subject)
    {
        using var c = f.Svc<Db>().Open();
        return (long)Db.Scalar(c, "SELECT COUNT(*) FROM sightings WHERE subject_id=@s", ("@s", subject))!;
    }

    [Fact]
    public async Task Fresh_account_cannot_upload_until_two_players_see_it_without_the_tag()
    {
        using var f = Factory();
        var target = await f.Login(skipWait: false);
        var r1 = await f.Login(skipWait: false);
        var r2 = await f.Login(skipWait: false);
        Assert.Equal("unconfirmed", await Reason(target));
        Assert.Equal(HttpStatusCode.Forbidden, (await target.Client.Upload(Images.Png())).StatusCode);

        await Sight(r1, target.Id, false);
        Assert.Equal("unconfirmed", await Reason(target));
        await Sight(r2, target.Id, false);
        Assert.Null(await Reason(target));

        // Permanent: still fine long after the sightings expired.
        f.Time.Advance(TimeSpan.FromDays(10));
        RunCleanup(f);
        Assert.Equal(0, StoredSightings(f, target.Id));
        Assert.Null(await Reason(target));
        Assert.NotNull(f.Svc<SocialService>().GetUser(target.Id)!.ConfirmedNotNewAt);
    }

    [Fact]
    public async Task One_trusted_reporter_confirms_and_new_user_sightings_dont()
    {
        using var f = Factory();
        var target = await f.Login(skipWait: false);
        var other = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        f.Svc<ModerationService>().SetTrustedReporter(admin.Id, true, "mod");

        await Sight(other, target.Id, true); // seen WITH the tag: no proof
        Assert.Equal("unconfirmed", await Reason(target));
        f.Time.Advance(TimeSpan.FromMinutes(5));
        await Sight(admin, target.Id, false);
        Assert.Null(await Reason(target));
    }

    [Fact]
    public async Task Unflagged_sightings_are_kept_only_for_mod_users_awaiting_proof()
    {
        using var f = Factory();
        var target = await f.Login(skipWait: false);
        var admin = await f.Login(skipWait: false);
        f.Svc<ModerationService>().SetTrustedReporter(admin.Id, true, "mod");
        var stranger = Guid.NewGuid().ToString(); // not a mod user

        await admin.Client.PostAsJsonAsync("/api/v1/sightings", new { players = new[]
            { new { userId = stranger, isNewUser = false }, new { userId = target.Id, isNewUser = false } } });
        Assert.Equal(0, StoredSightings(f, stranger));
        Assert.Equal(1, StoredSightings(f, target.Id));
        Assert.NotNull(f.Svc<SocialService>().GetUser(target.Id)!.ConfirmedNotNewAt); // confirmed right away

        // Once confirmed, further "not new" sightings of them aren't stored.
        f.Time.Advance(TimeSpan.FromDays(8));
        RunCleanup(f);
        await Sight(admin, target.Id, false);
        Assert.Equal(0, StoredSightings(f, target.Id));
    }

    [Fact]
    public async Task Admin_never_new_override_skips_the_proof()
    {
        using var f = Factory();
        var target = await f.Login(skipWait: true); // sets "never new"
        Assert.Null(await Reason(target));
    }
}

public class NotNewConfirmationDefaultTests
{
    [Fact]
    public async Task Proof_requirement_is_off_by_default_and_stores_nothing()
    {
        using var f = new SxFactory();
        var target = await f.Login(skipWait: false);
        var other = await f.Login(skipWait: false);
        var me = await (await target.Client.GetAsync("/api/v1/me")).Json();
        Assert.True(me.GetProperty("upload").GetProperty("allowed").GetBoolean());
        Assert.False(me.GetProperty("limits").GetProperty("requireNotNewConfirmation").GetBoolean());
        await other.Client.PostAsJsonAsync("/api/v1/sightings", new { players = new[] { new { userId = target.Id, isNewUser = false } } });
        using var c = f.Svc<Db>().Open();
        Assert.Equal(0L, (long)Db.Scalar(c, "SELECT COUNT(*) FROM sightings")!);
    }
}
