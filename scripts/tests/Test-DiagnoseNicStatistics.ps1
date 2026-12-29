<#
.SYNOPSIS
    VELOCIX — diagnose-nic-statistics.ps1 のサンプリング増分の回帰テスト（VELO-159）

.DESCRIPTION
    diagnose-nic-statistics.ps1 本体を最後まで実行し、出力 JSON と画面表示を検証する。
    カウンターのリセット・スナップショット欠落・取得失敗・取得元変更の区間が、増分ではなく
    null と理由になること、正常な増分と実測ゼロが保持されることを確認する。

    NIC 検出と前後のスナップショットは合成値に置き換える。ネットワーク通信はせず、
    実機カウンターの検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-DiagnoseNicStatistics.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — Windows PowerShell 5.1 でも実行するため。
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

function New-Counter {
    param([long]$Sent, [long]$Received, [string]$Source = 'NetAdapterStatistics')
    @{ Ok = $true; SentBytes = $Sent; ReceivedBytes = $Received; Source = $Source; Failure = $null; Detail = $null }
}
function New-Failure {
    param([string]$Failure, [string]$Detail)
    @{ Ok = $false; SentBytes = $null; ReceivedBytes = $null; Source = $null; Failure = $Failure; Detail = $Detail }
}

# Before / After が $null のケースは、その回のスナップショットに記録自体がない。
# Reason は DeltaReason に含まれるべき文字列（空 = DeltaReason は null）。
$nas = 'NetAdapterStatistics'
$big = 9000000000000000000
$cases = @(
    @{ Name = 'increase'; Before = New-Counter 1000 2000; After = New-Counter 1500 2700; Sent = 500; Received = 700; Source = $nas; Reason = @() }
    @{ Name = 'zero'; Before = New-Counter 1000 2000; After = New-Counter 1000 2000; Sent = 0; Received = 0; Source = $nas; Reason = @() }
    @{ Name = 'large'; Before = New-Counter ($big - 1) 5000000000; After = New-Counter $big 15000000000; Sent = 1; Received = 10000000000; Source = $nas; Reason = @() }
    @{ Name = 'sent-reset'; Before = New-Counter 5000 2000; After = New-Counter 100 2300; Sent = $null; Received = 300; Source = $nas; Reason = @('送信カウンターが減少 (5000 → 100)') }
    @{ Name = 'received-reset'; Before = New-Counter 5000 2000; After = New-Counter 5000 0; Sent = 0; Received = $null; Source = $nas; Reason = @('受信カウンターが減少 (2000 → 0)') }
    @{ Name = 'both-reset'; Before = New-Counter 5000 2000; After = New-Counter 10 20; Sent = $null; Received = $null; Source = $nas; Reason = @('送信カウンターが減少', '受信カウンターが減少') }
    @{ Name = 'before-missing'; Before = $null; After = New-Counter 10 20; Sent = $null; Received = $null; Source = " → $nas"; Reason = @('測定前のスナップショットなし') }
    @{ Name = 'after-missing'; Before = New-Counter 10 20; After = $null; Sent = $null; Received = $null; Source = "$nas → "; Reason = @('測定後のスナップショットなし') }
    @{ Name = 'before-failed'; Before = New-Failure 'NoData' 'no instance'; After = New-Counter 10 20; Sent = $null; Received = $null; Source = " → $nas"; Reason = @('測定前の取得失敗 (NoData: no instance)') }
    @{ Name = 'after-failed'; Before = New-Counter 10 20; After = New-Failure 'Timeout' 'stalled'; Sent = $null; Received = $null; Source = "$nas → "; Reason = @('測定後の取得失敗 (Timeout: stalled)') }
    @{ Name = 'both-failed'; Before = New-Failure 'Error' 'first'; After = New-Failure 'Error' 'second'; Sent = $null; Received = $null; Source = ' → '; Reason = @('測定前の取得失敗 (Error: first)', '測定後の取得失敗 (Error: second)') }
    @{ Name = 'source-changed'; Before = New-Counter 10 20; After = New-Counter 900 900 'PerfCounterRaw'; Sent = $null; Received = $null; Source = "$nas → PerfCounterRaw"; Reason = @("カウンター取得元が変更 ($nas → PerfCounterRaw)") }
)
for ($i = 0; $i -lt $cases.Count; $i++) { $cases[$i].IfIndex = $i + 1 }

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
$fakeState = @{ Snapshots = 0; Slept = @() }
function Get-NetAdapter {
    [CmdletBinding()] param()
    foreach ($c in $cases) {
        [PSCustomObject]@{ Name = $c.Name; ifIndex = $c.IfIndex; InterfaceDescription = "Synthetic $($c.Name)"; Status = 'Up'; LinkSpeed = '2.5 Gbps' }
    }
}
function Get-NetAdapterStatistics {
    [CmdletBinding()] param($Name, $InterfaceDescription)
    [PSCustomObject]@{ Name = $Name; SentBytes = 1; ReceivedBytes = 2 }
}
function Get-CimInstance { [CmdletBinding()] param($ClassName) }
function Start-Sleep { param($Seconds) $fakeState.Slept += $Seconds }
function Get-FakeSnapshot {
    param($Adapters, $StatisticsGetterText, $SelectorName, $TimeoutSec)
    $fakeState.Snapshots++
    $side = if ($fakeState.Snapshots -eq 1) { 'Before' } else { 'After' }
    foreach ($c in $cases) {
        if ($null -eq $c[$side]) { continue }
        $r = $c[$side]
        [PSCustomObject]@{
            IfIndex = $c.IfIndex; Name = $c.Name; Ok = $r.Ok; SentBytes = $r.SentBytes; ReceivedBytes = $r.ReceivedBytes
            Source = $r.Source; Failure = $r.Failure; Detail = $r.Detail; ErrorId = $null; ErrorCategory = $null
        }
    }
}
# 本体が dot-source するライブラリの同名関数より優先させるため、エイリアスで置き換える
Set-Alias -Name Invoke-AdapterStatisticsSnapshot -Value Get-FakeSnapshot

