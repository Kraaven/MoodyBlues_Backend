using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>Shared setup of the phase 6 tests: a database, a storage root, an admin-configured server and helpers that seed accounts, projects, versions and sessions.</summary>
public sealed class Phase6Fixture : IDisposable
{
    public const string AdminEmail = "admin@example.com";

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "mb-phase6-" + Guid.NewGuid().ToString("N"));

    public ServerConfig Config { get; }

    public StoragePaths Paths { get; }

    public MoodyBluesDbContext Db { get; } = TestDbContextFactory.Create();

    public IMemoryCache Cache { get; } = TestCaches.Fresh();

    public EmailQueue Emails { get; } = new();

    public LoginThrottle Throttle { get; } = new();

    public JwtTokenService Jwt { get; }

    public Phase6Fixture(string? backupStatusFile = null)
    {
        Config = new ServerConfig
        {
            JwtSecret = "test-secret-at-least-32-bytes-long!!",
            ScenesDir = Path.Combine(Root, "scenes"),
            SessionsDir = Path.Combine(Root, "sessions"),
            AdminEmail = AdminEmail,
            BackupStatusFile = backupStatusFile,
        };
        Paths = new StoragePaths(Config);
        Jwt = new JwtTokenService(Config);
    }

    public void Dispose()
    {
        Db.Dispose();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    public DefaultHttpContext Http(string ip = "203.0.113.9")
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        return context;
    }

    public async Task<User> AddUserAsync(string email = "owner@example.com", string password = "owner-password-1", bool admin = false)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = PasswordHasher.Hash(password),
            CreatedAtUtc = DateTime.UtcNow,
            Role = admin ? UserRole.Admin : UserRole.User,
        };
        Db.Users.Add(user);
        await Db.SaveChangesAsync();
        return user;
    }

    public async Task<Project> AddProjectAsync(User owner, string name = "Game")
    {
        var summary = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest(name), TestPrincipal.For(owner.Id), Db, TestProjects.Protector, Cache));
        return await Db.Projects.SingleAsync(p => p.Id == summary!.Id);
    }

    /// <summary>A scene version as the pipeline leaves it: the gzip upload and, when <paramref name="optimized"/>, the brotli optimized copy.</summary>
    public async Task<SceneRevision> AddRevisionAsync(Guid projectId, string sceneId, string hash, int version, byte[]? optimized = null)
    {
        await IngestEndpointsTests.SeedRevisionAsync(Db, projectId, sceneId, hash);
        SceneRevision revision = (await Db.SceneRevisions.FindAsync(projectId, sceneId, hash))!;
        revision.Version = version;
        byte[] original = IngestEndpointsTests.FakeGlb(80);
        await IngestEndpointsTests.WriteStoredRawAsync(Paths.SceneFull(revision.RawGlbPath), original);
        revision.RawSizeBytes = new FileInfo(Paths.SceneFull(revision.RawGlbPath)).Length;
        revision.RawDecodedSizeBytes = original.Length;
        if (optimized is not null)
        {
            revision.OptimizedGlbPath = Path.Combine(StoragePaths.SceneRevisionDir(projectId, sceneId, hash), StoragePaths.OptimizedGlbCompressedFile);
            await WriteBrotliAsync(Paths.SceneFull(revision.OptimizedGlbPath), optimized);
            revision.OptimizedSizeBytes = new FileInfo(Paths.SceneFull(revision.OptimizedGlbPath)).Length;
            revision.OptimizedDecodedSizeBytes = optimized.Length;
            revision.Status = SceneProcessingStatus.Ready;
        }

        await Db.SaveChangesAsync();
        return revision;
    }

    /// <summary>A session with its raw log and (when Ready) replay file on disk.</summary>
    public async Task<Session> AddSessionAsync(
        Guid projectId,
        SessionStatus status,
        DateTime createdAtUtc,
        string sceneId = "scene1",
        string? sceneHash = null,
        byte[]? replay = null,
        bool pinned = false,
        DateTime? warnedAtUtc = null)
    {
        var id = Guid.NewGuid();
        string dir = StoragePaths.SessionDir(projectId, id);
        string rawRelative = Path.Combine(dir, StoragePaths.RawLogCompressedFile);
        await WriteBrotliAsync(Paths.SessionFull(rawRelative), [1, 2, 3, 4]);
        var session = new Session
        {
            Id = id,
            ProjectId = projectId,
            SceneId = sceneId,
            SceneHash = sceneHash ?? new string('a', 64),
            ClientSessionId = id.ToString(),
            StreamTokenHash = id.ToString(),
            RawLogPath = rawRelative,
            RawLogSizeBytes = new FileInfo(Paths.SessionFull(rawRelative)).Length,
            Status = status,
            CreatedAtUtc = createdAtUtc,
            LastActivityUtc = createdAtUtc,
            Pinned = pinned,
            RetentionWarnedAtUtc = warnedAtUtc,
        };
        if (replay is not null)
        {
            session.ReplayPath = Path.Combine(dir, StoragePaths.ReplayFile);
            await WriteBrotliAsync(Paths.SessionFull(session.ReplayPath), replay);
            session.ReplaySizeBytes = new FileInfo(Paths.SessionFull(session.ReplayPath)).Length;
            session.ReplayDecodedSizeBytes = replay.Length;
        }

        Db.Sessions.Add(session);
        await Db.SaveChangesAsync();
        return session;
    }

    public string SessionDirFull(Session s) => Paths.SessionFull(StoragePaths.SessionDir(s.ProjectId, s.Id));

    public static async Task WriteBrotliAsync(string fullPath, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var file = File.Create(fullPath);
        await using var brotli = new BrotliStream(file, CompressionLevel.Fastest);
        await brotli.WriteAsync(content);
    }

    /// <summary>Runs a result against a response and returns its body bytes.</summary>
    public static async Task<byte[]> BodyBytesAsync(IResult result, HttpContext http)
    {
        http.Response.Body = new MemoryStream();
        await result.ExecuteAsync(http);
        return ((MemoryStream)http.Response.Body).ToArray();
    }

    public static async Task<int> StatusAsync(IResult result) => (await HttpResultTestHelpers.ExecuteAsync(result)).StatusCode;
}
