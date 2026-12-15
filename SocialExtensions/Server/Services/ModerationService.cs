using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

public sealed record QueueEntry(ImageRow Image, string OwnerName, bool OwnerBanned, int OpenReports,
    List<(string ReporterId, string ReporterName, string Reason, string Note, long At, long ReporterTotal, long ReporterDismissed)> Reports);

public sealed record AuditEntry(long At, string Actor, string Action, string Target, string Detail);

public sealed class ModerationService
{
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly SocialService _social;
    private readonly IModNotifier _notify;
    private readonly SxOptions _o;

    public ModerationService(Db db, TimeProvider time, SocialService social, IModNotifier notify, IOptions<SxOptions> o)
    {
        _notify = notify;
        _o = o.Value;
        _db = db;
        _time = time;
        _social = social;
    }

    private static void Audit(SqliteConnection c, SqliteTransaction tx, long now, string actor, string action, string target, string detail = "") =>
        Db.Exec(c, tx, "INSERT INTO audit(at, actor, action, target, detail) VALUES(@at, @a, @act, @t, @d)",
            ("@at", now), ("@a", actor), ("@act", action), ("@t", target), ("@d", detail));

    /// <summary>Images with unresolved reports, most-reported first.</summary>
    public List<QueueEntry> ReportQueue(int limit = 100)
    {
        using var c = _db.Open();
        var ids = new List<string>();
        using (var cmd = Db.Cmd(c, """
            SELECT image_id FROM reports WHERE resolved_at IS NULL
            GROUP BY image_id ORDER BY COUNT(*) DESC, MIN(created_at) ASC LIMIT @l
            """, ("@l", limit)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetString(0));

        var result = new List<QueueEntry>();
        foreach (var id in ids)
        {
            var img = SocialService.GetImage(c, id);
            if (img == null) continue;
            var owner = SocialService.GetUser(c, img.OwnerId);
            var reports = new List<(string, string, string, string, long, long, long)>();
            // Each reporter's track record, to spot people mass-reporting for no reason.
            using (var cmd = Db.Cmd(c, """
                SELECT r.reporter_id, COALESCE(u.username, ''), r.reason, r.note, r.created_at,
                    (SELECT COUNT(*) FROM reports x WHERE x.reporter_id = r.reporter_id),
                    (SELECT COUNT(*) FROM reports x WHERE x.reporter_id = r.reporter_id AND x.resolution = 'dismissed')
                FROM reports r LEFT JOIN users u ON u.user_id = r.reporter_id
                WHERE r.image_id=@i AND r.resolved_at IS NULL ORDER BY r.created_at
                """, ("@i", id)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) reports.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
            result.Add(new QueueEntry(img, owner?.Username ?? "", owner?.Banned ?? false, reports.Count, reports));
        }
        return result;
    }

    /// <summary>Reports were unfounded: close them and un-hide the image if it was auto-hidden.</summary>
    public bool Dismiss(string imageId, string actor)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var img = SocialService.GetImage(c, imageId);
        if (img == null) return false;
        int closed = Db.Exec(c, tx, "UPDATE reports SET resolved_at=@now, resolution='dismissed' WHERE image_id=@i AND resolved_at IS NULL",
            ("@i", imageId), ("@now", now));
        if (img.Status == "hidden") Unhide(c, tx, img, now);
        Audit(c, tx, now, actor, "dismiss_reports", imageId);
        var owner = SocialService.GetUser(c, img.OwnerId);
        tx.Commit();
        _notify.Notify(new ModEvent("Reports dismissed", $"{closed} report(s) closed; the banner is fine.", ModColors.Undo,
            new List<(string, string)> { ("Owner", DiscordNotifier.Who(owner?.Username, img.OwnerId)), ("Moderator", DiscordNotifier.Esc(actor)) }));
        return true;
    }

    /// <summary>Deletes an image (file gone for good) and closes its reports.</summary>
    public bool RemoveImage(string imageId, string actor, string reason)
    {
        long now = Util.Now(_time);
        string? path = null, ownerName = null, ownerId = "";
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            var img = SocialService.GetImage(c, imageId);
            if (img == null) return false;
            RemoveImageInTx(c, tx, img, now, "removed");
            path = _social.ImagePath(img.Id, img.Ext);
            Audit(c, tx, now, actor, "remove_image", imageId, $"owner={img.OwnerId} reason={reason}");
            ownerName = SocialService.GetUser(c, img.OwnerId)?.Username;
            ownerId = img.OwnerId;
            tx.Commit();
        }
        SocialService.TryDelete(path);
        _notify.Notify(new ModEvent("Banner removed", "", ModColors.Action, new List<(string, string)>
            { ("Owner", DiscordNotifier.Who(ownerName, ownerId)), ("Reason", DiscordNotifier.Esc(reason)), ("Moderator", DiscordNotifier.Esc(actor)) },
            $"/admin/users/{ownerId}"));
        return true;
    }

