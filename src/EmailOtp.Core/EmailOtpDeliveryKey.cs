using System.Security.Cryptography;

namespace EmailOtp;

/// <summary>
/// The key that signs delivery tickets. One per root service provider (a singleton): tickets work across its scopes,
/// and not with another provider. The key is made on first use, lives only in memory and is cleared on dispose.
/// </summary>
internal sealed class EmailOtpDeliveryKey : IDisposable
{
    private const byte Version = 1;
    private const int KeyBytes = 32, NonceBytes = 32;

    private readonly object _gate = new();
    private byte[]? _key;
    private bool _disposed;

    /// <summary>A new ticket for <paramref name="challengeId"/>.</summary>
    public EmailOtpDeliveryTicket Issue(Guid challengeId)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = Sign(challengeId, nonce)
                  ?? throw new ObjectDisposedException(nameof(IEmailOtpIssuer));
        return new EmailOtpDeliveryTicket(challengeId, nonce, tag);
    }

    /// <summary>Whether this key signed <paramref name="ticket"/>. False after dispose.</summary>
    public bool Signed(EmailOtpDeliveryTicket ticket)
    {
        if (ticket.Nonce is not { Length: NonceBytes } || ticket.Tag is not { Length: SHA256.HashSizeInBytes })
            return false;
        var expected = Sign(ticket.ChallengeId, ticket.Nonce);
        return expected is not null && CryptographicOperations.FixedTimeEquals(expected, ticket.Tag);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_key is not null)
                CryptographicOperations.ZeroMemory(_key);
            _key = null;
        }
    }

    private byte[]? Sign(Guid challengeId, byte[] nonce)
    {
        Span<byte> data = stackalloc byte[1 + 16 + NonceBytes];
        data[0] = Version;
        challengeId.TryWriteBytes(data[1..17]);
        nonce.CopyTo(data[17..]);
        lock (_gate)
        {
            if (_disposed)
                return null;
            _key ??= RandomNumberGenerator.GetBytes(KeyBytes);
            return HMACSHA256.HashData(_key, data);
        }
    }
}
