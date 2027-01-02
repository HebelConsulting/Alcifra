using Alcifra.ApiClient;
using Alcifra.Cli.Commands;

namespace Alcifra.UnitTests;

/// <summary>
/// The CLI export's settings validation and the shared query spelling (#3155): both clients and the CLI send
/// the same parameter names, and a filter the shared parser refuses stops the command before a request.
/// </summary>
public sealed class DocumentExportCommandTests
{
    [Fact]
    public void Export_needs_a_document_unless_all_repositories_is_chosen()
    {
        var settings = new DocumentExportSettings { Out = "out.zip" };

        var result = settings.Validate();

        Assert.False(result.Successful);
        Assert.Contains("--all-repositories", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_filter_is_refused_by_the_shared_parser()
    {
        var settings = new DocumentExportSettings
        {
            Out = "out.zip",
            AllRepositories = true,
            Filter = "filingDate >= nope",
        };

        var result = settings.Validate();

        Assert.False(result.Successful);
        Assert.Contains("--filter", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_query_spells_versions_filter_anchors_and_permissions_once()
    {
        var anchor = Guid.NewGuid();
        var query = RepositoryExportQuery.Build(
            activeOnly: true,
            filter: "mask = Invoice",
            anchors: [anchor, anchor],
            includePermissions: true);

        Assert.Equal($"versions=active&filter=mask%20%3D%20Invoice&anchor={anchor:D}&includePermissions=true", query);
    }

    [Fact]
    public void The_default_query_is_all_versions_and_no_optional_parameters()
    {
        Assert.Equal("versions=all", RepositoryExportQuery.Build(activeOnly: false, filter: null));
    }
}
