namespace Alcifra.UnitTests;

// EVERY copy of db-init.sql must be byte-identical to scripts/, and the chart must wire the runtime static
// role end to end (#1249, ADR 0721).
//
// WHAT WENT WRONG, AND WHY NOTHING FAILED. A Helm chart cannot read outside itself, so charts/…/files/ carries
// a copy of the bootstrap SQL. Nothing compared them. ADR 0721 added the static `alcifra_runtime` login to
// scripts/db-init.sql — the role whose PASSWORD OpenBao rotates under a fixed username — and the chart copy
// never got it. Measured: 6 mentions on one side, 0 on the other, and the files had drifted in BOTH directions.
//
// The omission was not alone, and that is what made it invisible: db-init did not create the role,
// allowed_roles did not permit it, the policy did not grant reading it, and the deployment did not set
// OpenBao__DatabaseRuntimeStaticRole. Four gaps that AGREED with each other, so nothing errored — the app
// simply took the dynamic credential instead, which is the model 0721 exists to replace. Verified on a real
// chart install: the running database had alcifra, alcifra_app and alcifra_vault, and no
// alcifra_runtime.
//
// So this guards the whole chain rather than the file. A test that only compared the two SQL files would have
// passed the moment somebody copied one over the other, while the policy and the env stayed missing and the app
// carried on using a credential that dies at 24h.
//
// AND THERE WERE THREE COPIES, NOT TWO — which this guard missed for the same reason it was written. The KIOSK
// carries its own (tools/kiosk/config/db-init.sql), and while the chart was being fixed it sat at 115 lines
// with ZERO mentions of alcifra_runtime. A guard that names its subjects one by one only ever watches the
// ones somebody thought of, so the list is now DERIVED: every db-init.sql in the repository is compared, and a
// fourth copy appearing anywhere is picked up without anybody remembering to add it.
//
// The kiosk drift was also the more dangerous direction. The HOST had the correct file — somebody fixed the
// running demo by hand — so the repository was no longer the source of truth, and a kiosk rebuilt from
// tools/kiosk/ would have provisioned the pre-0721 role model whose credential dies at 24h. That is issue #668
// (the kiosk's config drifts silently) recurring on the very file its item 4 already named.
public class DbInitCopyLockstepTests
{
    [Fact]
    public void Every_copy_of_db_init_is_byte_identical()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var source = Path.Combine(root, "scripts", "db-init.sql");
        var canonical = File.ReadAllText(source);

