# One-click build + publish.
#   Source stays in this repo; the runnable program goes to the sibling
#   folder "CanStudioApp" next to the repo (auto-adapts if you move the repo).
# Usage:
#   .\publish.ps1                      framework-dependent (target needs .NET 8 Desktop Runtime x86)
#   .\publish.ps1 -SelfContained       self-contained (no runtime needed, bigger)
#   .\publish.ps1 -OutDir D:\CanStudio custom output directory

param(
    [string]$OutDir = (Join-Path $PSScriptRoot '..\CanStudioApp'),
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'

$dotnet = 'C:\Toolx\Microsoft Visual Studio\2022\xBuildTools\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

# Stop a running instance first, otherwise exe/dll files are locked.
Get-Process CanStudio -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

Push-Location $PSScriptRoot
try {
    if ($SelfContained) {
        & $dotnet publish -c Release -r win-x86 --self-contained true -o $OutDir
    } else {
        & $dotnet publish -c Release -o $OutDir
    }
    if ($LASTEXITCODE -ne 0) { throw ("publish failed, exit " + $LASTEXITCODE) }
    Write-Output ("PUBLISH OK -> " + $OutDir)
}
finally {
    Pop-Location
}
