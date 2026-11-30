using System.Security.Claims;
using MarqSpec.FuturesLiquidityDashboard.Api.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MarqSpec.FuturesLiquidityDashboard.UnitTests.Auth;

// reference: ARCHITECTURE.md D-77; ARCHITECTURE.md T-4
// What ForOidc does once a token's signature, issuer, audience and lifetime pass: the name every saved layout and journal
// entry is keyed by, the grants, and the refusal of a token that is not an access token. Every token is synthetic.
public sealed class OidcTokenValidatedTests
{
    private static readonly OidcOptions Oidc = new()
    {
        Enabled = true,
        Authority = "https://idp.example/realms/demo",
        ClientId = "futures-liquidity-dashboard",
        Grants = ["view-dashboard:MES", "not-a-grant"],
    };

    [Fact]
    public async Task OnTokenValidated_ShouldPrefixTheName_SoItCanNeverEqualAnApiKeysName()
    {
        var context = await Validated(new Claim("typ", "Bearer"), new Claim("preferred_username", "demo-viewer"));

        context.Result.Should().BeNull("nothing failed the token");
        context.Principal!.Identity!.Name.Should().Be("oidc:demo-viewer");
    }

    [Fact]
    public async Task OnTokenValidated_ShouldFallBackToTheSubject_WhenTheTokenHasNoUserName()
    {
        var context = await Validated(new Claim("typ", "Bearer"), new Claim("sub", "synthetic-subject"));

        context.Principal!.Identity!.Name.Should().Be("oidc:synthetic-subject");
    }

    [Fact]
    public async Task OnTokenValidated_ShouldGiveOnlyTheValidConfiguredGrants()
    {
        var context = await Validated(new Claim("typ", "Bearer"), new Claim("preferred_username", "demo-viewer"));

        context.Principal!.FindAll(Permissions.ClaimType).Select(c => c.Value).Should().Equal("view-dashboard:MES");
    }

    [Theory]
    [InlineData("ID")]
    [InlineData("Refresh")]
    [InlineData("Logout")]
    public async Task OnTokenValidated_ShouldFail_WhenThePayloadTypeIsNotBearer(string type)
    {
        var context = await Validated(new Claim("typ", type), new Claim("preferred_username", "demo-viewer"));

        context.Result.Should().NotBeNull();
        context.Result!.Failure.Should().NotBeNull();
        context.Principal!.FindAll(Permissions.ClaimType).Should().BeEmpty("a refused token is given no grants");
    }

    [Fact]
    public async Task OnTokenValidated_ShouldFail_WhenTheTokenHasNoType()
    {
        var context = await Validated(new Claim("preferred_username", "demo-viewer"));

        context.Result!.Failure.Should().NotBeNull();
    }

    [Theory]
    [InlineData("at+jwt")]
    [InlineData("application/at+jwt")]
    public void IsAccessToken_ShouldAccept_WhenTheHeaderMarksAnRfc9068AccessToken(string headerType)
    {
        var token = new JsonWebToken(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { TokenType = headerType }));

        AuthServiceCollectionExtensions.IsAccessToken(token, new ClaimsIdentity()).Should().BeTrue();
    }

    [Fact]
    public async Task ValidationParameters_ShouldRefuse_WhenTheTokenIsUnsigned()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var parameters = Parameters(new RsaSecurityKey(rsa));
        var unsigned = Descriptor();
        unsigned.SigningCredentials = null;

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(new JsonWebTokenHandler().CreateToken(unsigned), parameters);

        result.IsValid.Should().BeFalse("an unsigned token proves nothing about who issued it");
    }

    [Fact]
    public async Task ValidationParameters_ShouldRefuse_WhenTheTokenHasNoExpiry()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var key = new RsaSecurityKey(rsa);
        var forever = Descriptor(new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        forever.Expires = null;
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };

        var result = await handler.ValidateTokenAsync(handler.CreateToken(forever), Parameters(key));

        result.IsValid.Should().BeFalse("a token with no expiry would never stop working");
    }

    [Fact]
    public async Task ValidationParameters_ShouldAccept_WhenTheTokenIsSignedAndExpires()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var key = new RsaSecurityKey(rsa);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            new JsonWebTokenHandler().CreateToken(Descriptor(new SigningCredentials(key, SecurityAlgorithms.RsaSha256))), Parameters(key));

        result.IsValid.Should().BeTrue("the two refusals above must be for their one missing property");
    }

    /// <summary>ForOidc's own validation parameters, trusting <paramref name="key"/> as the provider's discovery keys would.</summary>
    private static TokenValidationParameters Parameters(SecurityKey key)
    {
        var parameters = new JwtBearerOptions().ForOidc(Oidc, isDevelopment: false).TokenValidationParameters.Clone();
        parameters.IssuerSigningKey = key;
        return parameters;
    }

    private static SecurityTokenDescriptor Descriptor(SigningCredentials? signing = null) => new()
    {
        Issuer = Oidc.Authority,
        Audience = Oidc.ClientId,
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["typ"] = "Bearer" },
        SigningCredentials = signing,
    };

    private static async Task<TokenValidatedContext> Validated(params Claim[] claims)
    {
        var jwt = new JwtBearerOptions().ForOidc(Oidc, isDevelopment: false);
        var identity = new ClaimsIdentity(claims, "Oidc", AuthServiceCollectionExtensions.ViewerNameClaim, roleType: null);
        var context = new TokenValidatedContext(
            new DefaultHttpContext(),
            new AuthenticationScheme(CredentialRouter.OidcSchemeName, displayName: null, typeof(JwtBearerHandler)),
            jwt)
        {
            Principal = new ClaimsPrincipal(identity),
            SecurityToken = new JsonWebToken(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor())),
        };

        await jwt.Events.OnTokenValidated(context);
        return context;
    }
}
