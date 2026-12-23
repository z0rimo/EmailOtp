using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace AccountRecovery;

public static class Accounts
{
    public static Task<Account?> Find(AppDbContext db, string email, CancellationToken ct)
    {
        var key = Account.Normalize(email);
        return db.Accounts.SingleOrDefaultAsync(a => a.NormalizedEmail == key, ct);
    }
}

/// <summary>Cookie sessions that carry the account's security stamp. Sample-level; ASP.NET Core Identity does more.</summary>
public static class Sessions
{
    private const string StampClaim = "stamp";

    public static ClaimsPrincipal Create(Account account) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new Claim(StampClaim, account.SecurityStamp),
        ],
        CookieAuthenticationDefaults.AuthenticationScheme));

    public static async Task RejectIfStampChanged(CookieValidatePrincipalContext context)
    {
        var id = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var stamp = context.Principal?.FindFirstValue(StampClaim);
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        var current = int.TryParse(id, out var accountId)
            ? await db.Accounts.Where(a => a.Id == accountId).Select(a => a.SecurityStamp).SingleOrDefaultAsync()
            : null;

        if (current is null || current != stamp)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }
}
