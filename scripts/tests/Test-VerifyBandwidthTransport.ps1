<#
.SYNOPSIS
    VELOCIX — verify-bandwidth.ps1 の再送回数・損失率の回帰テスト（VELO-116）

.DESCRIPTION
    verify-bandwidth.ps1 本体を最後まで実行し、iperf3 JSON の解析から結果 JSON /
    CSV / NIC 別 CSV の出力までを検証する。実測 0 は 0、欠測（キー欠落 / null）は
    JSON の null・CSV の空欄になること、既存列とスループットが変わらないことを確認する。

    NIC 検出・接続確認・iperf3 起動はこのファイルの関数で置き換える（ネットワーク
    通信・プロセス起動・権限昇格なし、OS 中立）。NIC カウンタは取得不能として扱うため、
    実機の帯域やカウンタの検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBandwidthTransport.ps1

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

# --- iperf3 -J の fixture（NIC の送信元 IP ごとに 1 種類）-------------------
# Sent / Recv は sum_sent / sum_received に追加する JSON 断片。Json / Csv は期待値。
$cases = @(
    @{ Nic = 'nic-values'; Ip = '192.0.2.1'; Sent = ', "retransmits": 12'; Recv = ', "lost_percent": 1.5'
        Retransmits = 12; LostPercent = 1.5; CsvRetransmits = '12'; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-zero'; Ip = '192.0.2.2'; Sent = ', "retransmits": 0'; Recv = ', "lost_percent": 0'
        Retransmits = 0; LostPercent = 0; CsvRetransmits = '0'; CsvLostPercent = '0' }
    @{ Nic = 'nic-missing'; Ip = '192.0.2.3'; Sent = ''; Recv = ''
        Retransmits = $null; LostPercent = $null; CsvRetransmits = ''; CsvLostPercent = '' }
    @{ Nic = 'nic-null'; Ip = '192.0.2.4'; Sent = ', "retransmits": null'; Recv = ', "lost_percent": null'
        Retransmits = $null; LostPercent = $null; CsvRetransmits = ''; CsvLostPercent = '' }
    # 片方だけ欠測しても、もう片方の実測値に影響しない
    @{ Nic = 'nic-mixed'; Ip = '192.0.2.5'; Sent = ', "retransmits": 3'; Recv = ''
        Retransmits = 3; LostPercent = $null; CsvRetransmits = '3'; CsvLostPercent = '' }
)
$fixtureByIp = @{}
foreach ($case in $cases) {
    $fixtureByIp[$case.Ip] = '{ "end": { "sum_sent": { "bytes": 1048576000, "bits_per_second": 2000000000' + $case.Sent +
        ' }, "sum_received": { "bytes": 943718400, "bits_per_second": 1900000000' + $case.Recv + ' } } }'
}

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param()
    for ($i = 0; $i -lt $cases.Count; $i++) {
        [PSCustomObject]@{
            Name = $cases[$i].Nic; InterfaceDescription = "Synthetic $($cases[$i].Nic)"; ifIndex = 9001 + $i; Status = 'Up'
            Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = '00-00-00-00-00-00'
        }
    }
}
function Get-NetIPAddress {
    [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
    [PSCustomObject]@{ IPAddress = $cases[$InterfaceIndex - 9001].Ip; PrefixLength = 24 }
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
    $bindIp = $ArgumentList[[array]::IndexOf($ArgumentList, '-B') + 1]
    [System.IO.File]::WriteAllText($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RedirectStandardOutput), $fixtureByIp[$bindIp])
    [PSCustomObject]@{ Handle = 1; ExitCode = 0 } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
}

. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')
. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

$existingCsvColumns = 'Timestamp,Mode,Direction,Nic,Run,Streams,DurationSec,SentGbps,RecvGbps,TotalGbps,AppMB,SentRatio,CounterSource,SendCheck,QuietCheck,Complete,Verified'
$existingPerNicColumns = 'Mode,Direction,Run,Nic,ifIndex,ServerPort,AppMB,Gbps,CounterSource,BytesSentDelta,BytesReceivedDelta,Ratio,SendCheck,Reason'

function Assert-CsvColumns {
    param([object[]]$Rows, [string]$Existing, [string]$Name)
    Assert-Equal "$Existing,Retransmits,LostPercent" (@($Rows[0].PSObject.Properties.Name) -join ',') $Name
}

