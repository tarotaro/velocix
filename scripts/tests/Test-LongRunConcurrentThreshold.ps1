<#
.SYNOPSIS
    VELO-142 と VELO-156 の組み合わせ — 並行開始した各回の対応と、丸め前の値による判定の検証。

.DESCRIPTION
    observe-longrun.ps1 を複数の実行空間から同じ <stamp> で並行開始し、下限の直下・一致・直上の
    合成サンプルを各回に書かせる。成果物の確保 → 原件の書き込み → 読み戻し → 集計 → 判定 →
    要約の保存は、すべて実際のスクリプトの経路を通る。置き換えるのはファイル名用の時刻と、
    書き込むサンプルの内容だけ。

    確認すること:
      - 要約の件数・観測時間・判定が、その要約が指す原件から数え直した値と一致する。
      - 表示値が丸めで下限に届いても、原件で下限未満の回は FAIL / exit 1 のまま。

    オフライン・管理者権限不要・実サービス不使用。実機での長時間観測を検証するものではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-LongRunConcurrentThreshold.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF（Windows PowerShell 5.1 でも実行するため）。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ($null -ne $Actual -and $Expected -ceq $Actual) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# 観測時間の下限は max(10 / 2, 10 - 120) = 5 秒、可用性の下限は既定の 99 %。
# Total 件を 0 から Ticks（100 ns 単位）まで等間隔に並べ、末尾の Total - Ok 件を IPC 失敗にする。
$cases = @(
    @{ Id = 'avail-below'; Ok = 296; Total = 299; Ticks = 2980000000L; Avail = $false; Duration = $true; ShownPercent = 99; ShownSec = 298 }
    @{ Id = 'avail-equal'; Ok = 297; Total = 300; Ticks = 2990000000L; Avail = $true; Duration = $true; ShownPercent = 99; ShownSec = 299 }
    @{ Id = 'avail-above'; Ok = 298; Total = 301; Ticks = 3000000000L; Avail = $true; Duration = $true; ShownPercent = 99; ShownSec = 300 }
    @{ Id = 'time-below-40ms'; Ok = 11; Total = 11; Ticks = 49600000L; Avail = $true; Duration = $false; ShownPercent = 100; ShownSec = 5 }
    @{ Id = 'time-below-1tick'; Ok = 12; Total = 12; Ticks = 49999999L; Avail = $true; Duration = $false; ShownPercent = 100; ShownSec = 5 }
    @{ Id = 'time-equal'; Ok = 13; Total = 13; Ticks = 50000000L; Avail = $true; Duration = $true; ShownPercent = 100; ShownSec = 5 }
    @{ Id = 'time-above-1tick'; Ok = 14; Total = 14; Ticks = 50000001L; Avail = $true; Duration = $true; ShownPercent = 100; ShownSec = 5 }
    @{ Id = 'both-below'; Ok = 395; Total = 399; Ticks = 49600000L; Avail = $false; Duration = $false; ShownPercent = 99; ShownSec = 5 }
)

