using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TakeSplitter.Web.Auth;

/// <summary>
/// Development only: every request is a fixed signed-in user. Enabled by TakeSplitter:DevAuth=true,
/// together with TakeSplitter:GraphBaseUrl pointing at the fake Graph server in tools/fake-graph.
/// </summary>
public sealed class DevAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Dev";
    public DevAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("oid", "dev-user"), new Claim("name", "Dev User"), new Claim("preferred_username", "dev@example.test"),
        }, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
