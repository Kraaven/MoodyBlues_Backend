using Microsoft.EntityFrameworkCore;

namespace MoodyBlues.Backend.Data;

/// <summary>
/// EF Core context. Postgres holds metadata only; GLBs, raw logs and replay files live on disk
/// under ScenesDir / SessionsDir and are referenced by relative path.
/// </summary>
public sealed class MoodyBluesDbContext(DbContextOptions<MoodyBluesDbContext> options) : DbContext(options)
{
    public DbSet<Scene> Scenes => Set<Scene>();

    public DbSet<SceneRevision> SceneRevisions => Set<SceneRevision>();

    public DbSet<User> Users => Set<User>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    public DbSet<EmailCode> EmailCodes => Set<EmailCode>();

    public DbSet<AppSettings> AppSettings => Set<AppSettings>();

    public DbSet<UserLimits> UserLimits => Set<UserLimits>();

    public DbSet<UsageSnapshot> UsageSnapshots => Set<UsageSnapshot>();

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Scene>(entity =>
        {
            entity.HasKey(s => new { s.ProjectId, s.SceneId });
            entity.HasOne<Project>().WithMany().HasForeignKey(s => s.ProjectId);
            entity.Property(s => s.UnityName).HasMaxLength(200);
        });

        modelBuilder.Entity<SceneRevision>(entity =>
        {
            entity.HasKey(r => new { r.ProjectId, r.SceneId, r.Hash });
            entity.HasOne<Scene>().WithMany().HasForeignKey(r => new { r.ProjectId, r.SceneId });
            entity.HasIndex(r => r.Status);
            entity.HasIndex(r => new { r.ProjectId, r.SceneId, r.Version }).IsUnique();
            entity.Ignore(r => r.ServableSizeBytes);
            entity.Ignore(r => r.StoredBytes);
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(u => u.Id);
            entity.HasIndex(u => u.Email).IsUnique();
            entity.Property(u => u.Role).HasConversion<string>().HasMaxLength(16).HasDefaultValue(UserRole.User);
            entity.Property(u => u.SuspendedReason).HasMaxLength(500);
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.HasIndex(p => p.RecordKeyHash).IsUnique();
            entity.HasIndex(p => p.UploadKeyHash).IsUnique();
            entity.HasOne<User>().WithMany().HasForeignKey(p => p.UserId);
            entity.Property(p => p.ShareDefaultsJson).HasColumnType("jsonb");
            entity.Property(p => p.NotifyOnReplay).HasConversion<string>().HasMaxLength(16).HasDefaultValue(ReplayNotifyMode.Off);
        });

        modelBuilder.Entity<Session>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.HasIndex(s => new { s.ProjectId, s.SceneId });
            entity.HasIndex(s => new { s.ProjectId, s.ClientSessionId }).IsUnique();
            entity.HasIndex(s => s.StreamTokenHash).IsUnique();
            entity.HasIndex(s => s.Status);
            entity.HasIndex(s => new { s.ProjectId, s.CreatedAtUtc });
            entity.HasIndex(s => s.Tags).HasMethod("gin");
            entity.HasIndex(s => s.NotificationPending).HasFilter("\"NotificationPending\"");
            entity.Property(s => s.BuildVersion).HasMaxLength(100);
            entity.Property(s => s.Platform).HasMaxLength(100);
            entity.Property(s => s.UnityVersion).HasMaxLength(100);
            entity.Property(s => s.Label).HasMaxLength(100);
            entity.HasIndex(s => s.ShareToken).IsUnique().HasFilter("\"ShareToken\" IS NOT NULL");

            // No FK to Scene/SceneRevision: the client streams and uploads concurrently, so a
            // session can exist before its scene revision does. The compile worker waits for it.
            entity.HasOne<Project>().WithMany().HasForeignKey(s => s.ProjectId);
            entity.Property(s => s.ActivityJson).HasColumnType("jsonb");
            entity.Property(s => s.ShareSettingsJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<Note>(entity =>
        {
            entity.HasKey(n => n.Id);
            entity.HasIndex(n => n.SessionId);
            entity.Property(n => n.Text).HasMaxLength(2000);
            entity.HasOne<Session>().WithMany().HasForeignKey(n => n.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.FamilyId);
            entity.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.AtUtc);
            entity.Property(e => e.Action).HasMaxLength(64);
            entity.Property(e => e.Target).HasMaxLength(512);
            entity.Property(e => e.Detail).HasMaxLength(2048);
        });

        modelBuilder.Entity<EmailCode>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => new { c.Email, c.Purpose });
            entity.Property(c => c.Email).HasMaxLength(320);
            entity.Property(c => c.Purpose).HasConversion<string>().HasMaxLength(16);
            entity.Property(c => c.CodeHash).HasMaxLength(64);
        });

        modelBuilder.Entity<AppSettings>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<UserLimits>(entity =>
        {
            entity.HasKey(l => l.UserId);
            entity.HasOne<User>().WithOne().HasForeignKey<UserLimits>(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(l => l.Note).HasMaxLength(1000);
        });

        modelBuilder.Entity<UsageSnapshot>(entity =>
        {
            entity.HasKey(u => u.Day);
        });
    }
}
