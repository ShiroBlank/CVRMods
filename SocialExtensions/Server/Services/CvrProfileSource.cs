using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

public sealed record CvrProfile(string Id, string Name, string Bio);

/// <summary>Reads public CVR profiles. Abstracted so tests can fake the CVR API.</summary>
public interface ICvrProfileSource
{
    /// <summary>Returns the profile, or null if it couldn't be read.</summary>
    Task<CvrProfile?> GetProfileAsync(string userId, CancellationToken ct);
}

/// <summary>Calls GET {CvrApiBaseUrl}/1/users/{id} with the service account's credentials.</summary>
public sealed class CvrApiProfileSource : ICvrProfileSource
{
    private readonly HttpClient _http;
    private readonly SxOptions _o;
    private readonly ILogger<CvrApiProfileSource> _log;

    public CvrApiProfileSource(HttpClient http, IOptions<SxOptions> options, ILogger<CvrApiProfileSource> log)
    {
        _http = http;
        _o = options.Value;
        _log = log;
    }

    public async Task<CvrProfile?> GetProfileAsync(string userId, CancellationToken ct)
    {
        // userId is already a validated lowercase GUID, so it's safe in the path.
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_o.CvrApiBaseUrl.TrimEnd('/')}/1/users/{userId}");
        req.Headers.TryAddWithoutValidation("Username", _o.CvrServiceUsername);
        req.Headers.TryAddWithoutValidation("AccessKey", _o.CvrServiceAccessKey);
        req.Headers.TryAddWithoutValidation("Platform", "Pc_Standalone");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("SocialExtensions-Server", "1.0"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning("CVR API request failed: {Message}", e.Message);
            return null;
        }

        using (resp)
        {
            string body;
            try { body = await resp.Content.ReadAsStringAsync(ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                _log.LogWarning("CVR API response couldn't be read: {Message}", e.Message);
                return null;
            }
            if (!resp.IsSuccessStatusCode)
            {
                // Log the error type only (never credentials or the profile itself).
                _log.LogWarning("CVR API returned {Status} for profile lookup: {Type}", (int)resp.StatusCode, ErrorType(body));
                return null;
            }
            return Parse(body);
        }
    }

    internal static CvrProfile? Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!TryGet(doc.RootElement, "data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            var id = GetString(data, "id");
            if (id == null) return null;
            return new CvrProfile(id, GetString(data, "name") ?? "", GetString(data, "profileBio") ?? "");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ErrorType(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return GetString(doc.RootElement, "type") ?? "unknown";
        }
        catch (JsonException) { return "non-json"; }
    }

    // The CVR API's JSON casing isn't documented; match property names case-insensitively.
    private static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var p in obj.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name) =>
        TryGet(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
