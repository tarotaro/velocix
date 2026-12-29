<#
.SYNOPSIS
    VELOCIX — export-iperf3-rtt.ps1 のテスト（VELO-160）

.DESCRIPTION
    合成した iperf3 JSON を一時ディレクトリに置き、スクリプト本体を実行して
    CSV / JSON の出力と終了コードを検証する（ネットワーク通信なし・OS 中立）。
    実機の RTT の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-ExportIperf3Rtt.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-ExportIperf3Rtt.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF。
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

$exporter = Join-Path (Split-Path -Parent $PSScriptRoot) 'export-iperf3-rtt.ps1'
$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-rtt-$([guid]::NewGuid().ToString('N'))"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$linux = 'Linux host 6.8.0 x86_64'
$darwin = 'Darwin Mac.local 25.6.0 arm64'
$cygwin = 'CYGWIN_NT-10.0-26100 PC 3.5.4 x86_64'

function New-Fixture {
    param([string]$Name, [string]$Content)
    $file = Join-Path $root $Name
    [System.IO.File]::WriteAllText($file, $Content, $utf8)
    return $file
}

# Rtt は各ストリームの sender に追加する JSON 断片。ソケット番号は 5, 7, 9, ...
function New-Iperf3Json {
    param([string[]]$Rtt, [string]$System = $linux, [string]$Protocol = 'TCP', [int]$Omit = 0, [int]$Bidir = 0, [string]$Tail = '')
    $connected = @()
    $streams = @()
    for ($i = 0; $i -lt $Rtt.Count; $i++) {
        $socket = 5 + 2 * $i
        $connected += '{ "socket": ' + $socket + ', "local_host": "192.0.2.1", "local_port": ' + (50000 + $i) +
            ', "remote_host": "192.0.2.50", "remote_port": 5201 }'
        $streams += '{ "sender": { "socket": ' + $socket + ', "bytes": 1000' + $Rtt[$i] + ', "sender": true }, "receiver": { "socket": ' +
            $socket + ', "bytes": 1000 } }'
    }
    return '{ "start": { "connected": [' + ($connected -join ',') + '], "version": "iperf 3.17", "system_info": "' + $System +
        '", "test_start": { "protocol": "' + $Protocol + '", "omit": ' + $Omit + ', "bidir": ' + $Bidir +
        ' } }, "intervals": [], "end": { "streams": [' + ($streams -join ',') + '] }' + $Tail + ' }'
}

function New-Rtt {
    param($Min, $Mean, $Max)
    return ', "max_rtt": ' + $Max + ', "min_rtt": ' + $Min + ', "mean_rtt": ' + $Mean
}

function Invoke-Exporter {
    param([string[]]$Path, [string]$Format)
    $text = (& $exporter -Path $Path -Format $Format) -join "`n"
    $script:ExitCode = $LASTEXITCODE
    # 5.1 の ConvertFrom-Json は配列を 1 個のオブジェクトとして返すため、変数を経由して展開する
    if ($Format -eq 'Json') { $parsed = $text | ConvertFrom-Json; return @($parsed | ForEach-Object { $_ }) }
    return @($text | ConvertFrom-Csv)
}

# JSON の行を返す。CSV も実行し、全列が JSON と一致することを確認する
function Get-Rows {
    param([string[]]$Path, [int]$ExitCode, [string]$Label)
    $rows = @(Invoke-Exporter $Path 'Json')
    Assert-Equal $ExitCode $script:ExitCode "${Label}: 終了コード (JSON)"
    $csv = @(Invoke-Exporter $Path 'Csv')
    Assert-Equal $ExitCode $script:ExitCode "${Label}: 終了コード (CSV)"
    Assert-Equal $rows.Count $csv.Count "${Label}: CSV と JSON の行数"
    for ($i = 0; $i -lt $rows.Count; $i++) {
        Assert-Equal ($rows[$i].PSObject.Properties.Name -join ',') ($csv[$i].PSObject.Properties.Name -join ',') "${Label}[$i]: 列"
        foreach ($p in $rows[$i].PSObject.Properties) {
            Assert-Equal "$($p.Value)" "$($csv[$i].($p.Name))" "${Label}[$i]: CSV と JSON の $($p.Name)"
        }
    }
    return $rows
}

