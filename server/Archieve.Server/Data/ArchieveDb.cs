using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Archieve.Server.Data;

public class ArchieveDb(DbContextOptions<ArchieveDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<Passkey> Passkeys => Set<Passkey>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<Game> Games => Set<Game>();
    public DbSet<Wish> Wishes => Set<Wish>();
    public DbSet<WishUser> WishUsers => Set<WishUser>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<InstallOrder> InstallOrders => Set<InstallOrder>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>().HasIndex(u => u.NameKey).IsUnique();
        model.Entity<User>().Property(u => u.DescriptionLanguage).HasDefaultValue("de");
        model.Entity<RecoveryCode>().HasOne<User>().WithMany().HasForeignKey(c => c.UserId);
        model.Entity<Passkey>().HasOne<User>().WithMany().HasForeignKey(p => p.UserId);
        model.Entity<Passkey>().HasIndex(p => p.CredentialId).IsUnique();
        model.Entity<Session>().HasIndex(s => s.TokenHash).IsUnique();
        model.Entity<Invite>().HasIndex(i => i.TokenHash).IsUnique();
        model.Entity<Game>().HasIndex(g => g.Folder).IsUnique();
        model.Entity<Wish>().HasIndex(w => w.Source).IsUnique();
        model.Entity<WishUser>().HasKey(u => new { u.WishId, u.UserId });
        model.Entity<Wish>().HasMany(w => w.Users).WithOne().HasForeignKey(u => u.WishId);
        model.Entity<WishUser>().HasOne(u => u.User).WithMany().HasForeignKey(u => u.UserId);
        model.Entity<Device>().HasIndex(d => d.SessionId).IsUnique();
        model.Entity<Device>().HasOne(d => d.Session).WithMany().HasForeignKey(d => d.SessionId);
        model.Entity<Device>().HasMany(d => d.Orders).WithOne(o => o.Device).HasForeignKey(o => o.DeviceId);
        model.Entity<InstallOrder>().HasOne(o => o.Game).WithMany().HasForeignKey(o => o.GameId);
        // A finished order gives way to a new one, so there is never more than one.
        model.Entity<InstallOrder>().HasIndex(o => new { o.DeviceId, o.GameId }).IsUnique();
        AsJson(model.Entity<Device>().Property(d => d.Folders));
        AsJson(model.Entity<Device>().Property(d => d.Games));
        // One JSON text each. The migration "MehrereStartdateien" writes StartEntries too, with the same property names.
        AsJson(model.Entity<Game>().Property(g => g.StartEntries));
        AsJson(model.Entity<Game>().Property(g => g.MoreTexts));
        AsJson(model.Entity<Game>().Property(g => g.PictureEntries));
        AsJson(model.Entity<Game>().Property(g => g.Picks));
        AsJson(model.Entity<Game>().Property(g => g.HiddenVersions));
        AsJson(model.Entity<Game>().Property(g => g.RenamedVersions));
        AsJson(model.Entity<Game>().Property(g => g.Offered));
    }

    private static void AsJson<T>(PropertyBuilder<List<T>> property) where T : notnull =>
        property.HasConversion(
            v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
            v => JsonSerializer.Deserialize<List<T>>(v, JsonSerializerOptions.Default)!,
            new ValueComparer<List<T>>(
                (a, b) => a!.SequenceEqual(b!),
                v => v.Aggregate(0, (hash, entry) => HashCode.Combine(hash, entry)),
                v => v.ToList()));

    protected override void ConfigureConventions(ModelConfigurationBuilder conventions) =>
        conventions.Properties<DateTime>().HaveConversion<UtcConverter>();

    // SQLite drops the kind of a DateTime. Without this, the API would send times without a zone.
    private sealed class UtcConverter()
        : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
