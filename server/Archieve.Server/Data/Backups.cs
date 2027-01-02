using Microsoft.Data.Sqlite;

namespace Archieve.Server.Data;

/// <summary>
/// Copies the database once a day. The games can be read from their folders again, but accounts and
/// invitations are only here.
/// </summary>
public class Backups(string database, string folder, TimeProvider time, ILogger<Backups> logger) : BackgroundService
{
    private const int Kept = 7;
    private const string Prefix = "archieve-";

    /// <summary>
    /// Puts the newest usable copy in place if the database is missing or damaged. A damaged one is kept next to it.
    /// </summary>
    /// <returns>True if a copy was restored.</returns>
    public static bool RestoreIfNeeded(string database, string folder, ILogger logger)
    {
        var exists = File.Exists(database);
        if (exists && IsHealthy(database))
            return false;
        if (exists)
            logger.LogError("The database {File} is damaged.", database);
        if (All(folder).Find(IsHealthy) is not { } newest)
        {
            if (exists)
                throw new InvalidOperationException($"The database {database} is damaged and there is no backup in {folder}.");
            return false;
        }

        SqliteConnection.ClearAllPools();
        foreach (var end in new[] { "", "-wal", "-shm" })
            if (File.Exists(database + end))
                File.Move(database + end, $"{database}.damaged{end}", overwrite: true);
        // First under another name, so that a crash in between leads to another try.
        File.Copy(newest, database + ".new", overwrite: true);
        File.Move(database + ".new", database);
        logger.LogWarning("The database was restored from {File}.", newest);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                logger.LogError(e, "The database could not be backed up to {Folder}.", folder);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }

    /// <summary>
    /// Does nothing if there is a copy from today, or if there are no accounts yet: restoring such a copy would
    /// let the next visitor become the admin.
    /// </summary>
    public void Save()
    {
        Directory.CreateDirectory(folder);
        var day = time.GetUtcNow().ToOffset(time.LocalTimeZone.GetUtcOffset(time.GetUtcNow()));
        var target = Path.Combine(folder, $"{Prefix}{day:yyyy-MM-dd}.db");
        if (!File.Exists(target))
        {
            var draft = target + ".tmp";
            File.Delete(draft);
            using (var connection = Open(database, SqliteOpenMode.ReadWrite))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM Users)";
                if (command.ExecuteScalar() is 0L)
                    return;
                command.CommandText = "VACUUM INTO $target";
                command.Parameters.AddWithValue("$target", draft);
                command.ExecuteNonQuery();
            }
            // It contains the hashes of the passwords and the secrets of the two-factor sign-in.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(draft, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(draft, target);
        }
        foreach (var old in All(folder).Skip(Kept))
            File.Delete(old);
    }

    /// <summary>The copies, newest first.</summary>
    private static List<string> All(string folder) => Directory.Exists(folder)
        ? [.. Directory.EnumerateFiles(folder, Prefix + "????-??-??.db").OrderDescending(StringComparer.Ordinal)]
        : [];

    private static bool IsHealthy(string file)
    {
        try
        {
            using var connection = Open(file, SqliteOpenMode.ReadWrite);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1)";
            return command.ExecuteScalar() as string == "ok";
        }
        // Everything else, such as missing rights, is no damage and has to come up.
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26)
        {
            return false;
        }
    }

    private static SqliteConnection Open(string file, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
