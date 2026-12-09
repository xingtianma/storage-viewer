using System.IO;

namespace StorageViewer.Core;

/// <summary>
/// Turns the scanned folder tree into rows that add up to the drive's used space.
/// Every byte the scan found is given to exactly one row:
///   - the deepest game/app whose folder contains it, or otherwise
///   - a named folder group (Windows, Downloads, AppData\Local\Google, ...).
/// Whatever Windows reports as used but the scan couldn't see becomes one final row.
/// </summary>
public static class Analyzer
{
    private const long SmallGroupBytes = 64L * 1024 * 1024;
    private const long RootFileMinBytes = 256L * 1024 * 1024;

    private sealed class Group
    {
        public required string Key, Path, Parent, Name, Source;
        public ItemKind Kind;
        public long Bytes;
        /// <summary>Row is only the files directly in Path, not the whole folder.</summary>
        public bool Loose;
        /// <summary>A game/app lives somewhere inside this folder (so deleting it would take that too).</summary>
        public bool HasNested;
    }

    /// <summary>The whole pipeline for one drive: find games/apps, scan, and build the rows.</summary>
    public static Breakdown AnalyzeDrive(string driveRoot, bool elevated, ScanProgress progress, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = Discovery.DiscoverAll(out var unlocated);
        var info = new DriveInfo(driveRoot);
        bool ntfs = string.Equals(info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        var tree = DiskScanner.Scan(driveRoot, ntfs, progress, ct, out int denied);
        // Re-read free space after the scan so the totals match the moment we finished.
        info = new DriveInfo(driveRoot);
        return Build(driveRoot, tree, items, unlocated, info.TotalSize, info.TotalFreeSpace, denied, sw.Elapsed, elevated);
    }

    public static Breakdown Build(string driveRoot, DirNode root, IReadOnlyList<InstalledItem> items,
        IReadOnlyList<InstalledItem> unlocatedApps, long totalBytes, long freeBytes, int deniedFolders,
        TimeSpan elapsed, bool elevated)
    {
        var entries = new List<BreakdownEntry>();
        var unlocated = new List<BreakdownEntry>();

        // 1. Pin each game/app onto its folder(s) in the tree.
        var located = new List<(InstalledItem Item, string Path)>();
        foreach (var item in items)
        {
            if (item.MainPath == null || !OnDrive(item.MainPath, driveRoot)) continue;
            string? displayPath = null;
            foreach (var p in item.Paths)
            {
                var node = Find(root, driveRoot, p);
                if (node != null && node != root && node.Owner == null)
                {
                    node.Owner = item;
                    displayPath ??= PathOf(node); // real on-disk casing (registry paths are often lowercase)
                }
            }
            if (displayPath != null) located.Add((item, displayPath));
            else unlocated.Add(UnlocatedEntry(item, "Its folder couldn't be read by the scan"));
        }

        // 2. Walk the tree, handing out every folder's files to an owner or a folder group.
        var owned = new Dictionary<InstalledItem, long>();
        var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(DirNode Node, string Path, InstalledItem? Owner, Group? Group)>();
        if (root.Children != null)
            foreach (var c in root.Children) stack.Push((c, driveRoot + c.Name, c.Owner, null));

        while (stack.Count > 0)
        {
            var (node, path, owner, group) = stack.Pop();
            if (owner != null)
            {
                owned[owner] = owned.GetValueOrDefault(owner) + node.FileBytes;
            }
            else
            {
                if (group == null)
                {
                    var segs = path[driveRoot.Length..].Split('\\');
                    if (segs.Length >= TargetDepth(segs)) group = GetGroup(groups, path, segs, false);
                    else if (node.FileBytes > 0) GetGroup(groups, path, segs, true).Bytes += node.FileBytes;
                }
                if (group != null) group.Bytes += node.FileBytes;
            }

            if (node.Children != null)
                foreach (var c in node.Children)
                {
                    if (owner == null && c.Owner != null && group != null) group.HasNested = true;
                    stack.Push((c, path + "\\" + c.Name, c.Owner ?? owner, group));
                }
        }

        foreach (var (item, path) in located)
        {
            entries.Add(new BreakdownEntry
            {
                Name = item.Name,
                Detail = path,
                Source = item.Source,
                Kind = item.Kind,
                Bytes = owned.GetValueOrDefault(item),
                FolderPath = path,
                IsExactFolder = true,
                Item = item,
            });
        }

        // 3. Folder groups; fold tiny sibling groups together so the list stays readable.
        foreach (var bucket in groups.Values.Where(g => g.Bytes > 0)
                     .GroupBy(g => g.Bytes < SmallGroupBytes ? g.Parent : g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var list = bucket.ToList();
            if (list.Count == 1)
            {
                var g = list[0];
                entries.Add(new BreakdownEntry
                {
                    Name = g.Name,
                    Detail = g.HasNested && !g.Loose ? g.Path + "  (excluding the games/apps inside, listed separately)" : g.Path,
                    Source = g.Source,
                    Kind = g.Kind,
                    Bytes = g.Bytes,
                    FolderPath = g.Path,
                    IsExactFolder = !g.Loose,
                    // Only offer Delete when the row is exactly this folder and nothing else lives inside it.
                    CanDelete = !g.Loose && !g.HasNested && FileDeleter.IsDeletable(g.Path, g.Kind),
                });
            }
            else
            {
                var parent = list[0].Parent;
                entries.Add(new BreakdownEntry
                {
                    Name = $"{list.Count} smaller folders in {DisplayName(parent, driveRoot)}",
                    Detail = parent,
                    Source = list[0].Source,
                    Kind = list[0].Kind,
                    Bytes = list.Sum(g => g.Bytes),
                    FolderPath = parent,
                });
            }
        }

        // 4. Files sitting directly in the drive root (pagefile.sys, hiberfil.sys, ...).
        long smallRootFiles = 0;
        int smallRootCount = 0;
        foreach (var (name, bytes) in root.Files ?? new())
        {
            var label = name.ToLowerInvariant() switch
            {
                "pagefile.sys" => "Page file (virtual memory)",
                "hiberfil.sys" => "Hibernation file",
                "swapfile.sys" => "Swap file",
                "dumpstack.log.tmp" => "Crash dump log",
                _ => null,
            };
            if (label != null || bytes >= RootFileMinBytes)
                entries.Add(new BreakdownEntry
                {
                    Name = label ?? name,
                    Detail = driveRoot + name,
                    Source = label != null ? "Windows" : "File",
                    Kind = label != null ? ItemKind.System : ItemKind.Other,
                    Bytes = bytes,
                });
            else { smallRootFiles += bytes; smallRootCount++; }
        }
        if (smallRootFiles > 0)
            entries.Add(new BreakdownEntry
            {
                Name = $"{smallRootCount} other files in {driveRoot}",
                Detail = driveRoot,
                Source = "File",
                Kind = ItemKind.Other,
                Bytes = smallRootFiles,
                FolderPath = driveRoot,
            });

        // 5. The part Windows counts as used that no folder listing shows.
        long used = totalBytes - freeBytes;
        long unaccounted = used - root.TotalBytes;
        if (unaccounted > 0)
            entries.Add(new BreakdownEntry
            {
                Name = "Unreadable & file-system overhead",
                Detail = elevated
                    ? "NTFS metadata (the $MFT, journal) and anything locked against even administrators"
                    : $"Protected folders ({deniedFolders:N0} couldn't be read) plus NTFS metadata. Run as administrator to shrink this",
                Source = "Windows",
                Kind = ItemKind.Unaccounted,
                Bytes = unaccounted,
            });

        foreach (var app in unlocatedApps)
            unlocated.Add(UnlocatedEntry(app, "Its installer didn't register a folder, so its files are counted under the folder they live in"));

        entries.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        unlocated.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));

        return new Breakdown
        {
            DriveRoot = driveRoot,
            TotalBytes = totalBytes,
            FreeBytes = freeBytes,
            ScannedBytes = root.TotalBytes,
            DeniedFolders = deniedFolders,
            Elevated = elevated,
            Elapsed = elapsed,
            Entries = entries,
            Unlocated = unlocated,
        };
    }

