using System.Net.Http.Json;
using System.Text.Json;
using MarqSpec.FuturesLiquidityDashboard.Api.Auth;
using MarqSpec.FuturesLiquidityDashboard.Api.Endpoints;

namespace MarqSpec.FuturesLiquidityDashboard.UnitTests.Auth;

// reference: ARCHITECTURE.md D-71; INTERFACES.md D.1
// The browser asks for an API key exactly when oidc is null, so a config that names a provider while sign-in is off
// would send every viewer to a sign-in page that cannot succeed.
public sealed class AuthConfigEndpointTests
{
    [Fact]
    public void For_ShouldAnswerNoProvider_WhenSignInIsOff()
    {
        var config = AuthConfigEndpoint.For(new OidcOptions { Enabled = false, Authority = "https://idp.example/realms/demo", ClientId = "c" });

        config.Oidc.Should().BeNull();
    }

    [Fact]
    public void For_ShouldAddOpenid_WhenTheScopeLeavesItOut()
    {
        var config = AuthConfigEndpoint.For(new OidcOptions { Enabled = true, Authority = "https://idp.example/realms/demo", ClientId = "c", Scope = "profile email" });

        config.Oidc!.Scope.Should().Be("openid profile email");
    }

    [Fact]
    public async Task Get_ShouldAnswerNullOidc_WhenSignInIsOff()
    {
        using var factory = new OidcHostFactory(new() { ["Auth:Oidc:Enabled"] = "false" });
        using var client = factory.CreateClient();

        var config = await client.GetFromJsonAsync<JsonElement>(new Uri(AuthConfigEndpoint.Path, UriKind.Relative));

        config.GetProperty("oidc").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
