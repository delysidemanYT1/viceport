[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory
)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
foreach ($file in 'VicePort.exe', 'VicePort.Service.exe', 'Catalog/catalog.json', 'Catalog/exemple-mesures.json') {
    if (-not (Test-Path -LiteralPath (Join-Path $package $file) -PathType Leaf)) {
        throw "Fichier absent du paquet : $file"
    }
}

$root = Join-Path ([IO.Path]::GetTempPath()) "VicePort-test-$([Guid]::NewGuid())"
$null = New-Item -ItemType Directory -Path $root
@{ defaultPath = (Join-Path $root 'jeu-absent') } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $root 'catalog.local.json') -Encoding utf8
$options = [Diagnostics.ProcessStartInfo]::new((Join-Path $package 'VicePort.Service.exe'))
$options.ArgumentList.Add('--test-root')
$options.ArgumentList.Add($root)
$options.UseShellExecute = $false
$options.RedirectStandardInput = $true
$options.RedirectStandardOutput = $true
$options.StandardOutputEncoding = [Text.Encoding]::UTF8
$options.CreateNoWindow = $true

function Invoke-Service([string] $Action, [hashtable] $Arguments = @{}) {
    $request = @{ action = $Action; args = $Arguments } | ConvertTo-Json -Compress
    $service.StandardInput.WriteLine($request)
    $service.StandardInput.Flush()
    $line = $service.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult()
    if (-not $line) { throw "Le service a fermé sa sortie pendant $Action." }
    $reply = $line | ConvertFrom-Json
    if ($reply.error) { throw $reply.error }
    return $reply.data
}

function Wait-ForSnapshot([scriptblock] $Condition) {
    $limit = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $snapshot = Invoke-Service 'snapshot'
        if ($snapshot.transfer.error) { throw $snapshot.transfer.error }
        if (& $Condition $snapshot) { return $snapshot }
        Start-Sleep -Milliseconds 60
    } while ([DateTime]::UtcNow -lt $limit)
    throw "Le service n’a pas atteint l’étape attendue."
}

$fixture = Join-Path $root 'catalog.published.test.json'
$bundled = Get-Content -Raw -LiteralPath (Join-Path $package 'Catalog/catalog.json') | ConvertFrom-Json
$initialVersion = [version]$bundled.version
$firstVersion = "$($initialVersion.Major).$($initialVersion.Minor).$($initialVersion.Build).$($initialVersion.Revision + 1)"
$secondVersion = "$($initialVersion.Major).$($initialVersion.Minor).$($initialVersion.Build).$($initialVersion.Revision + 2)"
function Write-CatalogFixture([string] $Version, [int] $Revision) {
    $ports = foreach ($id in 'test-port-a', 'test-port-b') {
        @{
            id = $id; name = $id; author = 'Fixture'; repository = ''; adapter = 'demo'; localVersion = ''
            localFolder = ''; libraryMarker = ''; gpus = @(); prerequisites = ''; options = @(); knownIssues = @()
            packages = @(@{
                version = "demo-$Revision"; revision = $Revision
                package = @{ uri = "demo://fixture/port-$Revision.zip"; format = 'zip' }
            })
        }
    }
    @{
        schema = 1; version = $Version; ports = @($bundled.ports) + @($ports); benchmarks = $bundled.benchmarks
        xbox = @{ localTorrent = @{ fileName = 'should-never-be-used.torrent' } }
    } | ConvertTo-Json -Depth 30 | Set-Content -Encoding utf8 -LiteralPath $fixture
}

