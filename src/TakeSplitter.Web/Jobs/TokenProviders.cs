using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Identity.Web;

namespace TakeSplitter.Web.Jobs;

/// <summary>
/// Hands out Graph access tokens for a signed-in user, also from background work where there is no
/// HTTP request: a fresh DI scope is opened per call and MSAL's cache refreshes silently.
/// </summary>
public sealed class TokenProviders
{
    public static readonly string[] GraphScopes = { "User.Read", "Files.ReadWrite" };
    private readonly IServiceScopeFactory _scopes;
    private readonly bool _devAuth;

    public TokenProviders(IServiceScopeFactory scopes, IConfiguration config)
    {
        _scopes = scopes;
        _devAuth = config.GetValue<bool>("TakeSplitter:DevAuth");
    }

    public Func<CancellationToken, Task<string>> For(ClaimsPrincipal user)
    {
        if (_devAuth) return _ => Task.FromResult("dev-token");
        return async ct =>
        {
            using var scope = _scopes.CreateScope();
            var acquisition = scope.ServiceProvider.GetRequiredService<ITokenAcquisition>();
            return await acquisition.GetAccessTokenForUserAsync(GraphScopes, user: user, authenticationScheme: OpenIdConnectDefaults.AuthenticationScheme);
        };
    }

    public static string UserId(ClaimsPrincipal user)
        => user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
           ?? user.FindFirst("oid")?.Value
           ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
           ?? user.Identity?.Name
           ?? "anonymous";

    public static string UserName(ClaimsPrincipal user)
        => user.FindFirst("name")?.Value ?? user.FindFirst("preferred_username")?.Value ?? user.Identity?.Name ?? "";
}
