using Microsoft.Extensions.Logging;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace UNVToUNXMigration.Web.Support;

/// <summary>
/// Development only: signs every request in as Web:DevelopmentUser with the
/// allowed groups, so the UI can be tried without IIS. Never registered outside
/// the Development environment.
/// </summary>
public class DevelopmentAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Development";
    private readonly WebOptions _web;

    public DevelopmentAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, IOptions<WebOptions> web) : base(options, logger, encoder)
    {
        _web = web.Value;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (string.IsNullOrWhiteSpace(_web.DevelopmentUser))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
        var claims = new List<Claim> { new(ClaimTypes.Name, _web.DevelopmentUser) };
        claims.AddRange(_web.AllowedGroups.Select(g => new Claim(ClaimTypes.Role, g)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
