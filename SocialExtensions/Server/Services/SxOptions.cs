namespace SocialExtensions.Server.Services;

/// <summary>Server configuration, bound from the "SX" section (env vars: SX__PublicBaseUrl etc.).</summary>
public sealed class SxOptions
{
    /// <summary>Public https base URL clients reach this server at, e.g. https://sx.example.com (no trailing slash).</summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>Where the SQLite database and images are stored.</summary>
    public string DataDir { get; set; } = "data";

    public string CvrApiBaseUrl { get; set; } = "https://api.chilloutvr.net";

    /// <summary>Username of the dedicated CVR service account used to read profiles during verification.</summary>
    public string CvrServiceUsername { get; set; } = "";

    /// <summary>AccessKey of the CVR service account. Keep it secret: it is a full account credential.</summary>
    public string CvrServiceAccessKey { get; set; } = "";

    /// <summary>Password for the /admin moderation panel. At least 12 characters.</summary>
    public string AdminPassword { get; set; } = "";

    /// <summary>
    /// Use the CF-Connecting-IP header as the client IP for rate limiting. Only enable behind Cloudflare. The header is
    /// only honoured on connections from a trusted proxy (TrustedProxies, or loopback), never from direct clients.
    /// </summary>
    public bool TrustCloudflareHeaders { get; set; }

    /// <summary>
    /// Reverse proxies allowed to set X-Forwarded-For / X-Forwarded-Proto: comma-separated IPs or CIDR ranges
    /// (e.g. "10.0.0.5" or "10.0.0.0/24"). Empty = only a proxy on this machine (loopback) is trusted.
    /// Without this, every request behind a remote proxy looks like it comes from the proxy, and all
    /// players share one rate limit.
    /// </summary>
    public string TrustedProxies { get; set; } = "";

    /// <summary>Parses <see cref="TrustedProxies"/>. Throws FormatException on a bad entry.</summary>
    public List<(System.Net.IPAddress Address, int? PrefixLength)> ParseTrustedProxies()
    {
        var list = new List<(System.Net.IPAddress, int?)>();
        foreach (var raw in TrustedProxies.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split('/');
            if (parts.Length > 2 || !System.Net.IPAddress.TryParse(parts[0], out var ip))
                throw new FormatException($"'{raw}' is not an IP address or CIDR range.");
            int? prefix = null;
            if (parts.Length == 2)
            {
                int max = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                if (!int.TryParse(parts[1], out var p) || p < 0 || p > max)
                    throw new FormatException($"'{raw}' has an invalid prefix length.");
                prefix = p;
            }
            list.Add((ip, prefix));
        }
        return list;
    }

    /// <summary>
    /// LOCAL TESTING ONLY: skip the CVR bio check (any client can claim any account). Only allowed when
    /// PublicBaseUrl points at this machine (localhost / 127.0.0.1 / ::1).
    /// </summary>
    public bool DevSkipCvrVerification { get; set; }

    /// <summary>
    /// Optional Discord webhook for the mod team (new reports, auto-hides, moderator actions). Keep it secret:
    /// anyone with the URL can post to that channel. Empty = off.
    /// </summary>
    public string DiscordWebhookUrl { get; set; } = "";

    // Upload limits
    public long MaxUploadBytes { get; set; } = 8 * 1024 * 1024;
    public long MaxStoredBytes { get; set; } = 12 * 1024 * 1024;
    public int MaxImageWidth { get; set; } = 2048;
    public int MaxImageHeight { get; set; } = 2048;
    public long MaxTotalPixels { get; set; } = 150_000_000;
    public int MaxUploadsPerHour { get; set; } = 10;

    // Auth
    public int SessionDays { get; set; } = 30;
    public int ChallengeMinutes { get; set; } = 5;
    /// <summary>Total CVR API profile reads per minute, across all users (protects the service account).</summary>
    public int MaxCvrCallsPerMinute { get; set; } = 60;
    public int VerifyAttempts { get; set; } = 3;
    public int VerifyRetryDelayMs { get; set; } = 1500;

    // New-user gate
    /// <summary>
    /// Uploads need proof the account isn't new: another mod user must have seen it in an instance without CVR's
    /// New User tag (one trusted reporter, or NewUserReporterThreshold ordinary ones). Saved permanently once met.
    /// Off by default: it's only practical once there are enough mod users that joining an instance or two does it.
    /// </summary>
    public bool RequireNotNewConfirmation { get; set; } = false;

    /// <summary>Optional extra wait (days) after an account first verifies before it can upload. 0 = off (default).</summary>
    public int NewUserWaitDays { get; set; } = 0;
    public int NewUserReporterThreshold { get; set; } = 2;
    public int NewUserSightingWindowDays { get; set; } = 7;

    // Moderation
    public int AutoHideReportThreshold { get; set; } = 3;
    public int ReplacedImageRetentionDays { get; set; } = 7;

    // Presence
    public int PresenceStaleMinutes { get; set; } = 15;

    public void Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
            errors.Add("SX:PublicBaseUrl must be an absolute http(s) URL.");
        if (PublicBaseUrl.EndsWith('/'))
            errors.Add("SX:PublicBaseUrl must not end with '/'.");
        if (DevSkipCvrVerification && (u == null || !u.IsLoopback))
            errors.Add("SX:DevSkipCvrVerification is only allowed with a localhost PublicBaseUrl.");
        if (!DevSkipCvrVerification && (string.IsNullOrWhiteSpace(CvrServiceUsername) || string.IsNullOrWhiteSpace(CvrServiceAccessKey)))
            errors.Add("SX:CvrServiceUsername and SX:CvrServiceAccessKey are required (account verification needs them).");
        try { ParseTrustedProxies(); }
        catch (FormatException e) { errors.Add("SX:TrustedProxies: " + e.Message); }
        if (DiscordWebhookUrl.Length > 0 && !DiscordNotifier.IsValidWebhookUrl(DiscordWebhookUrl))
            errors.Add("SX:DiscordWebhookUrl must be a Discord webhook URL (https://discord.com/api/webhooks/<id>/<token>).");
        if (AdminPassword.Length < 12)
            errors.Add("SX:AdminPassword must be at least 12 characters (moderation is mandatory).");
        if (MaxUploadBytes <= 0 || MaxStoredBytes <= 0 || MaxImageWidth <= 0 || MaxImageHeight <= 0)
            errors.Add("Upload limits must be positive.");
        if (NewUserReporterThreshold < 1 || AutoHideReportThreshold < 1)
            errors.Add("Thresholds must be at least 1.");
        if (errors.Count > 0)
            throw new InvalidOperationException("Invalid configuration:\n" + string.Join("\n", errors));
    }
}
