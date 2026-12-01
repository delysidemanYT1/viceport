[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$config = Get-Content -LiteralPath (Join-Path $repo 'desktop/src-tauri/tauri.conf.json') -Raw | ConvertFrom-Json
$output = [IO.Path]::GetFullPath($OutputDirectory)
$name = "VicePort-$($config.version)-Windows-x64"
$package = Join-Path $output $name
if (Test-Path -LiteralPath $package) {
    throw "Le dossier $package existe. Choisis un dossier de sortie vide pour éviter de mélanger des builds."
}

$null = New-Item -ItemType Directory -Path $package
$publishArgs = @(
    'publish', (Join-Path $repo 'desktop/Service/Service.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=none', '-o', $package
)
& $Dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "La publication du service .NET a échoué ($LASTEXITCODE)." }

$assets = Get-Content -LiteralPath (Join-Path $repo 'desktop/Service/obj/project.assets.json') -Raw | ConvertFrom-Json
$runtime = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
    Where-Object name -eq 'Microsoft.NETCore.App.Runtime.win-x64' | Select-Object -First 1
$runtimeVersion = ($runtime.version.Trim('[', ']').Split(',')[0]).Trim()
$runtimeFolders = foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
    Join-Path $folder "microsoft.netcore.app.runtime.win-x64/$runtimeVersion"
}
$runtimeDirectory = $runtimeFolders | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $runtimeDirectory) { throw "Le paquet runtime .NET est introuvable après restauration." }
$notices = New-Item -ItemType Directory -Path (Join-Path $package 'Licences/dotnet') -Force
foreach ($document in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    Copy-Item -LiteralPath (Join-Path $runtimeDirectory $document) -Destination $notices.FullName
}

$manifest = Join-Path $repo 'desktop/src-tauri/Cargo.toml'
$cargoOutput = Join-Path $repo 'desktop/src-tauri/target'
& cargo build --release --locked --manifest-path $manifest --target-dir $cargoOutput
if ($LASTEXITCODE -ne 0) { throw "La compilation de l’application Tauri a échoué ($LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $cargoOutput 'release/viceport.exe') -Destination (Join-Path $package 'VicePort.exe')
foreach ($document in 'README.md', 'README.fr.md', 'LICENSE') {
    Copy-Item -LiteralPath (Join-Path $repo $document) -Destination $package
}
$bannerDirectory = New-Item -ItemType Directory -Path (Join-Path $package 'docs/assets') -Force
Copy-Item -LiteralPath (Join-Path $repo 'docs/assets/viceport-banner.jpg') -Destination $bannerDirectory.FullName

$zip = Join-Path $output "$name.zip"
Compress-Archive -LiteralPath $package -DestinationPath $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $name.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
Write-Output $zip
