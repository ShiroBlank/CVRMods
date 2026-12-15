namespace SocialExtensions.Server.Services;

/// <summary>
/// LOCAL TESTING ONLY (SX:DevSkipCvrVerification). Pretends the CVR API returned a bio containing the user's
/// latest challenge code, so the server can run without a CVR service account. This trusts whatever user id
/// the client claims, so <see cref="SxOptions.Validate"/> only allows it on a loopback PublicBaseUrl.
/// </summary>
public sealed class DevProfileSource : ICvrProfileSource
{
    private readonly Db _db;
    public DevProfileSource(Db db) => _db = db;

    public Task<CvrProfile?> GetProfileAsync(string userId, CancellationToken ct)
    {
        using var c = _db.Open();
        var code = Db.Scalar(c, "SELECT code FROM challenges WHERE user_id=@u ORDER BY created_at DESC, rowid DESC LIMIT 1", ("@u", userId)) as string;
        return Task.FromResult<CvrProfile?>(code == null ? null : new CvrProfile(userId, "dev-" + userId[..8], code));
    }
}
