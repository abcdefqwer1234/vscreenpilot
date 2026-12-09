param(
    [Parameter(Mandatory = $false)]
    [string]$Path
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not $Path) {
    [xml]$project = Get-Content "src\VScreenPilot.Server\VScreenPilot.Server.csproj"
    $version = @($project.Project.PropertyGroup.Version)[0]
    $Path = "artifacts/release/v$version/server"
}

if (-not (Test-Path -LiteralPath $Path)) {
    throw "package path not found: $Path"
}

$required = @(
    "VScreenPilot.exe",
    "PaddleOCR.dll",
    "paddle_inference.dll",
    "inference\ppocr_keys.txt"
)

$missing = @()
foreach ($item in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $Path $item))) {
        $missing += $item
    }
}

$modelDir = Get-ChildItem -LiteralPath (Join-Path $Path "inference") -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like "*_infer*" } |
    Select-Object -First 1

if ($null -eq $modelDir) {
    $missing += "inference\<model>_infer"
}

if ($missing.Count -gt 0) {
    throw "package missing: $($missing -join ', ')"
}

Write-Host "[ok] package assets: $Path"
