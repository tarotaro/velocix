<#
.SYNOPSIS
    VELOCIX — verify-bandwidth.ps1 の iperf3 JSON 読み取りの回帰テスト（VELO-116 / VELO-146）

.DESCRIPTION
    verify-bandwidth.ps1 本体を最後まで実行し、iperf3 JSON の解析から結果 JSON /
    CSV / NIC 別 CSV の出力までを検証する。実測 0 は 0、欠測（キー欠落 / null）は
    JSON の null・CSV の空欄になること、既存列とスループットが変わらないことを確認する。
    必須値（送受の bytes / bits_per_second）が欠落・null・不正値の測定は、Single の
    サンプルにも完全な Aggregate にもならず、数値の 0 は有効なままであることも確認する。

    NIC 検出・接続確認・iperf3 起動はこのファイルの関数で置き換える（ネットワーク
    通信・プロセス起動・権限昇格なし、OS 中立）。NIC カウンタは取得不能として扱うため、
    実機の帯域やカウンタの検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBandwidthTransport.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param([string]$SharedOutput, [int]$FixturePort)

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
    @{ Nic = 'nic-fraction'; Ip = '192.0.2.6'; Sent = ', "retransmits": 1.5'; Recv = ', "lost_percent": 1.5'
        Retransmits = $null; LostPercent = 1.5; CsvRetransmits = ''; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-large'; Ip = '192.0.2.7'; Sent = ', "retransmits": 9007199254740993'; Recv = ', "lost_percent": 1.5'
        Retransmits = 9007199254740993; LostPercent = 1.5; CsvRetransmits = '9007199254740993'; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-max'; Ip = '192.0.2.8'; Sent = ', "retransmits": 9223372036854775807'; Recv = ', "lost_percent": 1.5'
        Retransmits = 9223372036854775807; LostPercent = 1.5; CsvRetransmits = '9223372036854775807'; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-overflow'; Ip = '192.0.2.9'; Sent = ', "retransmits": 9223372036854775808'; Recv = ', "lost_percent": 1.5'
        Retransmits = $null; LostPercent = 1.5; CsvRetransmits = ''; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-exponent'; Ip = '192.0.2.10'; Sent = ', "retransmits": 1e20'; Recv = ', "lost_percent": 1.5'
        Retransmits = $null; LostPercent = 1.5; CsvRetransmits = ''; CsvLostPercent = '1.5' }
    @{ Nic = 'nic-integral'; Ip = '192.0.2.11'; Sent = ', "retransmits": 12.0'; Recv = ', "lost_percent": 1.5'
        Retransmits = 12; LostPercent = 1.5; CsvRetransmits = '12'; CsvLostPercent = '1.5' }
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
    $payload = $fixtureByIp[$bindIp]
    if ($SharedOutput) {
        $sample = $payload | ConvertFrom-Json
        $sample.end.sum_sent | Add-Member -Force NoteProperty retransmits $FixturePort
        $payload = $sample | ConvertTo-Json -Depth 4
        Set-Content -LiteralPath $RedirectStandardError -Value "$FixturePort/$bindIp"
    }
    [System.IO.File]::WriteAllText($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RedirectStandardOutput), $payload)
    [PSCustomObject]@{ Handle = 1; ExitCode = 0 } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
}

