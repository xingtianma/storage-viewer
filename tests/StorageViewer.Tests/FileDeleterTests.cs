namespace StorageViewer.Tests;

/// <summary>
/// The delete safety rules. Real deletions only ever happen inside a scratch folder; protected
/// paths are only passed to the checks, never to the delete call itself.
/// </summary>
public class FileDeleterTests
{
    private static readonly string Sys = Path.GetPathRoot(Environment.SystemDirectory)!;
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static IEnumerable<object[]> ProtectedPaths() => new[]
    {
        // drive roots and Windows itself
        Sys, Sys.TrimEnd('\\'), @"D:\", Sys + "Windows", Sys + @"Windows\", Sys + @"Windows\System32",
        Sys + @"windows\system32\drivers", Sys.Replace('\\', '/') + "Windows", Sys + "Windows.", Sys + "Windows ",
        Sys + "Windows.old", Sys + "System Volume Information", Sys + "Recovery", Sys + "Boot", Sys + "PerfLogs",
        Sys + "Config.Msi", Sys + "$Recycle.Bin", Sys + @"$Recycle.Bin\S-1-5-21-123", Sys + "$WinREAgent",
        @"D:\$RECYCLE.BIN", @"D:\System Volume Information", @"D:\Windows",
        // the same places spelled differently
        @"\\?\" + Sys + "Windows", @"\\.\" + Sys + "Windows", @"\\localhost\C$\Windows",
        Profile + @"\Downloads\..\..\..\Windows", Profile + @"\.\..\..\Windows\System32",
        // program folders
        Sys + "Program Files", Sys + "Program Files (x86)", Sys + "ProgramData", Sys + @"Program Files\WindowsApps",
        Sys + @"Program Files\WindowsApps\Some.App_1.0", Sys + @"Program Files\Common Files",
        Sys + @"Program Files (x86)\Common Files\Setup", Sys + @"Program Files\Windows Defender",
        Sys + @"Program Files\Microsoft\Edge", Sys + @"Program Files\dotnet", Sys + @"ProgramData\Microsoft",
        Sys + @"ProgramData\Microsoft\Windows\Start Menu", Sys + @"ProgramData\Package Cache\{abc}",
        // the user profile
        Sys + "Users", Sys + @"Users\Public", Sys + @"Users\Public\Documents", Sys + @"Users\Default",
        Profile, Profile + @"\Desktop", Profile + @"\Documents", Profile + @"\Downloads", Profile + @"\Pictures",
        Profile + @"\Videos", Profile + @"\Music", Profile + @"\Saved Games", Profile + @"\OneDrive",
        Profile + @"\OneDrive\Photos", Profile + @"\OneDrive - Contoso\Work", Profile + @"\AppData", Local, Roaming,
        Profile + @"\AppData\LocalLow", Local + @"\Microsoft", Local + @"\Microsoft\Edge\User Data",
        Roaming + @"\Microsoft\Windows\Start Menu", Local + @"\Packages\Microsoft.WindowsStore_8wekyb3d8bbwe",
        Local + @"\Programs", Local + @"\Programs\Some App", Local + @"\Temp", Local + @"\Temp\leftovers",
        Profile + @"\AppData\LocalLow\Microsoft",
        // this app's own folder and the folders above it
        AppContext.BaseDirectory, Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\'))!,
        // malformed or ambiguous input
        "", "   ", "Windows", @"..\..", @"relative\folder", Profile + @"\Games\*", Profile + @"\Games\?ld",
        Profile + "\\Games\0" + Sys + "Windows", Profile + "\\Ga\"mes", Profile + @"\Games|x",
    }.Select(p => new object[] { p });

    [Theory]
    [MemberData(nameof(ProtectedPaths))]
    public void Protected_paths_are_refused(string path)
    {
        Assert.True(FileDeleter.IsProtected(path), $"'{path}' should be protected");
        Assert.False(FileDeleter.IsDeletable(path, ItemKind.UserFiles));
        Assert.False(FileDeleter.IsDeletable(path, ItemKind.Other));
        Assert.Throws<InvalidOperationException>(() => FileDeleter.EnsureDeletable(path));
    }

