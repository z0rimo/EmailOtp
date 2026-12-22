#!/usr/bin/env bash
# Install the packages into an empty project and run one request/verify round trip.
# usage: smoke.sh <package-dir|nuget.org> <version> <net8.0|net9.0|net10.0>
# With a directory, Zolab.EmailOtp* come only from it (the candidate). With nuget.org, everything comes from nuget.org.
set -euo pipefail
version=$2; tfm=$3
if [ "$1" = nuget.org ]; then dir=; else dir=$(cd "$1" && pwd); fi
case $tfm in net8.0) ef=8.0.11;; net9.0) ef=9.0.17;; net10.0) ef=10.0.9;; *) echo "unknown TFM $tfm" >&2; exit 2;; esac
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT; cd "$work"
# A private cache, so a published package of the same version cannot be used by mistake.
export NUGET_PACKAGES="$work/packages"
if [ -z "$dir" ]; then
cat > nuget.config <<XML
<configuration>
  <packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
</configuration>
XML
else
cat > nuget.config <<XML
<configuration>
  <packageSources><clear />
    <add key="candidate" value="$dir" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="Zolab.EmailOtp*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML
fi
cat > Smoke.csproj <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>$tfm</TargetFramework><RollForward>LatestPatch</RollForward>
    <Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Zolab.EmailOtp" Version="[$version]" />
    <PackageReference Include="Zolab.EmailOtp.EntityFramework" Version="[$version]" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="$ef" />
    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlite3" Version="2.1.14" />
  </ItemGroup>
</Project>
XML
cat > Program.cs <<'CS'
using EmailOtp;
using EmailOtp.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using var connection = new SqliteConnection("DataSource=:memory:");
connection.Open();
var services = new ServiceCollection();
services.AddDbContext<SmokeContext>(o => o.UseSqlite(connection));
services.AddEmailOtp(o => o.Secret = new string('x', 32)).UseEntityFramework<SmokeContext>().AddSender<Sender>();
using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
scope.ServiceProvider.GetRequiredService<SmokeContext>().Database.EnsureCreated();
var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
await otp.RequestAsync("user@example.com");
var wrong = await otp.VerifyAsync("user@example.com", "not-it");
var right = await otp.VerifyAsync("user@example.com", Sender.Code);
var again = await otp.VerifyAsync("user@example.com", Sender.Code);
Console.WriteLine($"runtime {Environment.Version}: wrong={wrong.Succeeded} right={right.Succeeded} again={again.Succeeded}");
return !wrong.Succeeded && right.Succeeded && !again.Succeeded ? 0 : 1;

public class Sender : IEmailOtpSender
{
    public static string Code = "";
    public Task SendAsync(string email, string code, string purpose, CancellationToken ct = default) { Code = code; return Task.CompletedTask; }
}
public class SmokeContext(DbContextOptions<SmokeContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) => b.AddEmailOtp();
}
CS
dotnet run -c Release
