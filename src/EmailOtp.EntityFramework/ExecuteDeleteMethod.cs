using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.EntityFramework;

/// <summary>
/// Finds EF Core's <c>ExecuteDeleteAsync</c> where the running EF Core version defines it. EF Core 8 defines it on
/// <see cref="RelationalQueryableExtensions"/> and EF Core 9 moved it to <see cref="EntityFrameworkQueryableExtensions"/>,
/// so the net8.0 build, compiled against EF Core 8, cannot call it directly when the application uses EF Core 9.
/// The method is looked up once, by its full signature, and called through a delegate, so its exceptions (database
/// errors, cancellation) reach the caller unchanged rather than wrapped.
/// </summary>
internal static class ExecuteDeleteMethod
{
    private const string Signature = "ExecuteDeleteAsync``1(System.Linq.IQueryable{``0},System.Threading.CancellationToken)";

    /// <summary>Where to look, newest location first.</summary>
    internal static readonly Type[] Locations =
        [typeof(EntityFrameworkQueryableExtensions), typeof(RelationalQueryableExtensions)];

    private static readonly Lazy<Func<IQueryable<EmailOtpChallenge>, CancellationToken, Task<int>>> Cached =
        new(() => Resolve(Locations), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The delegate for the running EF Core version; throws <see cref="InvalidOperationException"/> if none.</summary>
    [DynamicDependency(Signature, typeof(EntityFrameworkQueryableExtensions))]
    [DynamicDependency(Signature, typeof(RelationalQueryableExtensions))]
    internal static Func<IQueryable<EmailOtpChallenge>, CancellationToken, Task<int>> Get() => Cached.Value;

    internal static Func<IQueryable<EmailOtpChallenge>, CancellationToken, Task<int>> Resolve(IEnumerable<Type> locations)
    {
        var method = Find(locations) ?? throw new InvalidOperationException(
            "PurgeExpiredAsync is not supported with this version of Entity Framework Core: no method " +
            "'Task<int> ExecuteDeleteAsync<T>(IQueryable<T>, CancellationToken)' was found on " +
            string.Join(" or ", locations.Select(t => t.FullName)) + ". Other operations are not affected.");
        return method.MakeGenericMethod(typeof(EmailOtpChallenge))
            .CreateDelegate<Func<IQueryable<EmailOtpChallenge>, CancellationToken, Task<int>>>();
    }

    /// <summary>The first location that has exactly one method with the expected signature; null if none does.</summary>
    internal static MethodInfo? Find(IEnumerable<Type> locations)
    {
        foreach (var type in locations)
        {
            var matches = type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(IsExecuteDelete).ToList();
            if (matches.Count == 1)
                return matches[0];
        }
        return null;
    }

    private static bool IsExecuteDelete(MethodInfo method)
    {
        if (method.Name != "ExecuteDeleteAsync" || !method.IsGenericMethodDefinition || method.ReturnType != typeof(Task<int>))
            return false;
        var typeArguments = method.GetGenericArguments();
        if (typeArguments.Length != 1)
            return false;
        var parameters = method.GetParameters();
        return parameters.Length == 2
               && parameters[0].ParameterType == typeof(IQueryable<>).MakeGenericType(typeArguments[0])
               && parameters[1].ParameterType == typeof(CancellationToken);
    }
}
