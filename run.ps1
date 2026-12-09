# Storage Viewer launcher
#
#   irm https://raw.githubusercontent.com/xingtianma/storage-viewer/main/run.ps1 | iex
#
# Downloads StorageViewer.exe from the latest GitHub release into
# %LOCALAPPDATA%\StorageViewer (only when there is a newer version than the one
# already there) and starts it. Nothing is installed; delete that folder to remove it.
# Run the line from an administrator PowerShell to start the app elevated.

& {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'   # the progress bar makes downloads very slow in Windows PowerShell 5.1
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo    = 'xingtianma/storage-viewer'
    $api     = "https://api.github.com/repos/$repo/releases/latest"
    $direct  = "https://github.com/$repo/releases/latest/download/StorageViewer.exe"
    $dir     = Join-Path $env:LOCALAPPDATA 'StorageViewer'
    $exe     = Join-Path $dir 'StorageViewer.exe'
    $tagFile = Join-Path $dir 'version.txt'
    $headers = @{ 'User-Agent' = 'StorageViewer-launcher' }

    function Save-Exe([string]$url, [string]$sha256) {
        $tmp = "$exe.download"
        try {
            Invoke-WebRequest $url -OutFile $tmp -Headers $headers -UseBasicParsing
            if ($sha256) {
                # .NET directly, not Get-FileHash: that cmdlet is missing when Windows PowerShell
                # is started from inside PowerShell 7 (it picks up PowerShell 7's modules).
                $stream = [IO.File]::OpenRead($tmp)
                try { $bytes = [Security.Cryptography.SHA256]::Create().ComputeHash($stream) } finally { $stream.Dispose() }
                $got = -join ($bytes | ForEach-Object { $_.ToString('X2') })
                if ($got -ne $sha256) { throw "checksum mismatch (expected $sha256, got $got)" }
            }
            Move-Item $tmp $exe -Force
        } finally {
            Remove-Item $tmp -Force -ErrorAction SilentlyContinue
        }
    }

    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $have = $null
    if ((Test-Path $exe) -and (Test-Path $tagFile)) { $have = (Get-Content $tagFile -Raw).Trim() }

    # Ask GitHub which version is the latest.
    $tag = $null; $url = $null; $sha = $null
    try {
        $rel = Invoke-RestMethod $api -Headers $headers -TimeoutSec 20
        $asset = $rel.assets | Where-Object { $_.name -eq 'StorageViewer.exe' } | Select-Object -First 1
        if ($asset) {
            $tag = $rel.tag_name
            $url = $asset.browser_download_url
            if ($asset.digest -match '^sha256:([0-9a-fA-F]{64})$') { $sha = $Matches[1].ToUpper() }
        }
    } catch {
        Write-Host "Couldn't check GitHub for the latest version: $($_.Exception.Message)" -ForegroundColor Yellow
    }

    if ($tag -and $tag -ne $have) {
        Write-Host "Downloading Storage Viewer $tag (about 70 MB)..." -ForegroundColor Cyan
        try {
            Save-Exe $url $sha
            Set-Content $tagFile $tag
        } catch {
            if (Test-Path $exe) {
                Write-Host "Update failed ($($_.Exception.Message)). Starting the copy you already have." -ForegroundColor Yellow
            } else {
                Write-Host "Download failed: $($_.Exception.Message)" -ForegroundColor Red
                return
            }
        }
    } elseif (-not (Test-Path $exe)) {
        # GitHub's API was unreachable and there is no copy yet: try the direct link.
        Write-Host 'Downloading Storage Viewer (about 70 MB)...' -ForegroundColor Cyan
        try { Save-Exe $direct $null } catch {
            Write-Host "Download failed: $($_.Exception.Message)" -ForegroundColor Red
            return
        }
    }

    Write-Host 'Starting Storage Viewer...' -ForegroundColor Green
    Start-Process $exe
}
