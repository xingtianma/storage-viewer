using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace StorageViewer.Tests;

/// <summary>Locates files in the repository (the tests read the app's sources and scripts).</summary>
internal static class Repo
{
    public static string Root { get; } = Find();

    private static string Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "StorageViewer.csproj"))) return d.FullName;
        throw new InvalidOperationException("Couldn't find the repository root (the folder with StorageViewer.csproj).");
    }

    public static string PathOf(string relative) => Path.Combine(Root, relative);

    public static string Read(string relative) => File.ReadAllText(PathOf(relative));

    /// <summary>The app's own C# sources (not the tests, not build output).</summary>
    public static IEnumerable<string> AppSources() =>
        Directory.EnumerateFiles(Root, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                var rel = Path.GetRelativePath(Root, p);
                return !rel.StartsWith("tests" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                       && !rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                       && !rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
}

/// <summary>
/// A scratch folder under %LOCALAPPDATA%\StorageViewerTests, removed afterwards.
/// (Not %TEMP%: the app refuses to delete anything inside the temp folder, by design.)
/// </summary>
internal sealed class TempDir : IDisposable
{
    public string Root { get; }

    public TempDir()
    {
        Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StorageViewerTests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Root);
    }

    public string P(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public string Dir(params string[] parts)
    {
        var p = P(parts);
        Directory.CreateDirectory(p);
        return p;
    }

    /// <summary>Writes a file of exactly <paramref name="bytes"/> bytes (random content, so it can't be compressed away).</summary>
    public string File(string relative, int bytes)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var data = new byte[bytes];
        new Random(bytes ^ relative.Length).NextBytes(data);
        System.IO.File.WriteAllBytes(p, data);
        return p;
    }

    public void Dispose() => Cleanup.Remove(Root);
}

internal static class Cleanup
{
    /// <summary>Removes a test folder: links first (never followed), then read-only flags, then the rest.</summary>
    public static void Remove(string root)
    {
        // Antivirus scanning of freshly written scripts and downloads can hold files open for a moment,
        // which leaves the folder non-empty on the first try; retry briefly.
        for (int attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
        {
            try
            {
                Prepare(root);
                Directory.Delete(root, recursive: true);
            }
            catch (Exception) when (attempt < 19) { Thread.Sleep(100); }
            catch { /* best effort; it's a scratch folder */ }
        }
    }

    // Walks the folder by hand so it can never step through a junction (some tests point one at C:\Windows).
    private static void Prepare(string dir)
    {
        foreach (var sub in Directory.GetDirectories(dir))
        {
            var info = new DirectoryInfo(sub);
            if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(sub); // removes the link itself, never what it points at
                continue;
            }
            Prepare(sub);
        }
        foreach (var f in Directory.GetFiles(dir)) System.IO.File.SetAttributes(f, FileAttributes.Normal);
    }
}

internal static class Links
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr reserved);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, char[] shortPath, uint size);

    /// <summary>Creates a directory junction (no admin rights needed).</summary>
    public static void Junction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        p.WaitForExit(15000);
        if (p.ExitCode != 0 || !Directory.Exists(link))
            throw new InvalidOperationException("mklink /J failed: " + p.StandardError.ReadToEnd());
    }

    public static void HardLink(string link, string existing)
    {
        if (!CreateHardLinkW(link, existing, IntPtr.Zero))
            throw new InvalidOperationException("CreateHardLink failed: " + Marshal.GetLastWin32Error());
    }

    /// <summary>Directory symlink; needs Developer Mode or admin, so callers skip when it fails.</summary>
    public static bool TrySymlink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The 8.3 short form of a path, or null if the volume doesn't generate short names.</summary>
    public static string? ShortName(string path)
    {
        var buf = new char[1024];
        uint n = GetShortPathNameW(path, buf, (uint)buf.Length);
        if (n == 0 || n >= buf.Length) return null;
        var s = new string(buf, 0, (int)n);
        return string.Equals(s, path, StringComparison.OrdinalIgnoreCase) ? null : s;
    }
}

/// <summary>An independent way to measure a file's size on disk (FILE_STANDARD_INFO), to check the scanner against.</summary>
internal static unsafe class OnDisk
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, void* buf, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_STANDARD_INFO
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    public static long AllocatedBytes(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        FILE_STANDARD_INFO info;
        if (!GetFileInformationByHandleEx(fs.SafeFileHandle, 1 /*FileStandardInfo*/, &info, (uint)sizeof(FILE_STANDARD_INFO)))
            throw new InvalidOperationException("GetFileInformationByHandleEx failed: " + Marshal.GetLastWin32Error());
        return info.AllocationSize;
    }
}

/// <summary>Temporarily denies the current user the right to list a folder.</summary>
internal sealed class DenyListing : IDisposable
{
    private readonly DirectoryInfo _dir;
    private readonly FileSystemAccessRule _rule;

    public DenyListing(string path)
    {
        _dir = new DirectoryInfo(path);
        _rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory | FileSystemRights.ReadData,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
        var acl = _dir.GetAccessControl();
        acl.AddAccessRule(_rule);
        _dir.SetAccessControl(acl);
    }

    public void Dispose()
    {
        var acl = _dir.GetAccessControl();
        acl.RemoveAccessRule(_rule);
        _dir.SetAccessControl(acl);
    }
}
