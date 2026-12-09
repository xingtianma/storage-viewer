using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace StorageViewer.Tests;

/// <summary>
/// Reads the app's source code and fails if it gains abilities it shouldn't have: network access,
/// registry writes, file writes or deletes outside the one delete path, extra privileges, or
/// actions that skip the confirmation step. These keep the app's risk surface what the README says it is.
/// </summary>
public class SafetyAuditTests
{
    private static readonly Dictionary<string, string> Sources = Repo.AppSources()
        .ToDictionary(p => Path.GetRelativePath(Repo.Root, p).Replace('\\', '/'), p => StripComments(File.ReadAllText(p)));

    private static string StripComments(string code)
    {
        code = Regex.Replace(code, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(code, @"(?<!:)//.*$", "", RegexOptions.Multiline); // keep "://" inside URLs
    }

    private static List<string> Uses(string pattern, params string[] allowedFiles) =>
        Sources.Where(kv => !allowedFiles.Contains(kv.Key) && Regex.IsMatch(kv.Value, pattern))
               .Select(kv => $"{kv.Key}: {Regex.Match(kv.Value, pattern).Value}").ToList();

    [Fact]
    public void Audit_covers_the_whole_app()
    {
        Assert.Contains("Core/DiskScanner.cs", Sources.Keys);
        Assert.Contains("Core/FileDeleter.cs", Sources.Keys);
        Assert.Contains("MainWindow.xaml.cs", Sources.Keys);
        Assert.True(Sources.Count >= 10, "Expected to find the app's sources.");
    }

    [Fact]
    public void The_app_never_uses_the_network()
    {
        Assert.Empty(Uses(@"\b(HttpClient|WebClient|WebRequest|HttpWebRequest|Socket|TcpClient|UdpClient|Dns\.|WebSocket|System\.Net\b)"));
        Assert.Empty(Uses(@"https?://"));
    }

    [Fact]
    public void The_app_never_writes_to_the_registry()
    {
        Assert.Empty(Uses(@"\.(SetValue|CreateSubKey|DeleteSubKey|DeleteSubKeyTree|DeleteValue|SetAccessControl)\s*\("));
        Assert.Empty(Uses(@"OpenSubKey\([^)]*,\s*(true|writable)"));
        Assert.Empty(Uses(@"RegistryKeyPermissionCheck\.ReadWrite|RegistryRights\.(Write|FullControl|SetValue)"));
    }

    [Fact]
    public void Only_the_delete_code_can_remove_files()
    {
        Assert.Empty(Uses(@"\b(File|Directory)\.(Delete|Move|Replace)\s*\(|\bFileSystem\.Delete|\.MoveTo\s*\(|\.Delete\s*\(\s*(true|recursive)"));
        Assert.Empty(Uses(@"\b(DeleteFileW?|RemoveDirectoryW?|MoveFileW?|MoveFileExW?)\b"));
        Assert.Empty(Uses(@"\bSHFileOperationW?\b|\bSHEmptyRecycleBinW?\b|IFileOperation", "Core/FileDeleter.cs"));
    }

    [Fact]
    public void The_app_never_writes_or_creates_files()
    {
        Assert.Empty(Uses(@"\bFile\.(Write|Append|Create|Copy|Open\b|SetAttributes|SetLastWriteTime|SetCreationTime)"));
        Assert.Empty(Uses(@"\bDirectory\.CreateDirectory|\bnew\s+StreamWriter|\bFileMode\.(Create|CreateNew|OpenOrCreate|Append|Truncate)|\bFileAccess\.(Write|ReadWrite)"));
    }

    [Fact]
    public void The_scanner_opens_folders_only_to_list_them()
    {
        var native = Sources["Core/Native.cs"];
        // No write/delete access rights are even defined.
        Assert.DoesNotMatch(@"GENERIC_WRITE|GENERIC_ALL|FILE_WRITE|FILE_APPEND|\bDELETE\b|WRITE_DAC|WRITE_OWNER", native);

        var opens = Regex.Matches(string.Concat(Sources.Values), @"Native\.CreateFileW\((?<args>[^;]*)\);").Select(m => m.Groups["args"].Value).ToList();
        Assert.NotEmpty(opens);
        foreach (var args in opens)
        {
            var access = args.Split(',')[1].Trim();
            Assert.True(access is "Native.FILE_LIST_DIRECTORY | Native.SYNCHRONIZE" or "0",
                $"CreateFileW asks for '{access}'; only listing (or no access, to resolve a path) is allowed.");
            Assert.Contains("OPEN_EXISTING", args); // never creates anything
        }
    }

    [Fact]
    public void The_only_extra_privilege_is_the_read_only_backup_privilege()
    {
        var privileges = Regex.Matches(string.Concat(Sources.Values), @"""(Se\w+Privilege)""").Select(m => m.Groups[1].Value).Distinct();
        Assert.Equal(new[] { "SeBackupPrivilege" }, privileges);
        Assert.DoesNotMatch(@"SeRestorePrivilege|SeTakeOwnershipPrivilege|SeDebugPrivilege", string.Concat(Sources.Values));
    }

    [Fact]
    public void The_app_starts_as_a_normal_user()
    {
        var manifest = XDocument.Load(Repo.PathOf("app.manifest"));
        var level = manifest.Descendants().Single(e => e.Name.LocalName == "requestedExecutionLevel").Attribute("level")!.Value;
        Assert.Equal("asInvoker", level);
    }

    [Fact]
    public void Programs_are_only_started_by_the_uninstaller_explorer_and_admin_relaunch()
    {
        Assert.Empty(Uses(@"Process\.Start|ProcessStartInfo|ShellExecute", "Core/Uninstaller.cs", "MainWindow.xaml.cs"));
        var main = Sources["MainWindow.xaml.cs"];
        // In the window, the only program it starts itself is its own exe (Run as administrator).
        Assert.Single(Regex.Matches(main, @"Process\.Start"));
        Assert.Matches(@"Process\.Start\(new ProcessStartInfo\(Environment\.ProcessPath!\)", main);
    }

    [Fact]
    public void Delete_is_checked_again_at_the_last_moment()
    {
        var deleter = Sources["Core/FileDeleter.cs"];
        var body = Method(deleter, "internal static DeleteResult Delete(");
        Assert.StartsWith("EnsureDeletable(path);", body.Trim());
        Assert.True(body.IndexOf("EnsureDeletable", StringComparison.Ordinal) < body.IndexOf("SHFileOperationW", StringComparison.Ordinal));
    }

    [Fact]
    public void Delete_in_the_window_needs_an_allowed_row_and_the_confirmation_dialog()
    {
        var click = Method(Sources["MainWindow.xaml.cs"], "private void Delete_Click(");
        Assert.Contains("CanDelete: true", click);
        int dialog = click.IndexOf("dialog.ShowDialog() != true", StringComparison.Ordinal);
        int delete = click.IndexOf("FileDeleter.Delete(", StringComparison.Ordinal);
        Assert.True(dialog >= 0 && delete > dialog, "FileDeleter.Delete must only run after the dialog was confirmed.");
        Assert.Single(Regex.Matches(string.Concat(Sources.Values), @"FileDeleter\.Delete\("));
    }

    [Fact]
    public void Uninstall_in_the_window_asks_first_and_defaults_to_cancel()
    {
        var click = Method(Sources["MainWindow.xaml.cs"], "private void Uninstall_Click(");
        int ask = click.IndexOf("MessageBox.Show", StringComparison.Ordinal);
        int run = click.IndexOf("Uninstaller.Run(", StringComparison.Ordinal);
        Assert.True(ask >= 0 && run > ask, "The uninstaller must only start after the confirmation.");
        Assert.Contains("MessageBoxResult.Cancel)", click);           // Enter/Esc picks Cancel
        Assert.Contains("if (answer != MessageBoxResult.OK) return;", click);
        Assert.Single(Regex.Matches(string.Concat(Sources.Values), @"Uninstaller\.Run\("));
    }

    [Fact]
    public void The_delete_dialog_defaults_to_the_recycle_bin_and_escape_cancels()
    {
        var xaml = XDocument.Load(Repo.PathOf("DeleteDialog.xaml"));
        var buttons = xaml.Descendants().Where(e => e.Name.LocalName == "Button").ToList();
        string? Attr(XElement b, string name) => b.Attribute(name)?.Value;

        var permanent = buttons.Single(b => Attr(b, "Click") == "Permanent_Click");
        var recycle = buttons.Single(b => Attr(b, "Click") == "Recycle_Click");
        var cancel = buttons.Single(b => Attr(b, "Click") == "Cancel_Click");

        Assert.NotEqual("True", Attr(permanent, "IsDefault"));
        Assert.Equal("True", Attr(recycle, "IsDefault"));
        Assert.Equal("True", Attr(cancel, "IsCancel"));
    }

    /// <summary>The body of the method whose signature starts with <paramref name="signature"/>.</summary>
    private static string Method(string code, string signature)
    {
        int start = code.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Couldn't find '{signature}'");
        int open = code.IndexOf('{', start), depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[(open + 1)..i];
        }
        throw new InvalidOperationException("Unbalanced braces");
    }
}
