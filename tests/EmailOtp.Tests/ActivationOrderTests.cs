using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.Tests;

/// <summary>
/// Which code stays active when two codes for one slot are activated: a code issued later is never replaced by
/// one issued earlier. Store-level contract on real SQLite.
/// </summary>
public class ActivationOrderTests : IDisposable
{
    private const string Email = "order@example.com";
    private static readonly byte[] Hash = { 1, 2, 3, 4 };
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly SqliteConnection _conn;

    public ActivationOrderTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private TestEmailOtpDbContext NewContext()
        => new(new DbContextOptionsBuilder<TestEmailOtpDbContext>().UseSqlite(_conn).Options);

    private async Task<Guid> CreatePendingAsync(DateTimeOffset createdAt)
    {
        var id = Guid.NewGuid();
        await using var ctx = NewContext();
        await new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(createdAt))
            .CreatePendingAsync(new EmailOtpPendingChallenge(id, Email, EmailOtpPurposes.Login, Hash, T0.AddMinutes(30), createdAt));
        return id;
    }

    private async Task ActivateAsync(Guid id, DateTimeOffset now)
    {
        await using var ctx = NewContext();
        await new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(now)).ActivateAsync(id, Lifetime);
    }

    private async Task<EmailOtpChallengeStatus> StatusAsync(Guid id)
    {
        await using var ctx = NewContext();
        return (await ctx.Set<EmailOtpChallenge>().AsNoTracking().SingleAsync(c => c.Id == id)).Status;
    }

    [Fact]
    public async Task A_code_issued_earlier_does_not_replace_one_issued_later()
    {
        var earlier = await CreatePendingAsync(T0);
        var later = await CreatePendingAsync(T0.AddSeconds(1));
        await ActivateAsync(later, T0.AddSeconds(2));

        await Assert.ThrowsAsync<EmailOtpActivationException>(() => ActivateAsync(earlier, T0.AddSeconds(3)));

        Assert.Equal(EmailOtpChallengeStatus.Active, await StatusAsync(later));
        Assert.Equal(EmailOtpChallengeStatus.Superseded, await StatusAsync(earlier));
    }

    [Fact]
    public async Task Activating_the_refused_code_again_is_refused_again()
    {
        var earlier = await CreatePendingAsync(T0);
        var later = await CreatePendingAsync(T0.AddSeconds(1));
        await ActivateAsync(later, T0.AddSeconds(2));
        await Assert.ThrowsAsync<EmailOtpActivationException>(() => ActivateAsync(earlier, T0.AddSeconds(3)));

        await Assert.ThrowsAsync<EmailOtpActivationException>(() => ActivateAsync(earlier, T0.AddSeconds(4)));

        Assert.Equal(EmailOtpChallengeStatus.Active, await StatusAsync(later));
    }

    [Fact]
    public async Task A_code_issued_later_replaces_one_issued_earlier()
    {
        var earlier = await CreatePendingAsync(T0);
        var later = await CreatePendingAsync(T0.AddSeconds(1));
        await ActivateAsync(earlier, T0.AddSeconds(2));

        await ActivateAsync(later, T0.AddSeconds(3));

        Assert.Equal(EmailOtpChallengeStatus.Active, await StatusAsync(later));
        Assert.Equal(EmailOtpChallengeStatus.Superseded, await StatusAsync(earlier));
    }

    [Fact]
    public async Task With_the_same_issue_time_the_code_activated_last_stays()
    {
        var first = await CreatePendingAsync(T0);
        var second = await CreatePendingAsync(T0);
        await ActivateAsync(first, T0.AddSeconds(1));

        await ActivateAsync(second, T0.AddSeconds(2));

        Assert.Equal(EmailOtpChallengeStatus.Active, await StatusAsync(second));
        Assert.Equal(EmailOtpChallengeStatus.Superseded, await StatusAsync(first));
    }

    [Fact]
    public async Task Activating_the_active_code_again_succeeds()
    {
        var later = await CreatePendingAsync(T0.AddSeconds(1));
        await ActivateAsync(later, T0.AddSeconds(2));

        await ActivateAsync(later, T0.AddSeconds(3));

        Assert.Equal(EmailOtpChallengeStatus.Active, await StatusAsync(later));
    }

    [Fact]
    public async Task A_code_past_its_delivery_deadline_is_refused_with_the_activation_exception()
    {
        var late = await CreatePendingAsync(T0);

        await Assert.ThrowsAsync<EmailOtpActivationException>(() => ActivateAsync(late, T0.AddMinutes(31)));

        Assert.Equal(EmailOtpChallengeStatus.Expired, await StatusAsync(late));
    }
}
