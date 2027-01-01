using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Archieve.Server.Data;

public class ArchieveDb(DbContextOptions<ArchieveDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<Game> Games => Set<Game>();
    public DbSet<Wish> Wishes => Set<Wish>();
    public DbSet<WishUser> WishUsers => Set<WishUser>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>().HasIndex(u => u.NameKey).IsUnique();
        model.Entity<User>().Property(u => u.DescriptionLanguage).HasDefaultValue("de");
        model.Entity<Session>().HasIndex(s => s.TokenHash).IsUnique();
        model.Entity<Invite>().HasIndex(i => i.TokenHash).IsUnique();
        model.Entity<Game>().HasIndex(g => g.Folder).IsUnique();
        model.Entity<Wish>().HasIndex(w => w.Source).IsUnique();
        model.Entity<WishUser>().HasKey(u => new { u.WishId, u.UserId });
        model.Entity<Wish>().HasMany(w => w.Users).WithOne().HasForeignKey(u => u.WishId);
        model.Entity<WishUser>().HasOne(u => u.User).WithMany().HasForeignKey(u => u.UserId);
        // One JSON text. The migration "MehrereStartdateien" writes it too, with the same property names.
        model.Entity<Game>().Property(g => g.StartEntries).HasConversion(
            v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
            v => JsonSerializer.Deserialize<List<StartEntry>>(v, JsonSerializerOptions.Default)!,
            new ValueComparer<List<StartEntry>>(
                (a, b) => a!.SequenceEqual(b!),
                v => v.Aggregate(0, (hash, entry) => HashCode.Combine(hash, entry)),
                v => v.ToList()));
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder conventions) =>
        conventions.Properties<DateTime>().HaveConversion<UtcConverter>();

    // SQLite drops the kind of a DateTime. Without this, the API would send times without a zone.
    private sealed class UtcConverter()
        : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
