using System.ComponentModel;
using System.Diagnostics;

namespace StorageViewer.Core;

public static class Uninstaller
{
    /// <summary>Starts the uninstall. Returns false if the user cancelled the Windows (UAC) prompt.</summary>
    public static bool Run(UninstallAction action)
    {
        try
        {
            var psi = action.Url != null
                ? new ProcessStartInfo(action.Url) { UseShellExecute = true }
                : new ProcessStartInfo(action.FileName!, action.Arguments ?? "") { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            return false;
        }
    }

    /// <summary>
    /// Opens File Explorer. With highlight=true it opens the parent folder with this folder selected,
    /// so it can be deleted or renamed right there; otherwise it opens the folder itself.
    /// </summary>
    public static void ShowInExplorer(string path, bool highlight) =>
        Process.Start(new ProcessStartInfo("explorer.exe", ExplorerArgs(path, highlight)) { UseShellExecute = true });

    internal static string ExplorerArgs(string path, bool highlight)
    {
        if (path.TrimEnd('\\').EndsWith("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
            return "shell:RecycleBinFolder"; // the raw folder isn't browsable; open the real Recycle Bin view
        if (highlight && path.TrimEnd('\\').Length > 3)
            return $"/select,\"{path.TrimEnd('\\')}\"";
        // A trailing backslash before the closing quote would escape it ("C:\" -> C:"), so keep drive roots bare.
        return path.TrimEnd('\\').Length <= 2 ? path : $"\"{path.TrimEnd('\\')}\"";
    }
}
