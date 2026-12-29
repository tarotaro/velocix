<#
.SYNOPSIS
    VELOCIX — 保存済み iperf3 JSON からストリーム別の TCP RTT を CSV / JSON に出力する（VELO-160）

.DESCRIPTION
    verify-bandwidth.ps1 が保存した iperf3 -J の生 JSON（iperf3_single_*.json /
    iperf3_aggregate_*.json）を読み、1 ストリーム 1 行で RTT を出力する。
    入力ファイルを読むだけで、測定・通信・ネットワーク設定の変更は行わない。
    ストリーム間の合算や平均はしない。

    RTT の観測元は end.streams[].sender の min_rtt / mean_rtt / max_rtt。
    iperf3 が送信側ソケットの平滑化 RTT を区間ごとに読み、集計した値である。
      - 単位は iperf3 の実行 OS で異なる（start.system_info で判別）:
          Linux / FreeBSD / NetBSD / OpenBSD = マイクロ秒（tcpi_rtt）
          macOS                              = ミリ秒（tcpi_srtt）
        出力はマイクロ秒に統一し、元の単位を SourceUnit に残す。
        単位を確認できない OS の値は換算せず UNSUPPORTED_FORMAT とする。
      - -O で除外したウォームアップ区間も集計に含まれる（WarmupIncluded = true）。
      - mean_rtt は iperf3 が整数に切り捨てた値。
      - iperf3 の Windows 版は RTT を報告しない。受信方向（-R）でも、相手側の RTT は
        手元の JSON に入らず 0 と記録される。どちらも 0 ではなく NOT_OBSERVED とする。

    Status:
      OK                 RTT を出力した
      NOT_OBSERVED       RTT がない（キー欠落 / null / 未計測を表す 0）
      INVALID_VALUE      RTT が数値でない、負、または min <= mean <= max を満たさない
      MEASUREMENT_ERROR  iperf3 がエラーを報告した、または出力が空（途中終了）
      UNSUPPORTED_FORMAT iperf3 -J の TCP 測定ではない、双方向測定、または単位が不明
    OK 以外の行の RTT は空（CSV は空欄、JSON は null）で、理由を Reason に記録する。

.PARAMETER Path
    読み取る iperf3 JSON（複数可）。ワイルドカードは展開しない。

.PARAMETER Format
    Csv（既定）または Json。

.PARAMETER OutputPath
    出力先。省略時は標準出力。既存ファイルは上書きしない。

.EXAMPLE
    .\scripts\export-iperf3-rtt.ps1 -Path .\artifacts\iperf3_single_if5_run1.json

.EXAMPLE
    $files = (Get-ChildItem .\artifacts\iperf3_*.json).FullName
    .\scripts\export-iperf3-rtt.ps1 -Path $files -Format Json -OutputPath .\artifacts\rtt.json

.NOTES
    終了コード: 0 = 全行 OK / 1 = 実行できない（入力なし・出力先が既存など） /
    2 = 出力したが OK 以外の行がある。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path,

    [ValidateSet('Csv', 'Json')]
    [string]$Format = 'Csv',

    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'

$observedFrom = 'end.streams[].sender'

function New-RttRow {
    param([string]$File, [string]$Status, $Reason)
    return [PSCustomObject][ordered]@{
        File           = $File
        StreamIndex    = $null
        Socket         = $null
        Local          = $null
        Remote         = $null
        Source         = $observedFrom
        Status         = $Status
        MinRtt         = $null
        MeanRtt        = $null
        MaxRtt         = $null
        Unit           = 'us'
        SourceUnit     = $null
        WarmupIncluded = $null
        Reason         = $Reason
    }
}

# iperf3 の実行 OS ごとの RTT の単位（上流 src/tcp_info.c と各 OS の tcp.h で確認）
function Get-RttSourceUnit {
    param($SystemInfo)
    switch -Regex ([string]$SystemInfo) {
        '^(Linux|FreeBSD|NetBSD|OpenBSD) ' { return 'us' }
        '^Darwin ' { return 'ms' }
    }
    return $null
}

function Format-Endpoint {
    param($Address, $Port)
    if ($null -eq $Address -or $null -eq $Port) { return $null }
    if ("$Address".Contains(':')) { return "[$Address]:$Port" }
    return "${Address}:$Port"
}

function Set-StreamRtt {
    param($Row, $Sender, $SourceUnit, [string]$SystemInfo)

    $names = 'min_rtt', 'mean_rtt', 'max_rtt'
    $missing = @($names | Where-Object { $null -eq $Sender.$_ })
    $present = @($names | Where-Object { $null -ne $Sender.$_ })

    # 一部だけ欠けていても、残った値の不正は欠落より先に報告する
    foreach ($name in $present) {
        $value = $Sender.$name
        # 元の値は 32 ビット符号なし整数。文字列・小数・真偽値は iperf3 の出力ではない
        if (-not ($value -is [int] -or $value -is [long]) -or $value -lt 0 -or $value -gt [uint32]::MaxValue) {
            $Row.Status = 'INVALID_VALUE'
            $Row.Reason = "$name が 0 以上の整数ではない: $value"
            return
        }
    }
    if ($missing.Count -gt 0) {
        $Row.Status = 'NOT_OBSERVED'
        $Row.Reason = "$($missing -join ', ') がない（iperf3 の Windows 版などは RTT を報告しない）"
        return
    }

    $min = [long]$Sender.min_rtt
    $mean = [long]$Sender.mean_rtt
    $max = [long]$Sender.max_rtt
    if ($min -eq 0 -and $mean -eq 0 -and $max -eq 0) {
        $Row.Status = 'NOT_OBSERVED'
        $Row.Reason = 'RTT がすべて 0（受信方向などの未計測、または元の単位未満）'
        return
    }
    if ($min -gt $mean -or $mean -gt $max) {
        $Row.Status = 'INVALID_VALUE'
        $Row.Reason = "min <= mean <= max を満たさない: $min / $mean / $max"
        return
    }
    if ($null -eq $SourceUnit) {
        $Row.Status = 'UNSUPPORTED_FORMAT'
        $Row.Reason = "RTT の単位を確認できない OS: '$SystemInfo'（元の値 $min / $mean / $max）"
        return
    }

    $scale = if ($SourceUnit -eq 'ms') { 1000 } else { 1 }
    $Row.MinRtt = $min * $scale
    $Row.MeanRtt = $mean * $scale
    $Row.MaxRtt = $max * $scale
    $Row.SourceUnit = $SourceUnit
    $Row.Status = 'OK'
}

