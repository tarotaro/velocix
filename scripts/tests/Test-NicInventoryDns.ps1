<#
.SYNOPSIS
    VELOCIX — nic-inventory のアダプター別 DNS サーバー検証（合成データ・VELO-165）

.DESCRIPTION
    模擬コマンドレットで scripts/nic-inventory.ps1 を最後まで実行し、保存された JSON と
    CSV を読み戻して、各 NIC の IPv4 / IPv6 DNS サーバー・順序・状態を照合する。
    あわせて lib の Resolve-AdapterDnsServers の分岐を確認する。
    Windows 実機の DNS 設定は読まない（実機での取得結果は検証しない）。

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM あり) / LF — Windows PowerShell 5.1 でも読めるように。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')
$inventory = Join-Path $PSScriptRoot '../nic-inventory.ps1'

$script:Pass = 0
$script:Fail = 0
function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ([string]$Expected -ceq [string]$Actual) { $script:Pass++; Write-Verbose "PASS: $Name" }
    else { $script:Fail++; Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red }
}

# --- 模擬コマンドレット ----------------------------------------------------
function New-DnsEntry {
    param([int]$If, $Family, $Servers)
    [PSCustomObject]@{ InterfaceIndex = $If; AddressFamily = $Family; ServerAddresses = $Servers }
}
function Get-NetAdapter {
    foreach ($i in 3, 7, 9, 12) {
        [PSCustomObject]@{ ifIndex = $i; Name = "Ethernet $i"; InterfaceDescription = "Ethernet $i"; Virtual = $false
            Status = 'Up'; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = "00-00-00-00-00-0$i" }
    }
}
function Get-NetAdapterStatistics {} # セレクターなし → カウンタ採取はスキップされる
function Get-CimInstance { param($ClassName) }
function Get-NetRoute { param($DestinationPrefix) }
function Get-NetIPInterface { param($AddressFamily) }
function Get-NetIPAddress {
    param($AddressFamily)
    foreach ($i in 3, 7) {
        [PSCustomObject]@{ InterfaceIndex = $i; AddressFamily = 'IPv4'; IPAddress = "192.0.2.$i"; PrefixLength = 24 }
    }
}
function Get-DnsClientServerAddress {
    [CmdletBinding()]
    param()
    if ($scenario -eq 'AllFailed') { throw 'Injected total failure' }
    # アダプターの順とは異なる並び。アドレスファミリーは数値と名前の両方を混ぜる
    New-DnsEntry 7 ([uint16]23) @('2001:db8::53')
    New-DnsEntry 3 ([uint16]2) @('198.51.100.9', '192.0.2.1', '198.51.100.10')
    if ($scenario -eq 'PartialThrow') { throw 'Injected failure after partial results' }
    if ($scenario -eq 'PartialError') { Write-Error 'Injected non-terminating error'; return }
    New-DnsEntry 3 'IPv6' @('2001:db8::2', '2001:db8::1')
    New-DnsEntry 7 'IPv4' @()
    New-DnsEntry 9 ([uint16]2) $null
    New-DnsEntry 9 ([uint16]23) @()
    New-DnsEntry 99 ([uint16]2) @('203.0.113.99') # インベントリにない IF
    # ifIndex 12 の行は返さない
}

# --- 期待値: "ifIndex/ファミリー" -> サーバー, 状態 --------------------------
$v4of3 = '198.51.100.9, 192.0.2.1, 198.51.100.10'
$normal = @{
    '3/IPv4' = $v4of3, 'Configured'; '3/IPv6' = '2001:db8::2, 2001:db8::1', 'Configured'
    '7/IPv4' = '', 'NotConfigured'; '7/IPv6' = '2001:db8::53', 'Configured'
    '9/IPv4' = '', 'NotConfigured'; '9/IPv6' = '', 'NotConfigured'
    '12/IPv4' = '', 'NotReported'; '12/IPv6' = '', 'NotReported'
}
$partial = @{ '3/IPv4' = $v4of3, 'Configured'; '7/IPv6' = '2001:db8::53', 'Configured' }
$expectedByScenario = [ordered]@{ Normal = $normal; PartialThrow = $partial; PartialError = $partial; AllFailed = @{} }

$existingCsvColumns = 'Name,IfIndex,Status,LinkSpeedMbps,PhysicalMediaType,Virtual,HwInterface,Connector,IPv4,' +
    'PrefixLength,HasDefaultRoute,DefaultGateway,Candidate,ExcludedReason,SentBytes,ReceivedBytes,' +
    'CounterSource,SentDeltaBytes,ReceivedDeltaBytes'

