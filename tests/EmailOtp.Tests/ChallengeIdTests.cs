namespace EmailOtp.Tests;

/// <summary>Challenge ids come from the cryptographic random number generator and are never empty.</summary>
public class ChallengeIdTests
{
    [Fact]
    public void An_empty_id_is_drawn_again()
    {
        var calls = 0;
        var id = EmailOtpService.NewChallengeId(bytes =>
        {
            calls++;
            bytes.Clear();
            if (calls == 3)
                bytes[15] = 1;
        });

        Assert.Equal(3, calls);
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(1, id.ToByteArray()[15]);
    }

    [Fact]
    public void The_id_is_the_random_bytes_unchanged()
    {
        // No version or variant bits are set: all 16 bytes are random.
        var source = Enumerable.Range(1, 16).Select(i => (byte)(i * 15)).ToArray();

        var id = EmailOtpService.NewChallengeId(bytes => source.CopyTo(bytes));

        Assert.Equal(source, id.ToByteArray());
    }

    [Fact]
    public void Ids_are_not_empty_and_do_not_repeat()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => EmailOtpService.NewChallengeId()).ToList();

        Assert.DoesNotContain(Guid.Empty, ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }
}
