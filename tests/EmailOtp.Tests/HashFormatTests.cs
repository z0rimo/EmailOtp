using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EmailOtp.Tests.Fakes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>Hash formats, previous secrets and the store that compares after reading.</summary>
public class HashFormatTests
{
    private const string Email = "user@example.com";
    private const string Purpose = EmailOtpPurposes.Login;
    private const string SecretA = "first-secret-at-least-16-bytes!!";
    private const string SecretB = "second-secret-at-least-16-bytes!";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Host
    {
        public TestTimeProvider Clock { get; } = new(T0);

        public InMemoryEmailOtpStore Store { get; }

        public CapturingEmailOtpSender Sender { get; } = new();

        public Host() => Store = new InMemoryEmailOtpStore(Clock);

        public static EmailOtpOptions Options(string secret = SecretA, Action<EmailOtpOptions>? configure = null)
        {
            var options = new EmailOtpOptions { Secret = secret };
            configure?.Invoke(options);
            options.Validate();
            return options;
        }

        public EmailOtpService Service(
            EmailOtpOptions options, IEmailOtpStore? store = null, IEmailOtpHasher? hasher = null, params string[] codes)
            => new(
                Microsoft.Extensions.Options.Options.Create(options), store ?? Store,
                new SequenceEmailOtpCodeGenerator(codes.Length > 0 ? codes : ["123456"]),
                hasher ?? new HmacEmailOtpHasher(Microsoft.Extensions.Options.Options.Create(options)), Sender,
                new DefaultEmailOtpEmailNormalizer(Microsoft.Extensions.Options.Options.Create(options)), Clock);

        public EmailOtpIssuer Issuer(EmailOtpOptions options, EmailOtpDeliveryKey key, params string[] codes)
            => new(
                Microsoft.Extensions.Options.Options.Create(options), Store,
                new SequenceEmailOtpCodeGenerator(codes.Length > 0 ? codes : ["123456"]),
                new HmacEmailOtpHasher(Microsoft.Extensions.Options.Options.Create(options)),
                new DefaultEmailOtpEmailNormalizer(Microsoft.Extensions.Options.Options.Create(options)), Clock, key);

        public byte[] OnlyHash() => Assert.Single(Store.All(), c => c.Status == TestChallengeStatus.Active).CodeHash;

        /// <summary>Stores an active challenge with any hash, as another version or a damaged row would.</summary>
        public async Task PlantAsync(byte[] hash)
        {
            var id = Guid.NewGuid();
            await Store.CreatePendingAsync(new EmailOtpPendingChallenge(id, Email, Purpose, hash, T0.AddMinutes(10), T0));
            await Store.ActivateAsync(id, TimeSpan.FromMinutes(10));
        }
    }