    public static IEnumerable<object[]> OrdinaryFolders() => new[]
    {
        Roaming + @"\ROTK Launcher", Local + @"\Google", Local + @"\NVIDIA Corporation\GLCache",
        Profile + @"\AppData\LocalLow\Some Studio", Profile + @"\Games\Old Mod Pack", Profile + @"\Downloads\big-folder",
        Profile + @"\.gradle", Sys + "Intel", Sys + "AMD", Sys + @"Program Files\NVIDIA Corporation",
        Sys + @"Program Files (x86)\Old Game", Sys + @"ProgramData\Some Vendor", @"D:\Videos", @"D:\Old Backups\2019",
    }.Select(p => new object[] { p });

    [Theory]
    [MemberData(nameof(OrdinaryFolders))]
    public void Ordinary_leftover_folders_can_be_deleted(string path)
    {
        Assert.False(FileDeleter.IsProtected(path), $"'{path}' should be deletable");
        Assert.True(FileDeleter.IsDeletable(path, ItemKind.Other));
    }

    [Theory]
    [InlineData(ItemKind.Game)]
    [InlineData(ItemKind.App)]
    [InlineData(ItemKind.System)]
    [InlineData(ItemKind.Unaccounted)]
    [InlineData(ItemKind.Unlocated)]
    public void Only_user_files_and_other_folders_are_ever_deletable(ItemKind kind)
    {
        Assert.False(FileDeleter.IsDeletable(@"D:\Old Backups\2019", kind));
    }

    [Fact]
    public void Program_and_app_data_folders_get_an_extra_warning()
    {
        Assert.NotNull(FileDeleter.WarningFor(Sys + @"Program Files\NVIDIA Corporation"));
        Assert.NotNull(FileDeleter.WarningFor(Sys + @"Program Files (x86)\Old Game"));
        Assert.NotNull(FileDeleter.WarningFor(Sys + @"ProgramData\Some Vendor\x"));
        Assert.NotNull(FileDeleter.WarningFor(Roaming + @"\ROTK Launcher"));
        Assert.Null(FileDeleter.WarningFor(@"D:\Old Backups\2019"));
    }

    // ------------------------------------------------------------ tricks that resolve to somewhere protected

    [Fact]
    public void A_short_8dot3_name_of_a_protected_folder_is_refused()
    {
        var shortName = Links.ShortName(Sys + "Program Files");
        if (shortName == null) Assert.Skip("This drive doesn't create 8.3 short names.");

        Assert.Throws<InvalidOperationException>(() => FileDeleter.EnsureDeletable(shortName));
    }

    [Fact]
    public void A_junction_pointing_at_a_protected_folder_is_refused()
    {
        using var t = new TempDir();
        var link = t.P("looks-harmless");
        Links.Junction(link, Sys + "Windows");

        Assert.False(FileDeleter.IsProtected(link)); // the name alone looks fine...
        var ex = Assert.Throws<InvalidOperationException>(() => FileDeleter.EnsureDeletable(link)); // ...but it leads to Windows
        Assert.True(ex.Message.Contains("protected folder"), ex.Message);
    }