$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "velocix-dns-$([guid]::NewGuid())")
try {
    foreach ($scenario in $expectedByScenario.Keys) {
        $out = Join-Path $dir.FullName $scenario
        & $inventory -OutputDir $out *> $null
        $json = Get-Content (Join-Path $out '*.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $csv = @(Import-Csv (Join-Path $out '*.csv') -Encoding UTF8)
        Assert-Equal 4 @($json.Adapters).Count "${scenario}: JSON 4 行"
        Assert-Equal 4 $csv.Count "${scenario}: CSV 4 行"
        Assert-Equal 2 $json.Summary.CandidateCount "${scenario}: 候補数は DNS の結果に影響されない"

        $columns = @($csv[0].PSObject.Properties.Name)
        Assert-Equal $true (($columns -join ',').StartsWith("$existingCsvColumns,")) "${scenario}: 既存の CSV 列は名前・順序とも不変"

        foreach ($i in 3, 7, 9, 12) {
            $j = $json.Adapters | Where-Object { $_.IfIndex -eq $i }
            $c = $csv | Where-Object { $_.IfIndex -eq $i }
            Assert-Equal ($i -in 3, 7) $j.Candidate "$scenario/${i}: JSON Candidate"
            Assert-Equal ($i -in 3, 7) $c.Candidate "$scenario/${i}: CSV Candidate"
            foreach ($family in 'IPv4', 'IPv6') {
                $want = $expectedByScenario[$scenario]["$i/$family"]
                if (-not $want) { $want = '', 'QueryFailed' }
                $label = "$scenario/$i/$family"
                Assert-Equal $true ($j."Dns$family" -is [array]) "${label}: JSON は常に配列"
                Assert-Equal $want[0] ($j."Dns$family" -join ', ') "${label}: JSON サーバーと順序"
                Assert-Equal $want[1] $j."Dns${family}Status" "${label}: JSON 状態"
                Assert-Equal $want[0] $c."Dns$family" "${label}: CSV サーバーと順序"
                Assert-Equal $want[1] $c."Dns${family}Status" "${label}: CSV 状態"
            }
        }
    }
}
finally {
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}

# --- Resolve-AdapterDnsServers の残りの分岐 ---------------------------------
function Resolve-Test {
    param($Entries, $QueryError = $null)
    Resolve-AdapterDnsServers -InterfaceIndex 5 -AddressFamily IPv4 `
        -Snapshot ([PSCustomObject]@{ Entries = $Entries; QueryError = $QueryError })
}
$r = Resolve-Test @((New-DnsEntry 5 2 @('192.0.2.1')), (New-DnsEntry 5 2 @('192.0.2.2')))
Assert-Equal 'Ambiguous' $r.Status '食い違う重複行 → Ambiguous'
Assert-Equal 0 $r.Servers.Count '食い違う重複行 → どれも採用しない'
$r = Resolve-Test @((New-DnsEntry 5 2 @('192.0.2.1', '192.0.2.2')), (New-DnsEntry 5 2 @('192.0.2.2', '192.0.2.1')))
Assert-Equal 'Ambiguous' $r.Status '順序だけ異なる重複行 → Ambiguous'
$r = Resolve-Test @((New-DnsEntry 5 2 @('192.0.2.1')), (New-DnsEntry 5 2 @('192.0.2.1')))
Assert-Equal 'Configured' $r.Status '同一の重複行 → Configured'
Assert-Equal '192.0.2.1' ($r.Servers -join ', ') '同一の重複行 → 1 回だけ記録'
$r = Resolve-Test @([PSCustomObject]@{ InterfaceIndex = 5; AddressFamily = 2 })
Assert-Equal 'QueryFailed' $r.Status 'ServerAddresses 欄なし → QueryFailed（未設定と断定しない）'
$r = Resolve-Test @((New-DnsEntry 5 2 @())) 'error'
Assert-Equal 'NotConfigured' $r.Status '取得済みの空の行は、別の行のエラーに影響されない'

# --- 取得コマンドがない環境 --------------------------------------------------
Remove-Item Function:Get-DnsClientServerAddress
if (-not (Get-Command Get-DnsClientServerAddress -ErrorAction SilentlyContinue)) {
    $s = Get-DnsServerSnapshot
    Assert-Equal $false ([string]::IsNullOrWhiteSpace($s.QueryError)) 'コマンドなし → QueryError（例外にしない）'
    Assert-Equal 0 $s.Entries.Count 'コマンドなし → 0 行'
}

Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===（合成データのみ。Windows 実機の DNS 取得は未検証）"
if ($script:Fail -gt 0) { exit 1 }
exit 0
