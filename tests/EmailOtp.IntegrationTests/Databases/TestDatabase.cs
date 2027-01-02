using System.Collections.Concurrent;
using System.Globalization;
using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.IntegrationTests.Databases;

/// <summary>
/// A real database created for one test and dropped on dispose. Creation throws when the server is not
/// available, so a missing database fails the test; nothing is skipped.
/// </summary>
public abstract class TestDatabase : IAsyncDisposable
{
    /// <summary>Selects the provider and connection on an options builder.</summary>
    public abstract void Configure(DbContextOptionsBuilder builder);

    /// <summary>Provider-specific filter for the active-slot index; null keeps the library default.</summary>
    protected virtual string? ActiveIndexFilter => null;

    public abstract ValueTask DisposeAsync();

    /// <summary>A new context on its own connection.</summary>
    public TestDbContext CreateContext(Action<DbContextOptionsBuilder>? configure = null)
    {
        var builder = new DbContextOptionsBuilder<TestDbContext>();
        Configure(builder);
        configure?.Invoke(builder);
        return new TestDbContext(builder.Options, ActiveIndexFilter);
    }

    /// <summary>The library registered the way an application registers it, on this database.</summary>
    public EmailOtpApp CreateApp(
        Action<EmailOtpOptions>? options = null, Action<DbContextOptionsBuilder>? configure = null,
        TimeProvider? clock = null, IEmailOtpEmailNormalizer? normalizer = null)
        => new(this, options, configure, clock, normalizer);

    /// <summary>Runs a query on a context connection and returns its first value as invariant text.</summary>
    public async Task<string?> ScalarAsync(string sql)
    {
        await using var context = CreateContext();
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a server connection string; throws, and so fails the test, when it is not set.</summary>
    protected static string RequireServer(string variable)
        => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } server
            ? server
            : throw new InvalidOperationException(
                $"Set {variable} to a server connection string to run these tests. They are never skipped; " +
                "to run without this database, filter by trait, e.g. --filter \"Database=SQLite\".");

    protected async Task CreateSchemaAsync()
    {
        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }
}

public sealed class TestDbContext(DbContextOptions<TestDbContext> options, string? activeIndexFilter) : DbContext(options)
{
    // EF caches the model per provider, so the filter must depend on the provider only.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.AddEmailOtp(activeIndexFilter: activeIndexFilter);
}

/// <summary>Runs each call in its own DI scope, like a web request. Safe to call in parallel.</summary>
public sealed class EmailOtpApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    internal EmailOtpApp(
        TestDatabase database, Action<EmailOtpOptions>? options, Action<DbContextOptionsBuilder>? configure,
        TimeProvider? clock, IEmailOtpEmailNormalizer? normalizer)
    {
        var services = new ServiceCollection();
        if (clock is not null)
            services.AddSingleton(clock);
        if (normalizer is not null)
            services.AddSingleton(normalizer);
        services.AddSingleton(Outbox);
        services.AddScoped(_ => database.CreateContext(configure));
        services.AddEmailOtp(o =>
            {
                o.Secret = "integration-test-secret-0123456789";
                options?.Invoke(o);
            })
            .UseEntityFramework<TestDbContext>()
            .AddSender<OutboxSender>();
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public Outbox Outbox { get; } = new();

    /// <summary>A scope of its own, for calls that must share the scope's context.</summary>
    public AsyncServiceScope CreateScope() => _services.CreateAsyncScope();

    /// <summary>Requests a code and returns the one that was sent.</summary>
    public async Task<string> RequestCodeAsync(string email)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(email);
        return Outbox.LastCode(email);
    }

    public async Task<EmailOtpVerifyResult> VerifyAsync(string email, string code)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().VerifyAsync(email, code);
    }

    /// <summary>Creates a pending challenge directly through the store the application uses.</summary>
    public async Task CreatePendingAsync(EmailOtpPendingChallenge challenge)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEmailOtpStore>().CreatePendingAsync(challenge);
    }

#if !PACKAGE_BASELINE
    /// <summary>Issues a code without sending it, in a scope of its own.</summary>
    public async Task<EmailOtpIssuedCode> IssueAsync(string email)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().IssueAsync(email);
    }

    /// <summary>Confirms a delivery, in a scope of its own.</summary>
    public async Task<EmailOtpDeliveryOutcome> ConfirmAsync(EmailOtpDeliveryTicket ticket)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().ConfirmDeliveredAsync(ticket);
    }

    /// <summary>Reports a failed delivery, in a scope of its own.</summary>
    public async Task ReportAsync(EmailOtpDeliveryTicket ticket)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().ReportDeliveryFailedAsync(ticket);
    }
#endif

    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEmailOtpStore>().PurgeExpiredAsync(now, cancellationToken);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private sealed class OutboxSender(Outbox outbox) : IEmailOtpSender
    {
        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            if (outbox.FailDelivery)
                throw new IOException("simulated delivery failure");
            outbox.Add(email, code);
            return Task.CompletedTask;
        }
    }
}

public sealed class Outbox
{
    private readonly ConcurrentQueue<(string Email, string Code)> _sent = new();

    internal void Add(string email, string code) => _sent.Enqueue((email, code));

    public int Count => _sent.Count;

    /// <summary>Makes every send throw.</summary>
    public bool FailDelivery { get; set; }

    public string LastCode(string email) => _sent.Last(m => m.Email == email).Code;
}
