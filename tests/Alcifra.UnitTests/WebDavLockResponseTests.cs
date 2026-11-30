using System.Xml.Linq;
using Alcifra.Api.WebDav;

namespace Alcifra.UnitTests;

// #2510 as a rule, not a one-off fix: every value the LOCK response carries goes through WebDavXml's escaper. The
// token is server-generated today; this test is what keeps the response correct if that ever stops being true.
public class WebDavLockResponseTests
{
    private static readonly XNamespace Dav = "DAV:";

    [Fact]
    public void The_lock_body_escapes_the_owner_and_the_token()
    {
        const string owner = "a&b <owner> \"quoted\"";
        const string token = "opaquelocktoken:x<y&z\"w";
        var xml = WebDavXml.LockResponse(owner, token, 600);

        var document = XDocument.Parse(xml);   // well-formed, not merely escaped-looking
        Assert.Equal(owner, document.Descendants(Dav + "owner").Single().Value);
        Assert.Equal(token, document.Descendants(Dav + "locktoken").Descendants(Dav + "href").Single().Value);
        Assert.Contains("<D:timeout>Second-600</D:timeout>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<owner>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<y&z", xml, StringComparison.Ordinal);
    }
}
