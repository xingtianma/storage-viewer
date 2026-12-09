namespace StorageViewer.Tests;

/// <summary>Parsing launcher files and registry uninstall commands.</summary>
public class DiscoveryTests
{
    private static readonly string Pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    // ------------------------------------------------------------ Steam's VDF format

    [Fact]
    public void Parses_steam_libraryfolders()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"C:\\Program Files (x86)\\Steam"
                    "label"		""
                    "apps"
                    {
                        "228980"		"1234"
                    }
                }
                // a comment
                "1"
                {
                    "path"		"D:\\SteamLibrary"
                }
            }
            """;
        var lf = (Dictionary<string, object>)Vdf.Parse(vdf)["LibraryFolders"]; // keys are case-insensitive

        Assert.Equal(@"C:\Program Files (x86)\Steam", ((Dictionary<string, object>)lf["0"])["path"]);
        Assert.Equal(@"D:\SteamLibrary", ((Dictionary<string, object>)lf["1"])["path"]);
        Assert.Equal("1234", ((Dictionary<string, object>)((Dictionary<string, object>)lf["0"])["apps"])["228980"]);
    }

    [Fact]
    public void Parses_an_app_manifest()
    {
        const string acf = """
            "AppState"
            {
            	"appid"		"2507950"
            	"name"		"Delta Force"
            	"installdir"		"Delta Force"
            	"SizeOnDisk"		"238360076781"
            }
            """;
        var st = (Dictionary<string, object>)Vdf.Parse(acf)["AppState"];
        Assert.Equal("2507950", st["appid"]);
        Assert.Equal("Delta Force", st["installdir"]);
        Assert.Equal("238360076781", st["SizeOnDisk"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"")]
    [InlineData("{")]
    [InlineData("}}}}")]
    [InlineData("\"a\" {")]
    [InlineData("\"a\" { \"b\" ")]
    [InlineData("\"unterminated")]
    [InlineData("\"a\" \"b\\")]
    [InlineData("// only a comment")]
    public void Broken_vdf_files_do_not_crash(string text)
    {
        var ex = Record.Exception(() => Vdf.Parse(text));
        Assert.Null(ex);
    }

    [Fact]
    public async Task Random_garbage_never_crashes_or_hangs_the_vdf_parser()
    {
        var rng = new Random(42);
        const string alphabet = "\"{}\\/ \t\nab1";
        var ct = TestContext.Current.CancellationToken;
        var task = Task.Run(() =>
        {
            for (int i = 0; i < 5000; i++)
            {
                var chars = new char[rng.Next(0, 80)];
                for (int c = 0; c < chars.Length; c++) chars[c] = alphabet[rng.Next(alphabet.Length)];
                Vdf.Parse(new string(chars));
            }
        }, ct);
        await task.WaitAsync(TimeSpan.FromSeconds(30), ct); // TimeoutException if the parser hangs
    }

    // ------------------------------------------------------------ paths and commands from the registry

    [Theory]
    [InlineData(@"C:\Games\X\", @"C:\Games\X")]
    [InlineData("\"C:\\Games\\X\"", @"C:\Games\X")]
    [InlineData("C:/Games/X", @"C:\Games\X")]
    [InlineData(@"  C:\Games\X  ", @"C:\Games\X")]
    [InlineData(@"C:\Games\X\..\Y", @"C:\Games\Y")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"relative\path", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalizes_registry_paths(string? input, string? expected)
    {
        Assert.Equal(expected, Discovery.Norm(input));
    }

    [Fact]
    public void Expands_environment_variables_in_paths()
    {
        Assert.Equal(Local + @"\Thing", Discovery.Norm(@"%LOCALAPPDATA%\Thing"));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\uninst.exe\" /S", @"C:\Program Files\App\uninst.exe", "/S")]
    [InlineData(@"C:\Program Files\App\uninst.exe /S /x", @"C:\Program Files\App\uninst.exe", "/S /x")]
    [InlineData(@"C:\Games\unins000.exe", @"C:\Games\unins000.exe", "")]
    [InlineData("MsiExec.exe /X{1234}", "MsiExec.exe", "/X{1234}")]
    [InlineData("rundll32 something", null, "rundll32 something")]
    [InlineData("", null, "")]
    public void Splits_uninstall_commands_into_program_and_arguments(string cmd, string? file, string args)
    {
        var (f, a) = Discovery.ParseCommand(cmd);
        Assert.Equal(file, f);
        Assert.Equal(args, a);
    }

    [Theory]
    [InlineData("MsiExec.exe /I{6F1D-AB}", "/X{6F1D-AB}")]
    [InlineData("MsiExec.exe /i {6F1D-AB}", "/X{6F1D-AB}")]
    [InlineData("MsiExec.exe /X{6F1D-AB}", "/X{6F1D-AB}")]
    [InlineData("\"C:\\Windows\\System32\\msiexec.exe\" /I{6F1D-AB} /qb", "/X{6F1D-AB} /qb")]
    public void Msi_entries_run_the_uninstall_not_the_repair_screen(string cmd, string expectedArgs)
    {
        var action = Discovery.FromCommand(cmd, "d")!;
        Assert.Equal("msiexec.exe", action.FileName);
        Assert.Equal(expectedArgs, action.Arguments);
    }

    [Fact]
    public void Uninstall_commands_run_exactly_what_the_registry_says()
    {
        var action = Discovery.FromCommand("\"C:\\Program Files\\App\\uninstall.exe\" --mode=gui", "d")!;
        Assert.Equal(@"C:\Program Files\App\uninstall.exe", action.FileName);
        Assert.Equal("--mode=gui", action.Arguments);
        Assert.Null(action.Url);

        Assert.Null(Discovery.FromCommand(null, "d"));
        Assert.Null(Discovery.FromCommand("   ", "d"));
    }

    [Theory]
    [InlineData("\"C:\\Apps\\X\\x.exe\",0", @"C:\Apps\X\x.exe")]
    [InlineData(@"C:\Apps\X\x.exe,-101", @"C:\Apps\X\x.exe")]
    [InlineData(@"C:\Apps\X\x.ico", @"C:\Apps\X\x.ico")]
    [InlineData(@"C:\Apps\Jones, Inc\x.exe", @"C:\Apps\Jones, Inc\x.exe")]
    public void Cleans_icon_paths(string icon, string expected)
    {
        Assert.Equal(expected, Discovery.CleanIconPath(icon));
    }

    public static IEnumerable<object[]> SharedFolders() => new[]
    {
        @"C:\", @"D:\", Pf, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Profile,
        Path.GetDirectoryName(Profile)!, Local, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Local + @"\Programs", Profile + @"\Desktop", Profile + @"\Documents", Profile + @"\Downloads",
        Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\System32",
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles) + @"\Setup",
        Local + @"\Temp\installer", Pf + @"\WindowsApps\Some.App",
    }.Select(p => new object[] { p });

    /// <summary>A registry entry claiming one of these would swallow many unrelated apps' space.</summary>
    [Theory]
    [MemberData(nameof(SharedFolders))]
    public void Shared_folders_are_never_claimed_by_one_app(string path)
    {
        Assert.True(Discovery.IsTooBroad(path), path);
    }

    [Theory]
    [InlineData(@"\Vendor App")]
    [InlineData(@"\Programs\Some App")]
    public void A_specific_app_folder_can_be_claimed(string suffix)
    {
        Assert.False(Discovery.IsTooBroad(Pf + suffix));
        Assert.False(Discovery.IsTooBroad(Local + suffix));
    }
}

public class UninstallerTests
{
    [Theory]
    [InlineData(@"D:\Games\Old", true, "/select,\"D:\\Games\\Old\"")]
    [InlineData(@"D:\Games\Old\", true, "/select,\"D:\\Games\\Old\"")]
    [InlineData(@"D:\Jones, Inc\Thing", true, "/select,\"D:\\Jones, Inc\\Thing\"")]
    [InlineData(@"D:\Games\Old", false, "\"D:\\Games\\Old\"")]
    [InlineData(@"D:\", true, @"D:\")]
    [InlineData(@"D:\", false, @"D:\")]
    [InlineData(@"C:\$Recycle.Bin", true, "shell:RecycleBinFolder")]
    [InlineData(@"D:\$RECYCLE.BIN\", false, "shell:RecycleBinFolder")]
    public void Explorer_is_opened_on_the_right_folder(string path, bool highlight, string expected)
    {
        Assert.Equal(expected, Uninstaller.ExplorerArgs(path, highlight));
    }
}
