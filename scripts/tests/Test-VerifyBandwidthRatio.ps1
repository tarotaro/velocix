<#
.SYNOPSIS
    VELOCIX — verify-bandwidth.ps1 の最速単独 NIC 比の判定精度の回帰テスト（VELO-140）

.DESCRIPTION
    verify-bandwidth.ps1 本体を最後まで実行し、合成 iperf3 JSON の観測値から
    Gate.Checks / Gate.Verdict / Acceptance までを検証する。表示用の丸めで 1.8 倍に
    届く値を合格にしないこと、単独測定が 0 または欠測のとき合算比を主張しないことを確認する。

    NIC 検出・接続確認・iperf3 起動はこのファイルの関数で置き換える（ネットワーク
    通信・プロセス起動・権限昇格なし、OS 中立）。NIC カウンタは取得不能として扱うため、
    比が合格しても Verdict は PARTIAL になる。実機の帯域の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBandwidthRatio.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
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

# Single / Aggregate は NIC a, b の観測値（bits/s、$null はフィールド欠落）。Ratio は未丸めの期待値。
# MissingRun は Single の nic-a を欠測にする run。OtherMissing は判定に使わない方向の欠落。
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
)
$ips = @('192.0.2.1', '192.0.2.2')
$fixture = $null
$downloadRun = $false

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param()
    foreach ($i in 0, 1) {
        [PSCustomObject]@{
            Name = @('nic-a', 'nic-b')[$i]; InterfaceDescription = "Synthetic $i"; ifIndex = 9001 + $i; Status = 'Up'
            Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = '00-00-00-00-00-00'
        }
    }
}
function Get-NetIPAddress {
    [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
    [PSCustomObject]@{ IPAddress = $ips[$InterfaceIndex - 9001]; PrefixLength = 24 }
}
function Get-NetRoute { [CmdletBinding()] param($InterfaceIndex, $DestinationPrefix) }
# セレクターのない定義なので、カウンタ採取は「利用不可」になる（実 NIC を読まない）
function Get-NetAdapterStatistics { param() }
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
    $json = '{{ "end": {{ "sum_sent": {{ "bytes": 1048576000{0} }}, "sum_received": {{ "bytes": 1048576000{1} }} }} }}' -f (& $field $sent), (& $field $received)
    [System.IO.File]::WriteAllText($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RedirectStandardOutput), $json)
    [PSCustomObject]@{ Handle = 1; ExitCode = 0 } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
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

            & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -Mode Both -Runs $(if ($fixture.Runs) { $fixture.Runs } else { 1 }) `
                -DurationSec 5 -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $out -Reverse:$reverse 6>$null 3>$null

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
            Assert-Equal $fixture.Verdict $report.Acceptance.Verdict "${label}: Acceptance.Verdict"
            Assert-Equal $fixture.BestNic $gate.BestNic "${label}: BestNic"
            Assert-Equal $ratio $gate.AggregationRatioVsBestUnrounded "${label}: 未丸めの比"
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
            $total = $fixture.Aggregate[0] + $fixture.Aggregate[1]
            Assert-Equal $total $aggregate.TotalBitsPerSecond "${label}: Aggregate の観測値合計"
            Assert-Equal ([math]::Round($total / 1e9, 3)) $aggregate.TotalGbps "${label}: Aggregate の表示値"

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
