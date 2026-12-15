using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

public sealed record ChallengeResult(string ChallengeId, string Code, long ExpiresAt);

public sealed record SessionResult(string Token, string UserId, string Username, long ExpiresAt);

public enum VerifyError { None, NotFound, Expired, BioMismatch, CvrUnavailable }

public sealed class AuthService
{
    private readonly Db _db;
    private readonly ICvrProfileSource _cvr;
    private readonly SxOptions _o;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthService> _log;
    // Caps how often we call the CVR API in total, so nobody can get the service account throttled or flagged.
    private readonly TokenBucketRateLimiter _cvrBudget;

    public AuthService(Db db, ICvrProfileSource cvr, IOptions<SxOptions> o, TimeProvider time, ILogger<AuthService> log)
    {
        _db = db;
        _cvr = cvr;
        _o = o.Value;
        _time = time;
        _log = log;
        _cvrBudget = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = Math.Max(1, _o.MaxCvrCallsPerMinute),
            TokensPerPeriod = Math.Max(1, _o.MaxCvrCallsPerMinute),
            ReplenishmentPeriod = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    /// <summary>
    /// Creates a one-time bio code for userId. There's deliberately no per-account cap: anyone can ask for a
    /// challenge for any id, so a cap would let a stranger lock someone out of verifying. Abuse is bounded by
    /// the per-IP rate limit and the global CVR budget instead.
    /// </summary>
    public ChallengeResult CreateChallenge(string userId)
    {
        long now = Util.Now(_time);
        using var c = _db.Open();

        var id = Util.RandomId();
        var code = Util.ChallengeCode();
        long expires = now + _o.ChallengeMinutes * 60L;
        Db.Exec(c, "INSERT INTO challenges(id,user_id,code,created_at,expires_at,used) VALUES(@id,@u,@code,@now,@exp,0)",
            ("@id", id), ("@u", userId), ("@code", code), ("@now", now), ("@exp", expires));
        return new ChallengeResult(id, code, expires);
    }

    public async Task<(SessionResult? Session, VerifyError Error)> VerifyAsync(string challengeId, CancellationToken ct)
    {
        if (challengeId.Length > 64) return (null, VerifyError.NotFound);
        long now = Util.Now(_time);
        string userId, code;
        using (var c = _db.Open())
        {
            using var cmd = Db.Cmd(c, "SELECT user_id, code, expires_at, used FROM challenges WHERE id=@id", ("@id", challengeId));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (null, VerifyError.NotFound);
            userId = r.GetString(0);
            code = r.GetString(1);
            if (r.GetInt64(3) != 0) return (null, VerifyError.NotFound);
            if (r.GetInt64(2) <= now) return (null, VerifyError.Expired);
            r.Close();

            // Burn the challenge before talking to CVR so it can never be replayed or raced.
            if (Db.Exec(c, "UPDATE challenges SET used=1 WHERE id=@id AND used=0", ("@id", challengeId)) != 1)
                return (null, VerifyError.NotFound);
        }

        CvrProfile? profile = null;
        bool sawProfile = false;
        for (int attempt = 0; attempt < Math.Max(1, _o.VerifyAttempts); attempt++)
        {
            if (attempt > 0) await Task.Delay(_o.VerifyRetryDelayMs, ct);
            using (var lease = _cvrBudget.AttemptAcquire())
            {
                if (!lease.IsAcquired)
                {
                    _log.LogWarning("CVR API budget ({PerMinute}/min) used up; verification is paused briefly", _o.MaxCvrCallsPerMinute);
                    break;
                }
            }
            profile = await _cvr.GetProfileAsync(userId, ct);
            if (profile == null) continue;
            sawProfile = true;
            if (string.Equals(profile.Id, userId, StringComparison.OrdinalIgnoreCase)
                && profile.Bio.Contains(code, StringComparison.Ordinal))
                break;
            profile = null;
        }

        if (profile == null)
            return (null, sawProfile ? VerifyError.BioMismatch : VerifyError.CvrUnavailable);

        now = Util.Now(_time);
        var token = Util.RandomId(32);
        long expires = now + _o.SessionDays * 86400L;
        var name = profile.Name.Length > 64 ? profile.Name[..64] : profile.Name;
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            Db.Exec(c, tx, """
                INSERT INTO users(user_id, username, first_verified_at, last_seen_at) VALUES(@u, @n, @now, @now)
                ON CONFLICT(user_id) DO UPDATE SET username=excluded.username, last_seen_at=excluded.last_seen_at
                """, ("@u", userId), ("@n", name), ("@now", now));
            Db.Exec(c, tx, "INSERT INTO sessions(token_hash,user_id,created_at,expires_at) VALUES(@h,@u,@now,@exp)",
                ("@h", Util.Sha256Hex(token)), ("@u", userId), ("@now", now), ("@exp", expires));
            tx.Commit();
        }
        _log.LogInformation("User {UserId} verified", userId);
        return (new SessionResult(token, userId, name, expires), VerifyError.None);
    }

    /// <summary>Resolves a bearer token to a user id, or null.</summary>
    public string? Authenticate(string? authorizationHeader)
    {
        if (authorizationHeader == null || !authorizationHeader.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        var token = authorizationHeader.Substring(7).Trim();
        if (token.Length is < 20 or > 100) return null;
        long now = Util.Now(_time);
        using var c = _db.Open();
        var userId = Db.Scalar(c, "SELECT user_id FROM sessions WHERE token_hash=@h AND expires_at>@now",
            ("@h", Util.Sha256Hex(token)), ("@now", now)) as string;
        if (userId == null) return null;
        // Keep last_seen_at coarse (hourly) so we don't write on every request.
        Db.Exec(c, "UPDATE users SET last_seen_at=@now WHERE user_id=@u AND last_seen_at<@cut",
            ("@now", now), ("@u", userId), ("@cut", now - 3600));
        return userId;
    }

    public void Logout(string? authorizationHeader)
    {
        if (authorizationHeader == null || !authorizationHeader.StartsWith("Bearer ", StringComparison.Ordinal)) return;
        using var c = _db.Open();
        Db.Exec(c, "DELETE FROM sessions WHERE token_hash=@h", ("@h", Util.Sha256Hex(authorizationHeader.Substring(7).Trim())));
    }
}
