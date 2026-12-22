using System.Collections.Concurrent;
using EmailOtp;

namespace AccountRecovery;

/// <summary>Keeps messages in memory so that the sample runs without a mail server. Not for production.</summary>
public sealed class InMemoryOtpSender(Outbox outbox) : IEmailOtpSender
{
    public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
    {
        outbox.Messages.Enqueue(new OtpMessage(email, code, purpose));
        return Task.CompletedTask;
    }
}

public sealed class Outbox
{
    public ConcurrentQueue<OtpMessage> Messages { get; } = new();
}

public sealed record OtpMessage(string Email, string Code, string Purpose);
