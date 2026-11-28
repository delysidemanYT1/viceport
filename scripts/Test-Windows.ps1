[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory
)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
foreach ($file in 'Catalogue VI.exe', 'Catalogue.Service.exe', 'Catalog/catalog.json', 'Catalog/exemple-mesures.json') {
    if (-not (Test-Path -LiteralPath (Join-Path $package $file) -PathType Leaf)) {
        throw "Fichier absent du paquet : $file"
    }
}

$root = Join-Path ([IO.Path]::GetTempPath()) "CatalogueVI-test-$([Guid]::NewGuid())"
$null = New-Item -ItemType Directory -Path $root
@{ defaultPath = (Join-Path $root 'jeu-absent') } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $root 'catalog.local.json') -Encoding utf8
$options = [Diagnostics.ProcessStartInfo]::new((Join-Path $package 'Catalogue.Service.exe'))
$options.ArgumentList.Add('--test-root')
$options.ArgumentList.Add($root)
$options.UseShellExecute = $false
$options.RedirectStandardInput = $true
$options.RedirectStandardOutput = $true
$options.StandardOutputEncoding = [Text.Encoding]::UTF8
$options.CreateNoWindow = $true

function Invoke-Service([string] $Action) {
    $request = @{ action = $Action; args = @{} } | ConvertTo-Json -Compress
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

$service = [Diagnostics.Process]::Start($options)
try {
    $catalog = Invoke-Service 'catalog'
    if (@($catalog.ports).Count -lt 3) { throw 'Le catalogue est vide ou incomplet.' }
    $initial = Invoke-Service 'snapshot'
    if ($initial.build -or $initial.settings.buildSourceConfigured -or $initial.settings.torrent) {
        throw 'Le paquet public contient une source de jeu ou une installation préconfigurée.'
    }

    $null = Invoke-Service 'acquire'
    $null = Wait-ForSnapshot { param($s) $s.transfer.progress.received -gt 0 }
    $null = Invoke-Service 'pause'
    $paused = Wait-ForSnapshot { param($s) $s.transfer -and -not $s.transfer.active }
    if ($paused.transfer.job.kind -ne 'demo') { throw 'La reprise ne concerne pas la démonstration.' }
    $null = Invoke-Service 'resume'
    $done = Wait-ForSnapshot { param($s) -not $s.transfer }
    if ($done.notice -notlike '*terminé et contrôlé*') { throw "Le transfert n’a pas été validé." }

    $null = Invoke-Service 'shutdown'
    if (-not $service.WaitForExit(10000) -or $service.ExitCode -ne 0) {
        throw "Le service ne s’est pas arrêté correctement."
    }
    Write-Output "Paquet Windows vérifié. $(@($catalog.ports).Count) fiches et reprise de la démonstration."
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
