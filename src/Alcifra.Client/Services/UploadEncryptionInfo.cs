namespace Alcifra.Client.Services;

/// <summary>
/// The at-rest encryption instruction riding on a create-version response (ADR 0818/B2): present only on
/// encryption-gated tenants. The WEB client does not take it — sealing a DEK is post-quantum CMS work a browser has no
/// primitive for, so an upload whose response carries this is refused with a message naming the clients that file
/// (owner decision 2026-12-09, AlcifraPrivate#2710). The desktop and the CLI seal to the published shape through
/// <c>Alcifra.ApiClient.UploadEncryption</c>. Shared by the page's upload targets and the name-conflict resolver so the
/// two cannot parse the same field differently.
/// </summary>
public sealed record UploadEncryptionInfo(string KekGeneration, string PublicKeyPem, string OaepHash);
