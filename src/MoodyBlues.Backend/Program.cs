using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using MoodyBlues.Backend.Account;
using MoodyBlues.Backend.Admin;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Compiler;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Monitoring;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Scenes.Processing;
using MoodyBlues.Backend.Sessions;
using MoodyBlues.Backend.Storage;

var config = ServerConfig.FromEnvironment();

StartupChecks.Validate(config);

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://{config.Host}:{config.Port}");

// The compile and scene workers poll the database every few seconds; at Information, EF Core logs every SQL
// command, which made ~38,000 lines an hour of the server log. Warnings and errors still show; the
// application's own ConsoleLog lines (one per upload, session start and end, and compile) carry the story.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", Microsoft.Extensions.Logging.LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", Microsoft.Extensions.Logging.LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore", Microsoft.Extensions.Logging.LogLevel.Warning);

builder.Services.AddSingleton(config);
builder.Services.AddSingleton<StoragePaths>();
builder.Services.AddSingleton<RawLogWriterRegistry>();
builder.Services.AddSingleton<ActiveConnections>();
builder.Services.AddSingleton<SceneWorkSignal>();
builder.Services.AddSingleton<CompileWorkSignal>();
builder.Services.AddSingleton<StreamServer>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<IngestKeyProtector>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<EmailQueue>();
builder.Services.AddSingleton<AccountExistsThrottle>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<AlertService>();
if (config.SmtpEnabled)
{
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
}
else
{
    builder.Services.AddSingleton<IEmailSender, ConsoleEmailSender>();
}

builder.Services.AddHostedService<EmailDispatchService>();
builder.Services.AddScoped<IGltfOptimizer, NodeGltfOptimizer>();
builder.Services.AddHostedService<SceneProcessingWorker>();
builder.Services.AddHostedService<CompileWorker>();
builder.Services.AddHostedService<UsageSnapshotService>();
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<AlertMonitorService>();
builder.Services.AddDbContext<MoodyBluesDbContext>(options => options.UseNpgsql(config.DbConnectionString));
builder.Services.AddRequestDecompression();

builder.Services.AddMoodyBluesRateLimits(config.TrustCloudflare);

// Enums travel as their names ("Ready", not 3) so the dashboard needs no lookup table.
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddCors(options => options.AddPolicy("dashboard", policy => policy
    .WithOrigins(config.CorsOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    // Readable by the viewer, which sizes its download progress from it (see SceneEndpoints.ServeRevisionAsync).
    .WithExposedHeaders(SceneEndpoints.DecodedLengthHeader)
    // The dashboard signs in with httpOnly cookies, so its requests carry credentials.
    .AllowCredentials()));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new JwtTokenService(config).BuildValidationParameters();
        options.Events = new JwtBearerEvents
        {
            // The dashboard's access token is in an httpOnly cookie; a Bearer header still wins.
            OnMessageReceived = context =>
            {
                if (string.IsNullOrEmpty(context.Token) && context.Request.Cookies.TryGetValue(AuthCookies.AccessCookie, out string? cookie))
                {
                    context.Token = cookie;
                }

                return Task.CompletedTask;
            },
            // A signed token is only as good as the account's current security stamp: password resets,
            // sign out everywhere and the like rotate it, which kills every access token issued before.
            OnTokenValidated = async context =>
            {
                IServiceProvider services = context.HttpContext.RequestServices;
                if (context.Principal is null ||
                    !await SecurityStamps.IsCurrentAsync(
                        services.GetRequiredService<MoodyBluesDbContext>(),
                        services.GetRequiredService<IMemoryCache>(),
                        context.Principal,
                        context.HttpContext.RequestAborted))
                {
                    context.Fail("The access token was revoked.");
                }
            },
        };
    });
builder.Services.AddAuthorization(options => options.AddPolicy(
    AdminAccess.Policy,
    policy => policy.RequireAuthenticatedUser().AddRequirements(new AdminRequirement())));
builder.Services.AddScoped<IAuthorizationHandler, AdminAuthorizationHandler>();

if (config.TrustForwardedHeaders)
{
    // Only the listed proxies are believed (StartupChecks refuses an empty list): the backend shares the
    // Docker proxy network with other containers, and trusting any sender would let one of them spoof
    // X-Forwarded-For and so pick its own rate-limit bucket.
    (IPAddress[] proxyAddresses, System.Net.IPNetwork[] proxyNetworks) = TrustedProxyList.Resolve(config.TrustedProxies);
    ConsoleLog.Info(
        $"Trusting forwarded headers from: {string.Join(", ", proxyAddresses.Select(a => a.ToString()).Concat(proxyNetworks.Select(n => n.ToString())))} " +
        $"(from {string.Join(", ", config.TrustedProxies)}).");
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (IPAddress address in proxyAddresses)
        {
            options.KnownProxies.Add(address);
        }

        foreach (System.Net.IPNetwork network in proxyNetworks)
        {
            options.KnownIPNetworks.Add(network);
        }
    });
}

var app = builder.Build();

using (IServiceScope migrationScope = app.Services.CreateScope())
{
    var db = migrationScope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
    await db.Database.MigrateAsync();
    await AdminBootstrap.ApplyAsync(db, config);
}

if (config.TrustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.UseGlobalExceptionHandling(config);
app.UseSecurityHeaders(config);
app.UseCors("dashboard");
app.UseCsrfProtection();
app.UseRequestDecompression();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Unauthenticated and cheap, for an uptime monitor; HealthReport explains the fields. Nothing in it is a path or a secret.
app.MapGet("/health", async (MoodyBluesDbContext db, IMemoryCache cache) =>
{
    (int statusCode, HealthResponse body) = await HealthReport.BuildAsync(db, cache, config, DateTime.UtcNow);
    return Results.Json(body, statusCode: statusCode);
});

HandshakeEndpoints.Map(app);
SceneCheckEndpoints.Map(app);
StreamServer.Map(app);
SceneUploadEndpoints.Map(app);
AuthEndpoints.Map(app);
AccountEndpoints.Map(app);
ProjectEndpoints.Map(app);
SceneEndpoints.Map(app);
SessionEndpoints.Map(app);
ProjectSessionsEndpoints.Map(app);
ShareEndpoints.Map(app);
AdminEndpoints.Map(app);

ConsoleLog.Info(
    $"MoodyBlues backend listening on http://{config.Host}:{config.Port}/ " +
    $"(public {config.PublicScheme}://{config.PublicHostAndPort()}); scenes={Path.GetFullPath(config.ScenesDir)} " +
    $"sessions={Path.GetFullPath(config.SessionsDir)}");

await app.RunAsync();
