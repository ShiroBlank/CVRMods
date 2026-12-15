using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

/// <summary>Hourly housekeeping: expired auth rows, stale presence, old sightings, retired image files.</summary>
public sealed class CleanupService : BackgroundService
{
    private readonly Db _db;
    private readonly SxOptions _o;
    private readonly TimeProvider _time;
    private readonly SocialService _social;
    private readonly ILogger<CleanupService> _log;

    public CleanupService(Db db, IOptions<SxOptions> o, TimeProvider time, SocialService social, ILogger<CleanupService> log)
    {
        _db = db;
        _o = o.Value;
        _time = time;
        _social = social;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { RunOnce(); }
            catch (Exception e) { _log.LogError(e, "Cleanup failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), ct); }
            catch (TaskCanceledException) { return; }
        }
    }

    public void RunOnce()
    {
        long now = Util.Now(_time);
        var files = new List<string>();
        using (var c = _db.Open())
        {
            Db.Exec(c, "DELETE FROM challenges WHERE expires_at < @t", ("@t", now - 86400));
            Db.Exec(c, "DELETE FROM sessions WHERE expires_at < @t", ("@t", now));
            Db.Exec(c, "DELETE FROM admin_sessions WHERE expires_at < @t", ("@t", now));
            Db.Exec(c, "DELETE FROM presence WHERE updated_at < @t", ("@t", now - 86400));
            Db.Exec(c, "DELETE FROM sightings WHERE seen_at < @t", ("@t", now - _o.NewUserSightingWindowDays * 86400L));

            // Replaced banners are kept for a while so late reports can still be reviewed, then purged,
            // unless a report is still open on them.
            using var tx = c.BeginTransaction();
            using (var cmd = Db.Cmd(c, """
                SELECT id, ext FROM images i
                WHERE status='replaced' AND status_changed_at < @t
                AND NOT EXISTS (SELECT 1 FROM reports r WHERE r.image_id=i.id AND r.resolved_at IS NULL)
                """, ("@t", now - _o.ReplacedImageRetentionDays * 86400L)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) files.Add(r.GetString(0) + "." + r.GetString(1));
            foreach (var f in files)
                Db.Exec(c, tx, "UPDATE images SET status='purged', status_changed_at=@now WHERE id=@id",
                    ("@id", f[..f.IndexOf('.')]), ("@now", now));
            tx.Commit();
        }
        foreach (var f in files) SocialService.TryDelete(Path.Combine(_db.ImagesDir, f));
        if (files.Count > 0) _log.LogInformation("Purged {Count} retired images", files.Count);
    }
}
