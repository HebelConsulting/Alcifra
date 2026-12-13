using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.LoadTest;

/// <summary>
/// Ensures the benchmark's DEDICATED ACCOUNT POOL exists before a remote run (owner decision 2026-12-10).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why distinct accounts.</b> One shared account puts every simulated client into ONE refresh-token family:
/// the first client to refresh rotates the token, and a sibling presenting the original after the 30-second reuse
/// leeway revokes the family for all of them (ADR 0895's server-side revocation). The 2026-12-10 night measured
/// exactly that cascade — hundreds of native actions failing with "the session ended and could not be renewed",
/// across 20 of 30 and 42 of 60 users — which is a harness artefact, not the server under load.
/// </para>
/// <para>
/// <b>Everything is followed by rel, as `alcifra user create` and `alcifra acl grant` do</b> (ADR 0543/0871): the
/// root's <c>users</c> rel lists and creates accounts, and each account is granted through the repository's
/// <c>acl-entries</c> → <c>grantable-principals</c> rows — the same shared client the simulated users run on.
/// A failure here stops the run BEFORE the measurements: a population of refused logins would be reported as the
/// server degrading, which is the wrong finding stated confidently.
/// </para>
/// </remarks>
public static class BenchAccounts
{
    /// <summary>Signs in as the admin, then creates whatever of the template's accounts is missing and grants each.</summary>
    public static async Task EnsureAsync(
        string baseUrl, string adminEmail, string adminPassword, string template, int count, Action<string> say)
    {
        var session = await SignIn.NativeAsync(
            baseUrl, Alcifra.Presentation.WireNames.DesktopClientId, SignIn.DesktopRedirectUri, adminEmail, adminPassword);
        var store = new InMemoryTokenSessionStore();
        // The desktop registration this seeding session signs in with (#2789) — its own renewal path needs it too.
        store.Set(baseUrl, new TokenSession(session.AccessToken, session.RefreshToken, session.ExpiresAt,
            Alcifra.Presentation.WireNames.DesktopClientId));
        var core = ApiCore.Bound(baseUrl, store)
            ?? throw new InvalidOperationException("The store held no session straight after sign-in.");

        // 1. The accounts: GET lists (paged), POST creates — `alcifra user create`'s own rels and payload.
        var usersHref = await core.RootHrefAsync("users");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (string? page = usersHref; page is not null;)
        {
            var listing = await core.Http.GetFromJsonAsync<JsonElement>(page);
            foreach (var user in listing.GetProperty("users").EnumerateArray())
            {
                if (user.TryGetProperty("email", out var address) && address.GetString() is { } mail)
                {
                    existing.Add(mail);
                }
            }

            page = ApiCore.ParseLinks(listing)?.Href("next");
        }

        var created = 0;
        for (var n = 0; n < count; n++)
        {
            var account = template.Replace("{n}", n.ToString("D2"), StringComparison.Ordinal);
            if (existing.Contains(account))
            {
                continue;
            }

            using var response = await core.Http.PostAsJsonAsync(
                usersHref, new { email = account, displayName = NameOf(n), password = adminPassword });
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Creating {account} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }

            created++;
        }

        // 2. The rights: each account granted on the benchmark repository the run itself visits, full rights so the
        // steady actions measure the endpoints rather than an ACL refusal.
        var documents = new DocumentsClient(core, () => throw new InvalidOperationException("the bench seeding uses no reminders"));
        var repositories = await documents.GetRepositoriesAsync();
        var repository = repositories.FirstOrDefault(r => r.Name == "Demo Repository") ?? repositories.FirstOrDefault()
            ?? throw new InvalidOperationException("The admin sees no repository to grant the bench accounts on.");
        // The ACL lives on the DOCUMENT resource, not on the repository VIEW. The listing carries both links, and
        // `self` (the view) advertises only self/documents/recycle-bin — no `acl-entries`, even for the tenant admin.
        // The 2026-12-11 night measured exactly that: the code read the view, took the rel's absence for "no rights",
        // and stopped the run as if the accounts were missing. `document` is the surface `alcifra acl grant` navigates.
        var documentSelf = repository.Href("document") ?? repository.Href("self")
            ?? throw new InvalidOperationException(
                $"The repository '{repository.Name}' advertised neither a 'document' nor a 'self' link to read its access list from.");
        var acl = await documents.GetAclAsync(documentSelf);

        var granted = 0;
        for (var n = 0; n < count; n++)
        {
            var name = NameOf(n);
            var row = acl.Principals.FirstOrDefault(p =>
                    p.Type == "users" && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"The repository's access list offers no user '{name}' — was the account created? "
                    + $"(repository='{repository.Name}', forbidden={acl.Forbidden}, entries={acl.Entries.Count}, "
                    + $"principals={acl.Principals.Count}, admin='{adminEmail}')");
            if (acl.Entries.Any(entry => entry.PrincipalId == row.Id && entry.Rights == AclRoles.Manager))
            {
                continue;
            }

            await documents.SetAclEntryAsync(row, AclRoles.Manager);
            granted++;
        }

        say($"Bench accounts: {count} checked, {created} created, {granted} grant(s) written on '{repository.Name}'.");
    }

    /// <summary>The display name a bench account carries — what the ACL picker lists and matches on.</summary>
    private static string NameOf(int index) => $"Load test {index:D2}";
}
