using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using SocialExtensions.Server.Endpoints;
using SocialExtensions.Server.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<SxOptions>().Bind(builder.Configuration.GetSection("SX"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<ImageProcessor>();
builder.Services.AddSingleton<SocialService>();
builder.Services.AddSingleton<ModerationService>();
builder.Services.AddSingleton<AuthService>();
if (builder.Configuration.GetValue<bool>("SX:DevSkipCvrVerification"))
    builder.Services.AddSingleton<ICvrProfileSource, DevProfileSource>();
else
    builder.Services.AddHttpClient<ICvrProfileSource, CvrApiProfileSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
            c.MaxResponseContentBufferSize = 1024 * 1024; // a profile is a few KB
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<CleanupService>();
if (!string.IsNullOrEmpty(builder.Configuration["SX:DiscordWebhookUrl"]))
{
    builder.Services.AddHttpClient(DiscordNotifier.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<DiscordNotifier>();
    builder.Services.AddSingleton<IModNotifier>(sp => sp.GetRequiredService<DiscordNotifier>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordNotifier>());
}
else
    builder.Services.AddSingleton<IModNotifier, NullNotifier>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 1024 * 1024; // JSON endpoints; the upload endpoint raises its own limit
});

// Real client IPs from a trusted reverse proxy (rate limiting only; IPs are never stored or logged).
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    var proxies = new SxOptions { TrustedProxies = builder.Configuration["SX:TrustedProxies"] ?? "" };
    List<(System.Net.IPAddress Address, int? PrefixLength)> parsed;
    try { parsed = proxies.ParseTrustedProxies(); }
    catch (FormatException) { parsed = new(); } // reported properly by SxOptions.Validate at startup
    if (parsed.Count > 0)
    {
        o.KnownProxies.Clear();
        o.KnownNetworks.Clear();
        foreach (var (ip, prefix) in parsed)
        {
            if (prefix is int p) o.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(ip, p));
            else o.KnownProxies.Add(ip);
        }
    }
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.ContentType = "application/json";
        await ctx.HttpContext.Response.WriteAsync("{\"error\":\"rate_limited\",\"message\":\"rate_limited\"}", ct);
    };

    static RateLimitPartition<string> Window(string key, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = window,
            QueueLimit = 0,
        });

    // Backstop for everything, per client IP: stops floods that dodge the per-token limits with made-up tokens.
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx => Window("all:" + ClientIp.Get(ctx), 1200, TimeSpan.FromMinutes(1)));

    // Anonymous endpoints: keyed by client IP (kept in memory only, never logged or stored).
    o.AddPolicy("auth", ctx => Window("auth:" + ClientIp.Get(ctx), 10, TimeSpan.FromMinutes(1)));
    o.AddPolicy("admin-login", ctx => Window("login:" + ClientIp.Get(ctx), 5, TimeSpan.FromMinutes(1)));
    o.AddPolicy("images", ctx => Window("img:" + ClientIp.Get(ctx), 600, TimeSpan.FromMinutes(1)));
    // Authenticated endpoints: keyed by a hash of the bearer token, falling back to IP.
    o.AddPolicy("user", ctx => Window("user:" + ClientIp.UserKey(ctx), 120, TimeSpan.FromMinutes(1)));
    o.AddPolicy("upload", ctx => Window("upload:" + ClientIp.UserKey(ctx), 5, TimeSpan.FromMinutes(1)));
});

var app = builder.Build();

var sxOptions = app.Services.GetRequiredService<IOptions<SxOptions>>().Value;
sxOptions.Validate();
if (sxOptions.DevSkipCvrVerification)
    app.Logger.LogWarning("DEV MODE: CVR account verification is DISABLED. Never expose this server to other machines.");

// Self-test for deployments: `--check-cvr <userId>` reads one profile with the service account and exits.
if (args.Length >= 1 && args[0] == "--check-cvr")
{
    if (sxOptions.DevSkipCvrVerification)
    {
        Console.Error.WriteLine("--check-cvr is meaningless in dev mode (CVR verification is off).");
        return 2;
    }
    var checkId = args.Length >= 2 ? Util.NormalizeUserId(args[1]) : null;
    if (checkId == null)
    {
        Console.Error.WriteLine("Usage: --check-cvr <CVR user id (GUID)>");
        return 2;
    }
    var profile = await app.Services.GetRequiredService<ICvrProfileSource>().GetProfileAsync(checkId, CancellationToken.None);
    if (profile == null || !string.Equals(profile.Id, checkId, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("FAILED: couldn't read that profile with the service account. See the warning above for the CVR API's answer.");
        return 1;
    }
    Console.WriteLine($"OK: read the profile of '{profile.Name}' (bio: {profile.Bio.Length} characters). Account verification will work.");
    return 0;
}

// (After --check-cvr, which runs next to the live service.) Admin sessions don't survive a restart, so changing SX__AdminPassword (which needs a restart) logs everyone out.
using (var c = app.Services.GetRequiredService<Db>().Open())
    Db.Exec(c, "DELETE FROM admin_sessions");

// Remember whether the connection itself came from a trusted proxy, before UseForwardedHeaders rewrites the address.
var fwd = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
app.Use((ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip != null && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
    bool trusted = ip != null && (System.Net.IPAddress.IsLoopback(ip) || fwd.KnownProxies.Contains(ip)
                                  || fwd.KnownNetworks.Any(n => n.Contains(ip)));
    if (trusted) ctx.Items[ClientIp.ViaTrustedProxy] = true;
    return next(ctx);
});
app.UseForwardedHeaders();

var warnedUntrustedProxy = 0;
app.Use(async (ctx, next) =>
{
    // X-Forwarded-For still present = it came from a proxy we don't trust, so it was ignored.
    if (ctx.Request.Headers.ContainsKey("X-Forwarded-For") && Interlocked.Exchange(ref warnedUntrustedProxy, 1) == 0)
        app.Logger.LogWarning("Got X-Forwarded-For from an address that isn't a trusted proxy, so it was ignored and clients " +
                              "behind that proxy share one rate limit. Set SX__TrustedProxies to your reverse proxy's address.");
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    try
    {
        await next();
    }
    catch (Exception e) when (!ctx.Response.HasStarted && e is not OperationCanceledException)
    {
        app.Logger.LogError(e, "Unhandled error on {Path}", ctx.Request.Path);
        ctx.Response.Clear();
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { error = "server_error", message = "server_error" });
    }
});
app.UseRateLimiter();

ApiEndpoints.Map(app);
AdminEndpoints.Map(app);

app.Run();
return 0;

/// <summary>Client identity for rate limiting only.</summary>
static class ClientIp
{
    public const string ViaTrustedProxy = "sx.viaTrustedProxy";

    public static string Get(HttpContext ctx)
    {
        var o = ctx.RequestServices.GetRequiredService<IOptions<SxOptions>>().Value;
        // Only believe CF-Connecting-IP when it was relayed by our own proxy; a direct client could set anything.
        if (o.TrustCloudflareHeaders && ctx.Items.ContainsKey(ViaTrustedProxy))
        {
            var cf = ctx.Request.Headers["CF-Connecting-IP"].ToString();
            if (cf.Length is > 0 and < 64) return cf;
        }
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    public static string UserKey(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.Ordinal) && auth.Length < 200
            ? "t:" + Util.Sha256Hex(auth)[..16]
            : "ip:" + Get(ctx);
    }
}

public partial class Program;
