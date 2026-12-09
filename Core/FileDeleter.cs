using System.IO;
using System.Runtime.InteropServices;

namespace StorageViewer.Core;

public enum DeleteResult { Done, Cancelled, Partial }

/// <summary>
/// Deletes a folder through the Windows shell (the same engine File Explorer uses), so you get
/// the normal Recycle Bin behaviour, progress window and "file in use" prompts.
/// Refuses folders Windows or other software depends on.
/// </summary>
public static class FileDeleter
{
    private static readonly HashSet<string> KnownUserFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music", "Favorites",
        "Saved Games", "Contacts", "Links", "Searches", "3D Objects", "OneDrive",
    };

    private static readonly HashSet<string> SystemTopFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Windows.old", "System Volume Information", "Recovery", "Boot", "PerfLogs", "Config.Msi",
    };

    private static readonly HashSet<string> ProtectedProgramFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsApps", "ModifiableWindowsApps", "Common Files", "Microsoft", "Windows Defender",
        "Windows Defender Advanced Threat Protection", "Windows NT", "WindowsPowerShell", "Windows Mail",
        "Windows Media Player", "Windows Photo Viewer", "Windows Sidebar", "Windows Security", "Internet Explorer",
        "Package Cache", "Reference Assemblies", "MSBuild", "dotnet", "Microsoft Update Health Tools",
    };

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Folders the app will never delete.</summary>
    public static bool IsProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Unsafe) >= 0) return true;
        string full;
        try
        {
            path = StripLongPrefix(path);
            if (!Path.IsPathFullyQualified(path)) return true;   // relative paths depend on the current folder
            full = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch { return true; }
        var root = Path.GetPathRoot(full);
        if (root == null || full.Length <= root.TrimEnd('\\').Length) return true; // drive root

        var s = full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (s.Length == 0) return true;
        if (s.Any(seg => seg.StartsWith('$'))) return true;                     // $Recycle.Bin, $WinREAgent, ...
        if (SystemTopFolders.Contains(s[0])) return true;

        if (Eq(s[0], "Users"))
        {
            if (s.Length <= 2) return true;                                      // C:\Users, C:\Users\you
            if (s[2].StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)) return true; // would delete from the cloud too
            if (s.Length == 3 && KnownUserFolders.Contains(s[2])) return true;   // Downloads, Documents, ...
            if (Eq(s[2], "AppData"))
            {
                if (s.Length <= 4) return true;                                  // AppData, AppData\Local
                // Windows & Store app data, the shared per-user apps folder, and the temp folder itself
                if (Eq(s[4], "Microsoft") || Eq(s[4], "Packages") || Eq(s[4], "Programs") || Eq(s[4], "Temp")) return true;
            }
        }

        if (Eq(s[0], "Program Files") || Eq(s[0], "Program Files (x86)") || Eq(s[0], "ProgramData"))
        {
            if (s.Length == 1) return true;
            if (ProtectedProgramFolders.Contains(s[1])) return true;
        }

        // Never delete the folder this app is running from.
        var self = AppContext.BaseDirectory.TrimEnd('\\');
        if (Eq(self, full) || self.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    public static bool IsDeletable(string path, ItemKind kind) =>
        kind is ItemKind.UserFiles or ItemKind.Other && !IsProtected(path);

    // '*' and '?' would make the shell delete every match; '\0' would let one string name several paths.
    // None of these can appear in a real folder name.
    private static readonly char[] Unsafe = { '*', '?', '\0', '"', '<', '>', '|' };

    private static string StripLongPrefix(string p) =>
        p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + p[8..]
        : p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal) ? p[4..]
        : p;

    /// <summary>
    /// The folder's real location: resolves 8.3 short names, junctions and symlinks.
    /// Null if the folder doesn't exist or can't be opened.
    /// </summary>
    internal static string? RealPath(string path)
    {
        using var h = Native.CreateFileW(path, 0, Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING,
            Native.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid) return null;
        var buf = new char[32768];
        uint n = Native.GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
        if (n == 0 || n >= buf.Length) return null;
        return StripLongPrefix(new string(buf, 0, (int)n));
    }

    /// <summary>The last check before anything is deleted. Throws if the folder must not be deleted.</summary>
    internal static void EnsureDeletable(string path)
    {
        if (IsProtected(path)) throw new InvalidOperationException($"{path} is a protected folder and can't be deleted from here.");
        if (!Directory.Exists(path)) return;
        // Check where the path really leads too, so a short name or link can't sneak past the name checks.
        var real = RealPath(path) ?? throw new InvalidOperationException($"Couldn't verify where {path} leads, so it wasn't deleted.");
        if (IsProtected(real)) throw new InvalidOperationException($"{path} leads to {real}, a protected folder, so it can't be deleted from here.");
        if (new DirectoryInfo(path).LinkTarget != null) // junction or symlink (not cloud placeholders)
            throw new InvalidOperationException($"{path} is a link to another folder, so it wasn't deleted.");
    }

    /// <summary>An extra caution shown in the delete dialog, if this kind of folder needs one.</summary>
    public static string? WarningFor(string path)
    {
        if (path.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\ProgramData\", StringComparison.OrdinalIgnoreCase))
            return "This folder may belong to an installed program or driver that Windows doesn't list. " +
                   "Deleting it can break that program. If the program is still installed, uninstalling it is safer.";
        if (path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase))
            return "This is app data: settings, caches, logins, and sometimes game saves. " +
                   "If the app is still installed, it will lose these and may recreate the folder next time it runs.";
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    private const uint FO_DELETE = 3;
    private const ushort FOF_NOCONFIRMATION = 0x0010; // we already asked
    private const ushort FOF_ALLOWUNDO = 0x0040;      // send to Recycle Bin
    private const ushort FOF_WANTNUKEWARNING = 0x4000; // warn if too big for the Recycle Bin
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOERRORUI = 0x0400;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    /// <summary>Empties the Recycle Bin on one drive. Windows shows its own confirmation.</summary>
    public static bool EmptyRecycleBin(IntPtr ownerWindow, string driveRoot) =>
        SHEmptyRecycleBinW(ownerWindow, driveRoot, 0) == 0;

    public static DeleteResult Delete(IntPtr ownerWindow, string path, bool toRecycleBin) =>
        Delete(ownerWindow, path, toRecycleBin, quiet: false);

    /// <param name="quiet">No progress window or error dialogs (used by the tests).</param>
    internal static DeleteResult Delete(IntPtr ownerWindow, string path, bool toRecycleBin, bool quiet)
    {
        EnsureDeletable(path);
        if (!Directory.Exists(path)) return DeleteResult.Done;

        var op = new SHFILEOPSTRUCT
        {
            hwnd = ownerWindow,
            wFunc = FO_DELETE,
            pFrom = path + "\0", // must be double-null-terminated; the marshaller adds the second one
            fFlags = (ushort)(FOF_NOCONFIRMATION
                              | (toRecycleBin ? FOF_ALLOWUNDO | FOF_WANTNUKEWARNING : 0)
                              | (quiet ? FOF_SILENT | FOF_NOERRORUI : 0)),
        };
        int rc = SHFileOperationW(ref op);

        if (!Directory.Exists(path)) return DeleteResult.Done;
        if (op.fAnyOperationsAborted || rc == 0x4C7 /*ERROR_CANCELLED*/) return DeleteResult.Cancelled;
        return DeleteResult.Partial; // some files were in use or access was denied
    }
}
