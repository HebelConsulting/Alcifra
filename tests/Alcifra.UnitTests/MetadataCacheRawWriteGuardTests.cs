using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// ADR 1273: metadata invalidation rides the SaveChanges ChangeTracker. A raw ExecuteUpdate/ExecuteDelete on a
// cached metadata table (Mask, MaskVersion, FieldDefinition, containment edges, Group, GroupMembership, User,
// ServiceAccount, Tenant) never reaches the ChangeTracker and would leave every instance serving stale
// metadata until its TTL. This guard names the site when one appears.
public partial class MetadataCacheRawWriteGuardTests
{
    // The raw Tenant statements that are safe: none touches a column TenantFacts caches (Status,
    // EnforceClearance, AllowExternalLinks). Any other file — or a cached column added there — fails below.
    private static readonly Dictionary<string, string> AllowedTenantSites = new(StringComparer.Ordinal)
    {
        ["src/Alcifra.Infrastructure/Storage/StorageQuotaService.cs"] = "StorageUsedBytes only",
        ["src/Alcifra.Api/Certificates/CertificateEnrolment.cs"] = "StandardRepositoryId row lock only",
        ["src/Alcifra.Api/Manuals/ManualFiler.cs"] = "StandardRepositoryId row lock only",
        ["src/Alcifra.Api/Manuals/InstallationTree.cs"] = "StandardRepositoryId row lock only",
    };

    // A fluent chain that STARTS at a context's cached set and reaches ExecuteUpdate/Delete without a semicolon
    // in between — a mention of a cached set inside another statement's subquery is not a write to that set.
    [GeneratedRegex(
        @"(?:await|return|=)\s+(?:[A-Za-z_][\w]*\.)?(?<set>Masks|MaskVersions|FieldDefinitions|FieldDefinitionAcceptedMasks|MaskAllowedParents|MaskAdmittedChildren|Groups|GroupMemberships|Users|ServiceAccounts|Tenants)\b[^;]{0,600}?\.Execute(?:Update|Delete)(?:Async)?\b")]
    private static partial Regex RawWrite();

    [Fact]
    public void No_raw_bulk_write_touches_a_cached_metadata_table()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            var code = StripComments(File.ReadAllText(file));
            foreach (Match match in RawWrite().Matches(code))
            {
                var set = match.Groups["set"].Value;
                if (set == "Tenants" && AllowedTenantSites.ContainsKey(relative))
                {
                    continue;
                }

                offenders.Add($"{relative}: raw write on .{set} ({AllowedTenantSites.GetValueOrDefault(relative, "not allowlisted")})");
            }
        }

        Assert.True(offenders.Count == 0,
            "A raw ExecuteUpdate/ExecuteDelete bypasses SaveChanges and the metadata-cache invalidation (ADR 1273):\n"
            + string.Join("\n", offenders.Distinct()));
    }

    private static string StripComments(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
            {
                lines[i] = string.Empty;
            }
        }

        return string.Join('\n', lines);
    }
}