    private static byte[] V1(string secret, string code)
        => HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(code));

    /// <summary>The V2 tag written out from the format description, independently of the implementation.</summary>
    private static byte[] ExpectedTag(string secret, ReadOnlySpan<byte> header, string email, string purpose, string code)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), "EmailOtp.CodeHash.v2.key"u8);
        var input = new List<byte>("EmailOtp.CodeHash.v2"u8.ToArray());
        input.AddRange(header.ToArray());
        foreach (var field in new[] { email, purpose, code })
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            var length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            input.AddRange(length);
            input.AddRange(bytes);
        }
        return HMACSHA256.HashData(key, input.ToArray());
    }

    [Fact]
    public async Task By_default_the_stored_hash_is_the_one_of_0_2_2_and_verifies()
    {
        var host = new Host();
        var options = Host.Options();

        await host.Service(options).RequestAsync(Email);

        Assert.Equal(V1(SecretA, "123456"), host.OnlyHash());
        Assert.True((await host.Service(options).VerifyAsync(Email, "123456")).Succeeded);
        Assert.Equal(1, host.Store.MatcherCalls);
    }

    [Theory]
    [InlineData("default, right code", 1)]
    [InlineData("default, wrong code", 1)]
    [InlineData("v2", 2)]
    [InlineData("v1 under a previous secret", 2)]
    public async Task A_verification_computes_as_few_hmacs_as_its_row_needs(string kind, int expected)
    {
        var host = new Host();
        var issue = kind == "v2" ? Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2) : Host.Options();
        await host.Service(issue).RequestAsync(Email);
        var verify = kind.Contains("previous", StringComparison.Ordinal)
            ? Host.Options(SecretB, o => { o.SecretKeyId = 2; o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, SecretA)); })
            : issue;

        var result = await host.Service(verify).VerifyAsync(Email, kind.Contains("wrong", StringComparison.Ordinal) ? "000000" : "123456");

        Assert.Equal(!kind.Contains("wrong", StringComparison.Ordinal), result.Succeeded);
        Assert.Equal(expected, ((EmailOtpCodeHashing.Matcher)host.Store.LastMatcher!).HmacCount);
    }

    [Fact]
    public async Task A_v2_hash_has_its_header_the_documented_tag_and_a_new_salt_each_time()
    {
        var host = new Host();
        var options = Host.Options(configure: o => { o.HashFormat = EmailOtpHashFormat.V2; o.SecretKeyId = 7; });

        await host.Service(options).RequestAsync(Email);
        var first = host.OnlyHash();
        await host.Service(options).RequestAsync(Email);
        var second = host.OnlyHash();

        foreach (var hash in new[] { first, second })
        {
            Assert.Equal(50, hash.Length);
            Assert.Equal(0xE2, hash[0]);
            Assert.Equal(7, hash[1]);
            Assert.Equal(ExpectedTag(SecretA, hash.AsSpan(0, 18), Email, Purpose, "123456"), hash[18..]);
            // The tag is not keyed with the secret itself, which V1 uses.
            Assert.NotEqual(
                HMACSHA256.HashData(Encoding.UTF8.GetBytes(SecretA), hash.AsSpan(0, 18).ToArray()), hash[18..]);
        }
        Assert.NotEqual(first[2..18], second[2..18]);
        Assert.True((await host.Service(options).VerifyAsync(Email, "123456")).Succeeded);
    }

    [Fact]
    public void Changing_any_byte_or_any_field_of_a_v2_hash_stops_it_from_matching()
    {
        var hashing = new EmailOtpCodeHashing(Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2));
        var hash = hashing.HashV2("a@x.io", "login", "123456");
        Assert.True(hashing.CreateMatcher("a@x.io", "login", "123456").Matches(hash));

        for (var i = 0; i < hash.Length; i++)
        {
            var changed = (byte[])hash.Clone();
            changed[i] ^= 0x01;
            Assert.False(hashing.CreateMatcher("a@x.io", "login", "123456").Matches(changed), $"byte {i}");
        }
        Assert.False(hashing.CreateMatcher("b@x.io", "login", "123456").Matches(hash));
        Assert.False(hashing.CreateMatcher("a@x.io", "reset", "123456").Matches(hash));
        Assert.False(hashing.CreateMatcher("a@x.io", "login", "123457").Matches(hash));
        Assert.False(hashing.CreateMatcher("a@x.io", "login", "123456").Matches(hash.AsSpan(0, 49)));
    }

    [Fact]
    public void Moving_characters_between_fields_does_not_match()
    {
        var hashing = new EmailOtpCodeHashing(Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2));

        var emailAndPurpose = hashing.HashV2("a@x.iob", "c", "123456");
        Assert.False(hashing.CreateMatcher("a@x.io", "bc", "123456").Matches(emailAndPurpose));

        var purposeAndCode = hashing.HashV2("a@x.io", "login1", "23456");
        Assert.False(hashing.CreateMatcher("a@x.io", "login", "123456").Matches(purposeAndCode));
    }

    [Fact]
    public async Task After_a_rotation_codes_of_both_formats_made_with_the_previous_secret_verify()
    {
        var host = new Host();
        var before = Host.Options(SecretA, o => o.SecretKeyId = 1);
        await host.Service(before, codes: "111111").RequestAsync(Email);
        await host.Service(before, codes: "222222").RequestAsync("v2@example.com");
        var beforeV2 = Host.Options(SecretA, o => { o.SecretKeyId = 1; o.HashFormat = EmailOtpHashFormat.V2; });
        await host.Service(beforeV2, codes: "333333").RequestAsync("v2@example.com");

        var after = Host.Options(SecretB, o =>
        {
            o.SecretKeyId = 2;
            o.HashFormat = EmailOtpHashFormat.V2;
            o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, SecretA));
        });

        Assert.True((await host.Service(after).VerifyAsync(Email, "111111")).Succeeded);
        Assert.True((await host.Service(after).VerifyAsync("v2@example.com", "333333")).Succeeded);
    }

    [Fact]
    public async Task Removing_a_leaked_secret_makes_its_codes_wrong_guesses()
    {
        var host = new Host();
        var leaked = Host.Options(SecretA, o => { o.SecretKeyId = 1; o.HashFormat = EmailOtpHashFormat.V2; });
        await host.Service(leaked).RequestAsync(Email);

        var replaced = Host.Options(SecretB, o => { o.SecretKeyId = 2; o.HashFormat = EmailOtpHashFormat.V2; });
        var result = await host.Service(replaced).VerifyAsync(Email, "123456");

        Assert.Equal(EmailOtpFailureReason.CodeMismatch, result.FailureReason);
        Assert.Equal(4, result.RemainingAttempts);
    }

    [Theory]
    [InlineData("unknown key id")]
    [InlineData("unknown format")]
    [InlineData("other length")]
    [InlineData("longest")]
    [InlineData("one byte")]
    public async Task A_hash_that_cannot_be_read_is_a_wrong_guess_and_nothing_else(string kind)
    {
        var host = new Host();
        var options = Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2);
        var hash = new EmailOtpCodeHashing(options).HashV2(Email, Purpose, "123456");
        byte[] planted = kind switch
        {
            "unknown key id" => [hash[0], 9, .. hash[2..]],
            "unknown format" => [0xE3, .. hash[1..]],
            "other length" => hash[..40],
            "longest" => [.. hash, .. new byte[14]],
            _ => [0xE2],
        };
        await host.PlantAsync(planted);

        var result = await host.Service(options).VerifyAsync(Email, "123456");

        Assert.Equal(EmailOtpFailureReason.CodeMismatch, result.FailureReason);
        Assert.Equal(4, result.RemainingAttempts);
    }

    [Fact]
    public async Task A_wrong_guess_counts_once_however_many_secrets_are_tried()
    {
        var host = new Host();
        var options = Host.Options(configure: o =>
        {
            for (var id = 2; id < 2 + EmailOtpOptions.MaxPreviousSecrets; id++)
                o.PreviousSecrets.Add(new EmailOtpPreviousSecret(id, $"previous-secret-number-{id}-padding"));
        });
        await host.Service(options).RequestAsync(Email);

        var result = await host.Service(options).VerifyAsync(Email, "000000");

        Assert.Equal(4, result.RemainingAttempts);
        Assert.Equal(1, Assert.Single(host.Store.All()).AttemptCount);
        Assert.Equal(1, host.Store.MatcherCalls);
    }

    [Fact]
    public async Task Switching_back_to_v1_keeps_v2_codes_working()
    {
        var host = new Host();
        await host.Service(Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2)).RequestAsync(Email);

        Assert.True((await host.Service(Host.Options()).VerifyAsync(Email, "123456")).Succeeded);
    }

    [Fact]
    public async Task The_issuer_issues_v2_too()
    {
        var host = new Host();
        var options = Host.Options(configure: o => o.HashFormat = EmailOtpHashFormat.V2);
        using var key = new EmailOtpDeliveryKey();

        var issued = await host.Issuer(options, key).IssueAsync(Email);
        await host.Issuer(options, key).ConfirmDeliveredAsync(issued.Ticket);

        Assert.Equal(50, host.OnlyHash().Length);
        Assert.True((await host.Service(options).VerifyAsync(Email, issued.RevealCode())).Succeeded);
    }

    public static TheoryData<string, Action<EmailOtpOptions>> InvalidSettings => new()
    {
        { "SecretKeyId", o => o.SecretKeyId = 0 },
        { "SecretKeyId", o => o.SecretKeyId = 256 },
        { "HashFormat", o => o.HashFormat = (EmailOtpHashFormat)2 },
        { "between 1 and 255", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(0, SecretB)) },
        { "between 1 and 255", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(300, SecretB)) },
        { "used twice", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, SecretB)) },
        {
            "used twice", o =>
            {
                o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, SecretB));
                o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, SecretB + "x"));
            }
        },
        { "at least 16 bytes", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, "short")) },
        { "at least 16 bytes", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, new string(' ', 20))) },
        { "at least 16 bytes", o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, null!)) },
        { "must not contain null", o => o.PreviousSecrets.Add(null!) },
        {
            "at most 8", o =>
            {
                for (var id = 2; id <= 10; id++)
                    o.PreviousSecrets.Add(new EmailOtpPreviousSecret(id, SecretB + id));
            }
        },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public void Invalid_settings_are_rejected_without_showing_a_secret(string expected, Action<EmailOtpOptions> configure)
    {
        var options = new EmailOtpOptions { Secret = SecretA };
        configure(options);

        var e = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains(expected, e.Message);
        Assert.DoesNotContain(SecretA, e.Message);
        Assert.DoesNotContain(SecretB, e.Message);
    }

    [Fact]
    public void A_previous_secret_follows_the_same_length_rule_as_the_secret()
    {
        // 16 bytes in UTF-8 (8 two-byte characters) is enough for both; 15 is not.
        var sixteen = new string('é', 8);
        var fifteen = new string('a', 15);

        new EmailOtpOptions { Secret = sixteen }.Validate();
        Host.Options(configure: o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, sixteen)));
        Assert.Throws<InvalidOperationException>(() => new EmailOtpOptions { Secret = fifteen }.Validate());
        Assert.Throws<InvalidOperationException>(
            () => Host.Options(configure: o => o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, fifteen))));
    }

    [Fact]
    public void The_settings_bind_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailOtp:Secret"] = SecretB,
            ["EmailOtp:SecretKeyId"] = "2",
            ["EmailOtp:HashFormat"] = "V2",
            ["EmailOtp:PreviousSecrets:0:KeyId"] = "1",
            ["EmailOtp:PreviousSecrets:0:Secret"] = SecretA,
        }).Build();
        var options = new EmailOtpOptions();

        configuration.GetSection("EmailOtp").Bind(options);
        options.Validate();

        Assert.Equal(EmailOtpHashFormat.V2, options.HashFormat);
        Assert.Equal(2, options.SecretKeyId);
        var previous = Assert.Single(options.PreviousSecrets);
        Assert.Equal(1, previous.KeyId);
        Assert.Equal(SecretA, previous.Secret);
    }

    [Theory]
    [InlineData("v2", "hasher")]
    [InlineData("v2", "store")]
    [InlineData("previous", "hasher")]
    [InlineData("previous", "store")]
    public async Task A_custom_hasher_or_store_with_v2_or_previous_secrets_is_refused_before_anything_is_saved(
        string setting, string custom)
    {
        var host = new Host();
        var options = Host.Options(configure: o =>
        {
            if (setting == "v2")
                o.HashFormat = EmailOtpHashFormat.V2;
            else
                o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, SecretB));
        });
        var defaults = Microsoft.Extensions.Options.Options.Create(Host.Options());
        var service = custom == "hasher"
            ? host.Service(options, hasher: new SpyEmailOtpHasher(new HmacEmailOtpHasher(defaults)))
            : host.Service(options, store: new PlainStore(host.Store));

        var request = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAsync(Email));
        var verify = await Assert.ThrowsAsync<InvalidOperationException>(() => service.VerifyAsync(Email, "123456"));

        foreach (var e in new[] { request, verify })
        {
            Assert.Contains("IEmailOtpHashMatchingStore", e.Message);
            Assert.Contains("built-in IEmailOtpHasher", e.Message);
            Assert.DoesNotContain(SecretA, e.Message);
        }
        Assert.Empty(host.Store.All());
        Assert.Equal(0, host.Sender.SendCount);
    }

    [Fact]
    public async Task With_the_defaults_a_custom_hasher_and_a_custom_store_work_as_before()
    {
        var host = new Host();
        var options = Host.Options();
        var hasher = new SpyEmailOtpHasher(new HmacEmailOtpHasher(Microsoft.Extensions.Options.Options.Create(options)));
        var store = new PlainStore(host.Store);

        await host.Service(options, store, hasher).RequestAsync(Email);
        Assert.True((await host.Service(options, store, hasher).VerifyAsync(Email, "123456")).Succeeded);

        Assert.Equal(2, hasher.HashCallCount);
        Assert.Equal(V1(SecretA, "123456"), Assert.Single(host.Store.All()).CodeHash);
        Assert.Equal(1, store.HashVerifications);
    }

    [Fact]
    public void Secrets_and_codes_do_not_appear_in_strings_or_json()
    {
        var previous = new EmailOtpPreviousSecret(3, SecretB);
        var matcher = new EmailOtpCodeHashing(Host.Options()).CreateMatcher(Email, Purpose, "987654");

        Assert.Equal("EmailOtpPreviousSecret(KeyId = 3)", previous.ToString());
        var display = (System.Diagnostics.DebuggerDisplayAttribute)Attribute.GetCustomAttribute(
            typeof(EmailOtpPreviousSecret), typeof(System.Diagnostics.DebuggerDisplayAttribute))!;
        Assert.DoesNotContain("Secret}", display.Value);
        Assert.DoesNotContain("987654", matcher.ToString());
        Assert.DoesNotContain(SecretA, JsonSerializer.Serialize<object>(matcher));
    }

    [Fact]
    public void The_options_describe_themselves_without_secrets()
    {
        var options = new EmailOtpOptions { Secret = SecretA, HashFormat = EmailOtpHashFormat.V2, SecretKeyId = 4 };
        options.PreviousSecrets.Add(new EmailOtpPreviousSecret(3, SecretB));

        var text = options.ToString();

        Assert.Equal(
            "EmailOtpOptions(CodeLength = 6, Expiry = 00:10:00, MaxAttempts = 5, HashFormat = V2, SecretKeyId = 4, " +
            "PreviousSecretKeyIds = [3], NormalizeEmailToLowerInvariant = True, MaxEmailLength = 320, MaxPurposeLength = 64)",
            text);
        Assert.DoesNotContain(SecretA, text);
        Assert.DoesNotContain(SecretB, text);
        var display = (System.Diagnostics.DebuggerDisplayAttribute)Attribute.GetCustomAttribute(
            typeof(EmailOtpOptions), typeof(System.Diagnostics.DebuggerDisplayAttribute))!;
        Assert.Equal("{ToString(),nq}", display.Value);
    }

    [Fact]
    public void The_options_describe_a_null_previous_secret_without_failing()
    {
        var options = new EmailOtpOptions { Secret = SecretA };
        options.PreviousSecrets.Add(null!);

        Assert.Contains("PreviousSecretKeyIds = [null]", options.ToString());
    }

    /// <summary>A custom store that only implements <see cref="IEmailOtpStore"/>, as one compiled for 0.2.x.</summary>
    private sealed class PlainStore(InMemoryEmailOtpStore inner) : IEmailOtpStore
    {
        public int HashVerifications { get; private set; }

        public Task CreatePendingAsync(EmailOtpPendingChallenge challenge, CancellationToken cancellationToken = default)
            => inner.CreatePendingAsync(challenge, cancellationToken);

        public Task<EmailOtpActivationResult> ActivateAsync(
            Guid challengeId, TimeSpan lifetime, CancellationToken cancellationToken = default)
            => inner.ActivateAsync(challengeId, lifetime, cancellationToken);

        public Task<EmailOtpStoreVerificationResult> VerifyAsync(
            string email, string purpose, byte[] candidateHash, int maxAttempts,
            CancellationToken cancellationToken = default)
        {
            HashVerifications++;
            return inner.VerifyAsync(email, purpose, candidateHash, maxAttempts, cancellationToken);
        }

        public Task InvalidateAsync(
            Guid challengeId, EmailOtpStoreInvalidationReason reason, CancellationToken cancellationToken = default)
            => inner.InvalidateAsync(challengeId, reason, cancellationToken);

        public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.PurgeExpiredAsync(now, cancellationToken);
    }
}
