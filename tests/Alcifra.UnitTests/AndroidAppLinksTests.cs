using System.Text.Json;
using Alcifra.Api.Android;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Alcifra.UnitTests;

// #1711: the installation serves /.well-known/assetlinks.json for Android App Links. It is anonymous and
// cacheable, and says NOTHING until both the package and at least one signing fingerprint are configured — an
// empty claim would be wrong, and a half-configured one names no app.
public class AndroidAppLinksTests
{
    private static AssetLinksController Controller(string packageName, params string[] fingerprints)
    {
        var controller = new AssetLinksController(Options.Create(new AndroidAppLinksOptions
        {
            PackageName = packageName,
            CertificateFingerprints = fingerprints,
        }));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static string Json(AssetLinksController controller)
    {
        var result = Assert.IsType<JsonResult>(controller.Get());
        return JsonSerializer.Serialize(result.Value);
    }

    [Fact]
    public void An_unconfigured_installation_claims_nothing()
    {
        Assert.Equal("[]", Json(Controller(string.Empty)));
        Assert.Equal("[]", Json(Controller(string.Empty, "AA:BB")));
        Assert.Equal("[]", Json(Controller("com.alcifra.mobile")));
        Assert.Equal("[]", Json(Controller("com.alcifra.mobile", "  ")));
    }

    [Fact]
    public void A_configured_installation_publishes_the_android_statement()
    {
        var json = Json(Controller("com.alcifra.mobile", " AA:BB ", "CC:DD", "AA:BB"));

        using var document = JsonDocument.Parse(json);
        var statement = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(["delegate_permission/common.handle_all_urls"], statement.GetProperty("relation").EnumerateArray().Select(e => e.GetString()!).ToArray());
        var target = statement.GetProperty("target");
        Assert.Equal("android_app", target.GetProperty("namespace").GetString());
        Assert.Equal("com.alcifra.mobile", target.GetProperty("package_name").GetString());
        Assert.Equal(["AA:BB", "CC:DD"], target.GetProperty("sha256_cert_fingerprints").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public void The_response_is_cacheable_and_head_answers_without_a_body()
    {
        var get = Controller("com.alcifra.mobile", "AA:BB");
        Assert.IsType<JsonResult>(get.Get());
        Assert.Equal("public, max-age=3600", get.Response.Headers.CacheControl.ToString());

        var head = Controller("com.alcifra.mobile", "AA:BB");
        Assert.IsType<NoContentResult>(head.Head());
        Assert.Equal("public, max-age=3600", head.Response.Headers.CacheControl.ToString());
    }
}
