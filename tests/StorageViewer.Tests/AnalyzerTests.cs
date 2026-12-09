namespace StorageViewer.Tests;

/// <summary>An in-memory drive for the analyzer: folders and their file sizes, no disk access.</summary>
internal sealed class FakeDrive
{
    public string Root { get; }
    public DirNode Tree { get; }

    public FakeDrive(string root)
    {
        Root = root;
        Tree = new DirNode(root, null) { Files = new() };
    }

    public DirNode Dir(string relative)
    {
        var n = Tree;
        foreach (var seg in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var c = n.Child(seg);
            if (c == null)
            {
                c = new DirNode(seg, n);
                (n.Children ??= new()).Add(c);
            }
            n = c;
        }
        return n;
    }

    public FakeDrive Files(string relative, long bytes)
    {
        var n = Dir(relative);
        n.FileBytes += bytes;
        n.FileCount++;
        return this;
    }

    public FakeDrive RootFile(string name, long bytes)
    {
        Tree.Files!.Add((name, bytes));
        Tree.FileBytes += bytes;
        return this;
    }

    public long Scanned
    {
        get { Totals(Tree); return Tree.TotalBytes; }
    }

    private static long Totals(DirNode n)
    {
        long t = n.FileBytes;
        if (n.Children != null) foreach (var c in n.Children) t += Totals(c);
        return n.TotalBytes = t;
    }

