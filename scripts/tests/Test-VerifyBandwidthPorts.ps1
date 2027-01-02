<#
.SYNOPSIS
    VELOCIX — verify-bandwidth.ps1 の測定モード別ポート割り当ての回帰テスト（VELO-276）

.DESCRIPTION
    verify-bandwidth.ps1 本体を合成 NIC で最後まで実行し、接続確認・iperf3・MultiConn に
    渡されたポートと、レポートの AggregateServerPorts を確認する。
      - Single / MultiConn は -ServerPort の 1 ポートだけを使う（65535 でも実行できる）。
      - Aggregate / Both は NIC 別の連続ポートを使い、65535 を超える場合は計測前に拒否する。

    NIC 検出・接続確認・iperf3 起動・MultiConn の送信はこのファイルの定義で置き換える
    （ネットワーク通信・権限昇格なし）。実機の帯域や送出 NIC の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBandwidthPorts.ps1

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
    if ($Expected -ceq $Actual) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
$nicCount = 2
$probedPorts = [System.Collections.Generic.List[int]]::new()
$iperf3Ports = [System.Collections.Generic.List[string]]::new()

function Get-NetAdapter {
    [CmdletBinding()] param()
    for ($i = 1; $i -le $nicCount; $i++) {
        [PSCustomObject]@{
            Name = "nic-$i"; InterfaceDescription = "Synthetic nic-$i"; ifIndex = 9000 + $i; Status = 'Up'
            Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = '00-00-00-00-00-00'
        }
    }
}
function Get-NetIPAddress {
    [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
    [PSCustomObject]@{ IPAddress = "192.0.2.$($InterfaceIndex - 9000)"; PrefixLength = 24 }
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
    $client = [PSCustomObject]@{ Connected = $true; Wait = $wait; Probed = $probedPorts }
    $client | Add-Member ScriptMethod BeginConnect {
        param($Ip, $Port)
        $this.Probed.Add($Port)
        [PSCustomObject]@{ AsyncWaitHandle = $this.Wait }
    }
    $client | Add-Member -PassThru ScriptMethod Close { }
}
function Start-Process {
    param($FilePath, [switch]$PassThru, $WindowStyle, $ArgumentList, $RedirectStandardOutput, $RedirectStandardError)
    if ($FilePath -ne 'Invoke-FakeIperf3') { throw "unexpected Start-Process $FilePath" }
    $iperf3Ports.Add($ArgumentList[[array]::IndexOf($ArgumentList, '-p') + 1])
    [System.IO.File]::WriteAllText($RedirectStandardOutput,
        '{ "end": { "sum_sent": { "bytes": 1048576000, "bits_per_second": 2000000000 }, "sum_received": { "bytes": 1048576000, "bits_per_second": 2000000000 } } }')
    [PSCustomObject]@{ Handle = 1; ExitCode = 0 } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
}
# 本体は同名の型があれば再定義しない。渡されたポートを記録し、送信はしない。
Add-Type -TypeDefinition @'
using System.Collections.Generic;
namespace Velocix.Verify
{
    public class MultiConnResult
    {
        public string BindIp; public int IfIndex; public long BytesWritten; public double Seconds; public string Error;
    }
    public static class MultiConn
    {
        public static List<int> Ports = new List<int>();
        public static List<MultiConnResult> Run(string serverIp, int port, string[] bindIps, int[] bindIfIndexes,
                                                int connectionsPerBind, int durationSec, int connectTimeoutMs)
        {
            Ports.Add(port);
            var results = new List<MultiConnResult>();
            for (int i = 0; i < bindIps.Length; i++)
                for (int c = 0; c < connectionsPerBind; c++)
                    results.Add(new MultiConnResult { BindIp = bindIps[i], IfIndex = bindIfIndexes[i], BytesWritten = 1048576, Seconds = durationSec });
            return results;
        }
    }
}
'@

. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

Write-Host '=== verify-bandwidth.ps1 測定モード別のポート（合成 NIC）===' -ForegroundColor Cyan

# Port が $null なら -ServerPort を省略する（既定 5201）。
# Probed / Iperf3 / Multi は使用順、Aggregate はレポートの AggregateServerPorts。
# Error があるケースは、計測を始めずにそのメッセージで失敗すること。
$cases = @(
    @{ Mode = 'Single'; Nics = 2; Port = 65535; Probed = '65535'; Iperf3 = '65535,65535'; Multi = ''; Aggregate = '' }
    @{ Mode = 'MultiConn'; Nics = 2; Port = 65535; Probed = '65535'; Iperf3 = ''; Multi = '65535'; Aggregate = '' }
    @{ Mode = 'Single'; Nics = 3; Port = 65535; Probed = '65535'; Iperf3 = '65535,65535,65535'; Multi = ''; Aggregate = '' }
    @{ Mode = 'MultiConn'; Nics = 3; Port = 65535; Probed = '65535'; Iperf3 = ''; Multi = '65535'; Aggregate = '' }
    @{ Mode = 'Aggregate'; Nics = 2; Port = 65535; Error = 'ポート範囲が 65535 を超えます' }
    @{ Mode = 'Both'; Nics = 2; Port = 65535; Error = 'ポート範囲が 65535 を超えます' }
    @{ Mode = 'Both'; Nics = 3; Port = 65534; Error = 'ポート範囲が 65535 を超えます' }
    # 上限内の Aggregate / Both は従来どおり
    @{ Mode = 'Aggregate'; Nics = 2; Port = 65534; Probed = '65534,65534,65535'; Iperf3 = '65534,65535'; Multi = ''; Aggregate = '65534,65535' }
    @{ Mode = 'Both'; Nics = 3; Port = 65533; Probed = '65533,65533,65534,65535'; Iperf3 = '65533,65533,65533,65533,65534,65535'; Multi = ''; Aggregate = '65533,65534,65535' }
    @{ Mode = 'Aggregate'; Nics = 1; Port = 65535; Probed = '65535,65535'; Iperf3 = '65535'; Multi = ''; Aggregate = '65535' }
    # 既定の接続先
    @{ Mode = 'Single'; Nics = 2; Port = $null; Probed = '5201'; Iperf3 = '5201,5201'; Multi = ''; Aggregate = '' }
    @{ Mode = 'MultiConn'; Nics = 2; Port = $null; Probed = '5201'; Iperf3 = ''; Multi = '5201'; Aggregate = '' }
    @{ Mode = 'Both'; Nics = 2; Port = $null; Probed = '5201,5201,5202'; Iperf3 = '5201,5201,5201,5202'; Multi = ''; Aggregate = '5201,5202' }
)
# 有効範囲外の指定は、どのモードでも接続確認と出力先の作成より前に拒否する
foreach ($mode in 'Single', 'MultiConn', 'Aggregate', 'Both') {
    foreach ($port in -1, 0, 65536) {
        $cases += @{ Mode = $mode; Nics = 2; Port = $port; Error = '-ServerPort は 1〜65535'; NoOutput = $true }
    }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-ports-$([guid]::NewGuid().ToString('N'))"
try {
    $index = 0
    foreach ($case in $cases) {
        $label = "$($case.Mode) / $($case.Nics) NIC / $(if ($null -eq $case.Port) { '既定ポート' } else { $case.Port })"
        $out = Join-Path $root ($index++)
        $nicCount = $case.Nics
        $probedPorts.Clear(); $iperf3Ports.Clear(); [Velocix.Verify.MultiConn]::Ports.Clear()

        $run = @{ ServerIp = '192.0.2.100'; Mode = $case.Mode; Runs = 1; DurationSec = 5; Iperf3Path = 'Invoke-FakeIperf3'; OutputDir = $out }
        if ($null -ne $case.Port) { $run['ServerPort'] = $case.Port }
        $message = ''
        try { & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') @run 6>$null 3>$null }
        catch { $message = $_.Exception.Message }

        if ($case.Error) {
            Assert-Equal $true $message.Contains($case.Error) "${label}: 拒否の理由 (実際: '$message')"
            Assert-Equal 0 ($iperf3Ports.Count + [Velocix.Verify.MultiConn]::Ports.Count) "${label}: 計測を開始しない"
            if ($case.NoOutput) {
                Assert-Equal 0 $probedPorts.Count "${label}: 接続確認をしない"
                Assert-Equal $false (Test-Path -LiteralPath $out) "${label}: 出力先を作らない"
            }
            continue
        }

        Assert-Equal '' $message "${label}: 例外なし"
        Assert-Equal $case.Probed ($probedPorts -join ',') "${label}: 接続確認のポート"
        Assert-Equal $case.Iperf3 ($iperf3Ports -join ',') "${label}: iperf3 のポート"
        Assert-Equal $case.Multi ([Velocix.Verify.MultiConn]::Ports -join ',') "${label}: MultiConn のポート"

        $file = @(Get-ChildItem -Path $out -Filter 'velocix-verify_*.json' -ErrorAction SilentlyContinue)
        Assert-Equal 1 $file.Count "${label}: レポート 1 件"
        if ($file.Count -ne 1) { continue }
        $text = Get-Content -LiteralPath $file[0].FullName -Raw -Encoding UTF8
        $parameters = ($text | ConvertFrom-Json).Parameters
        Assert-Equal $(if ($null -eq $case.Port) { 5201 } else { $case.Port }) ([int]$parameters.ServerPort) "${label}: レポートの ServerPort"
        # 使わないモードでもキーと配列型を保つ（空配列）
        Assert-Equal $true ($parameters.AggregateServerPorts -is [array]) "${label}: AggregateServerPorts は配列"
        Assert-Equal $case.Aggregate ($parameters.AggregateServerPorts -join ',') "${label}: AggregateServerPorts"
        $check = Test-VelocixVerifyArtifact -Text $text -FileName $file[0].Name
        Assert-Equal 0 @($check.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count "${label}: 成果物検査でエラーなし"
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

# 以降の専用テストに、このファイルの置き換えを引き継がない
Remove-Item -Path function:New-Object

# 測定前後の Tailscale の証跡（VELO-331。事例は専用テストにある）
Write-Host '--- Test-TailscaleEvidence.ps1'
& (Join-Path $PSScriptRoot 'Test-TailscaleEvidence.ps1')
Assert-Equal 0 $LASTEXITCODE 'Tailscale の証跡: 専用テストが合格'

# 保存済みの証跡の前後比較（VELO-332。事例は専用テストにある）
Write-Host '--- Test-CompareTailscaleEvidence.ps1'
& (Join-Path $PSScriptRoot 'Test-CompareTailscaleEvidence.ps1')
Assert-Equal 0 $LASTEXITCODE 'Tailscale の証跡の照合: 専用テストが合格'

# 保存済みの記録から作る T7 の証跡（VELO-333。事例は専用テストにある）
Write-Host '--- Test-NewT7Evidence.ps1'
& (Join-Path $PSScriptRoot 'Test-NewT7Evidence.ps1')
Assert-Equal 0 $LASTEXITCODE 'T7 の証跡の作成: 専用テストが合格'

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
