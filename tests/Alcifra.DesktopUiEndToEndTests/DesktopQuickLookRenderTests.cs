namespace Alcifra.UiEndToEndTests;

// ADR 1269 §3: the desktop's quick-look renderer draws the shared page model with Skia to bitmaps — driven through
// the headless hook (`--render-quicklook <in> <out.png>`) so the check runs without a display, like `--render-pdf`.
public class DesktopQuickLookRenderTests
{
    [Fact]
    public async Task The_quick_look_hook_renders_a_page_model_to_png()
    {
        var root = Directory.CreateTempSubdirectory("quicklook-render-").FullName;
        try
        {
            var input = Path.Combine(root, "table.csv");
            await File.WriteAllTextAsync(input, "Name;Amount\nWidget;12.50\nGadget;7\n");
            var output = Path.Combine(root, "table.png");

            var (exitCode, text) = await DesktopProc.RunAsync("--render-quicklook", input, output);

            Assert.True(exitCode == 0, $"--render-quicklook exited {exitCode}. Output:\n{text}");
            Assert.True(File.Exists(output), $"no PNG was written. Output:\n{text}");
            var png = await File.ReadAllBytesAsync(output);
            Assert.True(png.Length > 100, "the PNG is suspiciously small");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_quick_look_hook_refuses_a_file_it_cannot_render()
    {
        var root = Directory.CreateTempSubdirectory("quicklook-bad-").FullName;
        try
        {
            var input = Path.Combine(root, "broken.docx");
            await File.WriteAllBytesAsync(input, [1, 2, 3, 4]);
            var (exitCode, _) = await DesktopProc.RunAsync("--render-quicklook", input, Path.Combine(root, "out.png"));
            Assert.NotEqual(0, exitCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