$service = [Diagnostics.Process]::Start($options)
try {
    $catalog = Invoke-Service 'catalog'
    if (@($catalog.ports).Count -lt 3) { throw 'Le catalogue est vide ou incomplet.' }
    $initial = Invoke-Service 'snapshot'
    if ($initial.build -or $initial.settings.buildSourceConfigured -or $initial.settings.torrent) {
        throw 'Le paquet public contient une source de jeu ou une installation préconfigurée.'
    }

    $noSource = $null
    try { $null = Invoke-Service 'acquire' } catch { $noSource = $_.Exception.Message }
    if ($noSource -notlike '*Aucune source de téléchargement*' -or (Invoke-Service 'snapshot').transfer) {
        throw 'Sans source, le build ne doit démarrer aucun transfert.'
    }
    $null = Invoke-Service 'demo'
    $null = Wait-ForSnapshot { param($s) $s.transfer.progress.received -gt 0 }
    $null = Invoke-Service 'pause'
    $paused = Wait-ForSnapshot { param($s) $s.transfer -and -not $s.transfer.active }
    if ($paused.transfer.job.kind -ne 'demo') { throw 'La reprise ne concerne pas la démonstration.' }
    $null = Invoke-Service 'resume'
    $done = Wait-ForSnapshot { param($s) -not $s.transfer }
    if ($done.notice -notlike '*terminé et contrôlé*') { throw "Le transfert n’a pas été validé." }

    Write-CatalogFixture $firstVersion 1
    $null = Invoke-Service 'scan'
    $first = Wait-ForSnapshot { param($s) $s.catalogVersion -eq $firstVersion -and -not $s.scanningVersions }
    if ($first.settings.buildSourceConfigured) { throw 'Une source Xbox distante a remplacé la configuration locale.' }
    foreach ($id in 'test-port-a', 'test-port-b') {
        $null = Invoke-Service 'install-port' @{ port = $id }
        $null = Wait-ForSnapshot { param($s) $s.ports.$id.active.version -eq 'demo-1' -and -not $s.transfer }
        $null = Invoke-Service 'auto' @{ port = $id; enabled = $true }
    }
    $null = Wait-ForSnapshot { param($s) -not $s.scanningVersions }

    Write-CatalogFixture $secondVersion 2
    $null = Invoke-Service 'scan'
    $updated = Wait-ForSnapshot { param($s) $s.catalogVersion -eq $secondVersion -and -not $s.scanningVersions }
    foreach ($id in 'test-port-a', 'test-port-b') {
        if ($updated.ports.$id.active.version -ne 'demo-2' -or @($updated.ports.$id.installed).Count -ne 2) {
            throw "La mise à jour automatique de $id a échoué."
        }
    }
    $rolledBack = Invoke-Service 'rollback' @{ port = 'test-port-a' }
    if ($rolledBack.ports.'test-port-a'.active.version -ne 'demo-1' -or -not $rolledBack.ports.'test-port-a'.choice.pinned) {
        throw 'La version précédente devait rester accessible après la mise à jour.'
    }
    Write-CatalogFixture $firstVersion 1
    $null = Invoke-Service 'scan'
    $null = Wait-ForSnapshot { param($s) $s.catalogVersion -eq $secondVersion -and -not $s.scanningVersions }

    $null = Invoke-Service 'shutdown'
    if (-not $service.WaitForExit(10000) -or $service.ExitCode -ne 0) {
        throw "Le service ne s’est pas arrêté correctement."
    }
    $service.Dispose()
    $service = [Diagnostics.Process]::Start($options)
    $cached = Invoke-Service 'snapshot'
    if ($cached.catalogVersion -ne $secondVersion -or $cached.ports.'test-port-a'.active.version -ne 'demo-1') {
        throw 'Le catalogue ou la version épinglée ont été perdus au redémarrage.'
    }
    $null = Invoke-Service 'shutdown'
    if (-not $service.WaitForExit(10000) -or $service.ExitCode -ne 0) { throw "Le service ne s’arrête pas." }
    Write-Output "Paquet Windows vérifié. $(@($catalog.ports).Count) fiches, démo reprenable, catalogue en cache, deux mises à jour automatiques et retour de version."
}
finally {
    if (-not $service.HasExited) {
        $service.Kill()
        $service.WaitForExit()
    }
    $service.Dispose()
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
