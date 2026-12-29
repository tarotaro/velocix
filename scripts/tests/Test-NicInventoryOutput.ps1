# Run the real inventory entry point against one synthetic adapter per invocation.
$ErrorActionPreference = 'Stop'
$scripts = Split-Path -Parent $PSScriptRoot
. (Join-Path $scripts 'lib/VelocixArtifactCheck.ps1')
$inventory = Join-Path $scripts 'nic-inventory.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ("inventory-test-" + [guid]::NewGuid())
$outputDir = Join-Path $root 'reports'
$worker = {
    param($Inventory, $OutputDir, $Marker)
    $ErrorActionPreference = 'Stop'
    function Get-Date {
        param($Format)
        $when = [datetime]'2026-01-02T03:04:05'
        if ($Format) { return $when.ToString($Format) }
        return $when
    }
    function Get-NetAdapter {
        [pscustomobject]@{
            Name = $Marker; ifIndex = 42; Status = 'Up'; LinkSpeed = '1 Gbps'
            Virtual = $false; PhysicalMediaType = '802.3'; InterfaceDescription = 'Synthetic'
        }
    }
    function Get-NetAdapterStatistics {}
    function Get-CimInstance {}
    function Get-NetIPAddress {}
    function Get-NetIPInterface {}
    function Get-NetRoute {}
    & $Inventory -OutputDir $OutputDir *> $null
}
$jobs = @()
try {
    & $worker $inventory $outputDir 'first'
    $prior = @(Get-ChildItem -LiteralPath $outputDir -File | Get-FileHash)
    if ($prior.Count -ne 2) { throw 'First invocation did not produce two files' }
    & $worker $inventory $outputDir 'second'
    foreach ($marker in 'parallel-a', 'parallel-b') {
        $jobs += Start-Job -ScriptBlock $worker -ArgumentList $inventory, $outputDir, $marker
    }
    $jobs | Wait-Job | Receive-Job -ErrorAction Stop
    foreach ($file in $prior) {
        if ((Get-FileHash -LiteralPath $file.Path).Hash -ne $file.Hash) {
            throw "Earlier file changed: $($file.Path)"
        }
    }
    $markers = foreach ($json in Get-ChildItem -LiteralPath $outputDir -Filter '*.json') {
        if ($json.Name -notlike 'nic-inventory_20260102_030405*.json' -or
            (Get-ArtifactKind -FileName $json.Name) -ne 'nic-inventory') {
            throw "Unrecognized report: $($json.Name)"
        }
        $report = Get-Content -LiteralPath $json.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        $csv = @(Import-Csv -LiteralPath ([IO.Path]::ChangeExtension($json.FullName, '.csv')))
        if ($csv.Count -ne 1 -or $report.Adapters.Count -ne 1 -or $report.Adapters[0].Name -ne $csv[0].Name) {
            throw "Mismatched report pair: $($json.Name)"
        }
        $csv[0].Name
    }
    if (($markers | Sort-Object) -join ',' -ne 'first,parallel-a,parallel-b,second' -or
        @(Get-ChildItem -LiteralPath $outputDir -Force).Count -ne 8) {
        throw 'Expected exactly four complete report pairs'
    }
    Write-Output 'PASS: four same-second report pairs, prior hashes and artifact recognition'
}
finally {
    $jobs | Remove-Job -Force
    if (Test-Path -LiteralPath $root) { [IO.Directory]::Delete($root, $true) }
}
