using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

/// <summary>A moderation event for the mod team (new report, ban, ...).</summary>
public sealed record ModEvent(string Title, string Description, int Color, IReadOnlyList<(string Name, string Value)> Fields,
    string? Link = null);

public interface IModNotifier
{
    /// <summary>Queues an event. Never blocks and never throws.</summary>
    void Notify(ModEvent e);
}

public sealed class NullNotifier : IModNotifier
{
    public void Notify(ModEvent e) { }
}

public static class ModColors
{
    public const int Report = 0xE0A030;
    public const int Hidden = 0xE06030;
    public const int Action = 0xC03030;
    public const int Undo = 0x30A050;
    public const int Info = 0x5070D0;
}

/// <summary>
/// Posts moderation events to a Discord webhook (SX:DiscordWebhookUrl). Events are queued and sent one at a time
/// in the background, so a slow or down Discord never slows the API. Never sends IP addresses; user-written text
/// is escaped and mentions are disabled, so nobody can ping @everyone or hide a link through a report note.
/// </summary>
public sealed partial class DiscordNotifier : BackgroundService, IModNotifier
{
    public const string HttpClientName = "discord";

    [GeneratedRegex(@"^https://(discord\.com|discordapp\.com|ptb\.discord\.com|canary\.discord\.com)/api/webhooks/[0-9]{5,30}/[A-Za-z0-9_-]{20,200}\z")]
    private static partial Regex WebhookRegex();

    public static bool IsValidWebhookUrl(string url) => WebhookRegex().IsMatch(url);

    private readonly Channel<ModEvent> _queue = Channel.CreateBounded<ModEvent>(
        new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly IHttpClientFactory _http;
    private readonly SxOptions _o;
    private readonly ILogger<DiscordNotifier> _log;
    private int _dropped;

    public DiscordNotifier(IHttpClientFactory http, IOptions<SxOptions> o, ILogger<DiscordNotifier> log)
    {
        _http = http;
        _o = o.Value;
        _log = log;
    }

    public void Notify(ModEvent e)
    {
        if (!_queue.Writer.TryWrite(e) && Interlocked.Increment(ref _dropped) == 1)
            _log.LogWarning("Discord notification queue is full; dropping events until it drains");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var e in _queue.Reader.ReadAllAsync(ct))
            {
                int dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                    await SendAsync(new ModEvent("Notifications dropped", $"{dropped} event(s) weren't posted because too many happened at once. Check the admin panel.",
                        ModColors.Info, Array.Empty<(string, string)>()), ct);
                await SendAsync(e, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Sends one event, waiting out Discord's rate limits (up to 3 tries). Public for tests.</summary>
    public async Task<bool> SendAsync(ModEvent e, CancellationToken ct)
    {
        var json = BuildPayload(e, _o.PublicBaseUrl);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var client = _http.CreateClient(HttpClientName);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync(_o.DiscordWebhookUrl, content, ct);
                if (resp.IsSuccessStatusCode) return true;
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(RetryAfter(resp, await SafeBody(resp, ct)), ct);
                    continue;
                }
                // Never log the webhook URL: it's a secret that lets anyone post to the channel.
                _log.LogWarning("Discord webhook returned {Status}; event '{Title}' not posted", (int)resp.StatusCode, e.Title);
                if ((int)resp.StatusCode >= 500) { await Task.Delay(2000, ct); continue; }
                return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.LogWarning("Discord webhook request failed ({Error})", ex.GetType().Name);
                await Task.Delay(2000, ct);
            }
        }
        return false;
    }

    private static async Task<string> SafeBody(HttpResponseMessage r, CancellationToken ct)
    {
        try { return await r.Content.ReadAsStringAsync(ct); }
        catch (Exception) { return ""; }
    }

    private static TimeSpan RetryAfter(HttpResponseMessage resp, string body)
    {
        double secs = 2;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("retry_after", out var v) && v.TryGetDouble(out var d)) secs = d;
        }
        catch (JsonException) { }
        if (resp.Headers.RetryAfter?.Delta is { } delta) secs = Math.Max(secs, delta.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(secs, 0.5, 60));
    }

    public static string BuildPayload(ModEvent e, string publicBaseUrl)
    {
        var embed = new Dictionary<string, object>
        {
            ["title"] = Trunc(e.Title, 256),
            ["description"] = Trunc(e.Description, 4000),
            ["color"] = e.Color,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("o"),
            ["fields"] = e.Fields.Take(25).Select(f => new Dictionary<string, object>
            {
                ["name"] = Trunc(f.Name, 256),
                ["value"] = Trunc(f.Value.Length == 0 ? "—" : f.Value, 1024),
                ["inline"] = f.Value.Length < 40,
            }).ToList(),
        };
        if (e.Link != null) embed["url"] = publicBaseUrl + e.Link;
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["username"] = "Social Extensions",
            ["allowed_mentions"] = new Dictionary<string, object> { ["parse"] = Array.Empty<string>() },
            ["embeds"] = new[] { embed },
        });
    }

    /// <summary>Escapes Discord markdown in user-written text (names, notes) so it shows literally.</summary>
    public static string Esc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '[' or ']' or '<' or '@' || (i == 0 && ch is '#' or '-'))
                sb.Append('\\');
            sb.Append(char.IsControl(ch) ? ' ' : ch);
            // Break "://" so a note can't become a clickable link in the mod channel.
            if (ch == ':' && i + 2 < s.Length && s[i + 1] == '/' && s[i + 2] == '/') sb.Append('\u200b');
        }
        return sb.ToString();
    }

    /// <summary>"name (id)" with the name escaped.</summary>
    public static string Who(string? name, string id) => string.IsNullOrEmpty(name) ? $"`{id}`" : $"{Esc(name)} (`{id}`)";

    private static string Trunc(string s, int max) => s.Length > max ? s[..(max - 1)] + "…" : s;
}