    /// <summary>Un-hides an auto-hidden image. Only the owner's current banner goes back to active.</summary>
    private static void Unhide(SqliteConnection c, SqliteTransaction tx, ImageRow img, long now)
    {
        var owner = SocialService.GetUser(c, img.OwnerId);
        var restored = owner != null && !owner.Banned && owner.BannerImageId == img.Id ? "active" : "replaced";
        Db.Exec(c, tx, "UPDATE images SET status=@s, status_changed_at=@now WHERE id=@i AND status='hidden'",
            ("@s", restored), ("@i", img.Id), ("@now", now));
    }

    /// <summary>
    /// Blocks (or unblocks) a user from reporting. Blocking also throws out their open reports, and un-hides any
    /// banner that was only hidden because of them. Their reports keep looking successful to them.
    /// </summary>
    public bool SetReportBlocked(string userId, bool blocked, string actor)
    {
        long now = Util.Now(_time);
        int closed = 0, restored = 0;
        string name;
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            var u = SocialService.GetUser(c, userId);
            if (u == null || u.ReportBlocked == blocked) return false;
            name = u.Username;
            Db.Exec(c, tx, "UPDATE users SET report_blocked=@b WHERE user_id=@u", ("@b", blocked ? 1 : 0), ("@u", userId));
            if (blocked)
            {
                var affected = new List<string>();
                using (var cmd = Db.Cmd(c, "SELECT image_id FROM reports WHERE reporter_id=@u AND resolved_at IS NULL", ("@u", userId)))
                {
                    cmd.Transaction = tx;
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) affected.Add(r.GetString(0));
                }
                closed = Db.Exec(c, tx, "UPDATE reports SET resolved_at=@now, resolution='reporter_blocked' WHERE reporter_id=@u AND resolved_at IS NULL",
                    ("@u", userId), ("@now", now));
                foreach (var id in affected)
                {
                    var img = SocialService.GetImage(c, id);
                    if (img?.Status != "hidden") continue;
                    var open = (long)Db.Scalar(c, "SELECT COUNT(DISTINCT reporter_id) FROM reports WHERE image_id=@i AND resolved_at IS NULL", ("@i", id))!;
                    if (open < _o.AutoHideReportThreshold) { Unhide(c, tx, img, now); restored++; }
                }
            }
            Audit(c, tx, now, actor, blocked ? "block_reporting" : "unblock_reporting", userId,
                blocked ? $"closed {closed} open report(s), un-hid {restored} banner(s)" : "");
            tx.Commit();
        }
        _notify.Notify(new ModEvent(blocked ? "Blocked from reporting" : "Unblocked from reporting",
            blocked ? $"Closed {closed} of their open report(s) and un-hid {restored} banner(s)." : "",
            blocked ? ModColors.Action : ModColors.Undo,
            new List<(string, string)> { ("User", DiscordNotifier.Who(name, userId)), ("Moderator", DiscordNotifier.Esc(actor)) },
            $"/admin/users/{userId}"));
        return true;
    }

    private static void RemoveImageInTx(SqliteConnection c, SqliteTransaction tx, ImageRow img, long now, string resolution)
    {
        Db.Exec(c, tx, "UPDATE images SET status='removed', status_changed_at=@now WHERE id=@i", ("@i", img.Id), ("@now", now));
        Db.Exec(c, tx, "UPDATE users SET banner_image_id=NULL WHERE banner_image_id=@i", ("@i", img.Id));
        Db.Exec(c, tx, "UPDATE reports SET resolved_at=@now, resolution=@res WHERE image_id=@i AND resolved_at IS NULL",
            ("@i", img.Id), ("@now", now), ("@res", resolution));
    }

    /// <summary>
    /// Bans a user: every image they own is deleted, their banner cleared, and uploads/reports refused.
    /// Works for users who never verified too (pre-emptive ban by id).
    /// </summary>
    public void Ban(string userId, string actor, string reason)
    {
        long now = Util.Now(_time);
        var paths = new List<string>();
        string? banName;
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            Db.Exec(c, tx, """
                INSERT INTO users(user_id, username, first_verified_at, last_seen_at, banned, ban_reason, banned_at)
                VALUES(@u, '', @now, @now, 1, @r, @now)
                ON CONFLICT(user_id) DO UPDATE SET banned=1, ban_reason=excluded.ban_reason, banned_at=excluded.banned_at
                """, ("@u", userId), ("@r", reason), ("@now", now));
            var images = new List<ImageRow>();
            using (var cmd = Db.Cmd(c, "SELECT id FROM images WHERE owner_id=@u AND status<>'removed' AND status<>'purged'", ("@u", userId)))
            {
                cmd.Transaction = tx;
                using var r = cmd.ExecuteReader();
                var ids = new List<string>();
                while (r.Read()) ids.Add(r.GetString(0));
                r.Close();
                foreach (var id in ids)
                    if (SocialService.GetImage(c, id) is { } img) images.Add(img);
            }
            foreach (var img in images)
            {
                RemoveImageInTx(c, tx, img, now, "banned");
                paths.Add(_social.ImagePath(img.Id, img.Ext));
            }
            Db.Exec(c, tx, "UPDATE users SET banner_image_id=NULL WHERE user_id=@u", ("@u", userId));
            Audit(c, tx, now, actor, "ban", userId, reason);
            banName = SocialService.GetUser(c, userId)?.Username;
            tx.Commit();
        }
        foreach (var p in paths) SocialService.TryDelete(p);
        _notify.Notify(new ModEvent("User banned", $"{paths.Count} image(s) deleted.", ModColors.Action, new List<(string, string)>
            { ("User", DiscordNotifier.Who(banName, userId)), ("Reason", DiscordNotifier.Esc(reason)), ("Moderator", DiscordNotifier.Esc(actor)) },
            $"/admin/users/{userId}"));
    }

    public bool Unban(string userId, string actor)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        if (Db.Exec(c, tx, "UPDATE users SET banned=0, ban_reason=NULL, banned_at=NULL WHERE user_id=@u AND banned=1", ("@u", userId)) == 0)
            return false;
        Audit(c, tx, now, actor, "unban", userId);
        var name = SocialService.GetUser(c, userId)?.Username;
        tx.Commit();
        _notify.Notify(new ModEvent("User unbanned", "", ModColors.Undo, new List<(string, string)>
            { ("User", DiscordNotifier.Who(name, userId)), ("Moderator", DiscordNotifier.Esc(actor)) }, $"/admin/users/{userId}"));
        return true;
    }

    /// <param name="value">null = automatic, 0 = never treat as new, 1 = always treat as new.</param>
    public bool SetNewUserOverride(string userId, int? value, string actor)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        if (Db.Exec(c, tx, "UPDATE users SET new_user_override=@v WHERE user_id=@u", ("@v", value), ("@u", userId)) == 0)
            return false;
        Audit(c, tx, now, actor, "new_user_override", userId, value switch { null => "auto", 0 => "not_new", _ => "new" });
        tx.Commit();
        return true;
    }

    /// <summary>Marks a user as a trusted reporter: their New User sightings count without confirmations.</summary>
    public bool SetTrustedReporter(string userId, bool trusted, string actor)
    {
        long now = Util.Now(_time);
        string name;
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            var u = SocialService.GetUser(c, userId);
            if (u == null || u.TrustedReporter == trusted) return false;
            name = u.Username;
            Db.Exec(c, tx, "UPDATE users SET trusted_reporter=@t WHERE user_id=@u", ("@t", trusted ? 1 : 0), ("@u", userId));
            Audit(c, tx, now, actor, trusted ? "trust_reporter" : "untrust_reporter", userId);
            tx.Commit();
        }
        _notify.Notify(new ModEvent(trusted ? "Trusted reporter added" : "Trusted reporter removed", "", ModColors.Info,
            new List<(string, string)> { ("User", DiscordNotifier.Who(name, userId)), ("Moderator", DiscordNotifier.Esc(actor)) },
            $"/admin/users/{userId}"));
        return true;
    }

    public List<UserRow> TrustedReporters()
    {
        using var c = _db.Open();
        var ids = new List<string>();
        using (var cmd = Db.Cmd(c, "SELECT user_id FROM users WHERE trusted_reporter=1 ORDER BY username"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetString(0));
        return ids.Select(id => SocialService.GetUser(c, id)).Where(u => u != null).Select(u => u!).ToList();
    }

    public List<UserRow> SearchUsers(string query, int limit = 50)
    {
        using var c = _db.Open();
        var ids = new List<string>();
        var norm = Util.NormalizeUserId(query.Trim());
        using (var cmd = norm != null
            ? Db.Cmd(c, "SELECT user_id FROM users WHERE user_id=@q", ("@q", norm))
            : Db.Cmd(c, "SELECT user_id FROM users WHERE username LIKE @q ESCAPE '\\' ORDER BY last_seen_at DESC LIMIT @l",
                ("@q", "%" + EscapeLike(query.Trim()) + "%"), ("@l", limit)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetString(0));
        return ids.Select(id => SocialService.GetUser(c, id)).Where(u => u != null).Select(u => u!).ToList();
    }

    public List<ImageRow> UserImages(string userId)
    {
        using var c = _db.Open();
        var ids = new List<string>();
        using (var cmd = Db.Cmd(c, "SELECT id FROM images WHERE owner_id=@u ORDER BY created_at DESC LIMIT 50", ("@u", userId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetString(0));
        return ids.Select(id => SocialService.GetImage(c, id)!).Where(i => i != null).ToList();
    }

    /// <summary>Reports this user has filed (to spot false-report abuse).</summary>
    public List<(string ImageId, string Reason, long At, string? Resolution)> ReportsFiledBy(string userId)
    {
        using var c = _db.Open();
        var list = new List<(string, string, long, string?)>();
        using var cmd = Db.Cmd(c, "SELECT image_id, reason, created_at, resolution FROM reports WHERE reporter_id=@u ORDER BY created_at DESC LIMIT 100", ("@u", userId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return list;
    }

    public List<AuditEntry> AuditLog(int limit = 200)
    {
        using var c = _db.Open();
        var list = new List<AuditEntry>();
        using var cmd = Db.Cmd(c, "SELECT at, actor, action, target, detail FROM audit ORDER BY id DESC LIMIT @l", ("@l", limit));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AuditEntry(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
