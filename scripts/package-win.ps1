$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$csproj = Join-Path $root "ApplyFlow.csproj"
$version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "ApplyFlow.csproj has no Version." }

$publishDir = Join-Path $root "publish\win-x64"
$releaseDir = Join-Path $root "release"
$setup = Join-Path $releaseDir "ApplyFlow-Setup-$version.exe"
$makensis = "${env:ProgramFiles(x86)}\NSIS\makensis.exe"
if (-not (Test-Path $makensis)) { throw "NSIS is not installed. Install it from https://nsis.sourceforge.io/ and run this script again." }

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
if (-not (Test-Path (Join-Path $publishDir "ApplyFlow.exe"))) { throw "Publish did not produce ApplyFlow.exe." }

Get-ChildItem $releaseDir -File | Where-Object { $_.Name -like "ApplyFlow*" -and $_.Name -notlike "*$version*" } | Remove-Item -Force
if (Test-Path $setup) { Remove-Item $setup -Force }

& $makensis "/DVERSION=$version" "/DPUBLISHDIR=$publishDir" "/DOUTFILE=$setup" (Join-Path $root "installer\ApplyFlow.nsi")
if ($LASTEXITCODE -ne 0) { throw "NSIS failed." }
if (-not (Test-Path $setup)) { throw "The setup program was not written." }

Write-Output "Wrote $setup"
