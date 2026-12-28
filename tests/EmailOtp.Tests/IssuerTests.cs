using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using EmailOtp.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.Tests;

/// <summary>
/// <see cref="IEmailOtpIssuer"/> with a custom (in-memory) store: the ticket's states, its checks, what it exposes,
/// and its registration.
/// </summary>
public class IssuerTests
{
    private const string Pepper = "test-pepper-at-least-16-bytes-long!!";
    private const string Email = "user@example.com";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Host : IDisposable
    {
        public Host(Action<IServiceCollection>? configure = null, IEmailOtpStore? store = null)
        {
            Clock = new TestTimeProvider(T0);
            Memory = new InMemoryEmailOtpStore(Clock);
            Store = new HookedStore(store ?? Memory);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddEmailOtp(o => o.Secret = Pepper).AddSender<CapturingEmailOtpSender>();
            services.AddScoped<IEmailOtpStore>(_ => Store);
            configure?.Invoke(services);
            Provider = services.BuildServiceProvider(validateScopes: true);
        }

        public TestTimeProvider Clock { get; }
        public InMemoryEmailOtpStore Memory { get; }
        public HookedStore Store { get; }
        public ServiceProvider Provider { get; }

        public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> use)
        {
            await using var scope = Provider.CreateAsyncScope();
            return await use(scope.ServiceProvider);
        }

        public IEmailOtpIssuer Issuer() => Provider.CreateScope().ServiceProvider.GetRequiredService<IEmailOtpIssuer>();

        public Task<EmailOtpVerifyResult> VerifyAsync(string code)
            => Provider.CreateScope().ServiceProvider.GetRequiredService<IEmailOtpService>().VerifyAsync(Email, code);