if ($SharedOutput) {
    & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -ServerPort $FixturePort -Mode Both -Runs 1 `
        -DurationSec 5 -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $SharedOutput 6>$null 3>$null
    return
}

. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')
. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

$existingCsvColumns = 'Timestamp,Mode,Direction,Nic,Run,Streams,DurationSec,SentGbps,RecvGbps,TotalGbps,AppMB,SentRatio,CounterSource,SendCheck,QuietCheck,Complete,Verified'
$existingPerNicColumns = 'Mode,Direction,Run,Nic,ifIndex,ServerPort,AppMB,Gbps,CounterSource,BytesSentDelta,BytesReceivedDelta,Ratio,SendCheck,Reason'

function Assert-CsvColumns {
    param([object[]]$Rows, [string]$Existing, [string]$Name)
    Assert-Equal "$Existing,Retransmits,LostPercent" (@($Rows[0].PSObject.Properties.Name) -join ',') $Name
}

Write-Host '=== verify-bandwidth.ps1 iperf3 JSON の読み取り（合成データ）===' -ForegroundColor Cyan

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
                Assert-Equal $true ($observations[$key][0].PSObject.Properties.Name -contains 'Retransmits') "$label/$nic ${key}: Retransmits key"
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

    # --- VELO-146: 必須測定値の欠落・null・不正値は測定失敗、数値の 0 は有効 ---
    $broken = $cases[0]
    $validJson = $fixtureByIp[$broken.Ip]
    $literals = @{
        'sum_sent.bytes' = '1048576000'; 'sum_sent.bits_per_second' = '2000000000'
        'sum_received.bytes' = '943718400'; 'sum_received.bits_per_second' = '1900000000'
    }
    $requiredCases = @(foreach ($path in ($literals.Keys | Sort-Object)) {
        foreach ($bad in $null, 'null', '"n/a"', '"1000"', '-1', 'true') { @{ Path = $path; Value = $bad; Valid = $false } }
        if ($path -like '*.bytes') { foreach ($bad in '1.5', '1e30', '9223372036854775808', '9223372036854775808.0') { @{ Path = $path; Value = $bad; Valid = $false } } }
        @{ Path = $path; Value = '0'; Valid = $true }
        # Int64 最大値は精度を落とさず受理する
        if ($path -like '*.bytes') { @{ Path = $path; Value = '9223372036854775807'; Valid = $true } }
    })
    # 集計がオブジェクトでなければ、中の値が正しくても失敗（{0} は元のオブジェクト）
    foreach ($path in 'sum_sent', 'sum_received', 'end') {
        foreach ($bad in '[{0}]', '[{0}, {0}]') { $requiredCases += @{ Path = $path; Value = $bad; Valid = $false; Wrap = $true } }
    }
    foreach ($path in 'sum_sent', 'sum_received') {
        foreach ($bad in '[]', '"text"', '1') { $requiredCases += @{ Path = $path; Value = $bad; Valid = $false; Wrap = $true } }
    }
    # 全 NIC が不正な run も、合計 0 の完全な測定にしない
    $requiredCases += @{ Path = 'sum_sent.bytes'; Value = $null; Valid = $false; AllNics = $true }
    foreach ($path in $literals.Keys) {
        $requiredCases += @{ Path = $path; Value = $null; Valid = $false; InvalidRetransmits = $true }
    }
    $runIndex = 0
    foreach ($reverse in @($false, $true)) {
        foreach ($case in $requiredCases) {
            $leaf = $case.Path.Split('.')[-1]
            $fullPath = if ($case.Path -eq 'end') { 'end' } else { "end.$($case.Path)" }
            $label = "$(if ($reverse) { 'Download' } else { 'Upload' })/$($case.Path)=$(if ($null -eq $case.Value) { '欠落' } else { $case.Value })$(if ($case.AllNics) { '（全 NIC）' })"
            $old = "`"$leaf`": $($literals[$case.Path])"
            $json = if ($case.Wrap) {
                $parsed = $validJson | ConvertFrom-Json
                $original = if ($leaf -eq 'end') { $parsed.end } else { $parsed.end.$leaf }
                $text = $case.Value.Replace('{0}', ($original | ConvertTo-Json -Compress -Depth 5))
                if ($leaf -eq 'end') { "{ `"end`": $text }" }
                else {
                    $otherSum = if ($leaf -eq 'sum_sent') { 'sum_received' } else { 'sum_sent' }
                    "{ `"end`": { `"$leaf`": $text, `"$otherSum`": $($parsed.end.$otherSum | ConvertTo-Json -Compress) } }"
                }
            }
            elseif ($null -eq $case.Value) { $validJson.Replace($old, '"unrelated": 1') } else { $validJson.Replace($old, "`"$leaf`": $($case.Value)") }
            if ($json -eq $validJson) { throw "fixture を変更できません: $label" }
            if ($case.InvalidRetransmits) {
                $label += '/retransmits=1e20'
                $json = $json.Replace('"retransmits": 12', '"retransmits": 1e20')
                if ($json -notlike '*"retransmits": 1e20*') { throw "Invalid fixture: $label" }
            }
            $saved = $fixtureByIp.Clone()
            $brokenCases = @(if ($case.AllNics) { $cases } else { $broken })
            foreach ($b in $brokenCases) { $fixtureByIp[$b.Ip] = $json }

            $out = Join-Path $root "required-$runIndex"
            $runIndex++
            try {
                $warnings = @(& (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -Mode Both -Runs 1 `
                    -DurationSec 5 -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $out -Reverse:$reverse 6>$null 3>&1)
            }
            catch {
                # 不正な 1 件で本体が中断すると、ほかの NIC の測定結果も失われる
                Assert-Equal '中断なし' "中断: $($_.Exception.Message)" "${label}: 本体が最後まで完了する"
                continue
            }
            finally { foreach ($ip in $saved.Keys) { $fixtureByIp[$ip] = $saved[$ip] } }

            $report = Get-Content -Path (Join-Path $out 'velocix-verify_*.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $csvFiles = @(Get-ChildItem -Path $out -Filter 'velocix-verify_*.csv')
            $csv = @($csvFiles | Where-Object { $_.Name -notlike '*_pernic_*' } | ForEach-Object { Import-Csv -LiteralPath $_.FullName -Encoding UTF8 })
            $perNicCsv = @($csvFiles | Where-Object { $_.Name -like '*_pernic_*' } | ForEach-Object { Import-Csv -LiteralPath $_.FullName -Encoding UTF8 })
            $single = @($report.Results | Where-Object { $_.Mode -eq 'Single' })
            $singleBroken = @($single | Where-Object { $_.Nic -eq $broken.Nic })
            $aggregate = @($report.Results | Where-Object { $_.Mode -eq 'Aggregate' })[0]
            $aggregateCsv = @($csv | Where-Object { $_.Mode -eq 'Aggregate' })[0]
            $fieldWarnings = @($warnings | Where-Object { "$_" -like "*($fullPath)*" })

            $goodCount = if ($case.Valid) { $cases.Count } else { $cases.Count - $brokenCases.Count }
            Assert-Equal $goodCount $single.Count "${label}: Single の有効サンプル数"
            Assert-Equal ([int]$case.Valid) $singleBroken.Count "${label}: Single の対象 NIC のサンプル数"
            Assert-Equal $goodCount @($aggregate.PerNic).Count "${label}: Aggregate に集計した NIC 数"
            Assert-Equal $(if ($case.Valid) { '' } else { @($brokenCases | ForEach-Object { $_.Nic }) -join ',' }) (@($aggregate.FailedNics) -join ',') "${label}: Aggregate の FailedNics"
            Assert-Equal $case.Valid $aggregate.Complete "${label}: Aggregate の Complete"
            Assert-Equal "$($case.Valid)" $aggregateCsv.Complete "${label}: Aggregate の Complete（CSV）"
            Assert-Equal ($goodCount * 2) @($perNicCsv | Where-Object { $_.Nic }).Count "${label}: NIC 別 CSV の行数"
            Assert-Equal $(if ($case.Valid) { 0 } else { $brokenCases.Count * 2 }) $fieldWarnings.Count "${label}: 該当フィールドの警告（Single + Aggregate）"

            if ($case.Valid) {
                Assert-Equal $true $report.Gate.RunsComplete "${label}: 数値の 0 は run の失敗にしない"
                $isSent = $case.Path -like 'sum_sent.*'
                $isRate = $leaf -eq 'bits_per_second'
                foreach ($row in @($singleBroken) + @($aggregate.PerNic | Where-Object { $_.Nic -eq $broken.Nic })) {
                    Assert-Equal $(if ($isRate -and $isSent) { 0 } else { 2.0 }) $row.SentGbps "${label}: SentGbps"
                    Assert-Equal $(if ($isRate -and -not $isSent) { 0 } else { 1.9 }) $row.RecvGbps "${label}: RecvGbps"
                    $appMB = if (-not $isRate -and $isSent -ne $reverse) { [math]::Round([long]$case.Value / 1MB, 2) } elseif ($reverse) { 900 } else { 1000 }
                    Assert-Equal $appMB $row.AppMB "${label}: AppMB"
                }
            }
            else {
                Assert-Equal $false $aggregate.Verified "${label}: Aggregate の Verified"
                Assert-Equal $(if ($case.AllNics) { 'NOT_EVALUATED' } else { 'FAIL' }) $report.Acceptance.CoreVerdict "${label}: 中核判定を合格にしない"
                if (-not $case.AllNics) { Assert-Equal $false $report.Gate.RunsComplete "${label}: Gate.RunsComplete" }
                Assert-Equal ([math]::Round($(if ($reverse) { 1.9 } else { 2.0 }) * $goodCount, 3)) $aggregate.TotalGbps "${label}: TotalGbps は有効な NIC だけの部分合計"
            }
        }
    }

    $shared = Join-Path $root 'shared'
    New-Item -ItemType Directory -Path $shared | Out-Null
    Set-Content -LiteralPath (Join-Path $shared 'iperf3_single_if9001_run1.json') -Value 'existing evidence'
    & $PSCommandPath -SharedOutput $shared -FixturePort 5201
    $original = Get-ChildItem -LiteralPath $shared | Get-FileHash
    $jobs = @()
    try {
        foreach ($port in 6201, 7201) {
            $jobs += Start-Job -ScriptBlock {
                param($testScript, $outputPath, $port)
                & $testScript -SharedOutput $outputPath -FixturePort $port
            } -ArgumentList $PSCommandPath, $shared, $port
        }
        $jobs | Wait-Job | Receive-Job -ErrorAction Stop
    }
    finally {
        $jobs | Remove-Job -Force
    }
    foreach ($file in $original) {
        Assert-Equal $file.Hash (Get-FileHash -LiteralPath $file.Path).Hash "preserved $($file.Path)"
    }
    $reports = @(Get-ChildItem -LiteralPath $shared -Filter 'velocix-verify_*.json')
    Assert-Equal 3 $reports.Count 'one report per invocation'
    $ports = foreach ($file in $reports) {
        $id = $file.BaseName.Substring('velocix-verify_'.Length)
        $report = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        $port = $report.Parameters.ServerPort
        $port
        $summary = Import-Csv -LiteralPath (Join-Path $shared "velocix-verify_$id.csv")
        $perNic = Import-Csv -LiteralPath (Join-Path $shared "velocix-verify_pernic_$id.csv")
        foreach ($row in $perNic) {
            $mode = $row.Mode.ToLowerInvariant()
            $raw = Join-Path $shared "iperf3_${mode}_if$($row.ifIndex)_run$($row.Run)_$id.json"
            $ip = $cases[[int]$row.ifIndex - 9001].Ip
            Assert-Equal "$port/$ip" (Get-Content -LiteralPath "$raw.err") "stderr $raw"
            Assert-Equal $port (Get-Content -LiteralPath $raw -Raw | ConvertFrom-Json).end.sum_sent.retransmits "stdout $raw"
            Assert-Equal $port $row.Retransmits "per-NIC CSV $raw"
        }
        Assert-Equal ($cases.Count * 2) $perNic.Count "per-NIC rows $id"
        foreach ($rows in @(@{ Data = $summary }, @{ Data = $report.Results })) {
            $single = @($rows.Data | Where-Object Mode -eq Single)
            Assert-Equal $cases.Count $single.Count "single rows $id"
            foreach ($row in $single) { Assert-Equal $port $row.Retransmits "summary $id" }
        }
    }
    Assert-Equal '5201,6201,7201' (($ports | Sort-Object) -join ',') 'all invocations represented'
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