    /// <summary>Total bytes under a folder of this drive (what deleting it would free).</summary>
    public long BytesUnder(string fullPath)
    {
        Totals(Tree);
        var n = Tree;
        foreach (var seg in fullPath[Root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            n = n.Child(seg) ?? throw new InvalidOperationException("No folder " + fullPath);
        return n.TotalBytes;
    }

    public Breakdown Build(IEnumerable<InstalledItem>? items = null, long overhead = 1_000_000,
        List<InstalledItem>? unlocated = null, long? used = null)
    {
        long scanned = Scanned;
        long u = used ?? scanned + overhead;
        long total = u + 500L * 1024 * 1024 * 1024;
        return Analyzer.Build(Root, Tree, (items ?? Enumerable.Empty<InstalledItem>()).ToList(), unlocated ?? new(),
            total, total - u, 3, TimeSpan.FromSeconds(1), elevated: false);
    }
}

public class AnalyzerTests
{
    private const long MB = 1024 * 1024, GB = 1024 * MB;
    private static readonly string Sys = Path.GetPathRoot(Environment.SystemDirectory)!; // usually C:\

    private static InstalledItem Item(string name, ItemKind kind, params string[] paths)
    {
        var i = new InstalledItem { Name = name, Source = "Test", Kind = kind };
        i.Paths.AddRange(paths);
        return i;
    }

    private static long Sum(Breakdown b) => b.Entries.Sum(e => e.Bytes);

    // ------------------------------------------------------------ the totals always add up

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Rows_add_up_to_exactly_the_used_space_on_random_drives(int seed)
    {
        var rng = new Random(seed);
        var root = seed % 3 == 0 ? @"Q:\" : Sys;
        var d = new FakeDrive(root);
        var folders = RandomTree(d, rng);
        var items = new List<InstalledItem>();
        for (int i = 0; i < rng.Next(0, 12); i++)
        {
            var paths = Enumerable.Range(0, rng.Next(1, 4)).Select(_ => root + folders[rng.Next(folders.Count)]).ToArray();
            items.Add(Item($"Item {i}", rng.Next(2) == 0 ? ItemKind.Game : ItemKind.App, paths));
        }
        items.Add(Item("Somewhere else", ItemKind.Game, @"Z:\Games\Elsewhere"));
        items.Add(Item("Missing folder", ItemKind.App, root + @"Not\There"));
        long overhead = rng.Next(0, 3) == 0 ? 0 : rng.NextInt64(1, 20 * GB);

        var b = d.Build(items, overhead);

        Assert.Equal(b.UsedBytes, Sum(b));
        Assert.All(b.Entries, e => Assert.True(e.Bytes >= 0, $"{e.Name} has negative size"));
        // Every scanned byte lands in exactly one row; the only extra row is the overhead row.
        Assert.Equal(d.Scanned, b.Entries.Where(e => e.Kind != ItemKind.Unaccounted).Sum(e => e.Bytes));
        Assert.Equal(overhead, b.Entries.Where(e => e.Kind == ItemKind.Unaccounted).Sum(e => e.Bytes));
        Assert.Contains(b.Unlocated, e => e.Name == "Missing folder");
        Assert.DoesNotContain(b.Entries.Concat(b.Unlocated), e => e.Name == "Somewhere else");
        AssertDeleteIsSafe(d, b, items);
    }

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 200).Select(i => new object[] { i });

    /// <summary>
    /// What makes the Delete button safe: it's only on rows that are exactly one unprotected folder,
    /// with no game or app inside, and the row's size is everything that folder holds
    /// (so deleting it can't take anything listed in another row).
    /// </summary>
    private static void AssertDeleteIsSafe(FakeDrive d, Breakdown b, IReadOnlyList<InstalledItem> items)
    {
        foreach (var e in b.Entries.Where(e => e.CanDelete))
        {
            Assert.True(e.Kind is ItemKind.UserFiles or ItemKind.Other, $"{e.Name}: Delete offered on a {e.Kind} row");
            Assert.True(e.IsExactFolder, $"{e.Name}: Delete offered on a row that isn't one whole folder");
            Assert.NotNull(e.FolderPath);
            Assert.Null(e.Item);
            Assert.False(FileDeleter.IsProtected(e.FolderPath!), $"{e.FolderPath} is protected but deletable");
            Assert.Equal(d.BytesUnder(e.FolderPath!), e.Bytes);
            foreach (var p in items.SelectMany(i => i.Paths))
                Assert.False(p.StartsWith(e.FolderPath!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                             || p.Equals(e.FolderPath, StringComparison.OrdinalIgnoreCase),
                    $"Deleting {e.FolderPath} would also delete {p}");
        }
    }

    private static List<string> RandomTree(FakeDrive d, Random rng)
    {
        string[] tops =
        {
            "Windows", @"Windows\System32", @"Windows\WinSxS", "$Recycle.Bin", "System Volume Information",
            @"Program Files\Vendor", @"Program Files\WindowsApps", @"Program Files (x86)\Steam\steamapps\common",
            @"ProgramData\Microsoft", @"ProgramData\Thing", @"Users\Public\Documents", @"Users\me\Downloads",
            @"Users\me\Documents", @"Users\me\AppData\Local\Google", @"Users\me\AppData\Local\Microsoft",
            @"Users\me\AppData\Roaming\Launcher", @"Users\me\AppData\Local\Temp", @"Users\me\AppData\Local\Programs",
            "Games", "SteamLibrary", "Videos", "Intel",
        };
        var folders = new List<string>();
        int count = rng.Next(5, 60);
        for (int i = 0; i < count; i++)
        {
            var path = tops[rng.Next(tops.Length)];
            for (int depth = rng.Next(0, 4); depth > 0; depth--) path += $"\\f{rng.Next(6)}";
            long bytes = rng.Next(4) switch
            {
                0 => rng.NextInt64(0, 10 * MB),
                1 => rng.NextInt64(10 * MB, 100 * MB),
                2 => rng.NextInt64(100 * MB, 5 * GB),
                _ => rng.NextInt64(5 * GB, 80 * GB),
            };
            d.Files(path, bytes);
            folders.Add(path);
        }
        if (rng.Next(2) == 0) d.RootFile("pagefile.sys", rng.NextInt64(1 * GB, 16 * GB));
        if (rng.Next(2) == 0) d.RootFile("big-export.iso", 4 * GB);
        if (rng.Next(2) == 0) d.RootFile("small.log", 10_000);
        return folders;
    }

    [Fact]
    public void When_the_scan_sees_more_than_used_no_row_is_negative()
    {
        // Files deleted mid-scan can make the scan see slightly more than Windows reports afterwards.
        var d = new FakeDrive(Sys).Files(@"Users\me\Downloads", 10 * GB);
        var b = d.Build(used: 9 * GB);

        Assert.All(b.Entries, e => Assert.True(e.Bytes >= 0));
        Assert.DoesNotContain(b.Entries, e => e.Kind == ItemKind.Unaccounted);
    }

    // ------------------------------------------------------------ games and apps

    [Fact]
    public void Steam_game_includes_its_workshop_mods_and_shader_cache()
    {
        var lib = @"D:\SteamLibrary\steamapps\";
        var d = new FakeDrive(@"D:\")
            .Files(@"SteamLibrary\steamapps\common\Big Game", 40 * GB)
            .Files(@"SteamLibrary\steamapps\common\Big Game\bin", 5 * GB)
            .Files(@"SteamLibrary\steamapps\workshop\content\123", 3 * GB)
            .Files(@"SteamLibrary\steamapps\shadercache\123", 1 * GB)
            .Files(@"SteamLibrary\steamapps\downloading", 2 * GB);
        var game = Item("Big Game", ItemKind.Game, lib + @"common\Big Game", lib + @"workshop\content\123", lib + @"shadercache\123");
        var library = Item("Steam library folder", ItemKind.App, @"D:\SteamLibrary");

        var b = d.Build(new[] { game, library });

        Assert.Equal(49 * GB, b.Entries.Single(e => e.Name == "Big Game").Bytes);
        Assert.Equal(2 * GB, b.Entries.Single(e => e.Name == "Steam library folder").Bytes);
        Assert.Equal(b.UsedBytes, Sum(b));
    }

    [Fact]
    public void An_app_inside_a_game_folder_gets_its_own_row_and_is_not_double_counted()
    {
        var d = new FakeDrive(@"D:\")
            .Files(@"Games\Outer", 10 * GB)
            .Files(@"Games\Outer\Tools\Mod Manager", 1 * GB);
        var outer = Item("Outer", ItemKind.Game, @"D:\Games\Outer");
        var inner = Item("Mod Manager", ItemKind.App, @"D:\Games\Outer\Tools\Mod Manager");

        var b = d.Build(new[] { outer, inner });

        Assert.Equal(10 * GB, b.Entries.Single(e => e.Name == "Outer").Bytes);
        Assert.Equal(1 * GB, b.Entries.Single(e => e.Name == "Mod Manager").Bytes);
        Assert.Equal(b.UsedBytes, Sum(b));
    }

    [Fact]
    public void Shows_the_real_folder_casing_even_when_the_registry_path_is_lowercase()
    {
        var d = new FakeDrive(@"D:\").Files(@"Games\Cool Game", 5 * GB);
        var b = d.Build(new[] { Item("Cool Game", ItemKind.Game, @"d:\games\cool game") });

        Assert.Equal(@"D:\Games\Cool Game", b.Entries.Single(e => e.Name == "Cool Game").FolderPath);
    }

    [Fact]
    public void Games_and_apps_are_never_offered_for_deletion()
    {
        var d = new FakeDrive(@"D:\").Files(@"Games\A", 5 * GB).Files(@"Apps\B", 5 * GB);
        var b = d.Build(new[] { Item("A", ItemKind.Game, @"D:\Games\A"), Item("B", ItemKind.App, @"D:\Apps\B") });

        Assert.All(b.Entries.Where(e => e.Item != null), e => Assert.False(e.CanDelete));
    }

    [Fact]
    public void Apps_whose_folder_is_unknown_are_listed_separately_and_not_counted()
    {
        var d = new FakeDrive(@"D:\").Files(@"Stuff\x", 3 * GB);
        var noFolder = new InstalledItem { Name = "MSI app", Source = "Installed app", Kind = ItemKind.Unlocated, ReportedBytes = 2 * GB };

        var b = d.Build(unlocated: new List<InstalledItem> { noFolder });

        Assert.Contains(b.Unlocated, e => e.Name == "MSI app" && e.Bytes == 2 * GB);
        Assert.Equal(b.UsedBytes, Sum(b));
    }

    // ------------------------------------------------------------ which rows may be deleted

    [Fact]
    public void A_folder_with_a_game_inside_is_not_deletable_and_says_so()
    {
        var d = new FakeDrive(@"D:\")
            .Files(@"Stuff\Pack", 2 * GB)
            .Files(@"Stuff\Pack\Game", 20 * GB);
        var b = d.Build(new[] { Item("Game", ItemKind.Game, @"D:\Stuff\Pack\Game") });

        var pack = b.Entries.Single(e => e.FolderPath == @"D:\Stuff\Pack");
        Assert.False(pack.CanDelete);
        Assert.Contains("excluding the games/apps inside", pack.Detail);
        Assert.Equal(2 * GB, pack.Bytes);
    }

    [Fact]
    public void A_plain_leftover_folder_is_deletable()
    {
        var d = new FakeDrive(Sys).Files(@"Users\me\AppData\Roaming\Old Launcher", 4 * GB);
        var row = d.Build().Entries.Single(e => e.Name == "Old Launcher");

        Assert.True(row.CanDelete);
        Assert.True(row.IsExactFolder);
        Assert.Equal(Sys + @"Users\me\AppData\Roaming\Old Launcher", row.FolderPath);
    }

    [Fact]
    public void Loose_files_rows_are_not_deletable()
    {
        // Files sitting directly in C:\Users\me (above the depth where folders get their own row).
        var d = new FakeDrive(Sys).Files(@"Users\me", 2 * GB).Files(@"Users\me\Videos", 3 * GB);
        var loose = d.Build().Entries.Single(e => e.Name.StartsWith("Loose files"));

        Assert.False(loose.CanDelete);
        Assert.False(loose.IsExactFolder);
    }

    [Fact]
    public void Merged_small_folders_are_not_deletable()
    {
        var d = new FakeDrive(@"D:\");
        for (int i = 0; i < 5; i++) d.Files($@"Misc\small{i}", 5 * MB);
        var merged = d.Build().Entries.Single(e => e.Name.StartsWith("5 smaller folders"));

        Assert.False(merged.CanDelete);
        Assert.Equal(25 * MB, merged.Bytes);
    }

    [Theory]
    [InlineData(@"Windows\System32")]
    [InlineData(@"$Recycle.Bin\S-1-5-21-1")]
    [InlineData(@"System Volume Information")]
    [InlineData(@"Recovery")]
    [InlineData(@"Program Files\WindowsApps")]
    [InlineData(@"Program Files\Common Files")]
    [InlineData(@"ProgramData\Microsoft\Windows")]
    [InlineData(@"Users\me\Downloads")]
    [InlineData(@"Users\me\Documents")]
    [InlineData(@"Users\me\Desktop")]
    [InlineData(@"Users\me\OneDrive\Photos")]
    [InlineData(@"Users\me\AppData\Local\Microsoft\Edge")]
    [InlineData(@"Users\me\AppData\Local\Packages\SomeStoreApp")]
    [InlineData(@"Users\me\AppData\Local\Programs\SomeApp")]
    [InlineData(@"Users\me\AppData\Local\Temp\junk")]
    [InlineData(@"Users\Public\Documents")]
    public void Windows_and_personal_folders_are_never_deletable(string folder)
    {
        var d = new FakeDrive(Sys).Files(folder, 10 * GB);
        var b = d.Build();

        Assert.DoesNotContain(b.Entries, e => e.CanDelete);
        Assert.Equal(b.UsedBytes, Sum(b));
    }

    [Fact]
    public void Windows_files_in_the_drive_root_are_labelled_and_not_deletable()
    {
        var d = new FakeDrive(Sys).RootFile("pagefile.sys", 8 * GB).RootFile("hiberfil.sys", 6 * GB).RootFile("notes.txt", 2000);
        var b = d.Build();

        var page = b.Entries.Single(e => e.Name == "Page file (virtual memory)");
        Assert.Equal(ItemKind.System, page.Kind);
        Assert.False(page.CanDelete);
        Assert.Contains(b.Entries, e => e.Name == "Hibernation file");
        Assert.Contains(b.Entries, e => e.Name == $"1 other files in {Sys}");
        Assert.Equal(b.UsedBytes, Sum(b));
    }

    [Fact]
    public void Top_level_folders_on_a_secondary_drive_count_as_your_files()
    {
        var row = new FakeDrive(@"Q:\").Files(@"Videos\2024", 30 * GB).Build().Entries.Single(e => e.Name == "2024");
        Assert.Equal(ItemKind.UserFiles, row.Kind);
    }

    [Fact]
    public void Windows_folder_is_a_single_system_row()
    {
        var d = new FakeDrive(Sys).Files(@"Windows\System32", 10 * GB).Files(@"Windows\WinSxS", 8 * GB).Files("Windows", 1 * GB);
        var windows = d.Build().Entries.Single(e => e.Name == "Windows");

        Assert.Equal(ItemKind.System, windows.Kind);
        Assert.Equal(19 * GB, windows.Bytes);
        Assert.False(windows.CanDelete);
    }
}
