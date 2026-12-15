using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

public sealed record UserRow(string UserId, string Username, long FirstVerifiedAt, bool Banned, string? BanReason,
    int? NewUserOverride, string? BannerImageId, bool ReportBlocked = false, bool TrustedReporter = false,
    long? ConfirmedNotNewAt = null);

public sealed record UploadEligibility(bool Allowed, string? Reason, long? UnlockAt);

public sealed record ImageRow(string Id, string OwnerId, string Ext, string ContentType, string Status, int Width, int Height,
    int Frames, long Bytes, long CreatedAt);

public enum UploadError { None, Blocked, RateLimited, Invalid }

public enum ReportError { None, NotFound, OwnImage, Banned, AlreadyReported }

public static class InviteStatuses
{
    public static readonly HashSet<string> All = new() { "ask", "all", "select", "dnd", "away" };
}

public static class ReportReasons
{
    public static readonly HashSet<string> All = new()
        { "sexual", "violence", "hate", "harassment", "personal_info", "impersonation", "spam", "other" };
}

public sealed class SocialService
{
    private readonly Db _db;
    private readonly SxOptions _o;
    private readonly TimeProvider _time;
    private readonly ImageProcessor _images;
    private readonly IModNotifier _notify;

    public SocialService(Db db, IOptions<SxOptions> o, TimeProvider time, ImageProcessor images, IModNotifier notify)
    {
        _notify = notify;
        _db = db;
        _o = o.Value;
        _time = time;
        _images = images;
    }

    public string ImageUrl(string id, string ext) => $"{_o.PublicBaseUrl}/i/{id}.{ext}";

    public string ImagePath(string id, string ext) => Path.Combine(_db.ImagesDir, $"{id}.{ext}");

    // ---------------- Users ----------------

    public static UserRow? GetUser(SqliteConnection c, string userId)
    {
        using var cmd = Db.Cmd(c, """
            SELECT user_id, username, first_verified_at, banned, ban_reason, new_user_override, banner_image_id, report_blocked,
                trusted_reporter, confirmed_not_new_at
            FROM users WHERE user_id=@u
            """, ("@u", userId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new UserRow(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3) != 0,
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5),
            r.IsDBNull(6) ? null : r.GetString(6), r.GetInt64(7) != 0, r.GetInt64(8) != 0,
            r.IsDBNull(9) ? null : r.GetInt64(9));
    }

    public UserRow? GetUser(string userId)
    {
        using var c = _db.Open();
        return GetUser(c, userId);
    }

    public static ImageRow? GetImage(SqliteConnection c, string imageId)
    {
        using var cmd = Db.Cmd(c, """
            SELECT id, owner_id, ext, content_type, status, width, height, frames, bytes, created_at
            FROM images WHERE id=@id
            """, ("@id", imageId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new ImageRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt64(8), r.GetInt64(9));
    }

    /// <summary>
    /// CVR "New User" detection from peer sightings. Each reporter has one row (their latest sighting).
    /// Flagged when at least T non-banned reporters saw the flag within the window, and fewer than T reporters
    /// have seen the user unflagged since the most recent flagged sighting.
    /// </summary>
    public bool IsFlaggedNewUser(SqliteConnection c, string userId, long now) => IsFlagged(LoadSightings(c, userId, now));

    /// <summary>Each other non-banned reporter's latest sighting of userId within the window.</summary>
    private List<(bool IsNew, long SeenAt, bool Trusted)> LoadSightings(SqliteConnection c, string userId, long now)
    {
        long cutoff = now - _o.NewUserSightingWindowDays * 86400L;
        var rows = new List<(bool IsNew, long SeenAt, bool Trusted)>();
        using (var cmd = Db.Cmd(c, """
            SELECT s.is_new, s.seen_at, r.trusted_reporter FROM sightings s
            JOIN users r ON r.user_id = s.reporter_id
            WHERE s.subject_id=@u AND s.seen_at>@cut AND r.banned=0 AND s.reporter_id<>@u
            """, ("@u", userId), ("@cut", cutoff)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0) != 0, r.GetInt64(1), r.GetInt64(2) != 0));
        return rows;
    }

