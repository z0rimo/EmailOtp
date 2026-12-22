using System.Linq.Expressions;
using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.Tests;

/// <summary>What the application adds to the library's table, or demands of every tracked row.</summary>
public enum ApplicationModel
{
    /// <summary>A shadow concurrency token: rowversion, xmin, or on SQLite a Guid that the context replaces.</summary>
    ConcurrencyToken,

    /// <summary>A shadow TenantId that is checked before every update.</summary>
    TenantGuard,

    /// <summary>A shadow TenantId that is part of the primary key.</summary>
    TenantInKey,

    /// <summary>Rows may only be tracked by a query or an insert.</summary>
    NoAttachedRows,

    /// <summary>A global filter hides finished rows, and the override reports zero rows for every save.</summary>
    FinishedRowsHidden,
}

/// <summary>
/// The library on contexts whose model or policies cover its table too. Its entity does not have the shadow values,
/// so only a row that was loaded by the context can be updated.
/// </summary>
public static class ApplicationModelScenario
{
    public static async Task RunAsync(ApplicationModel model, Action<DbContextOptionsBuilder> database, bool createSchema = false)
    {
        const string email = "user@example.com";
        var sender = new Sender();
        var services = new ServiceCollection();
        services.AddSingleton(new Model(model));
        services.AddDbContext<ApplicationModelDbContext>(o =>
        {
            database(o);
            o.ReplaceService<IModelCacheKeyFactory, ModelCacheKeyFactory>();
        });
        services.AddSingleton<IEmailOtpSender>(sender);
        services.AddEmailOtp(o => o.Secret = "test-pepper-at-least-16-bytes-long!!").UseEntityFramework<ApplicationModelDbContext>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        if (createSchema)
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ApplicationModelDbContext>().Database.EnsureCreatedAsync();
        }

        async Task<T> UseAsync<T>(Func<IEmailOtpService, Task<T>> action)
        {
            await using var scope = provider.CreateAsyncScope();
            return await action(scope.ServiceProvider.GetRequiredService<IEmailOtpService>());
        }
        async Task<string> RequestAsync()
        {
            await UseAsync(async otp => { await otp.RequestAsync(email); return true; });
            return sender.Codes[^1];
        }
        Task<EmailOtpVerifyResult> VerifyAsync(string code) => UseAsync(otp => otp.VerifyAsync(email, code));

        var first = await RequestAsync();
        var second = await RequestAsync();
        Assert.Equal(2, sender.Codes.Count);
        if (first != second)
            Assert.Equal(4, (await VerifyAsync(first)).RemainingAttempts);
        Assert.True((await VerifyAsync(second)).Succeeded);
        Assert.False((await VerifyAsync(second)).Succeeded);

        var third = await RequestAsync();
        for (var remaining = 4; remaining >= 0; remaining--)
            Assert.Equal(remaining, (await VerifyAsync("wrong")).RemainingAttempts);
        Assert.False((await VerifyAsync(third)).Succeeded);
    }

    public sealed record Model(ApplicationModel Value);

    /// <summary>EF caches one model per context type; here it also depends on <see cref="Model"/>.</summary>
    private sealed class ModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (context.GetType(), ((ApplicationModelDbContext)context).Model, designTime);
    }

    public sealed class ApplicationModelDbContext : DbContext
    {
        private const int Tenant = 7;

        public ApplicationModelDbContext(DbContextOptions<ApplicationModelDbContext> options, Model model) : base(options)
        {
            Model = model.Value;
            if (Model == ApplicationModel.NoAttachedRows)
                ChangeTracker.Tracked += (_, e) =>
                {
                    if (!e.FromQuery && e.Entry.State != EntityState.Added)
                        throw new InvalidOperationException("Only new or queried rows may be tracked.");
                };
        }

        public new ApplicationModel Model { get; }

        private bool ReplacesToken => Model == ApplicationModel.ConcurrencyToken
            && Database.ProviderName!.EndsWith("Sqlite", StringComparison.Ordinal);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            var type = modelBuilder.Model.GetEntityTypes().Single();
            var row = modelBuilder.Entity(type.ClrType);
            switch (Model)
            {
                case ApplicationModel.ConcurrencyToken when ReplacesToken:
                    row.Property<Guid>("Stamp").IsConcurrencyToken();
                    break;
                case ApplicationModel.ConcurrencyToken when Database.ProviderName!.StartsWith("Npgsql", StringComparison.Ordinal):
                    row.Property<uint>("Stamp").IsRowVersion(); // the system column xmin
                    break;
                case ApplicationModel.ConcurrencyToken:
                    row.Property<byte[]>("Stamp").IsRowVersion(); // rowversion
                    break;
                case ApplicationModel.TenantGuard:
                    row.Property<int>("TenantId");
                    break;
                case ApplicationModel.TenantInKey:
                    row.Property<int>("TenantId").ValueGeneratedNever();
                    row.HasKey("TenantId", "Id");
                    break;
                case ApplicationModel.FinishedRowsHidden:
                    var parameter = Expression.Parameter(type.ClrType);
                    var status = Expression.Property(parameter, "Status");
                    BinaryExpression Is(int value) => Expression.Equal(status, Expression.Constant(Enum.ToObject(status.Type, value)));
                    row.HasQueryFilter(Expression.Lambda(Expression.OrElse(Is(0), Is(6)), parameter)); // active or pending
                    break;
            }
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            ChangeTracker.DetectChanges();
            foreach (var entry in ChangeTracker.Entries())
            {
                if (ReplacesToken && entry.State is (EntityState.Added or EntityState.Modified)
                    && entry.Metadata.FindProperty("Stamp") is not null)
                    entry.Property("Stamp").CurrentValue = Guid.NewGuid();
                if (entry.Metadata.FindProperty("TenantId") is null)
                    continue;
                if (entry.State == EntityState.Added)
                    entry.Property("TenantId").CurrentValue = Tenant;
                else if (entry.State == EntityState.Modified && !Equals(entry.Property("TenantId").CurrentValue, Tenant))
                    throw new InvalidOperationException("The row belongs to another tenant.");
            }

            var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            return Model == ApplicationModel.FinishedRowsHidden ? 0 : written;
        }
    }

    private sealed class Sender : IEmailOtpSender
    {
        public List<string> Codes { get; } = [];

        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            Codes.Add(code);
            return Task.CompletedTask;
        }
    }
}
