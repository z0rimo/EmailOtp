using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.Tests;

/// <summary>
/// Finding EF Core's ExecuteDeleteAsync for the running EF Core version. Each target framework runs with its lowest
/// supported EF Core version, so net8.0 checks EF Core 8 and net9.0 and net10.0 check the newer location.
/// </summary>
public class ExecuteDeleteMethodTests
{
    private static int EfMajor => typeof(DbContext).Assembly.GetName().Version!.Major;

    [Fact]
    public void The_method_is_found_where_the_running_EF_Core_version_defines_it()
    {
        var method = ExecuteDeleteMethod.Find(ExecuteDeleteMethod.Locations);

        Assert.NotNull(method);
        var expected = EfMajor >= 9 ? typeof(EntityFrameworkQueryableExtensions) : typeof(RelationalQueryableExtensions);
        Assert.Equal(expected, method.DeclaringType);
    }

    [Fact]
    public void Only_the_EF_Core_8_location_has_it_on_EF_Core_8()
    {
        Assert.Equal(EfMajor < 9, ExecuteDeleteMethod.Find([typeof(RelationalQueryableExtensions)]) is not null);
        Assert.Equal(EfMajor >= 9, ExecuteDeleteMethod.Find([typeof(EntityFrameworkQueryableExtensions)]) is not null);
    }

    [Fact]
    public void Overloads_with_another_signature_are_not_taken()
    {
        Assert.Null(ExecuteDeleteMethod.Find([typeof(Decoys)]));
    }

    [Fact]
    public void A_method_with_the_expected_signature_is_found_on_any_location()
    {
        var method = ExecuteDeleteMethod.Find([typeof(Decoys), typeof(Match)]);

        Assert.Equal(typeof(Match), method?.DeclaringType);
    }

    [Fact]
    public void No_location_gives_an_error_that_names_purge()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ExecuteDeleteMethod.Resolve([typeof(Decoys)]));

        Assert.Contains("PurgeExpiredAsync", ex.Message);
        Assert.Contains(typeof(Decoys).FullName!, ex.Message);
    }

    [Fact]
    public async Task The_delegate_passes_exceptions_through_unwrapped()
    {
        var delete = ExecuteDeleteMethod.Resolve([typeof(Match)]);

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => delete(Array.Empty<EmailOtpChallenge>().AsQueryable(), CancellationToken.None));
        Assert.Equal("from the method", ex.Message);
    }

    private static class Decoys
    {
        public static Task<int> ExecuteDeleteAsync<T>(IQueryable<T> source) => Task.FromResult(0);
        public static Task<int> ExecuteDeleteAsync<T, TOther>(IQueryable<T> source, CancellationToken token) => Task.FromResult(0);
        public static Task<long> ExecuteDeleteAsync<T>(IQueryable<T> source, CancellationToken token) => Task.FromResult(0L);
        public static Task<int> ExecuteDeleteAsync<T>(IEnumerable<T> source, CancellationToken token) => Task.FromResult(0);
        public static int ExecuteDelete<T>(IQueryable<T> source) => 0;
    }

    private static class Match
    {
        public static Task<int> ExecuteDeleteAsync<T>(IQueryable<T> source, CancellationToken token)
            => throw new TimeoutException("from the method");
    }
}