function Assert-NoRtt {
    param($Row, [string]$Status, [string]$Label)
    Assert-Equal $Status $Row.Status "${Label}: Status"
    foreach ($name in 'MinRtt', 'MeanRtt', 'MaxRtt', 'SourceUnit') { Assert-Equal $null $Row.$name "${Label}: $name は null" }
    Assert-Equal $true (-not [string]::IsNullOrEmpty($Row.Reason)) "${Label}: Reason がある"
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    # --- 正常値: 複数ストリームを合算せず 1 行ずつ出力する -------------------
    $file = New-Fixture 'linux.json' (New-Iperf3Json @((New-Rtt 210 350 900), (New-Rtt 1200 1500 4000)) -Omit 3)
    $hash = (Get-FileHash -LiteralPath $file).Hash
    $rows = @(Get-Rows $file 0 'linux')
    Assert-Equal 2 $rows.Count 'linux: 1 ストリーム 1 行'
    Assert-Equal '210,350,900' "$($rows[0].MinRtt),$($rows[0].MeanRtt),$($rows[0].MaxRtt)" 'linux[0]: マイクロ秒のまま'
    Assert-Equal '1200,1500,4000' "$($rows[1].MinRtt),$($rows[1].MeanRtt),$($rows[1].MaxRtt)" 'linux[1]: マイクロ秒のまま'
    Assert-Equal '0:5,1:7' (($rows | ForEach-Object { "$($_.StreamIndex):$($_.Socket)" }) -join ',') 'linux: ストリーム識別子'
    Assert-Equal '192.0.2.1:50001' $rows[1].Local 'linux[1]: 同じソケットの送信元'
    Assert-Equal '192.0.2.50:5201' $rows[1].Remote 'linux[1]: 同じソケットの宛先'
    foreach ($row in $rows) {
        Assert-Equal $file $row.File 'linux: File'
        Assert-Equal 'OK' $row.Status 'linux: Status'
        Assert-Equal 'end.streams[].sender' $row.Source 'linux: 観測元'
        Assert-Equal 'us' $row.Unit 'linux: Unit'
        Assert-Equal 'us' $row.SourceUnit 'linux: SourceUnit'
        Assert-Equal $true $row.WarmupIncluded 'linux: -O の区間を含む'
        Assert-Equal $null $row.Reason 'linux: Reason は null'
    }
    Assert-Equal $hash (Get-FileHash -LiteralPath $file).Hash 'linux: 入力ファイルは変わらない'

    # --- macOS の値はミリ秒なので換算する -------------------------------------
    $file = New-Fixture 'darwin.json' (New-Iperf3Json @((New-Rtt 1 2 3)) -System $darwin)
    $rows = @(Get-Rows $file 0 'darwin')
    Assert-Equal 1 $rows.Count 'darwin: 1 行でも JSON は読める'
    Assert-Equal '1000,2000,3000' "$($rows[0].MinRtt),$($rows[0].MeanRtt),$($rows[0].MaxRtt)" 'darwin: ミリ秒をマイクロ秒に換算'
    Assert-Equal 'us' $rows[0].Unit 'darwin: Unit'
    Assert-Equal 'ms' $rows[0].SourceUnit 'darwin: SourceUnit'
    Assert-Equal $false $rows[0].WarmupIncluded 'darwin: -O なし'
    Assert-Equal '[' ((& $exporter -Path $file -Format Json) -join "`n").Substring(0, 1) 'darwin: 1 行でも JSON は配列'

    # --- 値の欠落と不正値（同じファイルの正常なストリームは出力する）---------
    $cases = @(
        @{ Name = 'Windows 版（キーなし）'; Rtt = ''; Status = 'NOT_OBSERVED' }
        @{ Name = 'mean だけ欠落'; Rtt = ', "max_rtt": 9, "min_rtt": 1'; Status = 'NOT_OBSERVED' }
        @{ Name = 'null'; Rtt = (New-Rtt 'null' 'null' 'null'); Status = 'NOT_OBSERVED' }
        @{ Name = '受信方向（すべて 0）'; Rtt = (New-Rtt 0 0 0); Status = 'NOT_OBSERVED' }
        @{ Name = '負の値'; Rtt = (New-Rtt -1 5 9); Status = 'INVALID_VALUE' }
        @{ Name = '文字列'; Rtt = (New-Rtt 1 '"5"' 9); Status = 'INVALID_VALUE' }
        @{ Name = '真偽値'; Rtt = (New-Rtt 1 'true' 9); Status = 'INVALID_VALUE' }
        @{ Name = '小数'; Rtt = (New-Rtt 1 5.5 9); Status = 'INVALID_VALUE' }
        @{ Name = '32 ビット超'; Rtt = (New-Rtt 1 5 4294967296); Status = 'INVALID_VALUE' }
        @{ Name = '64 ビット超'; Rtt = (New-Rtt 1 5 99999999999999999999); Status = 'INVALID_VALUE' }
        @{ Name = 'min > mean'; Rtt = (New-Rtt 6 5 9); Status = 'INVALID_VALUE' }
        @{ Name = 'mean > max'; Rtt = (New-Rtt 1 10 9); Status = 'INVALID_VALUE' }
        @{ Name = '不正値と欠落'; Rtt = ', "min_rtt": -1'; Status = 'INVALID_VALUE' }
    )
    $file = New-Fixture 'values.json' (New-Iperf3Json (@($cases | ForEach-Object { $_.Rtt }) + (New-Rtt 1 5 4294967295)))
    $rows = @(Get-Rows $file 2 'values')
    Assert-Equal ($cases.Count + 1) $rows.Count 'values: 全ストリームを出力'
    for ($i = 0; $i -lt $cases.Count; $i++) { Assert-NoRtt $rows[$i] $cases[$i].Status $cases[$i].Name }
    Assert-Equal 'OK' $rows[-1].Status 'values: 正常なストリームは影響を受けない'
    Assert-Equal 4294967295 $rows[-1].MaxRtt 'values: 32 ビットの上限'

    # --- ファイル単位の異常 ---------------------------------------------------
    $good = New-Rtt 1 5 9
    $cases = @(
        @{ Name = 'empty.json'; Status = 'MEASUREMENT_ERROR'; Content = '' }
        @{ Name = 'refused.json'; Status = 'MEASUREMENT_ERROR'
            Content = '{ "start": { "connected": [], "version": "iperf 3.17" }, "intervals": [], "end": {}, "error": "unable to connect" }' }
        # 途中で失敗した測定に値が残っていても、正常な結果として扱わない
        @{ Name = 'aborted.json'; Status = 'MEASUREMENT_ERROR'
            Content = (New-Iperf3Json @($good) -Tail ', "error": "control socket has closed unexpectedly"') }
        @{ Name = 'truncated.json'; Status = 'UNSUPPORTED_FORMAT'; Content = '{ "start": { "version": "iperf 3.17"' }
        @{ Name = 'other.json'; Status = 'UNSUPPORTED_FORMAT'; Content = '{ "Mode": "Single", "Results": [] }' }
        @{ Name = 'scalar.json'; Status = 'UNSUPPORTED_FORMAT'; Content = '42' }
        @{ Name = 'udp.json'; Status = 'UNSUPPORTED_FORMAT'; Content = (New-Iperf3Json @($good) -Protocol 'UDP') }
        @{ Name = 'bidir.json'; Status = 'UNSUPPORTED_FORMAT'; Content = (New-Iperf3Json @($good) -Bidir 1) }
        @{ Name = 'unknown-unit.json'; Status = 'UNSUPPORTED_FORMAT'; Content = (New-Iperf3Json @($good) -System $cygwin) }
        @{ Name = 'no-streams.json'; Status = 'NOT_OBSERVED'; Content = (New-Iperf3Json @()) }
    )
    $files = @($cases | ForEach-Object { New-Fixture $_.Name $_.Content })
    $rows = @(Get-Rows $files 2 'files')
    Assert-Equal $cases.Count $rows.Count 'files: ファイルごとに 1 行'
    for ($i = 0; $i -lt $cases.Count; $i++) {
        Assert-Equal $files[$i] $rows[$i].File "$($cases[$i].Name): File"
        Assert-NoRtt $rows[$i] $cases[$i].Status $cases[$i].Name
    }
    Assert-Equal 'iperf3: unable to connect' $rows[1].Reason 'refused.json: iperf3 のエラーを残す'

    # --- iperf3 3.7 の形式（test_start に bidir がなく、双方向では合計のキーが重複する）---
    $legacy = {
        param([string[]]$Directions, [int]$Reverse)
        $streams = @(for ($i = 0; $i -lt $Directions.Count; $i++) {
            $rtt = if ($Directions[$i] -eq 'true') { $good } else { New-Rtt 0 0 0 }
            '{ "sender": { "socket": ' + (5 + 2 * $i) + $rtt + ', "sender": ' + $Directions[$i] + ' }, "receiver": { "socket": ' +
                (5 + 2 * $i) + ', "sender": ' + $Directions[$i] + ' } }'
        })
        $sums = @($Directions | Select-Object -Unique | ForEach-Object { '"sum_sent": { "sender": ' + $_ + ' }, "sum_received": { "sender": ' + $_ + ' }' })
        return '{ "start": { "connected": [], "version": "iperf 3.7", "system_info": "' + $linux +
            '", "test_start": { "protocol": "TCP", "omit": 0, "reverse": ' + $Reverse + ' } }, "intervals": [], "end": { "streams": [' +
            ($streams -join ',') + '], ' + ($sums -join ',') + ' } }'
    }
    foreach ($directions in @('true', 'false'), @('false', 'true'), @('true', 'true', 'false', 'false')) {
        $label = "3.7 双方向 ($($directions -join ','))"
        $rows = @(Get-Rows (New-Fixture 'v37-bidir.json' (& $legacy $directions 0)) 2 $label)
        Assert-Equal 1 $rows.Count "${label}: ファイル単位の 1 行"
        Assert-NoRtt $rows[0] 'UNSUPPORTED_FORMAT' $label
    }
    $rows = @(Get-Rows (New-Fixture 'v37-up.json' (& $legacy @('true', 'true') 0)) 0 '3.7 送信')
    Assert-Equal 'OK,OK' (($rows | ForEach-Object { $_.Status }) -join ',') '3.7 送信: 片方向は出力する'
    Assert-Equal '1,5,9' "$($rows[1].MinRtt),$($rows[1].MeanRtt),$($rows[1].MaxRtt)" '3.7 送信: RTT'
    $rows = @(Get-Rows (New-Fixture 'v37-down.json' (& $legacy @('false', 'false') 1)) 2 '3.7 受信')
    Assert-Equal 'NOT_OBSERVED,NOT_OBSERVED' (($rows | ForEach-Object { $_.Status }) -join ',') '3.7 受信: 双方向とは区別する'

    # --- ファイル出力 ---------------------------------------------------------
    $file = Join-Path $root 'linux.json'
    foreach ($format in 'Csv', 'Json') {
        $out = Join-Path $root "out.$format"
        $printed = @(& $exporter -Path $file -Format $format -OutputPath $out)
        Assert-Equal 0 $LASTEXITCODE "${format} 出力: 終了コード"
        Assert-Equal 0 $printed.Count "${format} 出力: 標準出力なし"
        $expected = (& $exporter -Path $file -Format $format) -join "`n"
        Assert-Equal $expected.Trim() ([System.IO.File]::ReadAllText($out).Trim()) "${format} 出力: 標準出力と同じ内容"
        Assert-Equal ($format -eq 'Csv') ([System.IO.File]::ReadAllBytes($out)[0] -eq 0xEF) "${format} 出力: BOM は CSV だけ"
    }

    # --- 実行できない場合は何も書かない ---------------------------------------
    & $exporter -Path $file -OutputPath $file
    Assert-Equal 1 $LASTEXITCODE '入力ファイルへの上書きを拒否'
    Assert-Equal $hash (Get-FileHash -LiteralPath $file).Hash '拒否後も入力ファイルは変わらない'
    # 存在確認の後、書き込みの前に別の実行が同じ出力先を作った場合。変換コマンドの置き換えで
    # その時点を再現する（関数はコマンドレットより優先され、スクリプトからも見える）
    $out = Join-Path $root 'race.json'
    function ConvertTo-Json {
        param($InputObject, $Depth)
        [System.IO.File]::WriteAllText($out, 'other run')
        Microsoft.PowerShell.Utility\ConvertTo-Json -InputObject $InputObject -Depth $Depth
    }
    & $exporter -Path $file -Format Json -OutputPath $out
    $raceExit = $LASTEXITCODE
    Remove-Item -LiteralPath Function:\ConvertTo-Json
    Assert-Equal 1 $raceExit '出力先の競合: 終了コード 1'
    Assert-Equal 'other run' ([System.IO.File]::ReadAllText($out)) '出力先の競合: 先に作られた結果を残す'
    $out = Join-Path $root 'missing-out.csv'
    & $exporter -Path $file, (Join-Path $root 'missing.json') -OutputPath $out
    Assert-Equal 1 $LASTEXITCODE '存在しない入力は終了コード 1'
    Assert-Equal $false (Test-Path -LiteralPath $out) '存在しない入力では出力を作らない'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
