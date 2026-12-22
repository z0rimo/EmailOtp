using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

namespace AccountRecovery;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddEmailOtp();
        modelBuilder.Entity<Account>().HasIndex(a => a.NormalizedEmail).IsUnique();
    }
}

/// <summary>
/// A minimal account for the sample. A real application keeps more (lockout, security stamp, audit) or uses
/// ASP.NET Core Identity.
/// </summary>
public sealed class Account
{
    public int Id { get; set; }

    /// <summary>The address the account was registered with. Codes are sent to and checked against this value.</summary>
    public required string Email { get; set; }

    /// <summary>Lookup key: <see cref="Normalize"/> applied to <see cref="Email"/>.</summary>
    public required string NormalizedEmail { get; set; }

    public required string PasswordHash { get; set; }

    /// <summary>Changes with the password. Sessions issued with an older value are rejected.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

    public static string Normalize(string email) => email.Trim().ToLowerInvariant();
}
