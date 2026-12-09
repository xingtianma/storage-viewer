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
    public static void ShowInExplorer(string path, bool highlight)
    {
        string args;
        if (path.EndsWith("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
            args = "shell:RecycleBinFolder"; // the raw folder isn't browsable; open the real Recycle Bin view
        else if (highlight && path.TrimEnd('\\').Length > 3)
            args = $"/select,\"{path.TrimEnd('\\')}\"";
        else
            args = $"\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }
}
