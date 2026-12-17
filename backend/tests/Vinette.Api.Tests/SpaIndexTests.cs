using Vinette.Api.Configuration;
using Vinette.Api.Spa;

namespace Vinette.Api.Tests;

public class SpaIndexTests
{
    private const string Html = "<html><head><title>Vinette</title><!--vinette-head--></head><body></body></html>";

    [Fact]
    public void Render_Injects_Title_Favicon_And_Config_Block()
    {
        var result = SpaIndex.Render(Html, new BrandingOptions { Name = "Acme <Mail>", Accent = "#112233" });

        Assert.Contains("<title>Acme &lt;Mail&gt;</title>", result);
        Assert.Contains("href=\"/favicon.svg\"", result);
        Assert.Contains("id=\"vinette-config\"", result);
        Assert.DoesNotContain("<Mail>", result);
        Assert.DoesNotContain(SpaIndex.HeadMarker, result);
    }

    [Fact]
    public void Render_Uses_Branding_Endpoints_When_Files_Configured()
    {
        var result = SpaIndex.Render(Html, new BrandingOptions { LogoPath = "/x/logo.png", FaviconPath = "/x/f.ico" });

        Assert.Contains("/branding/logo", result);
        Assert.Contains("href=\"/branding/favicon\"", result);
    }

    [Fact]
    public void Render_Tells_The_Sign_In_Screen_How_People_Sign_In_Before_Its_First_Render()
    {
        var password = Config(SpaIndex.Render(Html, new BrandingOptions(), new AuthOptions()));
        var sso = Config(SpaIndex.Render(Html, new BrandingOptions(), new AuthOptions { Mode = AuthMode.Oidc, Oidc = { DisplayName = "  Acme SSO </script> " } }));

        Assert.Equal("password", password.GetProperty("auth").GetProperty("mode").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, password.GetProperty("auth").GetProperty("displayName").ValueKind);
        Assert.Equal("oidc", sso.GetProperty("auth").GetProperty("mode").GetString());
        Assert.Equal("Acme SSO </script>", sso.GetProperty("auth").GetProperty("displayName").GetString());
    }

    [Fact]
    public void Render_Does_Not_Let_The_Name_Of_The_Sign_In_End_The_Script_Block()
    {
        var result = SpaIndex.Render(Html, new BrandingOptions(), new AuthOptions { Mode = AuthMode.Oidc, Oidc = { DisplayName = "x</script><img src=x onerror=alert(1)>" } });

        Assert.DoesNotContain("</script><img", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_Never_Passes_The_Provider_Secrets_To_The_Browser()
    {
        var result = SpaIndex.Render(Html, new BrandingOptions(), new AuthOptions { Mode = AuthMode.Oidc, Oidc = { Authority = "https://idp.test", ClientId = "client-id-x", ClientSecret = "very-secret-value" } });

        Assert.DoesNotContain("very-secret-value", result, StringComparison.Ordinal);
        Assert.DoesNotContain("client-id-x", result, StringComparison.Ordinal);
        Assert.DoesNotContain("idp.test", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_Tells_The_Application_Whether_To_Show_The_Credit_And_Passes_The_Tagline()
    {
        var shown = Config(SpaIndex.Render(Html, new BrandingOptions { Tagline = "Acme <b>mail</b>", Headline = "Acme\nmail" }));
        var hidden = Config(SpaIndex.Render(Html, new BrandingOptions { PoweredBy = false }));

        Assert.True(shown.GetProperty("branding").GetProperty("poweredBy").GetBoolean());
        Assert.False(hidden.GetProperty("branding").GetProperty("poweredBy").GetBoolean());
        Assert.Equal("Acme <b>mail</b>", shown.GetProperty("branding").GetProperty("tagline").GetString());
        Assert.Equal("Acme\nmail", shown.GetProperty("branding").GetProperty("headline").GetString());
    }

    private static System.Text.Json.JsonElement Config(string html)
    {
        var start = html.IndexOf("type=\"application/json\">", StringComparison.Ordinal) + "type=\"application/json\">".Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return System.Text.Json.JsonElement.Parse(html[start..end]);
    }
}