Write-Host '=== verify-bandwidth.ps1 再送回数・損失率（合成 iperf3 JSON）===' -ForegroundColor Cyan

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-transport-$([guid]::NewGuid().ToString('N'))"
try {
    foreach ($reverse in @($false, $true)) {
        $label = if ($reverse) { 'Download' } else { 'Upload' }
        $gbps = if ($reverse) { 1.9 } else { 2.0 }
        $appMB = if ($reverse) { 900 } else { 1000 }
        $out = Join-Path $root $label

        & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -Mode Both -Runs 1 `
            -DurationSec 5 -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $out -Reverse:$reverse 6>$null 3>$null

        $jsonText = Get-Content -Path (Join-Path $out 'velocix-verify_*.json') -Raw -Encoding UTF8
        $report = $jsonText | ConvertFrom-Json
        $csvFiles = @(Get-ChildItem -Path $out -Filter 'velocix-verify_*.csv')
        $csv = @($csvFiles | Where-Object { $_.Name -notlike '*_pernic_*' } | ForEach-Object { Import-Csv -LiteralPath $_.FullName -Encoding UTF8 })
        $perNicCsv = @($csvFiles | Where-Object { $_.Name -like '*_pernic_*' } | ForEach-Object { Import-Csv -LiteralPath $_.FullName -Encoding UTF8 })

        Assert-CsvColumns $csv $existingCsvColumns "${label}: CSV は既存列を維持し末尾に 2 列を追加"
        Assert-CsvColumns $perNicCsv $existingPerNicColumns "${label}: NIC 別 CSV は既存列を維持し末尾に 2 列を追加"
        Assert-Equal ($cases.Count + 1) $csv.Count "${label}: CSV 行数（Single x NIC + Aggregate）"
        Assert-Equal ($cases.Count * 2) $perNicCsv.Count "${label}: NIC 別 CSV 行数（Single + Aggregate）"

        # 列を追加しても既存の成果物検査を通る
        $perNicFile = @($csvFiles | Where-Object { $_.Name -like '*_pernic_*' })[0]
        $check = Test-VelocixPernicCsvArtifact -Text (Get-Content -LiteralPath $perNicFile.FullName -Raw -Encoding UTF8) -FileName $perNicFile.Name
        Assert-Equal 0 @($check.Findings).Count "${label}: NIC 別 CSV の成果物検査で指摘なし"

        $aggregate = @($report.Results | Where-Object { $_.Mode -eq 'Aggregate' })[0]
        foreach ($case in $cases) {
            $nic = $case.Nic
            $observations = @{
                'Single JSON'    = @($report.Results | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq $nic })
                'Aggregate JSON' = @($aggregate.PerNic | Where-Object { $_.Nic -eq $nic })
            }
            foreach ($key in $observations.Keys) {
                Assert-Equal 1 $observations[$key].Count "$label/$nic ${key}: 1 件"
                Assert-Equal $case.Retransmits $observations[$key][0].Retransmits "$label/$nic ${key}: Retransmits"
                Assert-Equal $case.LostPercent $observations[$key][0].LostPercent "$label/$nic ${key}: LostPercent"
                Assert-Equal $true ($observations[$key][0].PSObject.Properties.Name -contains 'LostPercent') "$label/$nic ${key}: 欠測でもキーを残す"
                Assert-Equal 2.0 $observations[$key][0].SentGbps "$label/$nic ${key}: SentGbps 不変"
                Assert-Equal 1.9 $observations[$key][0].RecvGbps "$label/$nic ${key}: RecvGbps 不変"
                Assert-Equal $appMB $observations[$key][0].AppMB "$label/$nic ${key}: AppMB 不変"
            }
            $csvRows = @{
                'Single CSV'            = @($csv | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq $nic })
                'Single NIC 別 CSV'    = @($perNicCsv | Where-Object { $_.Mode -eq 'Single' -and $_.Nic -eq $nic })
                'Aggregate NIC 別 CSV' = @($perNicCsv | Where-Object { $_.Mode -eq 'Aggregate' -and $_.Nic -eq $nic })
            }
            foreach ($key in $csvRows.Keys) {
                Assert-Equal 1 $csvRows[$key].Count "$label/$nic ${key}: 1 件"
                Assert-Equal $case.CsvRetransmits $csvRows[$key][0].Retransmits "$label/$nic ${key}: Retransmits"
                Assert-Equal $case.CsvLostPercent $csvRows[$key][0].LostPercent "$label/$nic ${key}: LostPercent"
            }
        }

        # Aggregate の合計行は再送・損失率を推計しない。スループット合計は従来どおり
        $aggregateCsv = @($csv | Where-Object { $_.Mode -eq 'Aggregate' })[0]
        Assert-Equal $null $aggregate.Retransmits "${label}: 合計行 JSON の Retransmits は null"
        Assert-Equal $null $aggregate.LostPercent "${label}: 合計行 JSON の LostPercent は null"
        Assert-Equal '' $aggregateCsv.Retransmits "${label}: 合計行 CSV の Retransmits は空欄"
        Assert-Equal '' $aggregateCsv.LostPercent "${label}: 合計行 CSV の LostPercent は空欄"
        Assert-Equal ([math]::Round($gbps * $cases.Count, 3)) $aggregate.TotalGbps "${label}: TotalGbps は全 NIC の合計"
        Assert-Equal $true $aggregate.Complete "${label}: 欠測は run の失敗にしない"
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

# --- 観測値として扱わない値 -------------------------------------------------
$invalid = Get-Iperf3TransportMetrics -End ('{ "sum_sent": { "retransmits": -1 }, "sum_received": { "lost_percent": 100.1 } }' | ConvertFrom-Json)
Assert-Equal $null $invalid.Retransmits '負の再送回数は欠測'
Assert-Equal $null $invalid.LostPercent '100% 超の損失率は欠測'
$invalid = Get-Iperf3TransportMetrics -End ('{ "sum_sent": { "retransmits": "" }, "sum_received": { "lost_percent": "n/a" } }' | ConvertFrom-Json)
Assert-Equal $null $invalid.Retransmits '空文字の再送回数は欠測'
Assert-Equal $null $invalid.LostPercent '数値でない損失率は欠測'

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