$outRoot = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-nic-diagnosis-$([guid]::NewGuid().ToString('N'))"

function Invoke-Script {
    param([string]$Name, [int]$Interval)
    $fakeState.Snapshots = 0
    $fakeState.Slept = @()
    $out = Join-Path $outRoot $Name
    $display = & (Join-Path $PSScriptRoot '../diagnose-nic-statistics.ps1') -SampleIntervalSec $Interval -OutputDir $out 6>&1 | Out-String -Width 400
    $json = @(Get-ChildItem -LiteralPath $out -Filter 'nic-statistics-diagnosis_*.json')
    Assert-Equal 1 $json.Count "${Name}: JSON を 1 件出力"
    $text = Get-Content -LiteralPath $json[0].FullName -Raw -Encoding UTF8
    [PSCustomObject]@{ Display = $display; Text = $text; Report = $text | ConvertFrom-Json }
}

Write-Host '=== diagnose-nic-statistics.ps1 サンプリング増分（模擬スナップショット）===' -ForegroundColor Cyan

try {
    $run = Invoke-Script 'sampled' 3
    Assert-Equal 2 $fakeState.Snapshots '2 回サンプリング'
    Assert-Equal '3' ($fakeState.Slept -join ',') '指定した間隔だけ待つ'
    Assert-Equal 'GeneratedAt,ComputerName,SampleIntervalSec,StatisticsPlan,PerfCounterClass,Adapters,ShippedPath' (@($run.Report.PSObject.Properties.Name) -join ',') '最上位フィールドは変更なし'
    Assert-Equal 'Ran,Before,After,Deltas' (@($run.Report.ShippedPath.PSObject.Properties.Name) -join ',') 'ShippedPath のフィールドは変更なし'
    Assert-Equal $cases.Count @($run.Report.ShippedPath.Deltas).Count 'アダプターごとに 1 行'

    # 表の列位置は見出しから求める（値がない列は空白になる）
    $lines = @($run.Display -split '\r?\n')
    $header = @($lines | Where-Object { $_ -match '^Name\s+IfIndex\s+Source\s+SentDeltaBytes\s+ReceivedDeltaBytes' })
    Assert-Equal 1 $header.Count '増分の表を 1 つ表示'
    $sentAt = ([string]$header[0]).IndexOf('SentDeltaBytes')
    $receivedAt = ([string]$header[0]).IndexOf('ReceivedDeltaBytes')

    foreach ($c in $cases) {
        $rows = @($run.Report.ShippedPath.Deltas | Where-Object { $_.IfIndex -eq $c.IfIndex })
        Assert-Equal 1 $rows.Count "$($c.Name): 行がある"
        if ($rows.Count -ne 1) { continue }
        $row = $rows[0]
        Assert-Equal 'Name,IfIndex,Source,SentDeltaBytes,ReceivedDeltaBytes,DeltaReason' (@($row.PSObject.Properties.Name) -join ',') "$($c.Name): 既存フィールドの順序を維持し、末尾に DeltaReason"
        Assert-Equal $c.Name $row.Name "$($c.Name): Name"
        Assert-Equal $c.Source $row.Source "$($c.Name): Source"
        Assert-Equal $c.Sent $row.SentDeltaBytes "$($c.Name): SentDeltaBytes"
        Assert-Equal $c.Received $row.ReceivedDeltaBytes "$($c.Name): ReceivedDeltaBytes"
        # 片方向だけ欠測でも、有効な方向の数値は正しい列に出る（取得元が 1 つの行だけ。'→' の表示幅は環境で変わる）
        if ($c.Source -eq $nas) {
            $line = @($lines | Where-Object { $_ -match "^$($c.Name)\s+$($c.IfIndex)\s+$nas(\s|$)" })
            Assert-Equal 1 $line.Count "$($c.Name): 増分の表に行がある"
            $text = ([string]$line[0]).PadRight($receivedAt + 'ReceivedDeltaBytes'.Length)
            Assert-Equal ([string]$c.Sent) $text.Substring($sentAt, $receivedAt - $sentAt).Trim() "$($c.Name): 表の SentDeltaBytes"
            Assert-Equal ([string]$c.Received) $text.Substring($receivedAt).Trim() "$($c.Name): 表の ReceivedDeltaBytes"
        }
        $shown = $run.Display.Contains("[欠測理由] $($c.Name) (ifIndex $($c.IfIndex)): ")
        if ($c.Reason.Count -eq 0) {
            Assert-Equal $null $row.DeltaReason "$($c.Name): DeltaReason は null"
            Assert-Equal $false $shown "$($c.Name): 理由を表示しない"
        }
        else {
            foreach ($reason in $c.Reason) {
                Assert-Equal $true ([string]$row.DeltaReason).Contains($reason) "$($c.Name): DeltaReason に '$reason'（実際: '$($row.DeltaReason)'）"
            }
            Assert-Equal $true $shown "$($c.Name): 理由を表示"
            Assert-Equal $true $run.Display.Contains([string]$row.DeltaReason) "$($c.Name): 表示と JSON の理由が一致"
        }
    }

    # --- 1 回だけの採取: 増分なし（従来どおり）-----------------------------
    $single = Invoke-Script 'single' 0
    Assert-Equal 1 $fakeState.Snapshots '間隔 0: 1 回だけ採取'
    Assert-Equal 0 @($single.Report.ShippedPath.Deltas).Count '間隔 0: Deltas は空'
    Assert-Equal $false $single.Display.Contains('[欠測理由]') '間隔 0: 理由の表示なし'
}
finally {
    if (Test-Path -LiteralPath $outRoot) { Remove-Item -LiteralPath $outRoot -Recurse -Force }
}

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
Write-Host '全項目合格（合成データによる検証 — 実機カウンターの検証ではない）。' -ForegroundColor Green
exit 0
