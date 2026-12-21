using Alcifra.Api.Audience;
using Alcifra.Api.Hypermedia;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// The recipient certificates an offline client seals a new or merged sealed-content version to (ADR 1230 slice 7):
/// the effective audience of an existing sealed document, or the audience a proposed new sealed document will have.
/// Public certificates only — never content or keys.
/// </summary>
public sealed class OfflineSealAudienceResource : HypermediaResource
{
    /// <summary>The existing declaring document, or null for a proposed new sealed document.</summary>
    public Guid? DocumentId { get; set; }

    /// <summary><c>sealed-document</c>, <c>password-store</c>, <c>cicd-store</c>, <c>proposed-sealed-document</c> or <c>proposed-sealed-module-document</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public bool IsPersonal { get; set; }

    /// <summary>The effective audience with the public certificates its content is sealed to.</summary>
    public List<ContentAudienceRecipient> Recipients { get; set; } = [];
}
