using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

namespace MinimalApi;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddEmailOtp();
}
