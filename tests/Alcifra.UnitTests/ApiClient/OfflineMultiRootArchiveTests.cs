using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// ADR 1136: several selected roots travel in ONE archive. The server writes every anchor into the manifest's
// `roots`; the reader must list each (not only the primary `root`), collapse nested anchors to the topmost, and the
// offline-copy merge must treat every anchor's subtree as the export's snapshot.
public sealed class OfflineMultiRootArchiveTests
{
    private static readonly Guid Primary = Guid.NewGuid();
    private static readonly Guid Secondary = Guid.NewGuid();
    private static readonly Guid Nested = Guid.NewGuid();
    private static readonly Guid PrimaryChild = Guid.NewGuid();
    private static readonly Guid SecondaryChild = Guid.NewGuid();

    private static byte[] Zip(Action<ZipArchive> write)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            write(zip);
        }

        return buffer.ToArray();
    }

    private static void Entry(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open());
        writer.Write(text);
    }

    private static byte[] Export(bool includeSecondary)
    {
        var roots = includeSecondary ? new[] { Primary, Secondary, Nested } : [Primary];
        return Zip(zip =>
        {
            Entry(zip, "manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                offline = true,
                root = new { documentId = Primary, name = "Primary" },
                roots = roots.Select(id => new { documentId = id, name = id == Primary ? "Primary" : id == Secondary ? "Secondary" : "Nested" }),
            }));
            var documents = new List<object>
            {
                new { id = Primary, parentId = (Guid?)null, name = "Primary" },
                new { id = PrimaryChild, parentId = (Guid?)Primary, name = "Primary child" },
                new { id = Nested, parentId = (Guid?)Primary, name = "Nested" },
            };
            if (includeSecondary)
            {
                documents.Add(new { id = Secondary, parentId = (Guid?)null, name = "Secondary" });
                documents.Add(new { id = SecondaryChild, parentId = (Guid?)Secondary, name = "Secondary child" });
            }

            Entry(zip, "tree/documents.jsonl", string.Join('\n', documents.Select(d => JsonSerializer.Serialize(d))));
        });
    }

    [Fact]
    public async Task The_reader_lists_every_top_level_anchor_and_hides_a_nested_one()
    {
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(Export(includeSecondary: true)));

        var roots = archive.Roots().Select(r => r.Id).ToList();

        Assert.Equal([Primary, Secondary], roots);
        Assert.Equal(Primary, archive.RootId);
        Assert.Equal("Primary", archive.Name);
    }

    [Fact]
    public async Task A_manifest_with_only_the_single_root_still_reads_its_root()
    {
        var single = Zip(zip =>
        {
            Entry(zip, "manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Primary, name = "Primary" } }));
            Entry(zip, "tree/documents.jsonl", JsonSerializer.Serialize(new { id = Primary, parentId = (Guid?)null, name = "Primary" }));
        });

        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(single));

        Assert.Equal([Primary], archive.Roots().Select(r => r.Id));
    }

    [Fact]
    public async Task Merging_keeps_every_anchor_and_a_later_narrower_export_removes_the_dropped_root()
    {
        var directory = Directory.CreateTempSubdirectory("offline-multi-root-").FullName;
        try
        {
            var merger = await ArchiveMerger.OpenAsync(directory, "Offline copies", (_, bytes) => bytes,
                (_, bytes, _) => Task.FromResult(bytes));
            await merger.MergeAsync(new ZipArchiveStorage(Export(includeSecondary: true)));
            merger.Flush();

            var merged = await OfflineArchive.OpenAsync(new DirectoryArchiveStorage(directory));
            Assert.Equal([Primary, Secondary], merged.Roots().Select(r => r.Id));
            Assert.Contains(merged.AllDocuments(), d => d.Id == SecondaryChild);

            var narrower = await ArchiveMerger.OpenAsync(directory, "Offline copies", (_, bytes) => bytes,
                (_, bytes, _) => Task.FromResult(bytes));
            await narrower.MergeAsync(new ZipArchiveStorage(Export(includeSecondary: false)));
            narrower.Flush();

            var after = await OfflineArchive.OpenAsync(new DirectoryArchiveStorage(directory));
            Assert.Equal([Primary], after.Roots().Select(r => r.Id));
            Assert.DoesNotContain(after.AllDocuments(), d => d.Id == Secondary || d.Id == SecondaryChild);
            Assert.Contains(after.AllDocuments(), d => d.Id == PrimaryChild);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
