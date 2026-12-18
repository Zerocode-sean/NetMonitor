using Microsoft.Data.Sqlite;

namespace NetMonitor;

public static class DatabasePathResolver
{
    public static string Resolve(string configuredPath)
    {
        string dataDirectory;

        if (OperatingSystem.IsWindows())
        {
            dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NetMonitor");
        }
        else if (OperatingSystem.IsMacOS())
        {
            dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Application Support",
                "NetMonitor");
        }
        else
        {
            string? xdgDataHome =
                Environment.GetEnvironmentVariable("XDG_DATA_HOME");

            string baseDirectory =
                !string.IsNullOrWhiteSpace(xdgDataHome)
                && Path.IsPathRooted(xdgDataHome)
                    ? xdgDataHome
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".local",
                        "share");

            dataDirectory = Path.Combine(baseDirectory, "NetMonitor");
        }

        Directory.CreateDirectory(dataDirectory);

        string destination = Path.GetFullPath(
            Path.Combine(dataDirectory, "netmonitor.db"));

        // Resolve the legacy path relative to the current working directory.
        string source = Path.GetFullPath(configuredPath);

        bool samePath = string.Equals(
            source,
            destination,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

        if (samePath)
        {
            if (File.Exists(destination))
                ValidateDatabase(destination);

            return destination;
        }

        // An existing persistent database is always preferred.
        // Never overwrite it with the legacy database.
        if (File.Exists(destination))
        {
            ValidateDatabase(destination);

            if (File.Exists(source))
            {
                Console.WriteLine(
                    "Using the existing persistent database. " +
                    "The legacy database has been left untouched:");

                Console.WriteLine($"Legacy: {source}");
            }

            return destination;
        }

        // No destination exists, so attempt migration if a legacy database exists.
        if (!File.Exists(source))
        {
            Console.WriteLine(
                "No existing database found. A new database will be created.");

            return destination;
        }

        Console.WriteLine($"Migrating database from: {source}");

        // Use a unique temporary file in the destination directory.
        // This keeps the eventual rename on the same filesystem.
        string temporaryPath =
            destination + "." + Guid.NewGuid().ToString("N") + ".migrating";

        try
        {
            var sourceConnectionString =
                new SqliteConnectionStringBuilder
                {
                    DataSource = source,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString();

            var temporaryConnectionString =
                new SqliteConnectionStringBuilder
                {
                    DataSource = temporaryPath
                }.ToString();

            // SQLite's online backup API safely includes committed WAL data.
            using (var sourceConnection =
                   new SqliteConnection(sourceConnectionString))
            using (var temporaryConnection =
                   new SqliteConnection(temporaryConnectionString))
            {
                sourceConnection.Open();
                temporaryConnection.Open();

                sourceConnection.BackupDatabase(temporaryConnection);
            }

            // Validate the completed backup before publishing it.
            ValidateDatabase(temporaryPath);

            // Atomic rename within the same directory.
            // This will not overwrite an existing destination.
            File.Move(temporaryPath, destination);

            Console.WriteLine(
                $"Database migration completed: {destination}");

            Console.WriteLine(
                "The original database has been preserved.");
        }
        finally
        {
            // Remove an incomplete temporary database if migration failed.
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        return destination;
    }

    private static void ValidateDatabase(string databasePath)
    {
        var connectionString =
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();

        using var connection = new SqliteConnection(connectionString);

        connection.Open();

        // Check database integrity.
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA integrity_check;";

            using var reader = command.ExecuteReader();

            var errors = new List<string>();

            while (reader.Read())
            {
                string result = reader.GetString(0);

                if (!string.Equals(
                        result,
                        "ok",
                        StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(result);
                }
            }

            if (errors.Count > 0)
            {
                throw new InvalidOperationException(
                    $"SQLite integrity check failed for '{databasePath}': " +
                    string.Join("; ", errors));
            }
        }

        // Check for foreign-key violations.
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_key_check;";

            using var reader = command.ExecuteReader();

            var violations = new List<string>();

            while (reader.Read())
            {
                var details = new string[reader.FieldCount];

                for (int i = 0; i < reader.FieldCount; i++)
                {
                    details[i] = reader.IsDBNull(i)
                        ? "NULL"
                        : reader.GetValue(i).ToString() ?? "NULL";
                }

                violations.Add(string.Join(", ", details));
            }

            if (violations.Count > 0)
            {
                throw new InvalidOperationException(
                    $"SQLite foreign-key check failed for '{databasePath}': " +
                    string.Join("; ", violations));
            }
        }

        Console.WriteLine($"Database validation passed: {databasePath}");
    }
}