function Get-Iperf3RttRows {
    param([string]$File)

    $text = Get-Content -LiteralPath $File -Raw -Encoding UTF8
    if ([string]::IsNullOrWhiteSpace($text)) {
        return New-RttRow $File 'MEASUREMENT_ERROR' '出力が空（iperf3 が結果を書く前に終了した）'
    }
    try { $json = $text | ConvertFrom-Json }
    catch { return New-RttRow $File 'UNSUPPORTED_FORMAT' 'JSON として読めない' }

    if ($json -isnot [System.Management.Automation.PSCustomObject]) {
        return New-RttRow $File 'UNSUPPORTED_FORMAT' 'iperf3 -J の出力ではない'
    }
    # 接続前に失敗した測定は start の内容がそろわないため、形式より先に確認する
    if ($json.error) {
        return New-RttRow $File 'MEASUREMENT_ERROR' "iperf3: $($json.error)"
    }
    if ("$($json.start.version)" -notlike 'iperf 3*') {
        return New-RttRow $File 'UNSUPPORTED_FORMAT' 'iperf3 -J の出力ではない（start.version がない）'
    }
    $test = $json.start.test_start
    if ($test.protocol -ne 'TCP') {
        return New-RttRow $File 'UNSUPPORTED_FORMAT' "TCP の測定ではない: '$($test.protocol)'"
    }
    $streams = @($json.end.streams | Where-Object { $null -ne $_ })
    # 3.7 などの旧版は双方向測定でも test_start.bidir を出力しないため、ストリームの方向の混在でも判定する
    $directions = @($streams | ForEach-Object { $_.sender.sender } | Where-Object { $_ -is [bool] } | Select-Object -Unique)
    if ($test.bidir -eq 1 -or $directions.Count -gt 1) {
        return New-RttRow $File 'UNSUPPORTED_FORMAT' '双方向測定（--bidir）には対応していない'
    }
    if ($streams.Count -eq 0) {
        return New-RttRow $File 'NOT_OBSERVED' 'end.streams にストリームがない'
    }

    $systemInfo = "$($json.start.system_info)"
    $sourceUnit = Get-RttSourceUnit $systemInfo
    for ($i = 0; $i -lt $streams.Count; $i++) {
        $row = New-RttRow $File '' $null
        $row.StreamIndex = $i
        $row.Socket = $streams[$i].sender.socket
        if ($null -eq $row.Socket) { $row.Socket = $streams[$i].receiver.socket }
        $connection = @($json.start.connected | Where-Object { $null -ne $row.Socket -and $_.socket -eq $row.Socket })
        if ($connection.Count -eq 1) {
            $row.Local = Format-Endpoint $connection[0].local_host $connection[0].local_port
            $row.Remote = Format-Endpoint $connection[0].remote_host $connection[0].remote_port
        }
        if ($null -ne $test.omit) { $row.WarmupIncluded = $test.omit -gt 0 }
        Set-StreamRtt $row $streams[$i].sender $sourceUnit $systemInfo
        $row
    }
}

try {
    foreach ($file in $Path) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "入力ファイルが見つかりません: $file" }
    }
    if ($OutputPath -and (Test-Path -LiteralPath $OutputPath)) { throw "出力先が既に存在します: $OutputPath" }

    $rows = @(foreach ($file in $Path) { Get-Iperf3RttRows $file })
    if ($Format -eq 'Json') {
        $content = ConvertTo-Json -InputObject $rows -Depth 3
    }
    else {
        # -NoTypeInformation は新しい PowerShell で廃止警告が出るため、5.1 が付ける型行を取り除く
        $content = @($rows | ConvertTo-Csv | Where-Object { $_ -notlike '#TYPE *' }) -join [Environment]::NewLine
    }

    if ($OutputPath) {
        $target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
        # CSV は Excel が日本語を正しく読めるように BOM を付ける
        $encoding = New-Object System.Text.UTF8Encoding($Format -eq 'Csv')
        # 存在確認の後に別の実行が作ったファイルも上書きしないよう、新規作成だけを許す
        $stream = New-Object System.IO.FileStream($target, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
        $writer = New-Object System.IO.StreamWriter($stream, $encoding)
        try { $writer.Write($content + [Environment]::NewLine) }
        finally { $writer.Dispose() }
    }
    else {
        Write-Output $content
    }
}
catch {
    [Console]::Error.WriteLine("export-iperf3-rtt: $($_.Exception.Message)")
    exit 1
}

if (@($rows | Where-Object { $_.Status -ne 'OK' }).Count -gt 0) { exit 2 }
exit 0
