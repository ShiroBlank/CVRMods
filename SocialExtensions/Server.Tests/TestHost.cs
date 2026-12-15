using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ImageMagick;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using SocialExtensions.Server.Services;

namespace SocialExtensions.Server.Tests;

/// <summary>Stands in for the CVR API: tests control each account's id, name and bio.</summary>
public sealed class FakeCvr : ICvrProfileSource
{
    public readonly ConcurrentDictionary<string, CvrProfile> Profiles = new();
    public bool Down;
    public int Calls;

    public Task<CvrProfile?> GetProfileAsync(string userId, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        if (Down) return Task.FromResult<CvrProfile?>(null);
        return Task.FromResult(Profiles.TryGetValue(userId, out var p) ? p : null);
    }
}

/// <summary>Captures moderation notifications instead of posting them to Discord.</summary>
public sealed class RecordingNotifier : IModNotifier
{
    public readonly ConcurrentQueue<ModEvent> Events = new();
    public void Notify(ModEvent e) => Events.Enqueue(e);
}

public sealed class SxFactory : WebApplicationFactory<Program>
{
    public readonly RecordingNotifier Notes = new();
    public readonly FakeCvr Cvr = new();
    public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    public readonly string DataDir = Path.Combine(Path.GetTempPath(), "sx-tests-" + Guid.NewGuid().ToString("N"));
    public const string AdminPassword = "correct-horse-battery-staple";
    /// <summary>Extra settings; fill before the first request.</summary>
    public readonly Dictionary<string, string> Extra = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("SX:PublicBaseUrl", "https://sx.test");
        builder.UseSetting("SX:DataDir", DataDir);
        builder.UseSetting("SX:CvrServiceUsername", "svc");
        builder.UseSetting("SX:CvrServiceAccessKey", "svc-key");
        builder.UseSetting("SX:AdminPassword", AdminPassword);
        builder.UseSetting("SX:VerifyAttempts", "2");
        builder.UseSetting("SX:VerifyRetryDelayMs", "1");
        foreach (var (k, v) in Extra) builder.UseSetting(k, v);
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            s.RemoveAll<ICvrProfileSource>();
            s.AddSingleton<ICvrProfileSource>(Cvr);
            s.RemoveAll<IModNotifier>();
            s.AddSingleton<IModNotifier>(Notes);
            // Tests run cleanup explicitly.
            var cleanup = s.Single(d => d.ImplementationType == typeof(CleanupService));
            s.Remove(cleanup);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(DataDir, true); } catch { /* best effort */ }
    }

    public T Svc<T>() where T : notnull => Services.GetRequiredService<T>();

    public sealed record User(HttpClient Client, string Id, string Name);

    /// <summary>Runs the real challenge/verify flow with the fake CVR API.</summary>
    public async Task<User> Login(string? name = null, bool skipWait = true)
    {
        var id = Guid.NewGuid().ToString();
        name ??= "user-" + id[..6];
        var client = CreateClient();
        var ch = await (await client.PostAsJsonAsync("/api/v1/auth/challenge", new { userId = id })).Content.ReadFromJsonAsync<JsonElement>();
        Cvr.Profiles[id] = new CvrProfile(id, name, "my bio\n" + ch.GetProperty("code").GetString());
        var resp = await client.PostAsJsonAsync("/api/v1/auth/verify", new { challengeId = ch.GetProperty("challengeId").GetString() });
        resp.EnsureSuccessStatusCode();
        var v = await resp.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", v.GetProperty("token").GetString());
        if (skipWait)
            Svc<ModerationService>().SetNewUserOverride(id, 0, "test"); // bypass new-user rules for upload tests
        return new User(client, id, name);
    }

    public HttpClient Admin()
    {
        // Over https, like a real browser: the admin cookie is Secure and is never sent over plain http.
        return CreateClient(new WebApplicationFactoryClientOptions
            { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
    }
}

public static class TestExtensions
{
    public static async Task<HttpResponseMessage> Upload(this HttpClient c, byte[] data, string fileName = "banner.png")
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        return await c.PostAsync("/api/v1/me/banner", content);
    }

    public static async Task<JsonElement> Json(this HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();
}

public static class Images
{
    public static byte[] Png(int w = 300, int h = 100)
    {
        using var img = new MagickImage(MagickColors.CornflowerBlue, (uint)w, (uint)h);
        return img.ToByteArray(MagickFormat.Png);
    }

    public static byte[] JpegWithGps()
    {
        using var img = new MagickImage(MagickColors.OrangeRed, 200, 100);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.Artist, "SECRET-ARTIST");
        img.SetProfile(exif);
        img.Comment = "SECRET-COMMENT";
        return img.ToByteArray(MagickFormat.Jpeg);
    }

    public static byte[] Gif(int frames = 3, int w = 120, int h = 60)
    {
        using var coll = new MagickImageCollection();
        var colors = new[] { MagickColors.Red, MagickColors.Green, MagickColors.Blue };
        for (int i = 0; i < frames; i++)
        {
            var f = new MagickImage(colors[i % 3], (uint)w, (uint)h) { AnimationDelay = 10 };
            coll.Add(f);
        }
        return coll.ToByteArray(MagickFormat.Gif);
    }
}
