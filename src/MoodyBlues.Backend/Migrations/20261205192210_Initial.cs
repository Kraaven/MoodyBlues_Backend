using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MoodyBlues.Backend.Migrations;

/// <inheritdoc />
public partial class Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AppSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                RegistrationOpen = table.Column<bool>(type: "boolean", nullable: false),
                StorageBytes = table.Column<long>(type: "bigint", nullable: false),
                MaxProjects = table.Column<int>(type: "integer", nullable: false),
                MaxConcurrentRecordings = table.Column<int>(type: "integer", nullable: false),
                MaxSessionsPerDay = table.Column<int>(type: "integer", nullable: false),
                MaxRecordedBytesPerDay = table.Column<long>(type: "bigint", nullable: false),
                MaxSessionMinutes = table.Column<int>(type: "integer", nullable: false),
                MaxSessionBytes = table.Column<long>(type: "bigint", nullable: false),
                MaxSceneUploadBytes = table.Column<long>(type: "bigint", nullable: false),
                MaxRevisionsPerScene = table.Column<int>(type: "integer", nullable: false),
                RetentionDays = table.Column<int>(type: "integer", nullable: false),
                MinFreeDiskBytes = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AppSettings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AuditEvents",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: true),
                Action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Target = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Detail = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AuditEvents", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "EmailCodes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                Purpose = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EmailCodes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "UsageSnapshots",
            columns: table => new
            {
                Day = table.Column<DateOnly>(type: "date", nullable: false),
                SceneBytes = table.Column<long>(type: "bigint", nullable: false),
                RawLogBytes = table.Column<long>(type: "bigint", nullable: false),
                ReplayBytes = table.Column<long>(type: "bigint", nullable: false),
                Accounts = table.Column<int>(type: "integer", nullable: false),
                Projects = table.Column<int>(type: "integer", nullable: false),
                Scenes = table.Column<int>(type: "integer", nullable: false),
                SceneRevisions = table.Column<int>(type: "integer", nullable: false),
                Sessions = table.Column<int>(type: "integer", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UsageSnapshots", x => x.Day);
            });

        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Email = table.Column<string>(type: "text", nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: false),
                SecurityStamp = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "User"),
                SuspendedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                SuspendedReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                TermsAcceptedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastLoginAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RetentionWarningSentAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Projects",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RecordKeyHash = table.Column<string>(type: "text", nullable: false),
                RecordKeyEncrypted = table.Column<string>(type: "text", nullable: false),
                RecordKeyPrefix = table.Column<string>(type: "text", nullable: false),
                RecordKeyCreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UploadKeyHash = table.Column<string>(type: "text", nullable: false),
                UploadKeyEncrypted = table.Column<string>(type: "text", nullable: false),
                UploadKeyPrefix = table.Column<string>(type: "text", nullable: false),
                UploadKeyCreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RecordingPaused = table.Column<bool>(type: "boolean", nullable: false),
                ShareDefaultsJson = table.Column<string>(type: "jsonb", nullable: true),
                FirstConnectionAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                NotifyOnReplay = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "Off"),
                LastReplayNotifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Projects", x => x.Id);
                table.ForeignKey(
                    name: "FK_Projects_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RefreshTokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "text", nullable: false),
                FamilyId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ReplacedByTokenId = table.Column<Guid>(type: "uuid", nullable: true),
                RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RefreshTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_RefreshTokens_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserLimits",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                StorageBytes = table.Column<long>(type: "bigint", nullable: true),
                MaxProjects = table.Column<int>(type: "integer", nullable: true),
                MaxConcurrentRecordings = table.Column<int>(type: "integer", nullable: true),
                MaxSessionsPerDay = table.Column<int>(type: "integer", nullable: true),
                MaxRecordedBytesPerDay = table.Column<long>(type: "bigint", nullable: true),
                MaxSessionMinutes = table.Column<int>(type: "integer", nullable: true),
                MaxSessionBytes = table.Column<long>(type: "bigint", nullable: true),
                MaxSceneUploadBytes = table.Column<long>(type: "bigint", nullable: true),
                MaxRevisionsPerScene = table.Column<int>(type: "integer", nullable: true),
                RetentionDays = table.Column<int>(type: "integer", nullable: true),
                Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserLimits", x => x.UserId);
                table.ForeignKey(
                    name: "FK_UserLimits_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Scenes",
            columns: table => new
            {
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                SceneId = table.Column<string>(type: "text", nullable: false),
                LatestHash = table.Column<string>(type: "text", nullable: false),
                DisplayName = table.Column<string>(type: "text", nullable: true),
                UnityName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Scenes", x => new { x.ProjectId, x.SceneId });
                table.ForeignKey(
                    name: "FK_Scenes_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Sessions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                SceneId = table.Column<string>(type: "text", nullable: false),
                SceneHash = table.Column<string>(type: "text", nullable: false),
                ClientSessionId = table.Column<string>(type: "text", nullable: false),
                StreamTokenHash = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastActivityUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                EndedCleanly = table.Column<bool>(type: "boolean", nullable: false),
                ConnectionCount = table.Column<int>(type: "integer", nullable: false),
                RawLogPath = table.Column<string>(type: "text", nullable: false),
                RawLogSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                ReplayPath = table.Column<string>(type: "text", nullable: true),
                ReplaySizeBytes = table.Column<long>(type: "bigint", nullable: false),
                ReplayDecodedSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                DurationSeconds = table.Column<double>(type: "double precision", nullable: false),
                ObjectCount = table.Column<int>(type: "integer", nullable: false),
                SpawnCount = table.Column<int>(type: "integer", nullable: false),
                KeyframeCount = table.Column<long>(type: "bigint", nullable: false),
                DeltaPromotions = table.Column<long>(type: "bigint", nullable: false),
                HardClamps = table.Column<long>(type: "bigint", nullable: false),
                DroppedEvents = table.Column<long>(type: "bigint", nullable: false),
                RotationWidenings = table.Column<long>(type: "bigint", nullable: false),
                InfoLogCount = table.Column<int>(type: "integer", nullable: false),
                WarningLogCount = table.Column<int>(type: "integer", nullable: false),
                ErrorLogCount = table.Column<int>(type: "integer", nullable: false),
                ActivityJson = table.Column<string>(type: "jsonb", nullable: true),
                CompilerVersion = table.Column<int>(type: "integer", nullable: false),
                CompiledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ErrorMessage = table.Column<string>(type: "text", nullable: true),
                IsPublic = table.Column<bool>(type: "boolean", nullable: false),
                ShareToken = table.Column<string>(type: "text", nullable: true),
                ShareSettingsJson = table.Column<string>(type: "jsonb", nullable: true),
                ShareExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Pinned = table.Column<bool>(type: "boolean", nullable: false),
                RetentionWarnedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ShareIncludeNotes = table.Column<bool>(type: "boolean", nullable: false),
                ShareAllowEmbed = table.Column<bool>(type: "boolean", nullable: false),
                BuildVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Platform = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                UnityVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Tags = table.Column<string[]>(type: "text[]", nullable: false),
                NotificationPending = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Sessions", x => x.Id);
                table.ForeignKey(
                    name: "FK_Sessions_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "SceneRevisions",
            columns: table => new
            {
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                SceneId = table.Column<string>(type: "text", nullable: false),
                Hash = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                RawGlbPath = table.Column<string>(type: "text", nullable: false),
                RawSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                RawDecodedSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                OptimizedGlbPath = table.Column<string>(type: "text", nullable: true),
                OptimizedSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                OptimizedDecodedSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                RegistryPath = table.Column<string>(type: "text", nullable: true),
                RegistryReady = table.Column<bool>(type: "boolean", nullable: false),
                TrackedObjectCount = table.Column<int>(type: "integer", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                ErrorMessage = table.Column<string>(type: "text", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SceneRevisions", x => new { x.ProjectId, x.SceneId, x.Hash });
                table.ForeignKey(
                    name: "FK_SceneRevisions_Scenes_ProjectId_SceneId",
                    columns: x => new { x.ProjectId, x.SceneId },
                    principalTable: "Scenes",
                    principalColumns: new[] { "ProjectId", "SceneId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Notes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                AuthorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TimeSec = table.Column<double>(type: "double precision", nullable: false),
                Text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Notes", x => x.Id);
                table.ForeignKey(
                    name: "FK_Notes_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AuditEvents_AtUtc",
            table: "AuditEvents",
            column: "AtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_EmailCodes_Email_Purpose",
            table: "EmailCodes",
            columns: new[] { "Email", "Purpose" });

        migrationBuilder.CreateIndex(
            name: "IX_Notes_SessionId",
            table: "Notes",
            column: "SessionId");

        migrationBuilder.CreateIndex(
            name: "IX_Projects_RecordKeyHash",
            table: "Projects",
            column: "RecordKeyHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Projects_UploadKeyHash",
            table: "Projects",
            column: "UploadKeyHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Projects_UserId",
            table: "Projects",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_RefreshTokens_FamilyId",
            table: "RefreshTokens",
            column: "FamilyId");

        migrationBuilder.CreateIndex(
            name: "IX_RefreshTokens_TokenHash",
            table: "RefreshTokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RefreshTokens_UserId",
            table: "RefreshTokens",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_SceneRevisions_ProjectId_SceneId_Version",
            table: "SceneRevisions",
            columns: new[] { "ProjectId", "SceneId", "Version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SceneRevisions_Status",
            table: "SceneRevisions",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_NotificationPending",
            table: "Sessions",
            column: "NotificationPending",
            filter: "\"NotificationPending\"");

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_ProjectId_ClientSessionId",
            table: "Sessions",
            columns: new[] { "ProjectId", "ClientSessionId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_ProjectId_CreatedAtUtc",
            table: "Sessions",
            columns: new[] { "ProjectId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_ProjectId_SceneId",
            table: "Sessions",
            columns: new[] { "ProjectId", "SceneId" });

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_ShareToken",
            table: "Sessions",
            column: "ShareToken",
            unique: true,
            filter: "\"ShareToken\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_Status",
            table: "Sessions",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_StreamTokenHash",
            table: "Sessions",
            column: "StreamTokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_Tags",
            table: "Sessions",
            column: "Tags")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_Users_Email",
            table: "Users",
            column: "Email",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AppSettings");

        migrationBuilder.DropTable(
            name: "AuditEvents");

        migrationBuilder.DropTable(
            name: "EmailCodes");

        migrationBuilder.DropTable(
            name: "Notes");

        migrationBuilder.DropTable(
            name: "RefreshTokens");

        migrationBuilder.DropTable(
            name: "SceneRevisions");

        migrationBuilder.DropTable(
            name: "UsageSnapshots");

        migrationBuilder.DropTable(
            name: "UserLimits");

        migrationBuilder.DropTable(
            name: "Sessions");

        migrationBuilder.DropTable(
            name: "Scenes");

        migrationBuilder.DropTable(
            name: "Projects");

        migrationBuilder.DropTable(
            name: "Users");
    }
}
