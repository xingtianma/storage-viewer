namespace StorageViewer.Core;

public enum ItemKind { Game, App, System, UserFiles, Other, Unaccounted, Unlocated }

/// <summary>How to uninstall something: either run a command or open a launcher URL.</summary>
public sealed class UninstallAction
{
    public string? FileName { get; init; }
    public string? Arguments { get; init; }
    public string? Url { get; init; }
    /// <summary>Shown in the confirmation dialog.</summary>
    public required string Description { get; init; }
    /// <summary>Shown after the action is launched (e.g. steps to finish in a launcher).</summary>
    public string? AfterNote { get; init; }
}

/// <summary>A game or app found through a launcher or the Windows uninstall registry.</summary>
public sealed class InstalledItem
{
    public required string Name { get; set; }
    public required string Source { get; init; }
    public ItemKind Kind { get; set; } = ItemKind.App;
    /// <summary>Folders that belong to this item. The first one is its install folder.</summary>
    public List<string> Paths { get; } = new();
    public UninstallAction? Uninstall { get; set; }
    /// <summary>Size the installer or launcher claims (may be missing or stale).</summary>
    public long ReportedBytes { get; set; }
    public string? Publisher { get; set; }
    public string? MainPath => Paths.Count > 0 ? Paths[0] : null;
}

/// <summary>One row of the final breakdown.</summary>
public sealed class BreakdownEntry
{
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public required string Source { get; init; }
    public required ItemKind Kind { get; init; }
    public long Bytes { get; init; }
    public string? FolderPath { get; init; }
    /// <summary>True when the row is exactly FolderPath (so Explorer can highlight it in its parent folder).</summary>
    public bool IsExactFolder { get; init; }
    /// <summary>True when the folder can safely be offered for deletion from the app.</summary>
    public bool CanDelete { get; init; }
    public InstalledItem? Item { get; init; }
}

public sealed class Breakdown
{
    public required string DriveRoot { get; init; }
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes => TotalBytes - FreeBytes;
    public long ScannedBytes { get; init; }
    public int DeniedFolders { get; init; }
    public bool Elevated { get; init; }
    public TimeSpan Elapsed { get; init; }
    /// <summary>Rows that together add up to UsedBytes.</summary>
    public required List<BreakdownEntry> Entries { get; init; }
    /// <summary>Installed apps whose folder is unknown; shown separately, not part of the sum.</summary>
    public required List<BreakdownEntry> Unlocated { get; init; }
}

public static class Fmt
{
    public static string Bytes(long b)
    {
        if (b < 1024) return $"{b} B";
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        double v = b / 1024.0;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        string num = i >= 2 ? (v < 10 ? v.ToString("0.00") : v.ToString("0.0")) : v.ToString("0");
        return $"{num} {units[i]}";
    }
}
