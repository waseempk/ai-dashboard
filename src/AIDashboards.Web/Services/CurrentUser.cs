using System.Security.Claims;
using AIDashboards.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

public sealed record Me(int Id, string Name, UserRole Role)
{
    public bool IsAdmin => Role == UserRole.Admin;
    public bool CanEdit => Role >= UserRole.Editor;
}

public interface ICurrentUser
{
    /// <summary>The signed-in person, read from the database each time so a change takes effect at once.</summary>
    Task<Me> GetAsync();
}

public static class CurrentUserRules
{
    public static async Task<Me> RequireAsync(this ICurrentUser current, UserRole role)
    {
        var me = await current.GetAsync();
        return me.Role >= role ? me : throw new UnauthorizedAccessException("Your sign-in does not allow this.");
    }
}

public sealed class CurrentUser(AuthenticationStateProvider authentication, IDbContextFactory<AppDbContext> factory) : ICurrentUser
{
    public async Task<Me> GetAsync()
    {
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        await using var db = await factory.CreateDbContextAsync();
        return await AccountService.FindAsync(db, principal) is { } user
            ? new Me(user.Id, user.DisplayName.Length > 0 ? user.DisplayName : user.UserName, user.Role)
            : throw new UnauthorizedAccessException("Sign in again.");
    }
}
