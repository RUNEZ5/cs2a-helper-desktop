param(
    [Parameter(Mandatory=$true)][int]$TargetPid,
    [Parameter(Mandatory=$true)][string]$ArchivePath,
    [Parameter(Mandatory=$true)][string]$InstallDirectory,
    [Parameter(Mandatory=$true)][string]$ExecutablePath
)
$ErrorActionPreference = 'Stop'
try {
    $process = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($process) { $process.WaitForExit() }
    $stage = Join-Path $env:TEMP ("CS2A-update-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    Expand-Archive -LiteralPath $ArchivePath -DestinationPath $stage -Force
    Get-ChildItem -LiteralPath $stage -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $InstallDirectory -Recurse -Force
    }
    Remove-Item -LiteralPath $stage -Recurse -Force
    Remove-Item -LiteralPath $ArchivePath -Force -ErrorAction SilentlyContinue
    Start-Process -FilePath $ExecutablePath -WorkingDirectory $InstallDirectory
} catch {
    $log = Join-Path $env:TEMP 'CS2A-update-error.txt'
    $_ | Out-String | Set-Content -LiteralPath $log
    exit 1
}
