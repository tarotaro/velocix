#requires -Version 7.0
<#
.SYNOPSIS
    VELOCIX — test-local-benchmark.ps1 の NIC 指定の適用結果表示の回帰テスト（VELO-158）

.DESCRIPTION
    test-local-benchmark.ps1 から Test-Direction を取り出し、合成したベンチマーク JSON を
    渡して、Upload / Download の出力とエラーを検証する。CLI の起動は置き換える
    （ネットワーク通信・プロセス起動なし、OS 中立）。

    スクリプト全体の実行、Windows でのソケットへの NIC 指定、物理帯域の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-LocalBenchmark.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ($Expected -ceq $Actual) {
        $script:Pass++
        Write-Host "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# --- 対象の関数だけを読み込む（本体は Windows 専用で exit するため実行しない）---
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot '../test-local-benchmark.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw "test-local-benchmark.ps1 の構文エラー: $($parseErrors[0].Message)" }
$function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-Direction'
    }, $false)
if (!$function) { throw 'Test-Direction が見つかりません。' }
. ([scriptblock]::Create($function.Extent.Text))

# --- CLI の置き換え -------------------------------------------------------
$LocalIPv4 = '192.0.2.10'
$nic = [PSCustomObject]@{ Id = '{synthetic}'; Name = 'Synthetic NIC'; IPv4InterfaceIndex = 9001 }
$script:Json = ''
$script:Closed = 0

function Start-Cli([string[]]$Arguments) {
    $verb = if ($Arguments[0] -eq 'sink') { 'listening' } else { 'streaming' }
    $line = "TCP $($Arguments[0]) $verb on ${LocalIPv4}:50000"
    $reader = [System.IO.StringReader]::new($line)
    [PSCustomObject]@{ StandardError = $reader; HasExited = $false }
}
function Close-Cli($Process) { $script:Closed++ }
function Invoke-CliJson([string[]]$Arguments) { $script:Json | ConvertFrom-Json }

function New-Report([string]$Direction) {
    $sent = if ($Direction -eq 'Upload') { 4096 } else { 0 }
    $received = 4096 - $sent
    [ordered]@{
        Host = $LocalIPv4; Port = 50000; Direction = $Direction
        Totals = [ordered]@{
            TotalBytesSent = $sent; TotalBytesReceived = $received; TotalTransferredBytes = 4096
            TotalMbitsPerSecond = 0.5; TotalConnectionsEstablished = 1
        }
        PerNic = @([ordered]@{
                NicName = $nic.Name; LocalAddress = $LocalIPv4; InterfaceIndex = 9001
                ConnectionsPlanned = 1; ConnectionsEstablished = 1; UnicastInterfaceApplied = $true
                BytesSent = $sent; BytesReceived = $received; TransferredBytes = 4096
                Direction = $Direction; MbitsPerSecond = 0.5; Errors = @()
            })
    }
}

# Edit で合成レポートを変更し、出力行（失敗時は "ERROR: メッセージ"）を返す。
function Invoke-Case([string]$Direction, [scriptblock]$Edit) {
    $report = New-Report $Direction
    & $Edit $report $report.PerNic[0]
    $script:Json = $report | ConvertTo-Json -Depth 5
    $script:Closed = 0
    $peer, $field = if ($Direction -eq 'Upload') { 'sink', 'BytesSent' } else { 'source', 'BytesReceived' }
    try { @(Test-Direction $Direction $peer $field) -join "`n" }
    catch { "ERROR: $($_.Exception.Message)" }
}

Write-Host '=== test-local-benchmark.ps1 NIC 指定の適用結果（合成レポート）===' -ForegroundColor Cyan

foreach ($d in 'Upload', 'Download') {
    $transfer = "$d (Synthetic NIC, 192.0.2.10:50000): 1 connection, 4096 application bytes."
    $option = "$d NIC interface option (UnicastInterfaceApplied):"
    $format = "ERROR: Invalid $d report format: UnicastInterfaceApplied"
    $byteField = if ($d -eq 'Upload') { 'BytesSent' } else { 'BytesReceived' }

    $cases = @(
        @{ Name = 'true は適用済み'; Edit = { }; Expected = "$transfer`n$option applied." }
        @{ Name = 'false は転送成功のままアドレスバインドのみ'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false }
            Expected = "$transfer`n$option not applied (transfer used address binding only)." }
        @{ Name = '欠落は形式エラー'; Edit = { param($r, $n) $n.Remove('UnicastInterfaceApplied') }
            Expected = "$format is missing." }
        @{ Name = '文字列 "false" は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = 'false' }
            Expected = "$format must be a JSON boolean, got String." }
        @{ Name = 'null は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $null }
            Expected = "$format must be a JSON boolean, got null." }
        @{ Name = '数値 0 は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = 0 }
            Expected = "$format must be a JSON boolean, got Int64." }

        # 既存チェックは、適用結果が false でも従来どおり失敗にする
        @{ Name = '接続先の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $r.Port = 50001 }
            Expected = "ERROR: Unexpected endpoint, direction or NIC count in $d report." }
        @{ Name = 'LocalAddress の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.LocalAddress = '192.0.2.11' }
            Expected = "ERROR: Unexpected NIC binding in $d report." }
        @{ Name = 'InterfaceIndex の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.InterfaceIndex = 9002 }
            Expected = "ERROR: Unexpected NIC binding in $d report." }
        @{ Name = '接続失敗'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.ConnectionsEstablished = 0; $n.Errors = @('refused') }
            Expected = "ERROR: $d connection failed: refused" }
        @{ Name = '転送 0 バイト'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.$byteField = 0; $n.TransferredBytes = 0 }
            Expected = "ERROR: Invalid $d byte count." }
        @{ Name = '合計の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $r.Totals.TotalTransferredBytes = 4097 }
            Expected = "ERROR: $d TransferredBytes total mismatch." }
    )
    foreach ($case in $cases) {
        Assert-Equal $case.Expected (Invoke-Case $d $case.Edit) "${d}: $($case.Name)"
        Assert-Equal 1 $script:Closed "${d}: $($case.Name) — 相手側プロセスを終了する"
    }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
