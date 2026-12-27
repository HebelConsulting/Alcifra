using System.Diagnostics;
using System.Text;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.UiEndToEndTests;

// ADR 1269 §2: the desktop's locally installed office suite — discovery (standard locations then PATH, version read
// once), headless conversion in a private run directory with an isolated profile, and a missing, refusing,
// hanging or garbage-writing suite answered as a fallback rather than an exception. The fake suite is a POSIX
// shell script, so the process-level tests are skipped on Windows.
public sealed class LocalOfficeSuiteTests
{
    private static string WriteSuite(string directory, string body)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "soffice");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    // The script body every conversion test shares: "--version" prints a suite-style version, anything else
    // logs its arguments and writes the outdir's content.pdf with $1's payload (empty = write nothing).
    private static string ConversionScript(string logPath, string pdfPayload)
    {
        var payload = pdfPayload.Length == 0
            ? ":"
            : $"printf '%s' '{pdfPayload}' > \"$outdir/content.pdf\"";
        return $$"""
            if [ "$1" = "--version" ]; then echo "Suite 24.8.4.2 420(Build:2)"; exit 0; fi
            for a in "$@"; do echo "ARG:$a" >> "{{logPath}}"; done
            outdir=""
            prev=""
            for a in "$@"; do
              if [ "$prev" = "--outdir" ]; then outdir="$a"; fi
              prev="$a"
            done
            {{payload}}
            exit 0
            """;
    }

    [Fact]
    public void Discovery_reads_the_version_and_prefers_a_standard_candidate_over_path()
    {
        var root = Directory.CreateTempSubdirectory("office-discovery-").FullName;
        try
        {
            var onPath = WriteSuite(Path.Combine(root, "path-dir"), "if [ \"$1\" = \"--version\" ]; then echo 'Suite 24.8.4.2'; exit 0; fi");
            var candidate = WriteSuite(Path.Combine(root, "candidate-dir"), "if [ \"$1\" = \"--version\" ]; then echo 'Suite 7.6.7.2'; exit 0; fi");

            var fromPath = LocalOfficeSuite.Find(Path.GetDirectoryName(onPath)!, []);
            Assert.NotNull(fromPath);
            Assert.Equal(onPath, fromPath!.ExecutablePath);
            Assert.Equal("24.8.4.2", fromPath.Version);

            var fromCandidate = LocalOfficeSuite.Find(Path.GetDirectoryName(onPath)!, [candidate]);
            Assert.NotNull(fromCandidate);
            Assert.Equal(candidate, fromCandidate!.ExecutablePath);
            Assert.Equal("7.6.7.2", fromCandidate.Version);

            Assert.Null(LocalOfficeSuite.Find(Path.Combine(root, "absent"), [Path.Combine(root, "missing", "soffice")]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Conversion_runs_headless_with_a_private_profile_returns_the_pdf_and_cleans_up()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("office-convert-").FullName;
        try
        {
            var log = Path.Combine(root, "argv.log");
            var executable = WriteSuite(Path.Combine(root, "suite"), ConversionScript(log, "%PDF-1.4 converted"));
            var runRoot = Path.Combine(root, "temp");
            Directory.CreateDirectory(runRoot);
            var suite = new LocalOfficeSuite(executable, "24.8.4.2") { TempRoot = runRoot, Timeout = TimeSpan.FromSeconds(20) };

            var first = await suite.ConvertToPdfAsync(Encoding.UTF8.GetBytes("office bytes"), ".docx");
            Assert.Null(first.Failure);
            Assert.NotNull(first.Pdf);
            Assert.Equal("%PDF-1.4 converted", Encoding.ASCII.GetString(first.Pdf!));

            var arguments = File.ReadAllLines(log);
            Assert.Contains("ARG:--headless", arguments);
            Assert.Contains("ARG:--norestore", arguments);
            Assert.Contains("ARG:--convert-to", arguments);
            Assert.Contains("ARG:pdf", arguments);
            var profileArgument = Assert.Single(arguments, a => a.StartsWith("ARG:-env:UserInstallation=file://", StringComparison.Ordinal));
            Assert.Contains("office-", profileArgument);
            Assert.Contains("/profile", profileArgument);
            Assert.Contains(arguments, a => a.EndsWith("input.docx", StringComparison.Ordinal));

            // The private run directory — plaintext input, isolated profile and output — is gone when the call returns.
            Assert.Empty(Directory.EnumerateDirectories(runRoot));

            // A second run uses a different isolated profile: parallel previews cannot contend on the suite's profile lock.
            var second = await suite.ConvertToPdfAsync(Encoding.UTF8.GetBytes("office bytes"), ".docx");
            Assert.NotNull(second.Pdf);
            var profiles = File.ReadAllLines(log).Where(a => a.StartsWith("ARG:-env:UserInstallation=file://", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, profiles.Count);
            Assert.NotEqual(profiles[0], profiles[1]);
            Assert.Empty(Directory.EnumerateDirectories(runRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_non_zero_exit_is_a_fallback_and_leaves_no_run_directory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("office-exit-").FullName;
        try
        {
            var executable = WriteSuite(Path.Combine(root, "suite"), "exit 3");
            var runRoot = Path.Combine(root, "temp");
            Directory.CreateDirectory(runRoot);
            var suite = new LocalOfficeSuite(executable, null) { TempRoot = runRoot };

            var result = await suite.ConvertToPdfAsync([1, 2, 3], ".xlsx");

            Assert.Null(result.Pdf);
            Assert.Contains("3", result.Failure);
            Assert.Empty(Directory.EnumerateDirectories(runRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_garbage_or_missing_output_is_refused_and_leaves_no_run_directory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("office-garbage-").FullName;
        try
        {
            var garbage = WriteSuite(Path.Combine(root, "garbage"), ConversionScript(Path.Combine(root, "garbage.log"), "not a pdf"));
            var none = WriteSuite(Path.Combine(root, "none"), ConversionScript(Path.Combine(root, "none.log"), string.Empty));
            var runRoot = Path.Combine(root, "temp");
            Directory.CreateDirectory(runRoot);

            var garbageResult = await new LocalOfficeSuite(garbage, null) { TempRoot = runRoot }.ConvertToPdfAsync([1, 2, 3], ".pptx");
            var noneResult = await new LocalOfficeSuite(none, null) { TempRoot = runRoot }.ConvertToPdfAsync([1, 2, 3], ".pptx");

            Assert.Null(garbageResult.Pdf);
            Assert.NotNull(garbageResult.Failure);
            Assert.Null(noneResult.Pdf);
            Assert.NotNull(noneResult.Failure);
            Assert.Empty(Directory.EnumerateDirectories(runRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_hanging_suite_is_killed_after_the_timeout_and_leaves_no_run_directory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("office-timeout-").FullName;
        try
        {
            var executable = WriteSuite(Path.Combine(root, "suite"), "sleep 30 & wait");
            var runRoot = Path.Combine(root, "temp");
            Directory.CreateDirectory(runRoot);
            var suite = new LocalOfficeSuite(executable, null) { TempRoot = runRoot, Timeout = TimeSpan.FromMilliseconds(250) };

            var watch = Stopwatch.StartNew();
            var result = await suite.ConvertToPdfAsync([1, 2, 3], ".odt");
            watch.Stop();

            Assert.Null(result.Pdf);
            Assert.Contains("timed out", result.Failure);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the timeout took {watch.Elapsed.TotalSeconds:0.0} s");
            Assert.Empty(Directory.EnumerateDirectories(runRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_format_the_suite_cannot_open_is_refused_without_running_it()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("office-format-").FullName;
        try
        {
            var log = Path.Combine(root, "argv.log");
            var executable = WriteSuite(Path.Combine(root, "suite"), ConversionScript(log, "%PDF-1.4 converted"));
            var runRoot = Path.Combine(root, "temp");
            Directory.CreateDirectory(runRoot);
            var suite = new LocalOfficeSuite(executable, null) { TempRoot = runRoot };

            var result = await suite.ConvertToPdfAsync([1, 2, 3], ".pdf");

            Assert.Null(result.Pdf);
            Assert.Equal("not an office format", result.Failure);
            Assert.False(File.Exists(log));
            Assert.Empty(Directory.EnumerateDirectories(runRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Office_preview_settings_default_on_and_persist_off()
    {
        var root = Directory.CreateTempSubdirectory("office-settings-").FullName;
        var previous = LocalOfficePreviewSettings.FilePath;
        try
        {
            LocalOfficePreviewSettings.FilePath = Path.Combine(root, "office-preview.json");
            LocalOfficePreviewSettings.ResetForTests();
            Assert.True(LocalOfficePreviewSettings.UseInstalledSuite());

            LocalOfficePreviewSettings.SetUseInstalledSuite(false);
            LocalOfficePreviewSettings.ResetForTests();
            Assert.False(LocalOfficePreviewSettings.UseInstalledSuite());

            LocalOfficePreviewSettings.SetUseInstalledSuite(true);
            LocalOfficePreviewSettings.ResetForTests();
            Assert.True(LocalOfficePreviewSettings.UseInstalledSuite());
        }
        finally
        {
            LocalOfficePreviewSettings.FilePath = previous;
            LocalOfficePreviewSettings.ResetForTests();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_attribution_badge_names_the_renderer()
    {
        var vm = new PreviewViewModel(new TestShell());
        Assert.Equal(Strings.Get("RbConvertedPreview"), vm.PreviewAttributionText);

        vm.PreviewSource = OfficePreviewSource.InstalledSuite;
        Assert.Equal(Strings.Get("PvPreviewedBySuite"), vm.PreviewAttributionText);

        vm.PreviewSource = OfficePreviewSource.QuickLook;
        Assert.Equal(Strings.Get("PvQuickLook"), vm.PreviewAttributionText);

        vm.PreviewSource = OfficePreviewSource.Server;
        Assert.Equal(Strings.Get("RbConvertedPreview"), vm.PreviewAttributionText);
    }
}
