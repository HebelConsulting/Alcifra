using Alcifra.Domain.Masks;

namespace Alcifra.Api.Documents;

/// <summary>
/// Which index fields can carry a provenance badge (#2880): the tooltip says "a new version refreshes/overwrites
/// this", so the badge is offered only on fields a content refresher actually reads from the bytes and a person can
/// still edit — the e-invoice extractor and the e-mail/calendar/contact classifiers. Read-only classifier fields
/// (Contact UID, Event UID, Start, End) cannot disagree and carry none; ordinary, seeded and module masks have no
/// content refresh and carry none either.
/// </summary>
internal static class IndexOriginPolicy
{
    private static readonly IReadOnlyDictionary<Guid, IReadOnlySet<string>> RefreshedFields = Build();

    /// <summary>Whether a field of a document wearing <paramref name="maskId"/> should show/store its origin.</summary>
    public static bool Tracks(Guid? maskId, string fieldName)
    {
        if (maskId is not { } id
            || !RefreshedFields.TryGetValue(id, out var fields)
            || !fields.Contains(fieldName))
        {
            return false;
        }

        return !(WellKnownMaskIds.ClassifierOwnedFields.TryGetValue(id, out var readOnly) && readOnly.Contains(fieldName));
    }

    private static IReadOnlyDictionary<Guid, IReadOnlySet<string>> Build()
    {
        var map = new Dictionary<Guid, IReadOnlySet<string>>
        {
            [WellKnownMaskIds.EInvoice] = InvoiceClassifier.OwnedFields,
            [WellKnownMaskIds.EMail] = EmailClassifier.OwnedFields,
        };
        foreach (var (maskId, fields) in CalendarContactClassifier.OwnedFieldsByMask)
        {
            map[maskId] = fields;
        }

        return map;
    }
}