    /// <summary>
    /// Positive proof the account isn't new: the latest trusted sighting says "not new", or at least T ordinary
    /// reporters saw it without the tag after its most recent "new" sighting (if any).
    /// </summary>
    private bool IsConfirmedNotNew(List<(bool IsNew, long SeenAt, bool Trusted)> rows)
    {
        var latestTrusted = rows.Where(x => x.Trusted).OrderByDescending(x => x.SeenAt).FirstOrDefault();
        if (latestTrusted.Trusted && !latestTrusted.IsNew) return true;
        long latestFlagged = rows.Where(x => x.IsNew).Select(x => x.SeenAt).DefaultIfEmpty(0).Max();
        return rows.Count(x => !x.IsNew && x.SeenAt > latestFlagged) >= _o.NewUserReporterThreshold;
    }

    /// <summary>Checks the sightings and, if they prove it, records permanently that userId isn't new.</summary>
    private bool TryConfirmNotNew(SqliteConnection c, string userId, long now)
    {
        var rows = LoadSightings(c, userId, now);
        if (IsFlagged(rows) || !IsConfirmedNotNew(rows)) return false;
        Db.Exec(c, "UPDATE users SET confirmed_not_new_at=@now WHERE user_id=@u AND confirmed_not_new_at IS NULL",
            ("@now", now), ("@u", userId));
        return true;
    }

    private bool IsFlagged(List<(bool IsNew, long SeenAt, bool Trusted)> rows)
    {
        // Trusted reporters (set by an admin) can only vouch: if the latest trusted sighting says "not new", that's
        // the answer, whatever ordinary reporters say. A trusted "new" gets no extra weight; it counts as one
        // ordinary sighting below.
        var latestTrusted = rows.Where(x => x.Trusted).OrderByDescending(x => x.SeenAt).FirstOrDefault();
        if (latestTrusted.Trusted && !latestTrusted.IsNew) return false;

        var flagged = rows.Where(x => x.IsNew).ToList();
        if (flagged.Count < _o.NewUserReporterThreshold) return false;
        long latestFlagged = flagged.Max(x => x.SeenAt);
        int clearedSince = rows.Count(x => !x.IsNew && x.SeenAt > latestFlagged);
        return clearedSince < _o.NewUserReporterThreshold;
    }

    public UploadEligibility GetUploadEligibility(SqliteConnection c, UserRow u)
    {
        long now = Util.Now(_time);
        if (u.Banned) return new UploadEligibility(false, "banned", null);
        if (u.NewUserOverride == 0) return new UploadEligibility(true, null, null);
        if (u.NewUserOverride == 1) return new UploadEligibility(false, "new_user", null);
        if (IsFlaggedNewUser(c, u.UserId, now)) return new UploadEligibility(false, "new_user", null);
        if (_o.RequireNotNewConfirmation && u.ConfirmedNotNewAt == null && !TryConfirmNotNew(c, u.UserId, now))
            return new UploadEligibility(false, "unconfirmed", null);
        long unlock = u.FirstVerifiedAt + _o.NewUserWaitDays * 86400L;
        if (_o.NewUserWaitDays > 0 && now < unlock) return new UploadEligibility(false, "wait_period", unlock);
        return new UploadEligibility(true, null, null);
    }

    public object GetMe(string userId)
    {
        using var c = _db.Open();
        var u = GetUser(c, userId) ?? throw new InvalidOperationException("Authenticated user has no row.");
        var elig = GetUploadEligibility(c, u);
        object? banner = null;
        if (u.BannerImageId != null && GetImage(c, u.BannerImageId) is { } img)
            banner = new { imageId = img.Id, url = img.Status == "active" ? ImageUrl(img.Id, img.Ext) : null, status = img.Status };
        return new
        {
            userId = u.UserId,
            username = u.Username,
            banned = u.Banned,
            banReason = u.BanReason,
            upload = new { allowed = elig.Allowed, reason = elig.Reason, unlockAt = elig.UnlockAt },
            banner,
            limits = new
            {
                maxBytes = _o.MaxUploadBytes,
                maxWidth = _o.MaxImageWidth,
                maxHeight = _o.MaxImageHeight,
                formats = new[] { "png", "jpg" },
                uploadsPerHour = _o.MaxUploadsPerHour,
                waitDays = _o.NewUserWaitDays,
                requireNotNewConfirmation = _o.RequireNotNewConfirmation,
                autoHideReports = _o.AutoHideReportThreshold,
            },
        };
    }

