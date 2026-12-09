using System.Security.Cryptography;

namespace StorageViewer.Tests;

/// <summary>The scanner on real folders: exact sizes, links, permissions, and that it never changes anything.</summary>
public class DiskScannerTests
{
    private static DirNode Scan(string root, bool dedupe = true) => Scan(root, dedupe, new ScanProgress(), out _);

    private static DirNode Scan(string root, bool dedupe, ScanProgress progress, out int denied)
    {
        // Run with a timeout so a link loop shows up as a failure instead of a hung test run.
        int d = 0;
        var task = Task.Run(() => DiskScanner.Scan(root, dedupe, progress, CancellationToken.None, out d));
        Assert.True(task.Wait(TimeSpan.FromSeconds(60)), "The scan didn't finish within 60 seconds.");
        denied = d;
        return task.Result;
    }

    private static DirNode Node(DirNode root, params string[] names)
    {
        var n = root;
        foreach (var name in names) n = n.Child(name) ?? throw new Xunit.Sdk.XunitException($"Folder '{name}' is missing from the scan.");
        return n;
    }

    private static long Allocated(IEnumerable<string> files) => files.Sum(OnDisk.AllocatedBytes);

    [Fact]
    public void Counts_the_real_on_disk_size_of_every_file()
    {
        using var t = new TempDir();
        var files = new[]
        {
            t.File(@"a\one.bin", 5_000),
            t.File(@"a\two.bin", 70_000),
            t.File(@"a\b\three.bin", 1_000_000),
            t.File(@"c\empty.bin", 0),
            t.File(@"c\tiny.txt", 100),       // small enough to live inside the MFT record: 0 bytes allocated
            t.File(@"top.bin", 123_457),
        };

        var root = Scan(t.Root);

        Assert.Equal(Allocated(files), root.TotalBytes);
        Assert.Equal(Allocated(files.Where(f => f.Contains(@"\a\"))), Node(root, "a").TotalBytes);
        Assert.Equal(Allocated(files.Where(f => f.Contains(@"\a\b\"))), Node(root, "a", "b").TotalBytes);
        Assert.Equal(2, Node(root, "a").FileCount);
        Assert.Equal(2, Node(root, "c").FileCount);
        Assert.True(root.TotalBytes >= 5_000 + 70_000 + 1_000_000 + 123_457, "Allocated size can't be smaller than the data.");
    }

    [Fact]
    public void Progress_counters_match_the_result()
    {
        using var t = new TempDir();
        for (int i = 0; i < 20; i++) t.File($@"d{i % 4}\f{i}.bin", 4096 * (i + 1));

        var progress = new ScanProgress();
        var root = Scan(t.Root, true, progress, out int denied);

        Assert.Equal(0, denied);
        Assert.Equal(20, progress.Files);
        Assert.Equal(5, progress.Folders); // root + d0..d3
        Assert.Equal(root.TotalBytes, progress.Bytes);
    }

    [Fact]
    public void Does_not_follow_junctions()
    {
        using var t = new TempDir();
        t.File(@"inside\real.bin", 50_000);
        var outside = t.Dir("outside");
        t.File(@"outside\big.bin", 2_000_000);
        var scanned = t.Dir("scanned");
        Directory.Move(t.P("inside"), Path.Combine(scanned, "inside"));
        Links.Junction(Path.Combine(scanned, "link"), outside);

        var root = Scan(scanned);

        Assert.Null(root.Child("link"));
        Assert.Equal(OnDisk.AllocatedBytes(Path.Combine(scanned, "inside", "real.bin")), root.TotalBytes);
    }

    [Fact]
    public void A_junction_loop_does_not_hang_the_scan()
    {
        using var t = new TempDir();
        t.File(@"a\b\file.bin", 10_000);
        Links.Junction(t.P("a", "b", "loop"), t.Root); // points back up at the scan root

        var root = Scan(t.Root); // fails via the timeout if the loop were followed

        Assert.Null(Node(root, "a", "b").Child("loop"));
        Assert.Equal(OnDisk.AllocatedBytes(t.P("a", "b", "file.bin")), root.TotalBytes);
    }

    [Fact]
    public void Does_not_follow_directory_symlinks()
    {
        using var t = new TempDir();
        var outside = t.Dir("outside");
        t.File(@"outside\big.bin", 1_000_000);
        var scanned = t.Dir("scanned");
        t.File(@"scanned\own.bin", 8_000);
        if (!Links.TrySymlink(Path.Combine(scanned, "symlink"), outside))
            Assert.Skip("Creating symlinks needs Developer Mode or administrator rights.");

        var root = Scan(scanned);

        Assert.Null(root.Child("symlink"));
        Assert.Equal(OnDisk.AllocatedBytes(Path.Combine(scanned, "own.bin")), root.TotalBytes);
    }

    [Fact]
    public void Hard_linked_files_are_counted_once_when_deduplicating()
    {
        using var t = new TempDir();
        var original = t.File(@"x\data.bin", 300_000);
        t.Dir("y");
        Links.HardLink(t.P("y", "same-data.bin"), original);
        long one = OnDisk.AllocatedBytes(original);

        Assert.Equal(one, Scan(t.Root, dedupe: true).TotalBytes);
        Assert.Equal(2 * one, Scan(t.Root, dedupe: false).TotalBytes);
    }

    [Fact]
    public void Handles_paths_longer_than_260_characters()
    {
        using var t = new TempDir();
        var parts = Enumerable.Range(0, 12).Select(i => $"deep-folder-name-number-{i:00}-padding").ToArray();
        var deep = Path.Combine(t.Root, Path.Combine(parts));
        Assert.True(deep.Length > 300);
        Directory.CreateDirectory(deep);
        var file = Path.Combine(deep, "file.bin");
        File.WriteAllBytes(file, new byte[64_000]);

        var root = Scan(t.Root);

        Assert.Equal(OnDisk.AllocatedBytes(file), root.TotalBytes);
        Assert.Equal(1, Node(root, parts).FileCount);
    }

    [Fact]
    public void An_unreadable_folder_is_reported_and_the_rest_still_counted()
    {
        using var t = new TempDir();
        var ok = t.File(@"readable\ok.bin", 40_000);
        t.File(@"locked\hidden.bin", 40_000);

        DirNode root;
        int denied;
        using (new DenyListing(t.P("locked")))
            root = Scan(t.Root, true, new ScanProgress(), out denied);

        Assert.Equal(1, denied);
        Assert.True(Node(root, "locked").Denied);
        Assert.Equal(OnDisk.AllocatedBytes(ok), root.TotalBytes);
    }

    [Fact]
    public void Scanning_changes_nothing_on_disk()
    {
        using var t = new TempDir();
        for (int i = 0; i < 30; i++) t.File($@"s{i % 5}\n{i % 3}\file{i}.bin", 1000 * (i + 3));
        File.SetAttributes(t.File(@"s0\readonly.bin", 9000), FileAttributes.ReadOnly);
        File.SetAttributes(t.File(@"s1\hidden.bin", 9000), FileAttributes.Hidden);

        var before = Snapshot(t.Root);
        Scan(t.Root);
        Scan(t.Root, dedupe: false);
        var after = Snapshot(t.Root);

        Assert.Equal(before, after);
    }

    [Fact]
    public void Can_scan_a_folder_while_a_file_in_it_is_locked_exclusively()
    {
        using var t = new TempDir();
        var path = t.File(@"busy\locked.bin", 20_000);
        long expected = OnDisk.AllocatedBytes(path);

        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var root = Scan(t.Root);

        Assert.Equal(expected, root.TotalBytes);
    }

    [Fact]
    public void Parallel_scans_give_the_same_answer_every_time()
    {
        using var t = new TempDir();
        var files = new List<string>();
        for (int i = 0; i < 400; i++) files.Add(t.File($@"g{i % 20}\h{i % 7}\f{i}.bin", 1500 + i * 37));
        long expected = Allocated(files);

        for (int run = 0; run < 5; run++)
        {
            var root = Scan(t.Root);
            Assert.Equal(expected, root.TotalBytes);
            Assert.Equal(20, root.Children!.Count);
        }
    }

    [Fact]
    public void A_cancelled_scan_stops_with_OperationCanceledException()
    {
        using var t = new TempDir();
        t.File(@"a\f.bin", 5000);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => DiskScanner.Scan(t.Root, true, new ScanProgress(), cts.Token, out _));
    }

    /// <summary>Every file's name, size, attributes, timestamps and content hash, and every folder's timestamps.</summary>
    private static List<string> Snapshot(string root)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        var list = new List<string>();
        foreach (var d in Directory.EnumerateDirectories(root, "*", opts).Order())
        {
            var di = new DirectoryInfo(d);
            list.Add($"D {d} {di.Attributes} {di.CreationTimeUtc.Ticks} {di.LastWriteTimeUtc.Ticks}");
        }
        foreach (var f in Directory.EnumerateFiles(root, "*", opts).Order())
        {
            var fi = new FileInfo(f);
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            list.Add($"F {f} {fi.Length} {fi.Attributes} {fi.CreationTimeUtc.Ticks} {fi.LastWriteTimeUtc.Ticks} {Convert.ToHexString(SHA256.HashData(s))}");
        }
        return list;
    }
}