$stamp = '20261227-120000'
$fine = 'yyyy-MM-ddTHH:mm:ss.fffffffZ'
$t0 = [DateTime]::new(2026, 12, 27, 0, 0, 0, [DateTimeKind]::Utc)
foreach ($case in $cases) {
    $case.Text = @(for ($i = 0; $i -lt $case.Total; $i++) {
            # 整数演算で、先頭は 0、末尾はちょうど Ticks にする
            $offset = [long][Math]::Floor([decimal]$case.Ticks * $i / ($case.Total - 1))
            $time = $t0.AddTicks($offset).ToString($fine, [Globalization.CultureInfo]::InvariantCulture)
            $seq = $i + 1
            if ($i -lt $case.Ok) {
                "{`"seq`":$seq,`"timestampUtc`":`"$time`",`"ipcOk`":true,`"run`":`"$($case.Id)`",`"status`":{`"state`":`"Running`",`"uptimeSeconds`":$(100 + [long][Math]::Floor($offset / 10000000))},`"statistics`":{`"totalBytesSent`":0}}"
            }
            else { "{`"seq`":$seq,`"timestampUtc`":`"$time`",`"ipcOk`":false,`"run`":`"$($case.Id)`",`"ipcError`":`"x`"}" }
        }) -join "`n"
}

$observe = {
    param($Case, $Script, $Dir, $Barrier)
    $ErrorActionPreference = 'Stop'
    function Get-Date {
        param([string]$Format)
        if (-not $Format) { return [DateTime]::Now }
        if (-not $Barrier.SignalAndWait(60000)) { throw '並行開始の待ち合わせが時間切れ' }
        return '20261227-120000'
    }
    # サンプルの 1 行目を合成サンプル全件に、2 行目以降を空行（読み戻しで無視される）に置き換える。
    function ConvertTo-Json {
        param([Parameter(ValueFromPipeline = $true)]$InputObject, [switch]$Compress, [int]$Depth = 2)
        process {
            if ($InputObject.PSObject.Properties['seq'] -and $InputObject.PSObject.Properties['ipcOk']) {
                if ($InputObject.seq -eq 1) { return $Case.Text }
                return ''
            }
            Microsoft.PowerShell.Utility\ConvertTo-Json -InputObject $InputObject -Compress:$Compress -Depth $Depth
        }
    }
    & $Script -Attach -PipeName "velocix-test-$($Case.Id)" -DurationSec 10 -SampleIntervalSec 1 `
        -ConnectTimeoutMs 500 -OutputDir $Dir 3>$null 6>$null | Out-Null
    return $LASTEXITCODE
}

Write-Host '=== VELO-142 + VELO-156: 並行開始した各回の対応と丸め前の判定 ===' -ForegroundColor Cyan

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-longrun-threshold-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
$barrier = New-Object System.Threading.Barrier($cases.Count)
$pool = [runspacefactory]::CreateRunspacePool($cases.Count, $cases.Count)
$jobs = @()
try {
    $pool.Open()
    $jobs = @(foreach ($case in $cases) {
            $ps = [powershell]::Create()
            $ps.RunspacePool = $pool
            [void]$ps.AddScript($observe.ToString()).AddArgument($case).
                AddArgument((Join-Path $PSScriptRoot '../observe-longrun.ps1')).AddArgument($root).AddArgument($barrier)
            @{ Case = $case; Ps = $ps; Async = $ps.BeginInvoke() }
        })
    foreach ($job in $jobs) {
        $exitCode = try { @($job.Ps.EndInvoke($job.Async))[0] } catch { $_.Exception.GetBaseException().Message }
        $expected = if ($job.Case.Avail -and $job.Case.Duration) { 0 } else { 1 }
        Assert-Equal $expected $exitCode "$($job.Case.Id): 終了コード"
    }

    Assert-Equal (4 * $cases.Count) @(Get-ChildItem -LiteralPath $root -Force).Count '全体: 4 ファイル x 回数だけがある'
    $reports = @(Get-ChildItem -LiteralPath $root -Filter 'longrun_summary_*.json' | ForEach-Object {
            @{ Path = $_.FullName; Json = (Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json) } })

    foreach ($case in $cases) {
        $id = $case.Id
        $mine = @($reports | Where-Object { $_.Json.Parameters.PipeName -ceq "velocix-test-$id" })
        Assert-Equal 1 $mine.Count "${id}: 要約が 1 件残る"
        if ($mine.Count -ne 1) { continue }
        $json = $mine[0].Json
        Assert-Equal $mine[0].Path $json.Artifacts.Summary "${id}: 要約は自分のパスを記録する"
        $ids = @($json.Artifacts.Samples, $json.Artifacts.Events, $json.Artifacts.Intervals, $json.Artifacts.Summary |
                ForEach-Object { [System.IO.Path]::GetFileNameWithoutExtension($_) -replace '^longrun_[a-z]+_', '' } | Sort-Object -Unique)
        Assert-Equal 1 $ids.Count "${id}: 一式の <stamp> は共通"
        Assert-Equal $true $ids[0].StartsWith($stamp) "${id}: 全員が同じ秒に始めている"

        # 原件から、スクリプトの集計関数を使わずに数え直す
        $lines = @([System.IO.File]::ReadAllLines($json.Artifacts.Samples) | Where-Object { $_ })
        Assert-Equal $case.Text ($lines -join "`n") "${id}: 原件は自分のサンプルだけで、欠落も混入もない"
        $times = @($lines | ForEach-Object {
                [DateTime]::ParseExact([regex]::Match($_, '"timestampUtc":"([^"]+)"').Groups[1].Value, $fine,
                    [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind) })
        $okCount = @($lines | Where-Object { $_.Contains('"ipcOk":true') }).Count
        Assert-Equal $lines.Count ([int]$json.Summary.SampleCount) "${id}: 全サンプル数は原件と一致"
        Assert-Equal $okCount ([int]$json.Summary.OkSampleCount) "${id}: 成功数は原件と一致"
        $rawTicks = ($times[$times.Count - 1] - $times[0]).Ticks
        Assert-Equal $rawTicks $json.Summary.ObservedDurationTicks "${id}: 丸め前の観測時間は原件と一致"
        $gaps = @(Import-Csv -LiteralPath $json.Artifacts.Events | Where-Object { $_.Type -eq 'ipc-gap' } | ForEach-Object { [int]$_.Count })
        Assert-Equal ($lines.Count - $okCount) ([int]($gaps | Measure-Object -Sum).Sum) "${id}: イベント CSV の失敗数は原件と一致"

        # 表示値は丸めで下限に届くが、判定は原件の値に従う
        Assert-Equal ([double]$case.ShownPercent) ([double]$json.Summary.AvailabilityPercent) "${id}: 可用性の表示値"
        Assert-Equal ([double]$case.ShownSec) ([double]$json.Summary.ObservedDurationSec) "${id}: 観測時間の表示値"
        Assert-Equal ($okCount * 100 -ge 99 * $lines.Count) (@($json.Checks | Where-Object { $_.Item -like 'IPC 可用性*' })[0].Pass) "${id}: 可用性チェックは原件の件数に従う"
        Assert-Equal ($rawTicks -ge 50000000) (@($json.Checks | Where-Object { $_.Item -like '観測時間 >=*' })[0].Pass) "${id}: 観測時間チェックは原件の時刻に従う"
        $failed = @($json.Checks | Where-Object { -not $_.Pass }).Count
        Assert-Equal ([int](-not $case.Avail) + [int](-not $case.Duration)) $failed "${id}: 不合格は下限未満のチェックだけ"
        Assert-Equal $(if ($failed -eq 0) { 'PASS' } else { 'FAIL' }) $json.Verdict "${id}: 総合判定"
    }

    # 成果物検査: そのままなら指摘なし。FAIL の回を PASS に書き換えると ERROR。
    # VelocixArtifactCheck.ps1 は BOM なし（pwsh 7 用）のため、5.1 では実行しない。
    if ($PSVersionTable.PSVersion.Major -ge 6) {
        . (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')
        foreach ($file in @(Get-ChildItem -LiteralPath $root)) {
            $result = Test-ArtifactText -FileName $file.Name -Text ([System.IO.File]::ReadAllText($file.FullName))
            Assert-Equal 0 @($result.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count "成果物検査: $($file.Name) に ERROR なし"
        }
        foreach ($report in $reports) {
            if ($report.Json.Verdict -ne 'FAIL') { continue }
            $expected = @($report.Json.Checks | Where-Object { -not $_.Pass }).Count
            $report.Json.Verdict = 'PASS'
            $report.Json.Notes = @()
            foreach ($check in $report.Json.Checks) { $check.Pass = $true }
            $result = Test-ArtifactText -FileName ([System.IO.Path]::GetFileName($report.Path)) -Text ($report.Json | ConvertTo-Json -Depth 10)
            Assert-Equal $expected @($result.Findings | Where-Object { $_.Code -eq 'INCONSISTENT_PASS' }).Count "成果物検査: $($report.Json.Parameters.PipeName) を PASS に書き換えると ERROR"
        }
    }
    else { Write-Host '注: 成果物検査の項目は pwsh 7 でのみ実行（この実行ではスキップ）。' }
}
finally {
    foreach ($job in $jobs) { $job.Ps.Dispose() }
    $pool.Dispose()
    $barrier.Dispose()
    Remove-Item -LiteralPath $root -Recurse -Force
}

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
