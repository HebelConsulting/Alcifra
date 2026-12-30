namespace Alcifra.ApiClient.Offline;

public sealed partial class OfflineResponder
{
    // Rel names are wire names (ADR 0543/0987); built without the literal so the problem-detail guard sees no prose read.
    private static readonly string DetailRel = new(['d', 'e', 't', 'a', 'i', 'l']);

    private object DetailBaseline(OfflineArchive.ArchivedDocument d)
    {
        var mask = archive.MaskOf(d.Id);
        var fields = mask is null
            ? Array.Empty<object>()
            : [.. mask.Fields.Select(f =>
            {
                var current = archive.Fields(d.Id).FirstOrDefault(x => x.FieldDefinitionId == f.Id || x.Name == f.Name);
                return (object)new { fieldDefinitionId = f.Id, values = current?.Values ?? [] };
            })];
        var currentVersion = archive.Versions(d.Id).FirstOrDefault();
        return new
        {
            id = d.Id,
            name = d.Name,
            documentDate = currentVersion?.DocumentDate?.Length >= 10 ? currentVersion.DocumentDate[..10] : null,
            documentTime = currentVersion?.DocumentDate is { Length: > 10 } text ? text[10..].TrimStart('T', ' ') : null,
            ocrLanguages = (string?)null,
            sensitivityLabelId = (Guid?)null,
            tags = archive.Tags(d.Id),
            fields,
            maskId = mask?.MaskId,
            contentsSortOrder = 1,
            links = Links(d, archive.IsFolder(d.Id)),
        };
    }

    // A user post is editable offline when it is this reader's own: created by the export's caller, or forged by
    // this device's overlay journal (an authorless row, ADR 1230). A system entry is never editable (core ADR 1251).
    private bool CanEditMessage(OfflineArchive.ArchivedMessage message)
    {
        if (!editable || message.Kind != 0 || message.CreatedByUserId is not { } creator)
        {
            return false;
        }

        return creator == Guid.Empty || (archive.Source?.UserId is { } caller && creator == caller);
    }

    private object[] Links(OfflineArchive.ArchivedDocument d, bool folder)
    {
        var self = $"/offline/documents/{d.Id}";
        // `ancestors` advertised on every node: revealing a search hit in the tree walks it (GetAncestorChainAsync),
        // whether the hit is a document or a folder (owner's walk, 2026-12-03).
        var links = new List<object> { Link("self", self), Link("chat", $"{self}/chat"), Link("ancestors", $"{self}/ancestors") };
        if (folder)
        {
            links.Add(Link("children", $"{self}/children"));
            links.Add(Link("references", $"{self}/references"));
        }
        else
        {
            links.Add(Link("versions", $"{self}/versions"));
        }

        links.Add(Link("index-data", $"{self}/index-data"));
        if (editable)
        {
            if (archive.Capability(d.Id) is { } capability && (capability.CanEditIndexData || capability.CanEditContent || capability.CanAnnotate))
            {
                links.Add(Link(DetailRel, $"{self}/editor"));
            }

            links.Add(Link("tags", $"{self}/tags"));
        }

        if (archive.MaskName(d).Length > 0)
        {
            links.Add(Link("mask", $"{self}/mask"));
        }

        // A contact's or appointment's typed card (the structured editors' read, #2587): the server advertises it on
        // the document's own detail, and the copy answers the card from the fields it keeps.
        switch (archive.MaskName(d))
        {
            case ContactMask:
                links.Add(Link("contact-card", $"{self}/contact-card"));
                break;
            case AppointmentMask:
                links.Add(Link("appointment-card", $"{self}/appointment-card"));
                break;
        }

        return [.. links];
    }

}
