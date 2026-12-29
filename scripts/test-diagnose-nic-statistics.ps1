# Synthetic test for the diagnostic's public script entry point (PS 5.1 / 7).
$ErrorActionPreference = 'Stop'
$diagnostic = Join-Path $PSScriptRoot 'diagnose-nic-statistics.ps1'
$root = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) (New-Guid))).FullName
$outputDir = Join-Path $root 'output[1]'
$prefix = 'nic-statistics-diagnosis_20260102_030405'
$worker = {
    param($diagnostic, $outputDir, $label, $forcedId, $gate)
    $ErrorActionPreference = 'Stop'
    function Get-NetAdapter {
        [pscustomobject]@{ Name = $label; ifIndex = 1; InterfaceDescription = 'Synthetic' }
    }
    function Get-NetAdapterStatistics { param($Unused) }
    function Get-CimInstance { param($ClassName) [pscustomobject]@{ Name = 'Unused' } }
    function Get-Date {
        param($Format)
        $now = [datetime]'2026-01-02T03:04:05'
        if ($Format -eq 'yyyyMMdd_HHmmss' -and $gate) {
            [IO.File]::WriteAllText((Join-Path $gate "$label.ready"), '')
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while ([IO.Directory]::GetFiles($gate, '*.ready').Count -lt 2) {
                if ($timer.Elapsed.TotalSeconds -gt 30) { throw 'Concurrent worker timeout' }
                Start-Sleep -Milliseconds 20
            }
        }
        if ($Format) { return $now.ToString($Format) }
        return $now
    }
    if ($forcedId) { function New-Guid { $forcedId } }
    & $diagnostic -OutputDir $outputDir 6>$null
}
$jobs = @()
try {
    Write-Output "PowerShell $($PSVersionTable.PSVersion)"
    [IO.Directory]::CreateDirectory($outputDir) | Out-Null
    foreach ($ext in 'json', 'csv') {
        [IO.File]::WriteAllText((Join-Path $outputDir "$prefix.$ext"), "original-$ext")
    }
    foreach ($label in 'first', 'second') { & $worker $diagnostic $outputDir $label }
    foreach ($label in 'third', 'fourth') {
        $jobs += Start-Job $worker -ArgumentList $diagnostic, $outputDir, $label, $null, $root
    }
    $jobs | Wait-Job | Receive-Job
    $labels = foreach ($path in [IO.Directory]::GetFiles($outputDir, "${prefix}_*.json")) {
        $adapter = (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json).Adapters
        $csv = Import-Csv -LiteralPath ([IO.Path]::ChangeExtension($path, 'csv')) -Encoding UTF8
        if ($csv.Name -ne $adapter.Name) { throw 'Mismatched measurement pair' }
        $csv.Name
    }
    if (($labels | Sort-Object) -join ',' -ne 'first,fourth,second,third') { throw 'Missing measurement' }
    foreach ($ext in 'json', 'csv') {
        if ([IO.File]::ReadAllText((Join-Path $outputDir "$prefix.$ext")) -cne "original-$ext") {
            throw "Overwrote legacy $ext"
        }
        $id = New-Guid
        $collision = Join-Path $outputDir "${prefix}_$id.$ext"
        [IO.File]::WriteAllText($collision, 'preserve')
        $failed = $false
        try { & $worker $diagnostic $outputDir 'collision' $id }
        catch [IO.IOException] { $failed = $true }
        if (!$failed -or [IO.File]::ReadAllText($collision) -cne 'preserve') { throw "Unsafe $ext collision" }
        [IO.File]::Delete($collision)
    }
    if ([IO.Directory]::GetFiles($outputDir).Count -ne 10) { throw 'Unexpected partial report' }
    Write-Output 'PASS: legacy bytes, sequential and concurrent pairs, JSON/CSV collisions and error propagation'
}
finally {
    $jobs | Remove-Job -Force
    [IO.Directory]::Delete($root, $true)
}