    private static BreakdownEntry UnlocatedEntry(InstalledItem item, string why) => new()
    {
        Name = item.Name,
        Detail = (item.ReportedBytes > 0 ? $"Installer reports {Fmt.Bytes(item.ReportedBytes)}. " : "") + why,
        Source = item.Source,
        Kind = ItemKind.Unlocated,
        Bytes = item.ReportedBytes,
        FolderPath = item.MainPath != null && Directory.Exists(item.MainPath) ? item.MainPath : null,
        Item = item,
    };

    private static bool OnDrive(string path, string driveRoot) =>
        string.Equals(Path.GetPathRoot(path), driveRoot, StringComparison.OrdinalIgnoreCase);

    private static DirNode? Find(DirNode root, string driveRoot, string path)
    {
        if (!OnDrive(path, driveRoot)) return null;
        var node = root;
        foreach (var seg in path[driveRoot.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Child(seg);
            if (node == null) return null;
        }
        return node;
    }

    private static readonly string SystemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

    private static bool SystemDrive(string path) =>
        string.Equals(Path.GetPathRoot(path), SystemRoot, StringComparison.OrdinalIgnoreCase);

    private static string PathOf(DirNode node)
    {
        var parts = new List<string>();
        for (var n = node; n.Parent != null; n = n.Parent) parts.Add(n.Name);
        parts.Reverse();
        var root = node;
        while (root.Parent != null) root = root.Parent;
        return root.Name + string.Join('\\', parts);
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemRoot(string top) =>
        Eq(top, "Windows") || top.StartsWith('$') || Eq(top, "System Volume Information") || Eq(top, "Recovery")
        || Eq(top, "Windows.old") || Eq(top, "PerfLogs") || Eq(top, "Config.Msi");

    /// <summary>How deep below the root a leftover folder gets its own row.</summary>
    private static int TargetDepth(string[] s)
    {
        if (IsSystemRoot(s[0])) return 1;                               // C:\Windows
        if (Eq(s[0], "Users"))
        {
            if (s.Length < 2) return 2;
            if (Eq(s[1], "Public") || Eq(s[1], "Default") || Eq(s[1], "All Users") || Eq(s[1], "Default User")) return 2;
            if (s.Length >= 3 && Eq(s[2], "AppData")) return 5;          // C:\Users\you\AppData\Local\Google
            return 3;                                                    // C:\Users\you\Downloads
        }
        return 2;                                                        // C:\Program Files\NVIDIA Corporation
    }

    private static Group GetGroup(Dictionary<string, Group> groups, string path, string[] s, bool looseFiles)
    {
        string key = looseFiles ? path + "|files" : path;
        if (groups.TryGetValue(key, out var g)) return g;

        string top = s[0];
        bool programFolder = Eq(top, "Program Files") || Eq(top, "Program Files (x86)") || Eq(top, "ProgramData");
        // On a secondary drive, plain top-level folders (D:\Videos, D:\Downloads) are the user's own files.
        bool userFolder = Eq(top, "Users") || (!SystemDrive(path) && !programFolder);
        ItemKind kind = IsSystemRoot(top) ? ItemKind.System : userFolder ? ItemKind.UserFiles : ItemKind.Other;
        string last = s[^1];
        string name, source;

        if (looseFiles)
        {
            name = $"Loose files in {last}";
            source = kind == ItemKind.UserFiles ? "Your files" : "Folder";
        }
        else if (s.Length == 1)
        {
            (name, source) = top.ToLowerInvariant() switch
            {
                "windows" => ("Windows", "Windows"),
                "system volume information" => ("System Restore points & shadow copies", "Windows"),
                "$recycle.bin" => ("Recycle Bin", "Windows"),
                "windows.old" => ("Previous Windows install (Windows.old)", "Windows"),
                "recovery" => ("Windows recovery files", "Windows"),
                "$winreagent" => ("Windows update recovery files", "Windows"),
                "$windows.~bt" or "$windows.~ws" => ("Windows upgrade files", "Windows"),
                "config.msi" => ("Installer rollback files", "Windows"),
                _ => (top, "Folder"),
            };
            if (Eq(top, "$Recycle.Bin")) kind = ItemKind.Other;
        }
        else if (Eq(top, "Users"))
        {
            if (s.Length == 2) { name = $"{last} (shared user files)"; source = "Your files"; }
            else if (s.Length >= 5 && Eq(s[2], "AppData")) { name = last; source = $"AppData\\{s[3]}"; }
            else { name = last; source = "Your files"; }
        }
        else if (Eq(top, "ProgramData")) { name = last; source = "ProgramData"; }
        else if (Eq(top, "Program Files") || Eq(top, "Program Files (x86)"))
        {
            name = Eq(last, "WindowsApps") ? "Microsoft Store apps" : last;
            source = top;
        }
        else { name = last; source = kind == ItemKind.UserFiles ? "Your files" : "Folder"; }

        g = new Group
        {
            Key = key,
            Path = path,
            Parent = looseFiles ? path : Path.GetDirectoryName(path) ?? path,
            Name = name,
            Source = source,
            Kind = kind,
            Loose = looseFiles,
        };
        groups[key] = g;
        return g;
    }

    private static string DisplayName(string path, string driveRoot)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? driveRoot : name;
    }
}