    // ---------------- Banner ----------------

    public (ImageRow? Image, UploadError Error, string Detail) UploadBanner(string userId, byte[] data)
    {
        long now = Util.Now(_time);
        using (var c = _db.Open())
        {
            var u = GetUser(c, userId)!;
            var elig = GetUploadEligibility(c, u);
            if (!elig.Allowed) return (null, UploadError.Blocked, elig.Reason!);
            var recent = (long)Db.Scalar(c, "SELECT COUNT(*) FROM images WHERE owner_id=@u AND created_at>@since",
                ("@u", userId), ("@since", now - 3600))!;
            if (recent >= _o.MaxUploadsPerHour) return (null, UploadError.RateLimited, "too_many_uploads");
        }

        // Decode outside any DB connection: it's the slow part.
        var (processed, err) = _images.Process(data);
        if (err == ImageError.Busy) return (null, UploadError.RateLimited, "server_busy");
        if (processed == null) return (null, UploadError.Invalid, err.ToString());

        var id = Util.RandomId();
        var path = ImagePath(id, processed.Ext);
        File.WriteAllBytes(path, processed.Data);

        try
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            // Re-check under the transaction: a ban may have landed while we were decoding.
            var u = GetUser(c, userId)!;
            if (u.Banned)
            {
                tx.Rollback();
                File.Delete(path);
                return (null, UploadError.Blocked, "banned");
            }
            Db.Exec(c, tx, """
                INSERT INTO images(id, owner_id, kind, ext, content_type, sha256, width, height, frames, bytes, created_at, status, status_changed_at)
                VALUES(@id, @o, 'banner', @ext, @ct, @sha, @w, @h, @f, @b, @now, 'active', @now)
                """, ("@id", id), ("@o", userId), ("@ext", processed.Ext), ("@ct", processed.ContentType),
                ("@sha", Util.Sha256Hex(processed.Data)), ("@w", processed.Width), ("@h", processed.Height),
                ("@f", processed.Frames), ("@b", processed.Data.Length), ("@now", now));
            if (u.BannerImageId != null)
                Db.Exec(c, tx, "UPDATE images SET status='replaced', status_changed_at=@now WHERE id=@id AND status IN ('active','hidden')",
                    ("@id", u.BannerImageId), ("@now", now));
            Db.Exec(c, tx, "UPDATE users SET banner_image_id=@id WHERE user_id=@u", ("@id", id), ("@u", userId));
            tx.Commit();
            return (GetImage(c, id), UploadError.None, "");
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    public void RemoveBanner(string userId)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var u = GetUser(c, userId);
        if (u?.BannerImageId == null) return;
        Db.Exec(c, tx, "UPDATE images SET status='replaced', status_changed_at=@now WHERE id=@id AND status IN ('active','hidden')",
            ("@id", u.BannerImageId), ("@now", now));
        Db.Exec(c, tx, "UPDATE users SET banner_image_id=NULL WHERE user_id=@u", ("@u", userId));
        tx.Commit();
    }

