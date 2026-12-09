using System.Diagnostics;
using System.Windows.Automation;

namespace StorageViewer.Tests;

/// <summary>
/// The real thing on this computer: the same pipeline the window runs, on every fixed drive, and
/// the app itself started and read through UI Automation. Read-only: nothing is deleted or uninstalled.
/// </summary>
/// <summary>
/// Whole-drive scans run one at a time, after the other tests: two at once just fight over the disk
/// (a CI runner's C: holds millions of files and takes minutes to scan).
/// </summary>
[CollectionDefinition(nameof(RealDriveCollection), DisableParallelization = true)]
public class RealDriveCollection { }

[Trait("Category", "Integration")]
[Collection(nameof(RealDriveCollection))]
public class EndToEndTests
{
    public static IEnumerable<object[]> FixedDrives() =>
        DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).Select(d => new object[] { d.RootDirectory.FullName });

    [Theory]
    [MemberData(nameof(FixedDrives))]
    public void Real_drive_rows_add_up_and_delete_is_only_offered_where_safe(string drive)
    {
        var b = Analyzer.AnalyzeDrive(drive, Native.IsElevated(), new ScanProgress(), TestContext.Current.CancellationToken);
        long sum = b.Entries.Sum(e => e.Bytes);

        Assert.NotEmpty(b.Entries);
        Assert.All(b.Entries, e => Assert.True(e.Bytes >= 0, $"{e.Name} is negative"));
        if (b.ScannedBytes <= b.UsedBytes)
            Assert.Equal(b.UsedBytes, sum);
        else // files removed while the scan ran; must be tiny
            Assert.True(b.ScannedBytes - b.UsedBytes < b.UsedBytes / 200, $"Scan saw {b.ScannedBytes - b.UsedBytes:N0} bytes more than used");

        var itemPaths = b.Entries.Where(e => e.Item != null).SelectMany(e => e.Item!.Paths).ToList();
        foreach (var e in b.Entries.Where(e => e.CanDelete))
        {
            Assert.True(e.Kind is ItemKind.UserFiles or ItemKind.Other, e.Name);
            Assert.True(e.IsExactFolder, e.Name);
            Assert.Null(e.Item);
            Assert.False(FileDeleter.IsProtected(e.FolderPath!), e.FolderPath);
            Assert.DoesNotContain(itemPaths, p => p.StartsWith(e.FolderPath!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        if (string.Equals(drive, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
        {
            var windows = b.Entries.Single(e => e.Name == "Windows");
            Assert.Equal(ItemKind.System, windows.Kind);
            Assert.False(windows.CanDelete);
            Assert.True(windows.Bytes > 1L << 30, "The Windows folder should be several GB.");
        }
    }

    [Fact]
    public void Discovered_games_and_apps_point_at_real_specific_folders()
    {
        var items = Discovery.DiscoverAll(out var unlocated);
        string[] neverOwnedByOneApp =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!,
        };

        Assert.Equal(items.Count, items.Select(i => i.MainPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var item in items)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Name));
            Assert.True(Path.IsPathFullyQualified(item.MainPath!), item.MainPath);
            Assert.True(Directory.Exists(item.MainPath), $"{item.Name}: {item.MainPath} doesn't exist");
            Assert.True(item.MainPath!.TrimEnd('\\').Length > 2, $"{item.Name} claims a whole drive");
            Assert.DoesNotContain(item.MainPath, neverOwnedByOneApp, StringComparer.OrdinalIgnoreCase);
            if (item.Source == "Installed app") Assert.False(Discovery.IsTooBroad(item.MainPath), $"{item.Name}: {item.MainPath}");
            if (item.Uninstall is { } u) AssertSaneUninstall(item.Name, u);
        }
        Assert.All(unlocated, u => Assert.Equal(ItemKind.Unlocated, u.Kind));
    }

    private static void AssertSaneUninstall(string name, UninstallAction u)
    {
        Assert.False(string.IsNullOrWhiteSpace(u.Description));
        if (u.Url != null)
            Assert.True(u.Url.StartsWith("steam://uninstall/") || u.Url.StartsWith("uplay://uninstall/") || u.Url == "com.epicgames.launcher://",
                $"{name}: unexpected launcher link {u.Url}");
        else
            Assert.False(string.IsNullOrWhiteSpace(u.FileName), $"{name}: uninstall has neither a link nor a program");
    }
}

/// <summary>Starts the real app (the build output, or the exe in STORAGEVIEWER_EXE) and checks it works.</summary>
[Trait("Category", "UI")]
[Collection(nameof(RealDriveCollection))]
public class AppSmokeTests
{
    private static string AppExe()
    {
        var env = Environment.GetEnvironmentVariable("STORAGEVIEWER_EXE");
        if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Repo.PathOf(Path.Combine("bin", config, "net8.0-windows", "StorageViewer.exe"));
    }

    [Fact]
    public void The_app_opens_scans_the_system_drive_and_the_rows_add_up()
    {
        var exe = AppExe();
        Assert.True(File.Exists(exe), "App not built: " + exe);

        using var app = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })!;
        try
        {
            var window = WaitFor(TimeSpan.FromSeconds(60), () =>
                AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
                    new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id),
                    new PropertyCondition(AutomationElement.NameProperty, "Storage Viewer"))));

            // The window starts by scanning the system drive; the footer reports the result.
            var footerText = WaitFor(TimeSpan.FromMinutes(25), () =>
            {
                Assert.False(app.HasExited, $"The app exited (code {(app.HasExited ? app.ExitCode : 0)}) before finishing the scan.");
                var footer = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "FooterText"));
                var text = footer?.Current.Name;
                return text != null && text.Contains("add up to") ? text : null;
            });

            Assert.Contains("exactly the used space Windows reports", footerText);

            var list = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "ItemsList"));
            Assert.NotNull(list);
            var rows = list.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            Assert.True(rows.Count > 0, "The list has no rows.");

            // Closing the window ends the process promptly (no hang, no leftover background work).
            ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
            Assert.True(app.WaitForExit(15_000), "The app didn't exit after its window was closed.");
            Assert.Equal(0, app.ExitCode);
        }
        finally
        {
            if (!app.HasExited) app.Kill(entireProcessTree: true);
        }
    }

    private static T WaitFor<T>(TimeSpan timeout, Func<T?> probe) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (probe() is { } found) return found;
            Thread.Sleep(250);
        }
        throw new TimeoutException($"Gave up after {timeout.TotalSeconds:0}s.");
    }
}
