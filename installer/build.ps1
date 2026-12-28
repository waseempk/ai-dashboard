# Publishes the app and builds the Windows installer into artifacts\.
# Signing needs a certificate: pass the whole signtool command, ending in $f, as -SignTool.
param([string]$Version = "0.1.0", [string]$SignTool)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent

$compiler = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) { throw "Inno Setup 6 is not installed: winget install JRSoftware.InnoSetup" }

$publish = Join-Path $root "artifacts\publish"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root "src\AIDashboards.Web") -c Release -r win-x64 --self-contained -o $publish "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

$arguments = @("/Qp", "/DVersion=$Version")
if ($SignTool) { $arguments += "/DSigned", "/Ssign=$SignTool" }
& $compiler @arguments (Join-Path $PSScriptRoot "AIDashboards.iss")
if ($LASTEXITCODE -ne 0) { throw "The installer could not be built." }
