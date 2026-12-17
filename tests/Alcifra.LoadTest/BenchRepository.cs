using Alcifra.ApiClient;

namespace Alcifra.LoadTest;

/// <summary>
/// The repository every benchmark action works in: the dedicated Benchmark tenant's own repository (ADR 1202).
/// </summary>
/// <remarks>
/// The nightly loads the dedicated Benchmark tenant, whose first repository is "Benchmark Repository". A manual
/// run against the old Demo tenant still finds "Demo Repository"; a self-hosted calibration run finds its seed's
/// first repository. Picking by name first keeps a tenant that carries an extra repository from choosing it by
/// accident (which repository is measured must not depend on listing order).
/// </remarks>
public static class BenchRepository
{
    public const string PreferredName = "Benchmark Repository";
    public const string DemoName = "Demo Repository";

    public static Node Pick(IReadOnlyList<Node> repositories) =>
        repositories.FirstOrDefault(r => string.Equals(r.Name, PreferredName, StringComparison.Ordinal))
        ?? repositories.FirstOrDefault(r => string.Equals(r.Name, DemoName, StringComparison.Ordinal))
        ?? repositories.FirstOrDefault()
        ?? throw new InvalidOperationException("the repositories listing returned no repository this user can see");
}
