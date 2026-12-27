using EmailOtp.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>
/// A normalized email may not start or end with white space, as <see cref="char.IsWhiteSpace(char)"/> defines it.
/// A custom normalizer's result is used as returned: never trimmed, and rejected before the store is called.
/// </summary>
public class WhiteSpaceRuleTests
{
    private const string Pepper = "unit-test-pepper-at-least-16-bytes";

    /// <summary>Every character <see cref="char.IsWhiteSpace(char)"/> accepts, which is what string.Trim() removes.</summary>
    public static TheoryData<int> WhiteSpace()
    {
        var data = new TheoryData<int>();
        foreach (var c in WhiteSpaceCharacters())
            data.Add(c);
        return data;
    }

    private static IEnumerable<int> WhiteSpaceCharacters()
        => Enumerable.Range(0, char.MaxValue + 1).Where(c => char.IsWhiteSpace((char)c));

    [Fact]
    public void The_white_space_set_is_the_documented_one()
    {
        int[] expected =
        [
            0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x20, 0x85, 0xA0, 0x1680,
            0x2000, 0x2001, 0x2002, 0x2003, 0x2004, 0x2005, 0x2006, 0x2007, 0x2008, 0x2009, 0x200A,
            0x2028, 0x2029, 0x202F, 0x205F, 0x3000,
        ];
        Assert.Equal(expected, WhiteSpaceCharacters());
    }

    [Theory, MemberData(nameof(WhiteSpace))]
    public async Task A_result_that_starts_or_ends_with_white_space_is_rejected_for_both_calls(int c)
    {
        var space = ((char)c).ToString();
        foreach (var email in new[] { space + "user@example.com", "user@example.com" + space, space + "user@example.com" + space })
        {
            var h = Build(email);

            var request = await Assert.ThrowsAsync<ArgumentException>(() => h.Service.RequestAsync("input"));
            var verify = await Assert.ThrowsAsync<ArgumentException>(() => h.Service.VerifyAsync("input", "123456"));

            foreach (var ex in new[] { request, verify })
            {
                Assert.Equal("email", ex.ParamName);
                Assert.StartsWith("The normalized email must not start or end with white space.", ex.Message);
                Assert.DoesNotContain("user", ex.Message);
            }
            Assert.Equal(0, h.Store.Calls);
            Assert.Equal(0, h.Sender.Count);
        }
    }

    [Theory]
    [InlineData("user@exa mple.com")]
    [InlineData("us\u00A0er@example.com")]
    [InlineData("\u200Buser@example.com")] // zero-width space is not white space
    [InlineData("user@example.com\uFEFF")]
    public async Task White_space_inside_and_characters_that_are_not_white_space_are_kept(string email)
    {
        var h = Build(email);

        var result = await h.Service.RequestAsync("input");

        Assert.Equal(email, result.Email);
        Assert.Equal(email, h.Sender.LastEmail);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\u3000\u00A0")]
    public async Task Empty_and_white_space_only_results_are_still_rejected(string email)
    {
        var h = Build(email);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => h.Service.RequestAsync("input"));

        Assert.Equal("Not a valid email address. (Parameter 'email')", ex.Message);
        Assert.Equal(0, h.Store.Calls);
    }

    [Theory, MemberData(nameof(WhiteSpace))]
    public async Task The_default_normalizer_still_trims_every_white_space(int c)
    {
        var space = ((char)c).ToString();
        var options = new EmailOtpOptions { Secret = Pepper };
        var h = Build(new DefaultEmailOtpEmailNormalizer(Options.Create(options)).Normalize);

        var result = await h.Service.RequestAsync(space + "User@Example.com" + space);

        Assert.Equal("user@example.com", result.Email);
    }

    // ---- helpers ----

    private sealed class Harness
    {
        public required EmailOtpService Service { get; init; }
        public required CountingStore Store { get; init; }
        public required RecordingSender Sender { get; init; }
    }

    private static Harness Build(string normalized) => Build(_ => normalized);

    private static Harness Build(Func<string, string> normalize)
    {
        var options = new EmailOtpOptions { Secret = Pepper };
        options.Validate();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new CountingStore(new InMemoryEmailOtpStore(clock));
        var sender = new RecordingSender();
        var service = new EmailOtpService(
            Options.Create(options), store, new SequenceEmailOtpCodeGenerator("123456"),
            new HmacEmailOtpHasher(Options.Create(options)), sender, new Normalizer(normalize), clock);
        return new Harness { Service = service, Store = store, Sender = sender };
    }

    private sealed class Normalizer(Func<string, string> normalize) : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) => normalize(email);
    }

    private sealed class RecordingSender : IEmailOtpSender
    {
        public int Count { get; private set; }

        public string? LastEmail { get; private set; }

        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            (Count, LastEmail) = (Count + 1, email);
            return Task.CompletedTask;
        }
    }

    /// <summary>Counts every call, so a test can show the store was not reached.</summary>
    private sealed class CountingStore(IEmailOtpStore inner) : IEmailOtpStore
    {
        public int Calls { get; private set; }

        public Task CreatePendingAsync(EmailOtpPendingChallenge challenge, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.CreatePendingAsync(challenge, cancellationToken);
        }

        public Task<EmailOtpActivationResult> ActivateAsync(Guid challengeId, TimeSpan lifetime, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.ActivateAsync(challengeId, lifetime, cancellationToken);
        }

        public Task InvalidateAsync(Guid challengeId, EmailOtpStoreInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.InvalidateAsync(challengeId, reason, cancellationToken);
        }

        public Task<EmailOtpStoreVerificationResult> VerifyAsync(
            string email, string purpose, byte[] candidateHash, int maxAttempts, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.VerifyAsync(email, purpose, candidateHash, maxAttempts, cancellationToken);
        }

        public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.PurgeExpiredAsync(now, cancellationToken);
        }
    }
}
