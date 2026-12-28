using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EmailOtp;

/// <summary>
/// The code hash formats and secrets of one configuration. V1 is HMAC-SHA256(secret, UTF-8(code)), 32 bytes, as in
/// 0.2.x. V2 is <c>[0xE2][key id][salt 16][tag 32]</c>, 50 bytes: the tag is HMAC-SHA256 under a key derived from the
/// secret, over a fixed label, the header, and the length-prefixed email, purpose and code.
/// </summary>
internal sealed class EmailOtpCodeHashing
{
    internal const byte V2Marker = 0xE2;
    internal const int V1Length = 32, SaltLength = 16, TagLength = 32;
    internal const int V2Length = 2 + SaltLength + TagLength;

    // Keeps the derived key and the input of V2 apart from V1, whatever characters a custom code generator uses.
    private static readonly byte[] KeyLabel = "EmailOtp.CodeHash.v2.key"u8.ToArray();
    private static readonly byte[] InputLabel = "EmailOtp.CodeHash.v2"u8.ToArray();

    private readonly EmailOtpHashFormat _format;
    private readonly (byte Id, byte[] Secret) _current;
    private readonly (byte Id, byte[] Secret)[] _all; // the current secret first

    public EmailOtpCodeHashing(EmailOtpOptions options)
    {
        _format = options.HashFormat;
        _current = ((byte)options.SecretKeyId, Encoding.UTF8.GetBytes(options.Secret));
        _all = [_current, .. options.PreviousSecrets.Select(p => ((byte)p.KeyId, Encoding.UTF8.GetBytes(p.Secret)))];
    }

    /// <summary>
    /// Whether this configuration needs the built-in hasher and an <see cref="IEmailOtpHashMatchingStore"/>: V2 codes
    /// are issued, or previous secrets must verify.
    /// </summary>
    public bool NeedsMatching => _format == EmailOtpHashFormat.V2 || _all.Length > 1;

    public bool IssuesV2 => _format == EmailOtpHashFormat.V2;

    /// <summary>
    /// Whether verification can compare after the row is read: the built-in hasher, whose secret this configuration
    /// holds, and a store that implements <see cref="IEmailOtpHashMatchingStore"/>. Then every format and every
    /// configured secret verifies, whatever <see cref="EmailOtpOptions.HashFormat"/> is set to.
    /// </summary>
    public static bool CanMatch(IEmailOtpHasher hasher, IEmailOtpStore store)
        => hasher is HmacEmailOtpHasher && store is IEmailOtpHashMatchingStore;

    /// <summary>Throws the configuration error if this configuration does not work with this hasher and store.</summary>
    public void RequireSupport(IEmailOtpHasher hasher, IEmailOtpStore store)
    {
        if (NeedsMatching && !CanMatch(hasher, store))
            throw new InvalidOperationException(
                "EmailOtpOptions.HashFormat V2 and EmailOtpOptions.PreviousSecrets need the built-in IEmailOtpHasher " +
                "and an IEmailOtpStore that implements IEmailOtpHashMatchingStore, such as the Entity Framework Core " +
                "store. Remove the custom hasher, implement IEmailOtpHashMatchingStore in the custom store, or use " +
                "HashFormat V1 without previous secrets.");
    }

    /// <summary>A V2 hash of <paramref name="code"/> under the current secret, with a new random salt.</summary>
    public byte[] HashV2(string email, string purpose, string code)
    {
        var hash = new byte[V2Length];
        hash[0] = V2Marker;
        hash[1] = _current.Id;
        RandomNumberGenerator.Fill(hash.AsSpan(2, SaltLength));
        Tag(_current.Secret, hash.AsSpan(0, 2 + SaltLength), email, purpose, code, hash.AsSpan(2 + SaltLength));
        return hash;
    }

    public IEmailOtpCodeMatcher CreateMatcher(string email, string purpose, string code)
        => new Matcher(this, email, purpose, code);

    private static void Tag(
        byte[] secret, ReadOnlySpan<byte> header, string email, string purpose, string code, Span<byte> tag)
    {
        Span<byte> key = stackalloc byte[32];
        var input = new byte[InputLabel.Length + header.Length + 12
                             + Encoding.UTF8.GetByteCount(email) + Encoding.UTF8.GetByteCount(purpose)
                             + Encoding.UTF8.GetByteCount(code)];
        try
        {
            HMACSHA256.HashData(secret, KeyLabel, key);

            var at = 0;
            InputLabel.CopyTo(input, at);
            at += InputLabel.Length;
            header.CopyTo(input.AsSpan(at));
            at += header.Length;
            foreach (var field in (ReadOnlySpan<string>)[email, purpose, code])
            {
                var length = Encoding.UTF8.GetBytes(field, input.AsSpan(at + 4));
                BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(at), (uint)length);
                at += 4 + length;
            }

            HMACSHA256.HashData(key, input, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    internal sealed class Matcher(EmailOtpCodeHashing hashing, string email, string purpose, string code)
        : IEmailOtpCodeMatcher
    {
        /// <summary>How many HMAC-SHA256 computations the comparisons made; tests read it.</summary>
        internal int HmacCount { get; private set; }

        public bool Matches(ReadOnlySpan<byte> storedHash)
        {
            if (storedHash.Length == V1Length)
                return MatchesV1(storedHash);
            if (storedHash.Length == V2Length && storedHash[0] == V2Marker)
                return MatchesV2(storedHash);
            return false;
        }

        // A V1 hash records no key id: try every secret, the current one first.
        private bool MatchesV1(ReadOnlySpan<byte> storedHash)
        {
            var codeBytes = Encoding.UTF8.GetBytes(code);
            Span<byte> candidate = stackalloc byte[V1Length];
            try
            {
                foreach (var (_, secret) in hashing._all)
                {
                    HMACSHA256.HashData(secret, codeBytes, candidate);
                    HmacCount++;
                    if (CryptographicOperations.FixedTimeEquals(candidate, storedHash))
                        return true;
                }
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidate);
                CryptographicOperations.ZeroMemory(codeBytes);
            }
        }

        private bool MatchesV2(ReadOnlySpan<byte> storedHash)
        {
            var keyId = storedHash[1];
            byte[]? secret = null;
            foreach (var (id, value) in hashing._all)
            {
                if (id == keyId)
                {
                    secret = value;
                    break;
                }
            }
            if (secret is null)
                return false; // unknown or removed key: a wrong code, nothing else is told

            Span<byte> candidate = stackalloc byte[TagLength];
            try
            {
                Tag(secret, storedHash[..(2 + SaltLength)], email, purpose, code, candidate);
                HmacCount += 2; // the derived key, then the tag
                return CryptographicOperations.FixedTimeEquals(candidate, storedHash[(2 + SaltLength)..]);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidate);
            }
        }

        public override string ToString() => nameof(IEmailOtpCodeMatcher);
    }
}
