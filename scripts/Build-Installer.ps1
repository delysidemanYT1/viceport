[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory,
    [string] $Compiler
)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$version = (Get-Item -LiteralPath (Join-Path $package 'VicePort.exe')).VersionInfo.ProductVersion
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Numéro de version de VicePort invalide.' }
if (-not $Compiler) {
    $Compiler = (Get-Command ISCC.exe -ErrorAction Ignore).Source
    if (-not $Compiler) {
        $Compiler = @(
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (-not $Compiler) { throw 'Installe Inno Setup 6 ou indique le chemin de ISCC.exe avec -Compiler.' }
$output = Split-Path -Parent $package
$installer = Join-Path $output "VicePort-$version-Setup-x64.exe"
& $Compiler "/DVicePortVersion=$version" "/DPackageDirectory=$package" "/O$output" (Join-Path $PSScriptRoot 'VicePort.iss')
if ($LASTEXITCODE -ne 0) { throw "Échec de la compilation de l’installation ($LASTEXITCODE)." }
$hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $installer)" | Set-Content -LiteralPath "$installer.sha256" -Encoding ascii
Write-Output $installer
