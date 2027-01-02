using Archieve.Server.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Auth;

/// <summary>
/// "--reset-two-factor" on the command line, for the only admin who lost the phone. Works while the server runs.
/// </summary>
public static class TwoFactorReset
{
    /// <summary>Turns the two-factor sign-in of one account off.</summary>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(string name, string dataDir, TextWriter output)
    {
        var database = Path.Join(Path.GetFullPath(dataDir), "archieve.db");
        if (!File.Exists(database))
        {
            output.WriteLine($"There is no database at {database}. Check ARCHIEVE_DATA.");
            return 1;
        }

        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();
        try
        {
            await using var db = new ArchieveDb(new DbContextOptionsBuilder<ArchieveDb>().UseSqlite(connection).Options);
            await using var transaction = await db.Database.BeginTransactionAsync();
            var key = User.KeyFor(name);
            var user = await db.Users.SingleOrDefaultAsync(u => u.NameKey == key);
            if (user is null)
            {
                output.WriteLine($"There is no account named \"{name}\".");
                return 1;
            }
            await TwoFactor.RemoveAsync(db, user.Id);
            await transaction.CommitAsync();
            output.WriteLine($"Two-factor sign-in is off for \"{user.Name}\".");
            return 0;
        }
        catch (Exception e) when (e is SqliteException or DbUpdateException)
        {
            output.WriteLine($"The database could not be changed: {e.Message}");
            return 1;
        }
    }
}
