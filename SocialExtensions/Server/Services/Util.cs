using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SocialExtensions.Server.Services;

public static partial class Util
{
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\z")]
    private static partial Regex GuidRegex();

    /// <summary>Normalises a CVR user id (lowercase GUID). Returns null if it isn't one.</summary>
    public static string? NormalizeUserId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length != 36) return null;
        var lower = id.ToLowerInvariant();
        return GuidRegex().IsMatch(lower) ? lower : null;
    }

    /// <summary>Validates, dedupes and lowercases a list of user ids. Invalid entries are dropped.</summary>
    public static List<string> NormalizeUserIds(IEnumerable<string?>? ids, int max)
    {
        var set = new HashSet<string>();
        var list = new List<string>();
        if (ids == null) return list;
        foreach (var raw in ids)
        {
            var id = NormalizeUserId(raw);
            if (id != null && set.Add(id))
            {
                list.Add(id);
                if (list.Count >= max) break;
            }
        }
        return list;
    }

    /// <summary>URL-safe random id. 16 bytes -> 22 chars.</summary>
    public static string RandomId(int bytes = 16) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Hex(string s) => Sha256Hex(Encoding.UTF8.GetBytes(s));

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789"; // no 0/O, 1/I/L, U

    /// <summary>One-time bio code, e.g. SX-7KQ2M9XWHT4P (12 chars, ~59 bits).</summary>
    public static string ChallengeCode()
    {
        var sb = new StringBuilder("SX-", 15);
        for (int i = 0; i < 12; i++) sb.Append(CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]);
        return sb.ToString();
    }

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    public static long Now(TimeProvider t) => t.GetUtcNow().ToUnixTimeSeconds();
}
