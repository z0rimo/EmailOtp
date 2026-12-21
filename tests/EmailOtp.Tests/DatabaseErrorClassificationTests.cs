using System.Data.Common;
using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EmailOtp.Tests;

/// <summary>The store decides what to retry from error codes of known drivers, not from the message text.</summary>
public class DatabaseErrorClassificationTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public DatabaseErrorClassificationTests()
    {
        _conn.Open();
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private TestEmailOtpDbContext NewContext(params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<TestEmailOtpDbContext>().UseSqlite(_conn).AddInterceptors(interceptors).Options);

    private async Task<Exception?> ActivateWithFirstSaveFailingAsync(Exception error)
    {
        var pending = new EmailOtpPendingChallenge(Guid.NewGuid(), "u@example.com", "login", [1, 2, 3], T0.AddMinutes(10), T0);
        await using (var ctx = NewContext())
            await new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(T0)).CreatePendingAsync(pending);

        await using var failing = NewContext(new FailFirstSave(error));
        var store = new EfEmailOtpStore<TestEmailOtpDbContext>(failing, new TestTimeProvider(T0));
        return await Record.ExceptionAsync(() => store.ActivateAsync(pending.Id, TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData(5, 5)]     // SQLITE_BUSY
    [InlineData(6, 6)]     // SQLITE_LOCKED
    [InlineData(19, 2067)] // SQLITE_CONSTRAINT_UNIQUE
    public async Task Conflicts_are_retried_whatever_the_message(int code, int extendedCode)
        => Assert.Null(await ActivateWithFirstSaveFailingAsync(new SqliteException("오류", code, extendedCode)));

    [Fact]
    public async Task Other_errors_propagate_even_if_the_message_looks_like_a_conflict()
    {
        var diskFull = new SqliteException("database is locked; deadlock; duplicate key", 13, 13); // SQLITE_FULL
        Assert.Same(diskFull, await ActivateWithFirstSaveFailingAsync(diskFull));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("HY000")]
    public async Task Errors_from_an_unknown_driver_propagate(string? sqlState)
    {
        var unknown = new UnknownDriverException(sqlState);
        Assert.Same(unknown, await ActivateWithFirstSaveFailingAsync(unknown));
    }

    /// <summary>Same member names and numbers as the known drivers, but not one of them.</summary>
    private sealed class UnknownDriverException(string? sqlState) : DbException("deadlock; duplicate key; database is locked")
    {
        public int Number => 1205;
        public int SqliteErrorCode => 5;
        public int SqliteExtendedErrorCode => 2067;
        public override string? SqlState => sqlState;
    }

    private sealed class FailFirstSave(Exception error) : SaveChangesInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failed) return new(result);
            _failed = true;
            throw error;
        }
    }
}
