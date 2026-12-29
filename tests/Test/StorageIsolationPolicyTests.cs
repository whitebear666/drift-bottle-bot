using Application.Common;

namespace Test;

public sealed class StorageIsolationPolicyTests
{
    [LinuxStorageFact]
    public void Storage_paths_reject_linked_ancestors()
    {
        var root = Directory.CreateTempSubdirectory("drift-storage-links-");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root.FullName, "data")).FullName;
            var link = Path.Combine(root.FullName, "linked");
            Directory.CreateSymbolicLink(link, data);
            Assert.Throws<InvalidOperationException>(() =>
                StorageIsolationPolicy.Validate(Path.Combine(data, "live.db"), Path.Combine(link, "keys")));
            Assert.Throws<InvalidOperationException>(() =>
                StorageIsolationPolicy.Validate(Path.Combine(link, "live.db"), Path.Combine(root.FullName, "admin", "keys")));
            Assert.Throws<InvalidOperationException>(() =>
                StorageIsolationPolicy.ValidateDatabasePath(Path.Combine(link, "live.db")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Shared_database_and_private_keys_must_be_separate()
    {
        var root = Path.Combine(Path.GetTempPath(), "drift-storage-policy");
        var db = Path.Combine(root, "data", "live.db");
        StorageIsolationPolicy.Validate(db, Path.Combine(root, "admin", "keys"));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.Validate(db, Path.Combine(root, "data")));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.Validate(db, Path.Combine(root, "data", "nested", "keys")));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.Validate(db, root));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.Validate(db, Path.Combine(root, "data", "..", "data", "keys")));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.Validate(db, "relative"));
        Assert.Throws<InvalidOperationException>(() => StorageIsolationPolicy.ValidateDatabasePath("relative.db"));
        StorageIsolationPolicy.ValidateDatabasePath(db);
    }
}

public sealed class LinuxStorageFactAttribute : FactAttribute
{
    public LinuxStorageFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires Linux symbolic links.";
    }
}
