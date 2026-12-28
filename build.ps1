[CmdletBinding()]
param(
    [string]$GameDir = "C:\Program Files (x86)\Car Mechanic Simulator 2021",
    [string]$CscPath = "",
    [switch]$Install
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $root "mod\OrderHighlightMod\OrderHighlightMod.cs"
$outputDir = Join-Path $root "dist"
$objDir = Join-Path $root "obj"

if (-not (Test-Path -LiteralPath $source)) { throw "Source not found: $source" }
if (-not (Test-Path -LiteralPath $GameDir)) { throw "Game directory not found: $GameDir" }

$managedDir = Join-Path $GameDir "MelonLoader\Managed"
$melonLoader = Join-Path $GameDir "MelonLoader\MelonLoader.dll"
if (-not (Test-Path -LiteralPath $managedDir)) { throw "MelonLoader Managed directory not found: $managedDir" }
if (-not (Test-Path -LiteralPath $melonLoader)) { throw "MelonLoader.dll not found: $melonLoader" }

function Resolve-Csc {
    param([string]$Requested)
    if ($Requested) {
        if (-not (Test-Path -LiteralPath $Requested)) { throw "csc.exe not found: $Requested" }
        return (Resolve-Path -LiteralPath $Requested).Path
    }
    $candidates = @(
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return $c }
    }
    $vsRoot = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio"
    if (Test-Path -LiteralPath $vsRoot) {
        $found = Get-ChildItem -LiteralPath $vsRoot -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'Roslyn\\csc\.exe$' } |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    throw "csc.exe not found. Install Visual Studio Build Tools or pass -CscPath."
}

$csc = Resolve-Csc $CscPath
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$refs = @(
    (Join-Path $managedDir "mscorlib.dll"),
    (Join-Path $managedDir "System.dll"),
    (Join-Path $managedDir "System.Core.dll"),
    $melonLoader,
    (Join-Path $managedDir "UnhollowerBaseLib.dll"),
    (Join-Path $managedDir "Il2Cppmscorlib.dll"),
    (Join-Path $managedDir "UnityEngine.CoreModule.dll"),
    (Join-Path $managedDir "UnityEngine.IMGUIModule.dll"),
    (Join-Path $managedDir "UnityEngine.UIModule.dll"),
    (Join-Path $managedDir "UnityEngine.UI.dll"),
    (Join-Path $managedDir "UnityEngine.TextRenderingModule.dll"),
    (Join-Path $managedDir "Assembly-CSharp-firstpass.dll")
)

$refLines = New-Object System.Collections.Generic.List[string]
foreach ($r in $refs) {
    if (-not (Test-Path -LiteralPath $r)) { throw "Reference not found: $r" }
    $refLines.Add('-r:"' + $r + '"')
}
$refsFile = Join-Path $objDir "refs.rsp"
[System.IO.File]::WriteAllLines($refsFile, $refLines, [System.Text.Encoding]::ASCII)

$outDll = Join-Path $outputDir "OrderHighlightMod.dll"
$argsList = @(
    "/nologo",
    "/target:library",
    "/optimize+",
    "/out:$outDll",
    "/langversion:7.3",
    "/nostdlib+",
    "@$refsFile",
    $source
)

& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $outDll)) { throw "Build output not found: $outDll" }

Write-Host ("Built: {0} ({1} bytes)" -f $outDll, (Get-Item -LiteralPath $outDll).Length)

if ($Install) {
    $gameProc = Get-Process -Name "Car Mechanic Simulator 2021" -ErrorAction SilentlyContinue
    if ($gameProc) { throw "Close Car Mechanic Simulator 2021 before installing." }
    $modsDir = Join-Path $GameDir "Mods"
    New-Item -ItemType Directory -Force -Path $modsDir | Out-Null
    $dest = Join-Path $modsDir "OrderHighlightMod.dll"
    Copy-Item -LiteralPath $outDll -Destination $dest -Force
    Write-Host ("Installed: {0}" -f $dest)
}
