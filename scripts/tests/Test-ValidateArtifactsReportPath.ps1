# Exercise the public CLI in a fresh working directory, including its exit code.
$ErrorActionPreference = 'Stop'
$cli = Join-Path (Split-Path $PSScriptRoot -Parent) 'validate-artifacts.ps1'
$shell = (Get-Process -Id $PID).Path
$temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
Push-Location $temp.FullName
try {
    $dir = New-Item -ItemType Directory -Path artifacts
    $inputFile = Join-Path $dir.FullName 'evidence.json'
    [IO.File]::WriteAllText($inputFile, '{"sample":1}')
    $hash = (Get-FileHash -LiteralPath $inputFile).Hash
    function Assert-Collision($source, $destination) {
        $before = (Get-FileHash -LiteralPath $destination).Hash
        $message = & $shell -NoProfile -File $cli -Path $source -ReportPath $destination
        $code = $LASTEXITCODE
        $after = (Get-FileHash -LiteralPath $destination).Hash
        Write-Host "collision source=$source destination=$destination exit=$code before=$before after=$after"
        if ($code -ne 1 -or $after -ne $before -or -not ($message -match 'REPORT_INPUT_COLLISION')) {
            throw 'Expected rejection with reason and byte-identical input'
        }
    }
    Assert-Collision $inputFile './artifacts/evidence.json'
    Assert-Collision '.' $inputFile
    if (Test-Path -LiteralPath './ARTIFACTS/EVIDENCE.JSON') {
        Assert-Collision '.' './ARTIFACTS/EVIDENCE.JSON'
    }
    $aliasType = if ([IO.Path]::DirectorySeparatorChar -eq '\') { 'Junction' } else { 'SymbolicLink' }
    $aliasDir = New-Item -Path 'alias' -ItemType $aliasType -Target $dir.FullName
    Assert-Collision $inputFile './alias/evidence.json'
    Assert-Collision './artifacts' './alias/evidence.json'
    $aliasDir.Delete()
    $aliasFile = New-Item -Path 'linked.json' -ItemType HardLink -Target $inputFile
    Assert-Collision $inputFile './linked.json'
    $aliasFile.Delete()

    $report = './artifacts/preflight/artifact-validation.json'
    foreach ($run in 1..2) {
        if ($run -eq 2) {
            [IO.File]::WriteAllText((Join-Path $dir.FullName 'second.json'), '{}')
        }
        & $shell -NoProfile -File $cli -RepoRoot $temp.FullName -ReportPath $report | Out-Host
        $code = $LASTEXITCODE
        $json = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
        Write-Host "run=$run exit=$code summary=$($json.Summary | ConvertTo-Json -Compress)"
        if ($code -ne 0 -or $json.Summary.Files -ne $run -or $json.Summary.Errors -ne 0 -or
            $json.Targets.Count -ne $run -or $json.Targets -notcontains $inputFile -or
            $json.Targets -contains (Get-Item $report).FullName -or
            $json.Results[0].Verdict -ne 'PASS' -or (Get-FileHash $inputFile).Hash -ne $hash) {
            throw 'Unexpected report contents or exit code'
        }
    }
    Assert-Collision $report $report
} finally {
    Pop-Location
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