    /// <summary>Banners of the given users that are currently visible (active, owner not banned).</summary>
    public Dictionary<string, object> QueryDecorations(IReadOnlyList<string> userIds)
    {
        var result = new Dictionary<string, object>();
        if (userIds.Count == 0) return result;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        var list = Db.InList(cmd, userIds);
        cmd.CommandText = $"""
            SELECT u.user_id, i.id, i.ext FROM users u JOIN images i ON i.id = u.banner_image_id
            WHERE u.user_id IN ({list}) AND u.banned = 0 AND i.status = 'active'
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetString(0)] = new { banner = new { imageId = r.GetString(1), url = ImageUrl(r.GetString(1), r.GetString(2)) } };
        return result;
    }

    // ---------------- Account deletion ----------------

    /// <summary>
    /// Deletes everything stored about the user. A banned user's ban record is kept (id + ban only),
    /// otherwise deleting and re-verifying would lift the ban.
    /// </summary>
    public void DeleteAccount(string userId)
    {
        var files = new List<string>();
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            var u = GetUser(c, userId);
            if (u == null) return;
            using (var cmd = Db.Cmd(c, "SELECT id, ext FROM images WHERE owner_id=@u", ("@u", userId)))
            {
                cmd.Transaction = tx;
                using var r = cmd.ExecuteReader();
                while (r.Read()) files.Add(ImagePath(r.GetString(0), r.GetString(1)));
            }
            Db.Exec(c, tx, "DELETE FROM reports WHERE image_id IN (SELECT id FROM images WHERE owner_id=@u)", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM images WHERE owner_id=@u", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM sessions WHERE user_id=@u", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM challenges WHERE user_id=@u", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM presence WHERE user_id=@u", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM friends WHERE user_id=@u", ("@u", userId));
            Db.Exec(c, tx, "DELETE FROM sightings WHERE reporter_id=@u OR subject_id=@u", ("@u", userId));
            if (u.Banned)
                Db.Exec(c, tx, "UPDATE users SET username='', banner_image_id=NULL WHERE user_id=@u", ("@u", userId));
            else
                Db.Exec(c, tx, "DELETE FROM users WHERE user_id=@u", ("@u", userId));
            tx.Commit();
        }
        foreach (var f in files) TryDelete(f);
    }

    // ---------------- Presence ----------------

    public void SetPresence(string userId, string? status)
    {
        using var c = _db.Open();
        if (status == null)
            Db.Exec(c, "DELETE FROM presence WHERE user_id=@u", ("@u", userId));
        else
            Db.Exec(c, """
                INSERT INTO presence(user_id, invite_status, updated_at) VALUES(@u, @s, @now)
                ON CONFLICT(user_id) DO UPDATE SET invite_status=excluded.invite_status, updated_at=excluded.updated_at
                """, ("@u", userId), ("@s", status), ("@now", Util.Now(_time)));
    }

    public void SetFriends(string userId, IReadOnlyList<string> friendIds)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        Db.Exec(c, tx, "DELETE FROM friends WHERE user_id=@u", ("@u", userId));
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO friends(user_id, friend_id) VALUES(@u, @f)";
        var pu = cmd.Parameters.Add("@u", SqliteType.Text);
        var pf = cmd.Parameters.Add("@f", SqliteType.Text);
        pu.Value = userId;
        foreach (var f in friendIds)
        {
            if (f == userId) continue;
            pf.Value = f;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// Statuses of targets that are mutual friends with the requester and have a fresh heartbeat.
    /// Everyone else is simply absent from the result, indistinguishable from "no status".
    /// </summary>
    public Dictionary<string, string> QueryPresence(string requesterId, IReadOnlyList<string> userIds)
    {
        var result = new Dictionary<string, string>();
        if (userIds.Count == 0) return result;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        var list = Db.InList(cmd, userIds);
        cmd.CommandText = $"""
            SELECT p.user_id, p.invite_status FROM presence p
            JOIN friends theirs ON theirs.user_id = p.user_id AND theirs.friend_id = @me
            JOIN friends mine   ON mine.user_id = @me      AND mine.friend_id = p.user_id
            WHERE p.user_id IN ({list}) AND p.updated_at > @fresh
            """;
        cmd.Parameters.AddWithValue("@me", requesterId);
        cmd.Parameters.AddWithValue("@fresh", Util.Now(_time) - _o.PresenceStaleMinutes * 60L);
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    // ---------------- Sightings ----------------

    public bool RecordSightings(string reporterId, IReadOnlyList<(string UserId, bool IsNew)> players)
    {
        using var c = _db.Open();
        var reporter = GetUser(c, reporterId);
        if (reporter == null || reporter.Banned) return false;
        long now = Util.Now(_time);
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO sightings(subject_id, reporter_id, is_new, seen_at) VALUES(@s, @r, @n, @now)
            ON CONFLICT(subject_id, reporter_id) DO UPDATE SET is_new=excluded.is_new, seen_at=excluded.seen_at
            """;
        var ps = cmd.Parameters.Add("@s", SqliteType.Text);
        var pn = cmd.Parameters.Add("@n", SqliteType.Integer);
        cmd.Parameters.AddWithValue("@r", reporterId);
        cmd.Parameters.AddWithValue("@now", now);

        // Privacy: sightings reveal who shared an instance with whom. Only keep what the new-user rules need:
        // flagged sightings; unflagged ones for users who currently have a flagged sighting to clear; and unflagged
        // ones of mod users still waiting for proof they aren't new (they opted in, and it stops once confirmed).
        using var flaggedCmd = c.CreateCommand();
        flaggedCmd.Transaction = tx;
        flaggedCmd.CommandText = "SELECT 1 FROM sightings WHERE subject_id=@s AND is_new=1 AND seen_at>@cut LIMIT 1";
        var fs = flaggedCmd.Parameters.Add("@s", SqliteType.Text);
        flaggedCmd.Parameters.AddWithValue("@cut", now - _o.NewUserSightingWindowDays * 86400L);

        using var waitingCmd = c.CreateCommand();
        waitingCmd.Transaction = tx;
        waitingCmd.CommandText = "SELECT 1 FROM users WHERE user_id=@s AND confirmed_not_new_at IS NULL AND banned=0";
        var ws = waitingCmd.Parameters.Add("@s", SqliteType.Text);
        var waiting = new List<string>();

        foreach (var (id, isNew) in players)
        {
            if (id == reporterId) continue;
            if (!isNew)
            {
                ws.Value = id;
                bool isWaiting = _o.RequireNotNewConfirmation && waitingCmd.ExecuteScalar() != null;
                if (isWaiting) waiting.Add(id);
                fs.Value = id;
                if (!isWaiting && flaggedCmd.ExecuteScalar() == null) continue;
            }
            ps.Value = id;
            pn.Value = isNew ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        // Lock in confirmations now, so they don't depend on the person opening the menu within the window.
        foreach (var id in waiting) TryConfirmNotNew(c, id, now);
        return true;
    }

    // ---------------- Reports ----------------

    public ReportError Report(string reporterId, string imageId, string reason, string note)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var reporter = GetUser(c, reporterId);
        if (reporter == null || reporter.Banned) return ReportError.Banned;
        var img = GetImage(c, imageId);
        // Only things a user could currently see (or that are already hidden pending review) can be reported.
        if (img == null || (img.Status != "active" && img.Status != "hidden")) return ReportError.NotFound;
        if (img.OwnerId == reporterId) return ReportError.OwnImage;
        // Blocked from reporting (false-report abuse): looks like it worked to them, but nothing is stored.
        if (reporter.ReportBlocked) return ReportError.None;

        int inserted = Db.Exec(c, tx, """
            INSERT OR IGNORE INTO reports(image_id, reporter_id, reason, note, created_at) VALUES(@i, @r, @reason, @note, @now)
            """, ("@i", imageId), ("@r", reporterId), ("@reason", reason), ("@note", note), ("@now", now));
        if (inserted == 0)
        {
            tx.Rollback();
            return ReportError.AlreadyReported;
        }

        var open = (long)Db.Scalar(c, "SELECT COUNT(DISTINCT reporter_id) FROM reports WHERE image_id=@i AND resolved_at IS NULL",
            ("@i", imageId))!;
        bool hidden = open >= _o.AutoHideReportThreshold && img.Status == "active"
            && Db.Exec(c, tx, "UPDATE images SET status='hidden', status_changed_at=@now WHERE id=@i AND status='active'",
                ("@i", imageId), ("@now", now)) == 1;
        var owner = GetUser(c, img.OwnerId);
        tx.Commit();

        _notify.Notify(new ModEvent(
            hidden ? "Banner auto-hidden after reports" : "New report",
            hidden ? $"It reached {open} open reports, so it's hidden until a moderator reviews it." : "",
            hidden ? ModColors.Hidden : ModColors.Report,
            new List<(string, string)>
            {
                ("Reason", reason),
                ("Open reports", open.ToString()),
                ("Owner", DiscordNotifier.Who(owner?.Username, img.OwnerId)),
                ("Reporter", DiscordNotifier.Who(reporter.Username, reporterId)),
                ("Note", DiscordNotifier.Esc(note)),
            },
            "/admin"));
        return ReportError.None;
    }

    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
