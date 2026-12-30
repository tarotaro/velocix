<#
.SYNOPSIS
    VELOCIX — verify-bandwidth.ps1 の最速単独 NIC 比の判定精度の回帰テスト（VELO-140）

.DESCRIPTION
    verify-bandwidth.ps1 本体を最後まで実行し、合成 iperf3 JSON の観測値から
    Gate.Checks / Gate.Verdict / Acceptance までを検証する。表示用の丸めで 1.8 倍に
    届く値を合格にしないこと、単独測定が 0 または欠測のとき合算比を主張しないことを確認する。
    3 NIC 構成では、3 本目が候補・単独測定・合算・基準・効率のすべてに入ること、
    3 本目の欠測や失敗を成功にしないことを確認する（VELO-267）。

    NIC 検出・接続確認・iperf3 起動はこのファイルの関数で置き換える（ネットワーク
    通信・プロセス起動・権限昇格なし、OS 中立）。NIC カウンタは既定で取得不能として扱うため、
    比が合格しても Verdict は PARTIAL になる。Observed のケースだけ、転送量と一致する
    合成カウンタを返す。実機の帯域の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBandwidthRatio.ps1

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-VerifyBandwidthRatio.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    Windows PowerShell 5.1 で日本語を読めるよう、このファイルは BOM 付き UTF-8 で保存する。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    # $null は $null とだけ一致する（0 や '' と同一視しない）
    $eq = if ($null -eq $Expected -or $null -eq $Actual) { $null -eq $Expected -and $null -eq $Actual } else { $Expected -eq $Actual }
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# Single / Aggregate は NIC a, b（, c）の観測値（bits/s、$null はフィールド欠落）。要素数が NIC 数になる。
# Ratio は未丸めの期待値。Acceptance は Verdict と異なる場合の Acceptance.Verdict。
# MissingRun は Single の nic-a を欠測にする run。OtherMissing は判定に使わない方向の欠落。
# FailedNic は Aggregate の iperf3 を終了コード 1 にする NIC の添字。Observed は NIC カウンタを合成する。
$cases = @(
    @{ Name = '境界直下（4.499 / 2.500）'; Single = 2500000000, 2400000000; Aggregate = 2250000000, 2249000000
        Ratio = 4499000000 / 2500000000; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = 'nic-a' }
    # 観測値を小数第3位へ丸めると両 NIC とも 2.500 になり、4.500 / 2.500 = 1.8 に見える
    @{ Name = '境界直下（観測値の丸めで 1.8）'; Single = 2500000000, 2500400000; Aggregate = 2250000000, 2250000000
        Ratio = 4500000000 / 2500400000; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = 'nic-b' }
    @{ Name = '境界一致'; Single = 2500000000, 2400000000; Aggregate = 2250000000, 2250000000
        Ratio = 1.8; Result = 'PASS'; Verdict = 'PARTIAL'; BestNic = 'nic-a' }
    @{ Name = '境界直上'; Single = 2500000000, 2400000000; Aggregate = 2250000000, 2250001000
        Ratio = 4500001000 / 2500000000; Result = 'PASS'; Verdict = 'PARTIAL'; BestNic = 'nic-a' }
    @{ Name = '基準ゼロ'; Single = 0, 0; Aggregate = 2250000000, 2250000000
        Ratio = $null; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = $null }
    # 表示は 0.000 Gbps でも、観測値が 0 でなければ比は有効
    @{ Name = '表示だけゼロ'; Single = 400000, 300000; Aggregate = 400000, 400000
        Ratio = 2.0; Result = 'PASS'; Verdict = 'PARTIAL'; BestNic = 'nic-a' }
    # 最速候補が欠測のとき、残りの NIC（2.400）を基準にしない
    @{ Name = '最速候補の欠測'; Single = $null, 2400000000; Aggregate = 2250000000, 2249000000
        Ratio = $null; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = $null }
    @{ Name = '最速候補の一部 run の欠測'; Single = 2500000000, 2400000000; Aggregate = 2250000000, 2250000000; Runs = 2; MissingRun = 1
        Ratio = $null; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = $null }
    @{ Name = 'Aggregate の欠測'; Single = 2500000000, 2400000000; Aggregate = 2250000000, $null
        Ratio = 0.9; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = 'nic-a' }
    @{ Name = '判定に使わない方向の欠落'; Single = 2500000000, 2400000000; Aggregate = 2250000000, 2250000000; OtherMissing = $true
        Ratio = $null; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = $null }
    # 3 NIC と同じ条件の対照: 2 NIC なら合成カウンタで中核ゲートが PASS になる
    @{ Name = '2 NIC・カウンタ観測あり'; Single = 2500000000, 2400000000; Aggregate = 2400000000, 2300000001; Runs = 5; DurationSec = 30; Observed = $true
        Ratio = 4700000001 / 2500000000; Result = 'PASS'; Verdict = 'PASS'; Acceptance = 'PARTIAL'; BestNic = 'nic-a' }
    # VELO-267: 3 本目が最速。3 本目を落とすと基準・比・効率のすべてが変わる
    @{ Name = '3 NIC'; Single = 1000000000, 2400000000, 2500000000; Aggregate = 900000000, 2300000000, 2400000001
        Ratio = 5600000001 / 2500000000; Result = 'PASS'; Verdict = 'PARTIAL'; BestNic = 'nic-c' }
    # 反復回数・時間・送出検証を満たしても、1.8 倍は 2 NIC の基準なので正式な PASS にしない
    @{ Name = '3 NIC・カウンタ観測あり'; Single = 1000000000, 2400000000, 2500000000; Aggregate = 900000000, 2300000000, 2400000001; Runs = 5; DurationSec = 30; Observed = $true
        Ratio = 5600000001 / 2500000000; Result = 'PASS'; Verdict = 'PASS_WITH_NOTE'; Acceptance = 'PARTIAL'; BestNic = 'nic-c' }
    # 残り 2 本だけなら 1.8 倍を超える値で、3 本目の欠落だけが不合格の理由になるようにする
    @{ Name = '3 NIC・3本目の単独測定の欠測'; Single = 2500000000, 2400000000, $null; Aggregate = 2400000000, 2300000000, 900000000; Observed = $true
        Ratio = $null; Result = 'FAIL'; Verdict = 'FAIL'; BestNic = $null }
    @{ Name = '3 NIC・合算の3本目の失敗'; Single = 2500000000, 2400000000, 1000000000; Aggregate = 2400000000, 2300000000, 900000000; FailedNic = 2; Observed = $true
        Ratio = 4700000000 / 2500000000; Result = 'PASS'; Verdict = 'FAIL'; BestNic = 'nic-a' }
)
$nicNames = @('nic-a', 'nic-b', 'nic-c')
$ips = @('192.0.2.1', '192.0.2.2', '192.0.2.3')
$transferBytes = 1048576000
$counters = @{}   # ifIndex → 合成カウンタの累積値（送受とも同じ値）
$fixture = $null
$downloadRun = $false

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param()
    for ($i = 0; $i -lt $fixture.Single.Count; $i++) {
        [PSCustomObject]@{
            Name = $nicNames[$i]; InterfaceDescription = "Synthetic $i"; ifIndex = 9001 + $i; Status = 'Up'
            Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = '00-00-00-00-00-00'
        }
    }
}
function Get-NetIPAddress {
    [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
    [PSCustomObject]@{ IPAddress = $ips[$InterfaceIndex - 9001]; PrefixLength = 24 }
}
function Get-NetRoute { [CmdletBinding()] param($InterfaceIndex, $DestinationPrefix) }
# 合成カウンタ。本体が読み込む lib の同名関数より優先させるため、エイリアスで置き換える
function Get-FakeStatisticsSnapshot {
    param($Adapters, $StatisticsGetterText, $SelectorName, $TimeoutSec)
    foreach ($a in $Adapters) {
        $value = [long]$counters[[int]$a.ifIndex]
        [PSCustomObject]@{ IfIndex = $a.ifIndex; Name = $a.Name; Ok = $true; SentBytes = $value; ReceivedBytes = $value; Source = 'Synthetic'; Failure = $null; Detail = $null }
    }
}
Set-Alias -Name Invoke-AdapterStatisticsSnapshot -Value Get-FakeStatisticsSnapshot
function Get-CimInstance { [CmdletBinding()] param($ClassName) }
function Invoke-FakeIperf3 { throw 'must not be executed' }
function New-Object {
    param([string]$TypeName)
    if ($TypeName -ne 'System.Net.Sockets.TcpClient') { throw "unexpected New-Object $TypeName" }
    $wait = [PSCustomObject]@{} | Add-Member -PassThru ScriptMethod WaitOne { $true }
    $client = [PSCustomObject]@{ Connected = $true; Wait = $wait }
    $client | Add-Member ScriptMethod BeginConnect { [PSCustomObject]@{ AsyncWaitHandle = $this.Wait } }
    $client | Add-Member -PassThru ScriptMethod Close { }
}
function Start-Process {
    param($FilePath, [switch]$PassThru, $WindowStyle, $ArgumentList, $RedirectStandardOutput, $RedirectStandardError)
    if ($FilePath -ne 'Invoke-FakeIperf3') { throw "unexpected Start-Process $FilePath" }
    $nic = [array]::IndexOf($ips, $ArgumentList[[array]::IndexOf($ArgumentList, '-B') + 1])
    $mode = if ((Split-Path -Leaf $RedirectStandardOutput) -like 'iperf3_single_*') { 'Single' } else { 'Aggregate' }
    $measured = $fixture[$mode][$nic]
    if ($mode -eq 'Single' -and $nic -eq 0 -and $fixture.MissingRun -and $RedirectStandardOutput -like "*_run$($fixture.MissingRun)_*.json") { $measured = $null }
    # 判定に使わない方向には別の値を入れ、方向の取り違えを検出する
    $other = if ($fixture.OtherMissing -and $mode -eq 'Single' -and $nic -eq 0) { $null } else { 1000000000 }
    $sent, $received = if ($downloadRun) { $other, $measured } else { $measured, $other }
    $field = { param($Value) if ($null -ne $Value) { ", `"bits_per_second`": $Value" } }
    $json = '{{ "end": {{ "sum_sent": {{ "bytes": {2}{0} }}, "sum_received": {{ "bytes": {2}{1} }} }} }}' -f (& $field $sent), (& $field $received), $transferBytes
    [System.IO.File]::WriteAllText($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RedirectStandardOutput), $json)
    $counters[9001 + $nic] += $transferBytes
    $exitCode = if ($mode -eq 'Aggregate' -and $nic -eq $fixture.FailedNic) { 1 } else { 0 }
    [PSCustomObject]@{ Handle = 1; ExitCode = $exitCode } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
}

. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

Write-Host '=== verify-bandwidth.ps1 最速単独 NIC 比（合成 iperf3 JSON）===' -ForegroundColor Cyan

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-ratio-$([guid]::NewGuid().ToString('N'))"
try {
    foreach ($reverse in @($false, $true)) {
        $downloadRun = $reverse
        for ($i = 0; $i -lt $cases.Count; $i++) {
            $fixture = $cases[$i]
            $label = "$(if ($reverse) { 'Download' } else { 'Upload' })/$($fixture.Name)"
            $out = Join-Path $root "$reverse-$i"
            $runs = if ($fixture.Runs) { $fixture.Runs } else { 1 }
            $nicCount = $fixture.Single.Count
            $counters.Clear()
            # セレクターのない定義では、カウンタ採取は「利用不可」になる（どちらも実 NIC を読まない）
            if ($fixture.Observed) { function Get-NetAdapterStatistics { param($InterfaceIndex) } }
            else { function Get-NetAdapterStatistics { param() } }

            & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -Mode Both -Runs $runs `
                -DurationSec $(if ($fixture.DurationSec) { $fixture.DurationSec } else { 5 }) -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $out -Reverse:$reverse 6>$null 3>$null

            $jsonText = Get-Content -Path (Join-Path $out 'velocix-verify_*.json') -Raw -Encoding UTF8
            $report = $jsonText | ConvertFrom-Json
            $gate = $report.Gate
            $check = @($gate.Checks)[0]
            $ratio = $fixture.Ratio
            $rounded = if ($null -ne $ratio) { [math]::Round($ratio, 3) } else { $null }

            Assert-Equal $fixture.Result $check.Result "${label}: 比のチェック Result"
            Assert-Equal ($fixture.Result -eq 'PASS') $check.Pass "${label}: 比のチェック Pass"
            Assert-Equal $fixture.Verdict $gate.Verdict "${label}: Gate.Verdict"
            Assert-Equal $fixture.Verdict $report.Acceptance.CoreVerdict "${label}: Acceptance.CoreVerdict"
            Assert-Equal $(if ($fixture.Acceptance) { $fixture.Acceptance } else { $fixture.Verdict }) $report.Acceptance.Verdict "${label}: Acceptance.Verdict"
            Assert-Equal $fixture.BestNic $gate.BestNic "${label}: BestNic"
            # Windows PowerShell 5.1 の ConvertFrom-Json は小数を decimal で返すため、double に揃えて比較する
            $actualRatio = $gate.AggregationRatioVsBestUnrounded
            if ($null -ne $actualRatio) { $actualRatio = [double]$actualRatio }
            Assert-Equal $ratio $actualRatio "${label}: 未丸めの比"
            Assert-Equal $rounded $gate.AggregationRatioVsBest "${label}: 既存フィールドは小数第3位の表示値"

            # 元の観測値を残し、既存フィールドは従来の丸めを保つ
            $single = @($report.Results | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq 'nic-b' })[0]
            $aggregate = @($report.Results | Where-Object { $_.Mode -eq 'Aggregate' })[0]
            $gbpsName, $bpsName = if ($reverse) { 'RecvGbps', 'RecvBitsPerSecond' } else { 'SentGbps', 'SentBitsPerSecond' }
            Assert-Equal $fixture.Single[1] $single.$bpsName "${label}: Single の観測値"
            Assert-Equal ([math]::Round($fixture.Single[1] / 1e9, 3)) $single.$gbpsName "${label}: Single の表示値"
            $otherBps = if ($reverse) { $single.SentBitsPerSecond } else { $single.RecvBitsPerSecond }
            Assert-Equal 1000000000 $otherBps "${label}: nic-b の逆方向速度"
            if ($fixture.OtherMissing) {
                $excluded = @($report.Results | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq 'nic-a' })
                Assert-Equal 0 $excluded.Count "${label}: 逆方向速度が欠測した単独測定は除外"
            }
            $okNics = @(0..($nicCount - 1) | Where-Object { $null -ne $fixture.Aggregate[$_] -and $_ -ne $fixture.FailedNic })
            $failedNics = @(0..($nicCount - 1) | Where-Object { $okNics -notcontains $_ })
            $total = ($okNics | ForEach-Object { $fixture.Aggregate[$_] } | Measure-Object -Sum).Sum
            Assert-Equal $total $aggregate.TotalBitsPerSecond "${label}: Aggregate の観測値合計"
            Assert-Equal ([math]::Round($total / 1e9, 3)) $aggregate.TotalGbps "${label}: Aggregate の表示値"

            # 全 NIC が候補・単独行・合算内訳に入る
            $expectedNics = $nicNames[0..($nicCount - 1)] -join ','
            Assert-Equal $expectedNics (@($report.Candidates | ForEach-Object { $_.Name }) -join ',') "${label}: 候補 NIC"
            Assert-Equal $nicCount $gate.CandidateNicCount "${label}: CandidateNicCount"
            $expectedSingleRows = 0
            for ($n = 0; $n -lt $nicCount; $n++) {
                $expectedRows = if ($null -eq $fixture.Single[$n] -or ($n -eq 0 -and $fixture.OtherMissing)) { 0 } elseif ($n -eq 0 -and $fixture.MissingRun) { $runs - 1 } else { $runs }
                $expectedSingleRows += $expectedRows
                $rows = @($report.Results | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq $nicNames[$n] })
                Assert-Equal $expectedRows $rows.Count "${label}: $($nicNames[$n]) の単独行数"
                Assert-Equal 0 @($rows | Where-Object { $_.$bpsName -ne $fixture.Single[$n] }).Count "${label}: $($nicNames[$n]) の単独の観測値"
            }
            $aggregateRows = @($report.Results | Where-Object { $_.Mode -eq 'Aggregate' })
            Assert-Equal $runs $aggregateRows.Count "${label}: Aggregate の行数"
            $expectedPerNic = @($okNics | ForEach-Object { "$($nicNames[$_]):$(5201 + $_):$($fixture.Aggregate[$_])" }) -join ','
            foreach ($row in $aggregateRows) {
                Assert-Equal $expectedPerNic (@($row.PerNic | ForEach-Object { "$($_.Nic):$($_.ServerPort):$([long]$_.$bpsName)" }) -join ',') "${label}: Aggregate run$($row.Run) の NIC 別内訳"
                Assert-Equal (@($failedNics | ForEach-Object { $nicNames[$_] }) -join ',') (@($row.FailedNics) -join ',') "${label}: Aggregate run$($row.Run) の FailedNics"
                Assert-Equal ($failedNics.Count -eq 0) $row.Complete "${label}: Aggregate run$($row.Run) の Complete"
            }

            # 全 run 完了、合算効率、最速単独基準
            $allComplete = ($expectedSingleRows -eq $nicCount * $runs) -and $failedNics.Count -eq 0
            Assert-Equal $allComplete $gate.RunsComplete "${label}: RunsComplete"
            Assert-Equal $(if ($allComplete) { 'PASS' } else { 'FAIL' }) @($gate.Checks)[2].Result "${label}: 全 run 完了のチェック Result"
            $singleStats = $fixture.Single | Measure-Object -Sum -Maximum
            $efficiency = if ($null -ne $ratio) { [math]::Round($total / $singleStats.Sum, 3) } else { $null }
            Assert-Equal $efficiency $gate.AggregationEfficiency "${label}: 合算効率"
            $bestBps = if ($expectedSingleRows -eq $nicCount * $runs) { $singleStats.Maximum } else { $null }
            Assert-Equal $bestBps $gate.BestSingleMeanBitsPerSecond "${label}: 最速単独 NIC の平均"

            if ($fixture.Observed) {
                # 失敗は測定の欠落だけが原因になる（送出検証は観測した全行で PASS）
                Assert-Equal ($expectedSingleRows + $okNics.Count * $runs) $gate.SendCheckCounts.PASS "${label}: 送出検証 PASS の件数"
                Assert-Equal 'PASS' @($gate.Checks)[3].Result "${label}: 送出検証のチェック Result"
                $noteReasons = @($report.Acceptance.Reasons | Where-Object { $_ -like '*PASS_WITH_NOTE*' })
                Assert-Equal $(if ($fixture.Verdict -eq 'PASS_WITH_NOTE') { 1 } else { 0 }) $noteReasons.Count "${label}: 2 NIC 以外であることの Acceptance の理由"
            }

            $errors = @((Test-VelocixVerifyArtifact -Text $jsonText).Findings | Where-Object { $_.Level -eq 'ERROR' })
            Assert-Equal '' (@($errors | ForEach-Object { $_.Message }) -join ' | ') "${label}: 成果物検査で ERROR なし"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
