using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace EmailOtp.Tests;

/// <summary>Proves which runtime, EF Core and library build a test run really used, and logs it.</summary>
public class RuntimeTests
{
    private readonly ITestOutputHelper _output;

    public RuntimeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Run_uses_the_runtime_and_ef_core_of_its_target_framework()
    {
        var metadata = typeof(RuntimeTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(a => a.Key, a => a.Value);
        var target = Version.Parse(metadata["TestTargetFramework"]!["net".Length..]);
        var ef = typeof(DbContext).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];
        var library = typeof(IEmailOtpService).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;

        _output.WriteLine(
            $"target net{target}; runtime {Environment.Version}; EF Core {ef}; library {library}; {RuntimeInformation.OSDescription}");

        Assert.Equal(target.Major, Environment.Version.Major);
        Assert.Equal(metadata["TestEfVersion"], ef);
        Assert.Equal($".NETCoreApp,Version=v{target}", library);
    }
}
