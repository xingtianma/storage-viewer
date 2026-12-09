# Storage Viewer

A Windows storage viewer that shows **everything** on a drive, including games installed through
Steam, Riot, Epic, GOG, Ubisoft Connect and HoYoPlay. Windows' own Settings → Storage either leaves
those out or gets their size wrong. The rows always add up to exactly the used space Windows reports,
and you can uninstall games and apps straight from the list.

## Run it

Paste this into PowerShell (Windows 10/11, nothing else needed):

```powershell
irm https://raw.githubusercontent.com/xingtianma/storage-viewer/main/run.ps1 | iex
```

[`run.ps1`](run.ps1) downloads `StorageViewer.exe` from the
[latest release](https://github.com/xingtianma/storage-viewer/releases/latest) into
`%LOCALAPPDATA%\StorageViewer`, checks it against the SHA-256 that GitHub publishes for the file, and
starts it. Later runs only download again when a new version is out. Nothing is installed; delete that
folder to remove it. To start it as administrator, run the line from an administrator PowerShell.

You can also download `StorageViewer.exe` from the releases page and run it directly.

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet run -c Release
```

To build the same standalone `.exe` the releases contain (includes the .NET runtime, about 70 MB):

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -o publish
```

## Releasing

Push a version tag. The [release workflow](.github/workflows/release.yml) builds the exe and
publishes it as a GitHub release, which the one-line command picks up automatically.

```powershell
git tag v1.0.1
git push origin v1.0.1
```

## How the numbers add up

1. **Measure the whole drive.** Every folder is listed in parallel with `GetFileInformationByHandleEx`.
   That gives each file's real allocated size, so compressed files, sparse files and cloud-only
   OneDrive files count the way Windows counts them. Hard links (common in `C:\Windows\WinSxS`) are
   counted once, and junctions and symlinks are not followed.
2. **Find the games and apps.** Launcher data is read directly:

   | Source | Where it looks | Uninstall |
   |---|---|---|
   | Steam | `libraryfolders.vdf` + `appmanifest_*.acf` (also counts workshop mods and shader cache) | `steam://uninstall/<id>` |
   | Riot | `ProgramData\Riot Games\Metadata\*.product_settings.yaml` | Riot Client `--uninstall-product` |
   | Epic | `ProgramData\Epic\...\Manifests\*.item` | Opens the Epic launcher (Epic has no direct uninstall link) |
   | GOG | `HKLM\SOFTWARE\GOG.com\Games` | The game's own `unins000.exe` |
   | Ubisoft | `HKLM\SOFTWARE\Ubisoft\Launcher\Installs` | `uplay://uninstall/<id>` |
   | HoYoPlay | `HKCU\Software\Cognosphere\HYP` | HoYoPlay `--uninstall_game` |
   | Everything else | Windows uninstall registry (HKLM 64/32-bit + HKCU) | The app's registered uninstaller |

3. **Assign every byte to exactly one row.** It goes to the deepest game or app whose folder contains
   it. Anything else goes to a named folder (Windows, Downloads, `AppData\Local\Google`,
   `Program Files\NVIDIA Corporation`, …).
4. **The remainder.** Space Windows counts as used that no folder listing shows (NTFS metadata,
   folders the scan can't read) becomes one *Unreadable & file-system overhead* row.

**Run as administrator** for a more complete scan. The app then turns on the read-only backup
privilege, so it can list protected folders like System Volume Information and WindowsApps.

## Notes

- **Show in Explorer** opens File Explorer with the folder highlighted in its parent folder, so you
  can delete or move it yourself.
- **Uninstall** (games and apps) always goes through the official uninstaller or launcher, after a
  confirmation. Click **Rescan** once the uninstaller finishes.
- **Delete** (leftover folders) asks whether to *Move to Recycle Bin* (undoable, but the space isn't
  freed until the bin is emptied) or *Delete permanently*. It uses the same delete engine as File
  Explorer. Delete only appears when:
  - the row is exactly one folder, and no game or app is installed inside it;
  - the folder isn't one Windows or other software depends on (Windows, Program Files roots,
    Downloads/Documents/Desktop, OneDrive, `AppData\…\Microsoft`, `Packages`, `Programs`, `Temp`,
    the Recycle Bin).

  Folders in Program Files, ProgramData or AppData show an extra warning first. The drive is
  rescanned automatically afterwards.
- The **Recycle Bin** row has an **Empty** button (Windows asks you to confirm).
- *Apps without a folder* lists installed apps that never told Windows where their files are (common
  for MSI installers). Their files are already counted in the folder rows. That tab shows the
  installer's own size estimate and isn't part of the total.
- Microsoft Store / Xbox apps show up as folders (for example *Microsoft Store apps*) but can't be
  uninstalled from here yet.

## Project layout

```
Core/DiskScanner.cs   parallel native drive walk
Core/Discovery.cs     launcher + registry detection, Steam VDF parser
Core/Analyzer.cs      assigns every byte to a row, builds the breakdown
Core/Uninstaller.cs   runs uninstallers / launcher links
Core/FileDeleter.cs   Recycle Bin / permanent delete, protected-folder rules
MainWindow.xaml(.cs)  UI
run.ps1               one-line launcher (downloads the latest release)
.github/workflows/    builds and publishes releases on version tags
```
