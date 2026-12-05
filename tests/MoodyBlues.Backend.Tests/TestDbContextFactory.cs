using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Tests;

/// <summary>Builds a fresh EF Core InMemory-backed <see cref="MoodyBluesDbContext"/> per test -- no live Postgres needed.</summary>
public static class TestDbContextFactory
{
    public static MoodyBluesDbContext Create(bool registrationOpen = true)
    {
        var options = new DbContextOptionsBuilder<MoodyBluesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new MoodyBluesDbContext(options);
        if (registrationOpen)
        {
            // Registration is closed by default; the account tests need it open.
            db.AppSettings.Add(new AppSettings { RegistrationOpen = true });
            db.SaveChanges();
        }

        return db;
    }
}

/// <summary>The server config and ingest key protector the project endpoints need in tests.</summary>
public static class TestProjects
{
    public static readonly Config.ServerConfig Config = new();

    public static readonly IngestKeyProtector Protector = new(Config);
}

/// <summary>A fresh in-memory cache, so a limit changed in the database is seen by the next call.</summary>
public static class TestCaches
{
    public static Microsoft.Extensions.Caching.Memory.IMemoryCache Fresh() => new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
}
