using System.Security.Cryptography;
using Alcifra.ModuleAbi;

namespace Alcifra.EndToEndTests;

// Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): the tenant's composite-only switch is carried by the
// certificate settings resource and round-trips through the same PUT with If-Match every other certificate setting uses.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Certificate_settings_carry_software_composite_only_off_by_default_and_round_trip_it()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var href = Links(await TestJson.Get(rig.Admin, "/api"))["certificateSettings"];
            var before = await TestJson.Get(rig.Admin, href);
            Assert.False(before.GetProperty("softwareCompositeOnly").GetBoolean());

            using var read = await rig.Admin.GetAsync(href);
            await TestJson.Read(read);
            using var write = await PutWithTagAsync(rig.Admin, href, new
            {
                selfServiceEnabled = true,
                parentFolderId = rig.RepoId,
                unattestedAllowed = false,
                softwareCompositeOnly = true,
            }, read.Headers.ETag!.Tag);
            var updated = await TestJson.Read(write);
            Assert.True(updated.GetProperty("softwareCompositeOnly").GetBoolean());

            var reread = await TestJson.Get(rig.Admin, href);
            Assert.True(reread.GetProperty("softwareCompositeOnly").GetBoolean());

            // An older client that omits the field leaves the stored value standing.
            using var readAgain = await rig.Admin.GetAsync(href);
            await TestJson.Read(readAgain);
            using var legacyWrite = await PutWithTagAsync(rig.Admin, href, new
            {
                selfServiceEnabled = true,
                parentFolderId = rig.RepoId,
                unattestedAllowed = false,
            }, readAgain.Headers.ETag!.Tag);
            var afterLegacy = await TestJson.Read(legacyWrite);
            Assert.True(afterLegacy.GetProperty("softwareCompositeOnly").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
            Environment.SetEnvironmentVariable(LicensesVariable, null);
        }
    }
}