        public void Dispose() => Provider.Dispose();
    }

    /// <summary>A store that counts calls and can fail or wait before passing a call on.</summary>
    private sealed class HookedStore(IEmailOtpStore inner) : IEmailOtpStore
    {
        public int Activations, Invalidations;
        public Func<Task>? BeforeActivate, BeforeInvalidate;

        public Task CreatePendingAsync(EmailOtpPendingChallenge challenge, CancellationToken cancellationToken = default)
            => inner.CreatePendingAsync(challenge, cancellationToken);

        public async Task<EmailOtpActivationResult> ActivateAsync(
            Guid challengeId, TimeSpan lifetime, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Activations);
            if (BeforeActivate is { } hook)
                await hook();
            return await inner.ActivateAsync(challengeId, lifetime, cancellationToken);
        }

        public Task<EmailOtpStoreVerificationResult> VerifyAsync(
            string email, string purpose, byte[] candidateHash, int maxAttempts, CancellationToken cancellationToken = default)
            => inner.VerifyAsync(email, purpose, candidateHash, maxAttempts, cancellationToken);

        public async Task InvalidateAsync(
            Guid challengeId, EmailOtpStoreInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Invalidations);
            if (BeforeInvalidate is { } hook)
                await hook();
            await inner.InvalidateAsync(challengeId, reason, cancellationToken);
        }

        public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.PurgeExpiredAsync(now, cancellationToken);
    }

    private sealed class SimulatedFailure : Exception;

    // ── Issue, confirm, report ────────────────────────────────────

    [Fact]
    public async Task An_issued_code_works_only_after_its_delivery_is_confirmed()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);

        Assert.Equal(EmailOtpFailureReason.NotFound, (await host.VerifyAsync(issued.RevealCode())).FailureReason);
        Assert.Equal(T0 + TimeSpan.FromMinutes(10), issued.DeliveryDeadline);
        Assert.Equal(Email, issued.Email);
        Assert.Equal(EmailOtpPurposes.Login, issued.Purpose);

        var outcome = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);

        Assert.Equal(EmailOtpDeliveryStatus.Activated, outcome.Status);
        Assert.Equal(T0 + TimeSpan.FromMinutes(10), outcome.ExpiresAt);
        Assert.True((await host.VerifyAsync(issued.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task Issue_rejects_an_email_with_surrounding_white_space()
    {
        using var host = new Host(s => s.AddSingleton<IEmailOtpEmailNormalizer>(new KeepAsIsNormalizer()));

        await Assert.ThrowsAsync<ArgumentException>(() => host.Issuer().IssueAsync(" user@example.com"));
        Assert.Empty(host.Memory.All());
    }

    [Fact]
    public async Task A_second_confirmation_returns_the_same_outcome_without_the_store()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        var first = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);
        Assert.True((await host.VerifyAsync(issued.RevealCode())).Succeeded);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        var second = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);

        Assert.Same(first, second);
        Assert.Equal(1, host.Store.Activations);
    }

    [Fact]
    public async Task A_report_ends_the_code_and_keeps_the_active_one()
    {
        using var host = new Host();
        var active = await host.Issuer().IssueAsync(Email);
        await host.Issuer().ConfirmDeliveredAsync(active.Ticket);
        var failed = await host.Issuer().IssueAsync(Email);

        await host.Issuer().ReportDeliveryFailedAsync(failed.Ticket);

        Assert.Equal(TestChallengeStatus.DeliveryFailed, host.Memory.All().Single(c => c.Status != TestChallengeStatus.Active).Status);
        Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await host.VerifyAsync(failed.RevealCode())).FailureReason);
        Assert.True((await host.VerifyAsync(active.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task A_report_after_a_confirmation_keeps_the_code_active_and_reaches_no_store()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);

        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);

        Assert.Equal(0, host.Store.Invalidations);
        Assert.True((await host.VerifyAsync(issued.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task A_confirmation_after_a_report_does_not_activate_and_reaches_no_store()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);

        var outcome = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);

        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, outcome.Status);
        Assert.Null(outcome.ExpiresAt);
        Assert.Equal(0, host.Store.Activations);
        Assert.Equal(1, host.Store.Invalidations);
    }

    [Fact]
    public async Task A_confirmation_after_the_deadline_ends_the_ticket()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        host.Clock.Advance(TimeSpan.FromMinutes(10));

        var first = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);
        var second = await host.Issuer().ConfirmDeliveredAsync(issued.Ticket);
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);

        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, first.Status);
        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, second.Status);
        Assert.Equal(1, host.Store.Activations);
        Assert.Equal(0, host.Store.Invalidations);
        Assert.Equal(TestChallengeStatus.Expired, host.Memory.All().Single().Status);
    }

    [Fact]
    public async Task A_confirmation_that_throws_can_be_repeated()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        host.Store.BeforeActivate = () => throw new SimulatedFailure();

        await Assert.ThrowsAsync<SimulatedFailure>(() => host.Issuer().ConfirmDeliveredAsync(issued.Ticket));
        Assert.Equal(EmailOtpDeliveryTicket.Issued, issued.Ticket.State);

        host.Store.BeforeActivate = null;
        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await host.Issuer().ConfirmDeliveredAsync(issued.Ticket)).Status);
        Assert.Equal(EmailOtpDeliveryTicket.Confirmed, issued.Ticket.State);
    }

    [Fact]
    public async Task A_report_that_throws_can_be_repeated()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        host.Store.BeforeInvalidate = () => throw new SimulatedFailure();

        await Assert.ThrowsAsync<SimulatedFailure>(() => host.Issuer().ReportDeliveryFailedAsync(issued.Ticket));
        Assert.Equal(EmailOtpDeliveryTicket.Issued, issued.Ticket.State);

        host.Store.BeforeInvalidate = null;
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);
        Assert.Equal(TestChallengeStatus.DeliveryFailed, host.Memory.All().Single().Status);
    }

    [Fact]
    public async Task A_report_after_a_confirmation_that_threw_ends_the_code()
    {
        // The confirmation was committed but its result was lost: the ticket went back to Issued, so a report now ends
        // the active code. That is the fail-closed side, and the documented behavior.
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        host.Store.BeforeActivate = async () =>
        {
            host.Store.BeforeActivate = null;
            await host.Memory.ActivateAsync(issued.Ticket.ChallengeId, TimeSpan.FromMinutes(10));
            throw new SimulatedFailure();
        };

        await Assert.ThrowsAsync<SimulatedFailure>(() => host.Issuer().ConfirmDeliveredAsync(issued.Ticket));
        await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);

        Assert.Equal(TestChallengeStatus.DeliveryFailed, host.Memory.All().Single().Status);
        Assert.False((await host.VerifyAsync(issued.RevealCode())).Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task While_one_call_runs_another_with_the_same_ticket_is_refused(bool confirmFirst)
    {
        for (var round = 0; round < 12; round++)
        {
            using var host = new Host();
            var issued = await host.Issuer().IssueAsync(Email);
            var entered = new TaskCompletionSource();
            var release = new TaskCompletionSource();
            Func<Task> hold = async () =>
            {
                entered.TrySetResult();
                await release.Task;
            };
            if (confirmFirst)
                host.Store.BeforeActivate = hold;
            else
                host.Store.BeforeInvalidate = hold;

            var first = confirmFirst
                ? (Task)host.Issuer().ConfirmDeliveredAsync(issued.Ticket)
                : host.Issuer().ReportDeliveryFailedAsync(issued.Ticket);
            await entered.Task;

            var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Issuer().ConfirmDeliveredAsync(issued.Ticket));
            var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Issuer().ReportDeliveryFailedAsync(issued.Ticket));
            release.SetResult();
            await first;

            Assert.Equal(ex1.Message, ex2.Message);
            Assert.Equal(1, host.Store.Activations + host.Store.Invalidations);
            Assert.Equal(
                confirmFirst ? TestChallengeStatus.Active : TestChallengeStatus.DeliveryFailed,
                host.Memory.All().Single().Status);
        }
    }

    [Fact]
    public async Task Racing_confirmation_and_report_leave_one_outcome()
    {
        for (var round = 0; round < 50; round++)
        {
            using var host = new Host();
            var issued = await host.Issuer().IssueAsync(Email);
            using var start = new Barrier(2);

            var confirm = Task.Run(async () =>
            {
                start.SignalAndWait();
                try { return (await host.Issuer().ConfirmDeliveredAsync(issued.Ticket)).Status.ToString(); }
                catch (InvalidOperationException) { return "busy"; }
            });
            var report = Task.Run(async () =>
            {
                start.SignalAndWait();
                try { await host.Issuer().ReportDeliveryFailedAsync(issued.Ticket); return "reported"; }
                catch (InvalidOperationException) { return "busy"; }
            });
            await Task.WhenAll(confirm, report);

            // Exactly one call reached the store, and the row is in the state that call leads to: the other call was
            // refused while it ran, or found the ticket already confirmed or ended.
            Assert.Equal(1, host.Store.Activations + host.Store.Invalidations);
            var status = host.Memory.All().Single().Status;
            Assert.Equal(host.Store.Activations == 1 ? TestChallengeStatus.Active : TestChallengeStatus.DeliveryFailed, status);
        }
    }

    // ── Ticket checks ─────────────────────────────────────────────

    [Fact]
    public async Task A_ticket_works_across_scopes_of_one_provider()
    {
        using var host = new Host();
        var issued = await host.InScopeAsync(sp => sp.GetRequiredService<IEmailOtpIssuer>().IssueAsync(Email));

        var outcome = await host.InScopeAsync(sp => sp.GetRequiredService<IEmailOtpIssuer>().ConfirmDeliveredAsync(issued.Ticket));

        Assert.Equal(EmailOtpDeliveryStatus.Activated, outcome.Status);
    }

    [Fact]
    public async Task Tickets_from_another_provider_a_disposed_provider_or_a_changed_tag_are_refused_alike()
    {
        using var host = new Host();
        using var other = new Host(store: host.Memory);
        var foreign = await other.Issuer().IssueAsync(Email);
        var forged = await host.Issuer().IssueAsync(Email);
        forged.Ticket.Tag[0] ^= 1;
        var otherChallenge = await host.Issuer().IssueAsync(Email);
        var moved = new EmailOtpDeliveryTicket(Guid.NewGuid(), otherChallenge.Ticket.Nonce, otherChallenge.Ticket.Tag);

        var disposedHost = new Host(store: host.Memory);
        var late = await disposedHost.Issuer().IssueAsync(Email);
        var lateIssuer = disposedHost.Provider.CreateScope().ServiceProvider.GetRequiredService<IEmailOtpIssuer>();
        disposedHost.Dispose();

        var messages = new List<string>();
        foreach (var (issuer, ticket) in new[]
                 {
                     (host.Issuer(), foreign.Ticket), (host.Issuer(), forged.Ticket), (host.Issuer(), moved),
                     (lateIssuer, late.Ticket),
                 })
        {
            messages.Add((await Assert.ThrowsAsync<ArgumentException>(() => issuer.ConfirmDeliveredAsync(ticket))).Message);
            messages.Add((await Assert.ThrowsAsync<ArgumentException>(() => issuer.ReportDeliveryFailedAsync(ticket))).Message);
        }

        Assert.Single(messages.Distinct());
        Assert.Equal(0, host.Store.Activations + host.Store.Invalidations);
        Assert.All(host.Memory.All(), c => Assert.Equal(TestChallengeStatus.PendingDelivery, c.Status));
    }

    [Fact]
    public async Task A_null_ticket_is_refused()
    {
        using var host = new Host();

        await Assert.ThrowsAsync<ArgumentNullException>(() => host.Issuer().ConfirmDeliveredAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => host.Issuer().ReportDeliveryFailedAsync(null!));
    }

    // ── What is exposed ───────────────────────────────────────────

    [Fact]
    public async Task Ticket_and_code_do_not_appear_in_strings_json_debugger_display_or_exceptions()
    {
        using var host = new Host();
        var issued = await host.Issuer().IssueAsync(Email);
        var code = issued.RevealCode();
        var id = issued.Ticket.ChallengeId.ToString();
        using var other = new Host();
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => other.Issuer().ConfirmDeliveredAsync(issued.Ticket));

        var texts = new[]
        {
            issued.ToString(), issued.Ticket.ToString(),
            JsonSerializer.Serialize(issued), JsonSerializer.Serialize(issued.Ticket),
            typeof(EmailOtpIssuedCode).GetCustomAttribute<DebuggerDisplayAttribute>()!.Value,
            typeof(EmailOtpDeliveryTicket).GetCustomAttribute<DebuggerDisplayAttribute>()!.Value,
            refused.ToString(),
        };

        Assert.All(texts, t =>
        {
            Assert.DoesNotContain(code, t);
            Assert.DoesNotContain(id, t, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal("{}", JsonSerializer.Serialize(issued.Ticket));
        Assert.DoesNotContain(Email, issued.ToString());
    }

    [Fact]
    public void The_new_types_have_no_public_constructors_and_the_ticket_no_public_data()
    {
        foreach (var type in new[] { typeof(EmailOtpIssuedCode), typeof(EmailOtpDeliveryTicket), typeof(EmailOtpDeliveryOutcome) })
            Assert.Empty(type.GetConstructors());

        Assert.Empty(typeof(EmailOtpDeliveryTicket).GetProperties());
        Assert.Empty(typeof(EmailOtpDeliveryTicket).GetFields());
        Assert.False(typeof(System.Runtime.Serialization.ISerializable).IsAssignableFrom(typeof(EmailOtpDeliveryTicket)));
    }

    // ── Registration and compatibility ────────────────────────────

    [Fact]
    public async Task The_issuer_needs_no_sender()
    {
        var store = new InMemoryEmailOtpStore();
        var services = new ServiceCollection();
        services.AddEmailOtp(o => o.Secret = Pepper);
        services.AddScoped<IEmailOtpStore>(_ => store);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var issued = await scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().IssueAsync(Email);

        Assert.Single(store.All());
        Assert.NotNull(issued.Ticket);
        // IEmailOtpService still needs a sender, as before.
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IEmailOtpService>());
    }

    [Fact]
    public async Task The_issuer_copies_the_hash_of_a_hasher_that_reuses_its_buffer()
    {
        using var host = new Host(s => s.AddSingleton<IEmailOtpHasher>(new BufferReusingHasher()));
        var first = await host.Issuer().IssueAsync(Email);
        var second = await host.Issuer().IssueAsync("other@example.com");

        await host.Issuer().ConfirmDeliveredAsync(first.Ticket);
        await host.Issuer().ConfirmDeliveredAsync(second.Ticket);

        Assert.True((await host.VerifyAsync(first.RevealCode())).Succeeded);
    }

    private sealed class KeepAsIsNormalizer : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) => email;
    }

    /// <summary>Returns the same array every time, as the hasher contract allows.</summary>
    private sealed class BufferReusingHasher : IEmailOtpHasher
    {
        private readonly byte[] _buffer = new byte[32];

        public byte[] Hash(string code)
        {
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code), _buffer);
            return _buffer;
        }
    }
}
