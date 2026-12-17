using System.Reflection;
using Alcifra.Api.Documents;
using Masks = Alcifra.Domain.Masks.WellKnownMaskIds;

namespace Alcifra.UnitTests;

// Origin badges say "a new version refreshes/overwrites this" (#2880): only editable fields a content refresher
// actually owns may carry one. E-invoice fields keep their badge; e-mail/calendar fields do too; read-only
// classifier fields and every ordinary/seeded/module mask stay badge-free.
public class IndexOriginPolicyTests
{
    [Fact]
    public void Every_e_invoice_field_is_tracked()
    {
        var fields = typeof(Masks.InvoiceFields)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(fields);
        Assert.All(fields, field => Assert.True(IndexOriginPolicy.Tracks(Masks.EInvoice, field), field));
        Assert.False(IndexOriginPolicy.Tracks(Masks.EInvoice, "Not an invoice field"));
    }

    [Fact]
    public void Content_refreshed_editable_fields_are_tracked_while_read_only_ones_are_not()
    {
        Assert.True(IndexOriginPolicy.Tracks(Masks.EMail, "From"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.EMail, "Subject"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.EMail, "Date"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.EMail, "Conversation ID")); // not refreshed by the e-mail classifier

        Assert.False(IndexOriginPolicy.Tracks(Masks.Contact, "Contact UID"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Contact, "Full name"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Contact, "Email"));

        Assert.False(IndexOriginPolicy.Tracks(Masks.Appointment, "Event UID"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.Appointment, "Start"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.Appointment, "End"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Appointment, "Location"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Appointment, "Repeats"));

        Assert.False(IndexOriginPolicy.Tracks(Masks.Booking, "Start"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Booking, "Purpose"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.Block, "Reason"));
        Assert.True(IndexOriginPolicy.Tracks(Masks.AvailabilityWindow, "Note"));
    }

    [Fact]
    public void Ordinary_seeded_and_module_masks_carry_no_origin()
    {
        Assert.False(IndexOriginPolicy.Tracks(Masks.BasicEntry, "Keywords"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.Note, "Note UUID"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.PasswordEntry, "Site"));
        Assert.False(IndexOriginPolicy.Tracks(Masks.CiCdSecret, "Targets"));
        Assert.False(IndexOriginPolicy.Tracks(Guid.NewGuid(), "Description"));
        Assert.False(IndexOriginPolicy.Tracks(Guid.Parse("7A5A6E00-0000-0000-0000-000000000001"), "DATEV advisor number"));
        Assert.False(IndexOriginPolicy.Tracks(null, Masks.InvoiceFields.Seller));
    }
}