    [Fact]
    public void A_junction_to_an_ordinary_folder_is_refused_too()
    {
        using var t = new TempDir();
        var target = t.Dir("target");
        Links.Junction(t.P("link"), target);

        Assert.Throws<InvalidOperationException>(() => FileDeleter.EnsureDeletable(t.P("link")));
        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public void A_wildcard_never_reaches_the_shell()
    {
        using var t = new TempDir();
        t.File(@"keep\a.bin", 1000);
        t.File(@"keep2\b.bin", 1000);

        Assert.Throws<InvalidOperationException>(() => FileDeleter.Delete(IntPtr.Zero, t.P("*"), toRecycleBin: false, quiet: true));
        Assert.Throws<InvalidOperationException>(() => FileDeleter.Delete(IntPtr.Zero, t.P("kee?"), toRecycleBin: false, quiet: true));
        Assert.True(File.Exists(t.P("keep", "a.bin")));
        Assert.True(File.Exists(t.P("keep2", "b.bin")));
    }

    // ------------------------------------------------------------ real deletes, in a scratch folder

    [Fact]
    public void Permanent_delete_removes_the_folder_and_everything_in_it()
    {
        using var t = new TempDir();
        var target = t.Dir("Leftover");
        t.File(@"Leftover\a.bin", 50_000);
        t.File(@"Leftover\sub\deeper\b.bin", 10_000);
        File.SetAttributes(t.File(@"Leftover\readonly.txt", 100), FileAttributes.ReadOnly);
        File.SetAttributes(t.File(@"Leftover\hidden.txt", 100), FileAttributes.Hidden);

        var result = FileDeleter.Delete(IntPtr.Zero, target, toRecycleBin: false, quiet: true);

        Assert.Equal(DeleteResult.Done, result);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Delete_leaves_similarly_named_neighbours_alone()
    {
        using var t = new TempDir();
        var target = t.Dir("Target");
        t.File(@"Target\x.bin", 1000);
        var neighbours = new[] { t.File(@"Target2\x.bin", 1000), t.File(@"Target.bak\x.bin", 1000), t.File(@"Targe\x.bin", 1000), t.File("Target.txt", 1000) };

        FileDeleter.Delete(IntPtr.Zero, target, toRecycleBin: false, quiet: true);

        Assert.False(Directory.Exists(target));
        Assert.All(neighbours, n => Assert.True(File.Exists(n), n + " was deleted"));
    }

    [Fact]
    public void Deleting_a_folder_does_not_delete_through_a_junction_inside_it()
    {
        using var t = new TempDir();
        var precious = t.File(@"elsewhere\precious.bin", 20_000);
        var target = t.Dir("ToDelete");
        t.File(@"ToDelete\own.bin", 1000);
        Links.Junction(t.P("ToDelete", "shortcut-to-elsewhere"), t.P("elsewhere"));

        var result = FileDeleter.Delete(IntPtr.Zero, target, toRecycleBin: false, quiet: true);

        Assert.Equal(DeleteResult.Done, result);
        Assert.False(Directory.Exists(target));
        Assert.True(File.Exists(precious), "A file the junction pointed at was deleted.");
    }

    [Fact]
    public void Deleting_a_folder_keeps_hard_linked_copies_elsewhere()
    {
        using var t = new TempDir();
        var outside = t.File(@"elsewhere\data.bin", 30_000);
        var bytes = File.ReadAllBytes(outside);
        var target = t.Dir("ToDelete");
        Links.HardLink(t.P("ToDelete", "data.bin"), outside);

        FileDeleter.Delete(IntPtr.Zero, target, toRecycleBin: false, quiet: true);

        Assert.False(Directory.Exists(target));
        Assert.Equal(bytes, File.ReadAllBytes(outside));
    }

    [Fact]
    public void A_file_in_use_is_reported_as_partial_and_left_intact()
    {
        using var t = new TempDir();
        var target = t.Dir("Busy");
        t.File(@"Busy\free.bin", 1000);
        var busy = t.File(@"Busy\in-use.bin", 5000);

        DeleteResult result;
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = FileDeleter.Delete(IntPtr.Zero, target, toRecycleBin: false, quiet: true);

        Assert.NotEqual(DeleteResult.Done, result);
        Assert.True(File.Exists(busy));
    }

    [Fact]
    public void Deleting_a_folder_that_is_already_gone_is_a_no_op()
    {
        using var t = new TempDir();
        Assert.Equal(DeleteResult.Done, FileDeleter.Delete(IntPtr.Zero, t.P("never-existed"), toRecycleBin: false, quiet: true));
        Assert.True(Directory.Exists(t.Root));
    }
}
