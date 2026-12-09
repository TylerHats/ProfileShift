#requires -Version 5.1
param(
    [string]$Configuration = "Release",
    [switch]$Uncompressed
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $RepoRoot

$DistDir = Join-Path $RepoRoot "dist"
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null

$CompressProp = if ($Uncompressed) { "false" } else { "true" }

Write-Host "[*] Building Hat's ProfileShift portable single-file EXE..." -ForegroundColor Cyan
& dotnet clean ProfileShift.csproj -c $Configuration --nologo | Out-Null
& dotnet publish ProfileShift.csproj `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=$CompressProp `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    --nologo

$PubExe = Join-Path $RepoRoot "bin\$Configuration\net8.0-windows10.0.19041.0\win-x64\publish\ProfileShift.exe"
$DistExe = Join-Path $DistDir "ProfileShift.exe"
Copy-Item -LiteralPath $PubExe -Destination $DistExe -Force

$vi = (Get-Item -LiteralPath $DistExe).VersionInfo
$hash = (Get-FileHash -LiteralPath $DistExe -Algorithm SHA256).Hash
Write-Host "[+] Output      : $DistExe" -ForegroundColor Green
Write-Host "    Product     : $($vi.ProductName) ($($vi.ProductVersion))"
Write-Host "    Company     : $($vi.CompanyName)"
Write-Host "    Description : $($vi.FileDescription)"
Write-Host "    SHA-256     : $hash"