        // FOUND, not listed. Naming the copies is what let the kiosk's sit unwatched while the chart's was
        // being fixed; a search finds the one nobody remembered, and finds the next one for free.
        // Tracked files only: what ships, not what one machine happens to keep beside it (#2024).
        var copies = TrackedFiles.Under(root)
            .Where(f => Path.GetFileName(f) == "db-init.sql")
            .Select(f => Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar)))
            .Where(f => File.Exists(f) && !string.Equals(f, source, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        // Both known copies must still be among them: a rename or a move would otherwise leave this passing
        // while watching nothing, which is the failure mode the whole file is about.
        //
        // The KIOSK copy is required only in the private repository, and that is not a softening: `tools/` is
        // withheld from the public mirror (ADR 0484), so there the file is absent BY DESIGN — demanding it
        // turned the mirror's fast tier red for a day on a checkout where nothing had drifted. The comparison
        // itself still runs there over whatever copies the mirror DOES publish, which is the chart's, so the
        // published pair stays watched rather than the whole guard standing down. Asked of the ORIGIN, never of
        // the file's existence: the latter would also excuse a copy that somebody moved or deleted here.
        var required = PrivateRepositoryGate.IsPrivateRepository(root)
            ? new[]
            {
                Path.Combine("charts", "alcifra", "files", "db-init.sql"),
                Path.Combine("tools", "kiosk", "config", "db-init.sql"),
                Path.Combine("tools", "vendor", "config", "db-init.sql"),
            }
            : [Path.Combine("charts", "alcifra", "files", "db-init.sql")];

        foreach (var name in required)
        {
            Assert.True(copies.Any(c => c.EndsWith(name, StringComparison.Ordinal)),
                $"{name.Replace(Path.DirectorySeparatorChar, '/')} is gone. If it MOVED, this guard is now "
                + "watching one fewer bootstrap script than the repository ships — which is exactly how the "
                + "chart lost a role for a year (#1249) and how the kiosk's copy went stale (#668).");
        }

        var diverged = copies
            .Where(c => File.ReadAllText(c) != canonical)
            .Select(c => "  " + Path.GetRelativePath(root, c).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();

        Assert.True(diverged.Count == 0,
            "These copies of db-init.sql have diverged from scripts/db-init.sql:\n"
            + string.Join("\n", diverged)
            + "\n\nCopy the canonical file over them; do not edit them separately. Bootstrap scripts that "
            + "differ mean compose, Kubernetes and the kiosk provision DIFFERENT databases, and only one of "
            + "them is exercised by the test suite — which is how the chart lost an entire role for a year "
            + "(#1249), and how the kiosk's copy came to be missing alcifra_runtime while the running "
            + "host had it (#668).");
    }

    // The four places the runtime static role has to appear. Named individually rather than counted, because a
    // total would let one come back while another went missing — and it is precisely their AGREEING that made
    // the original omission silent.
    [Theory]
    [InlineData("charts/alcifra/files/db-init.sql", "alcifra_runtime",
        "db-init must CREATE the role; OpenBao can only rotate the password of a role that exists")]
    [InlineData("charts/alcifra/files/openbao-entrypoint.sh", "allowed_roles=alcifra,alcifra-owner,alcifra-runtime",
        "the database engine's allowlist must name it, or the engine refuses the static role — silently, as far as the app is concerned")]
    [InlineData("charts/alcifra/files/openbao-entrypoint.sh", "database/static-roles/alcifra-runtime",
        "the static role itself must be registered, with a rotation statement")]
    [InlineData("charts/alcifra/files/openbao-entrypoint.sh", "database/static-creds/alcifra-runtime",
        "the AppRole policy must grant reading it; CLAUDE.md flags this omission as failing silently into the old path")]
    [InlineData("charts/alcifra/templates/_helpers.tpl", "OpenBao__DatabaseRuntimeStaticRole",
        "Program.cs gates the static-password provider on this, so while it is unset the app uses the DYNAMIC credential")]
    public void The_chart_wires_the_runtime_static_role(string relativePath, string needle, string why)
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"{relativePath} has moved, so this guard stopped watching it.");

        Assert.Contains(needle, File.ReadAllText(path), StringComparison.Ordinal);

        // The message belongs to the failure, not to a passing run — restated here so a future reader who hits
        // this sees WHY the line matters rather than just that a string vanished.
        Assert.True(File.ReadAllText(path).Contains(needle, StringComparison.Ordinal),
            $"{relativePath} no longer contains '{needle}'.\n\n{why}.\n\n"
            + "All four of these must be present together: they agreed with each other when all four were "
            + "absent, which is exactly why a chart install ran the wrong credential model for a year without "
            + "a single error (#1249).");
    }

    // THE KIOSK WAS THE FIFTH PLACE (#1868). The theory above names the chart's files, so it never looked at
    // tools/kiosk/docker-compose.yml — whose openbao-init granted only database/creds/alcifra and whose api
    // env never set OpenBao__DatabaseRuntimeStaticRole. Its db-init (guarded above) created alcifra_runtime,
    // and nothing used it: the public demo ran one DYNAMIC user per instance start for as long as anyone looked.
    // So the chain is checked on every provisioner and every deployment the repository has, FOUND rather than
    // listed: a file that configures OpenBao's database engine must allow, register and grant the runtime static
    // role; a file that hands the app a connection template must also name the role.
    [Fact]
    public void Every_OpenBao_provisioner_wires_the_runtime_static_role()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var provisioners = DeploymentFiles(root)
            .Where(f => File.ReadAllText(f).Contains("bao write database/config/alcifra", StringComparison.Ordinal))
            .ToList();
        Assert.Contains(provisioners, f => f.EndsWith(Path.Combine("charts", "alcifra", "files", "openbao-entrypoint.sh"), StringComparison.Ordinal));
        if (PrivateRepositoryGate.IsPrivateRepository(root))
        {
            Assert.Contains(provisioners, f => f.EndsWith(Path.Combine("tools", "kiosk", "docker-compose.yml"), StringComparison.Ordinal));
        }

        var missing = new List<string>();
        foreach (var file in provisioners)
        {
            var text = File.ReadAllText(file);
            var name = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var allowed = text.Split('\n').FirstOrDefault(l => l.Contains("allowed_roles=", StringComparison.Ordinal));
            if (allowed is null || !allowed.Contains("alcifra-runtime", StringComparison.Ordinal))
            {
                missing.Add($"  {name}: allowed_roles does not name alcifra-runtime");
            }

            if (!text.Contains("database/static-roles/alcifra-runtime", StringComparison.Ordinal))
            {
                missing.Add($"  {name}: no database/static-roles/alcifra-runtime");
            }

            if (!text.Contains("database/static-creds/alcifra-runtime", StringComparison.Ordinal))
            {
                missing.Add($"  {name}: the policy grants no database/static-creds/alcifra-runtime");
            }
        }

        foreach (var file in DeploymentFiles(root)
            .Where(f => File.ReadAllText(f).Contains("OpenBao__DatabaseConnectionTemplate", StringComparison.Ordinal)))
        {
            if (!File.ReadAllText(file).Contains("OpenBao__DatabaseRuntimeStaticRole", StringComparison.Ordinal))
            {
                missing.Add($"  {Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/')}: "
                    + "sets OpenBao__DatabaseConnectionTemplate but not OpenBao__DatabaseRuntimeStaticRole");
            }
        }

        Assert.True(missing.Count == 0,
            "The runtime static role is not wired end to end:\n" + string.Join("\n", missing)
            + "\n\nEach gap fails SILENTLY into a dynamic credential (a new user name per lease, which a live pool "
            + "cannot swap; CLAUDE.md, ADR 0721). The kiosk ran that way unnoticed until #1868.");
    }

    // The OpenIddict signing/encryption certificates are issued ONCE, never on every provision (#2574). The
    // dev compose stack re-provisions its persistent OpenBao; issuing fresh keys on a re-run invalidated every
    // live token and gave the two api instances different signing/encryption keys, so tokens alternated 401
    // (ID2004) across the proxy and the device grant answered invalid_grant. Every provisioner must therefore
    // test for the secret before issuing it, as the chart and the vendor script already do.
    [Fact]
    public void Every_OpenBao_provisioner_issues_the_OpenIddict_certificates_once()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var provisioners = DeploymentFiles(root)
            .Where(f => File.ReadAllText(f).Contains("pki/issue/openiddict common_name=alcifra-signing", StringComparison.Ordinal))
            .ToList();
        Assert.Contains(provisioners, f => f.EndsWith(Path.Combine("charts", "alcifra", "files", "openbao-entrypoint.sh"), StringComparison.Ordinal));
        if (PrivateRepositoryGate.IsPrivateRepository(root))
        {
            Assert.Contains(provisioners, f => f.EndsWith(Path.Combine("tools", "kiosk", "docker-compose.yml"), StringComparison.Ordinal));
        }

        var missing = provisioners
            .Where(f => !File.ReadAllText(f).Contains("if ! bao kv get secret/alcifra/openiddict", StringComparison.Ordinal))
            .Select(f => "  " + Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();

        Assert.True(missing.Count == 0,
            "OpenIddict certificates are re-issued on every provision in:\n" + string.Join("\n", missing)
            + "\n\nRe-issuing invalidates every live token and leaves two instances with different keys (#2574). "
            + "Guard issuance with `if ! bao kv get secret/alcifra/openiddict >/dev/null 2>&1; then ... fi`.");
    }

    // Deployment configuration only: tracked compose files, shell provisioners and Helm templates, outside docs and
    // tests (which quote these strings to explain them). Tracked, because a gitignored backup of an old compose file
    // failed this on one machine only (#2024).
    private static IEnumerable<string> DeploymentFiles(string root) =>
        TrackedFiles.Under(root)
            .Where(f => f.EndsWith(".yml", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal)
                || f.EndsWith(".sh", StringComparison.Ordinal) || f.EndsWith(".tpl", StringComparison.Ordinal))
            .Where(f => !f.StartsWith("docs/", StringComparison.Ordinal) && !f.StartsWith("tests/", StringComparison.Ordinal))
            .Select(f => Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar)))
            .Where(File.Exists);   // tracked but deleted in the working tree, mid-change
}
