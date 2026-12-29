namespace Application.Common;

public static class StorageIsolationPolicy
{
    public static void ValidateDatabasePath(string databasePath)
    {
        if (!Path.IsPathFullyQualified(databasePath))
            throw new InvalidOperationException("Production database path must be absolute.");
        RejectLinkedComponents(Path.GetFullPath(databasePath));
    }

    public static void Validate(string databasePath, string keyRingPath)
    {
        if (!Path.IsPathFullyQualified(databasePath) || !Path.IsPathFullyQualified(keyRingPath))
            throw new InvalidOperationException("Production database and key ring paths must be absolute.");

        var database = Path.GetFullPath(databasePath);
        var dataDirectory = Path.GetDirectoryName(database)
            ?? throw new InvalidOperationException("Database must have a parent directory.");
        var keys = Path.GetFullPath(keyRingPath);
        ValidateDatabasePath(database);
        RejectLinkedComponents(keys);
        // The Bot has access to the database directory, including its SQLite sidecars.
        if (Contains(dataDirectory, keys) || Contains(keys, database))
            throw new InvalidOperationException("Production key ring must be outside the shared database directory.");
    }

    private static void RejectLinkedComponents(string path)
    {
        // Check existing ancestors too: the final directory may not have been created yet.
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Production storage paths must not contain symbolic links or junctions.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static bool Contains(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }
}
