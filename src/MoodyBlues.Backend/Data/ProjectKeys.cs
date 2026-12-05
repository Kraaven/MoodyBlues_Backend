using MoodyBlues.Backend.Common;

namespace MoodyBlues.Backend.Data;

/// <summary>A fresh project key and everything the project row stores about it.</summary>
public readonly record struct ProjectKeyMaterial(string Key, string Hash, string Encrypted, string Prefix)
{
    public static ProjectKeyMaterial Create(IngestKeyProtector protector, Guid projectId, ProjectKeyKind kind)
    {
        string key = IngestAccess.NewKey(kind);
        return new ProjectKeyMaterial(
            key, Hashing.Sha256Hex(key), protector.Protect(key, projectId, kind), IngestAccess.DisplayPrefix(key));
    }

    public void ApplyTo(Project project, ProjectKeyKind kind, DateTime now)
    {
        if (kind == ProjectKeyKind.Record)
        {
            project.RecordKeyHash = Hash;
            project.RecordKeyEncrypted = Encrypted;
            project.RecordKeyPrefix = Prefix;
            project.RecordKeyCreatedAtUtc = now;
        }
        else
        {
            project.UploadKeyHash = Hash;
            project.UploadKeyEncrypted = Encrypted;
            project.UploadKeyPrefix = Prefix;
            project.UploadKeyCreatedAtUtc = now;
        }
    }
}
