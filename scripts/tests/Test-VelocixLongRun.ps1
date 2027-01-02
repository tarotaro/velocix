<#
.SYNOPSIS
    VELOCIX — lib/VelocixLongRun.ps1 のロジック検証（クロスプラットフォーム・VELO-16）

.DESCRIPTION
    scripts/lib/VelocixLongRun.ps1 の純粋関数を合成データで検証する
    テストハーネス。Windows 固有情報・ネットワーク・プロセス起動を
    一切使わない（ファイルは一時ディレクトリだけに書く）ため macOS / Linux / Windows の pwsh 7（5.1 想定）で
    実行でき、CI に組み込める。

    検証対象:
      - ConvertFrom-LongRunSample       : JSONL サンプルの検証・正規化 + 異常系
      - NIC 候補フラグ（VELO-319）      : observe-longrun.ps1 の採取 → JSONL 保存 →
                                          読み戻しで true / false / 不明を保つ
      - Get-LongRunEvents               : 状態遷移 / uptime・stats リセット /
                                          IPC gap / 健康状態 / プロセス生死 /
                                          時刻逆行の検出と重複なし記録
      - Get-LongRunSummary              : 可用性・継続性・メモリ傾向・集計
      - Get-LongRunThroughputIntervals  : インターバル算出と無効行の監査可能性
      - Get-LongRunIntervalStats        : 有効行のみの統計
      - Get-LongRunVerdict              : PASS/FAIL 条件と注記 + 偽 PASS 防止
                                          （VELO-97: ExpectRestart の再起動 0 件 /
                                          IPC 成功 0 件の証拠依存チェック /
                                          MinObservedDurationSec 観測時間下限 /
                                          レビュー修正: EarlyServiceExit=true → FAIL）
      - Measure-ServiceLogEvidence      : ログ パターン集計
      - measure-restart-recovery.ps1    : 同じ秒に重なった保存での既存 JSON の保護（VELO-155）

    注意（誠実な報告）:
      このテストは「解析ロジック」を検証するもので、実サービス の長時間
      運転・Windows 実機での名前パイプ ACL・SCM 再起動・物理 NIC 挙動を
      検証するものではない。それらは docs/BUILD_GUIDE.md セクション 11 の
      実機ゲート手順（Windows 11 実機で実施）が正本。
      期待値はすべて合成データ由来（実測値ではない）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixLongRun.ps1
    pwsh -File scripts/tests/Test-VelocixLongRun.ps1 -Verbose

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-17 (VELO-16)
    更新: VELO-97 レビュー修正（Claude-mac 独立レビュー）— EarlyServiceExit=true
     の FAIL 化の回帰テストを追加（2026-12-24）。
    更新: VELO-101 — B3 の可用性下限（runbook §6.1）の境界を固定するテストを追加（2026-12-24）。
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixLongRun.ps1')

$script:Pass = 0
$script:Fail = 0

function Assert-True {
    param([bool]$Condition, [string]$Name)
    if ($Condition) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name" -ForegroundColor Red
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

function Assert-Throws {
    param([scriptblock]$Block, [string]$Name)
    try {
        & $Block | Out-Null
        $script:Fail++
        Write-Host "FAIL: $Name (例外が投げられませんでした)" -ForegroundColor Red
    }
    catch {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
}

# ---------------------------------------------------------------------------
# 合成サンプル生成ヘルパー（テスト内专用 — lib には持たせない）
# ---------------------------------------------------------------------------

function New-SyntheticSampleJson {
    <#
    observe-longrun.ps1 が書く JSONL 行と同じ形状を作る（テストは lib の
    パース → 解析経路を通すため JSON 文字列から始める）。
    #>
    param(
        [string]$TimestampUtc = '2026-12-17T00:00:00.000Z',
        [bool]$IpcOk = $true,
        [string]$IpcError = $null,
        [string]$State = 'Running',
        [long]$UptimeSeconds = 100,
        [long]$TotalBytesSent = 0,
        [long]$TotalBytesReceived = 0,
        [AllowNull()]$HealthState = $null,
        [string]$HealthReason = '',
        [string[]]$NicNames = @('Ethernet', 'Ethernet 2'),
        [AllowNull()]$WorkingSetMB = $null,
        [AllowNull()]$ProcessAlive = $null,
        [int]$Seq = 0
    )

    $status = $null
    $statistics = $null
    $nics = $null
    if ($IpcOk) {
        $status = [PSCustomObject]@{
            state              = $State
            version            = '1.0.0.0'
            uptimeSeconds      = $UptimeSeconds
            accelerationActive = $false
            candidateNicCount  = @($NicNames).Count
            detail             = $null
        }
        $statistics = [PSCustomObject]@{
            generatedAtUtc     = $TimestampUtc
            strategy           = 'LeastConnections'
            totalConnections   = 0
            pending            = 0
            established        = 0
            closed             = 0
            failed             = 0
            cancelled          = 0
            totalBytesSent     = $TotalBytesSent
            totalBytesReceived = $TotalBytesReceived
        }
        $nics = @($NicNames | ForEach-Object {
                [PSCustomObject]@{
                    name         = $_
                    isCandidate  = $true
                    healthState  = $HealthState
                    healthReason = $HealthReason
                }
            })
    }

    $process = $null
    if ($null -ne $WorkingSetMB -or $null -ne $ProcessAlive) {
        $process = [PSCustomObject]@{ pid = 4242; workingSetMB = $WorkingSetMB }
    }

    return ([PSCustomObject]@{
            seq          = $Seq
            timestampUtc = $TimestampUtc
            ipcOk        = $IpcOk
            ipcError     = $IpcError
            processAlive = $ProcessAlive
            status       = $status
            statistics   = $statistics
            nics         = $nics
            process      = $process
        } | ConvertTo-Json -Compress -Depth 6)
}

function Convert-Samples {
    param([string[]]$JsonLines)
    $out = @()
    foreach ($line in $JsonLines) { $out += ,(ConvertFrom-LongRunSample -Json $line) }
    return $out
}

Write-Host '=== lib/VelocixLongRun.ps1 ロジック検証（合成データ）===' -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# ConvertFrom-LongRunSample
# ---------------------------------------------------------------------------

$json = New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 42 -TotalBytesSent 12345
$s = ConvertFrom-LongRunSample -Json $json
Assert-Equal 'Running' $s.State 'サンプル: state 正規化'
Assert-Equal 42 ([long]$s.UptimeSeconds) 'サンプル: uptimeSeconds 正規化'
Assert-Equal 12345 ([long]$s.TotalBytesSent) 'サンプル: totalBytesSent 正規化'
Assert-Equal ([DateTime]::Parse('2026-12-17T00:00:00Z', $null, [Globalization.DateTimeStyles]::AdjustToUniversal)) $s.TimestampUtc 'サンプル: timestampUtc は UTC DateTime'
Assert-Equal 'UTC' $s.TimestampUtc.Kind 'サンプル: TimestampUtc の Kind=Utc'
Assert-Equal 2 $s.Nics.Count 'サンプル: nics 件数'
Assert-Equal $true $s.IpcOk 'サンプル: ipcOk'

# オフセット付きタイムスタンプは UTC に正規化される
$json = New-SyntheticSampleJson -TimestampUtc '2026-12-17T09:00:00.000+09:00'
$s = ConvertFrom-LongRunSample -Json $json
Assert-Equal '2026-12-17T00:00:00.000Z' (Format-LongRunUtc $s.TimestampUtc) 'サンプル: +09:00 オフセット → UTC 正規化'

# IPC 失敗行（status/statistics なし）は正常にパースできる
$json = New-SyntheticSampleJson -IpcOk $false -IpcError 'connect timeout'
$s = ConvertFrom-LongRunSample -Json $json
Assert-Equal $false $s.IpcOk 'サンプル: ipcOk=false 行'
Assert-Equal 'connect timeout' $s.IpcError 'サンプル: ipcError 保持'
Assert-Equal $null $s.State 'サンプル: ipcOk=false では state なし'
Assert-Equal 0 $s.Nics.Count 'サンプル: ipcOk=false では nics 空'

# プロセス情報の正規化
$json = New-SyntheticSampleJson -WorkingSetMB 88.5 -ProcessAlive $true
$s = ConvertFrom-LongRunSample -Json $json
Assert-Equal $true $s.ProcessAlive 'サンプル: processAlive'
Assert-Equal 88.5 ([double]$s.WorkingSetMB) 'サンプル: workingSetMB'

# healthState の透過
$json = New-SyntheticSampleJson -HealthState 'Stopped' -HealthReason 'link down'
$s = ConvertFrom-LongRunSample -Json $json
Assert-Equal 'Stopped' $s.Nics[0].HealthState 'サンプル: healthState 透過'
Assert-Equal 'link down' $s.Nics[0].HealthReason 'サンプル: healthReason 透過'

# 異常系
Assert-Throws { ConvertFrom-LongRunSample -Json '' } 'サンプル: 空文字は例外'
Assert-Throws { ConvertFrom-LongRunSample -Json 'not json' } 'サンプル: 不正 JSON は例外'
Assert-Throws { ConvertFrom-LongRunSample -Json '{"ipcOk":true}' } 'サンプル: timestampUtc 欠如は例外'
Assert-Throws { ConvertFrom-LongRunSample -Json '{"timestampUtc":"not-a-date","ipcOk":false}' } 'サンプル: 不正な時刻は例外'
Assert-Throws { ConvertFrom-LongRunSample -Json '{"timestampUtc":"2026-12-17T00:00:00.000Z","ipcOk":true}' } 'サンプル: ipcOk=true + status 欠如は例外'
Assert-Throws {
    ConvertFrom-LongRunSample -Json '{"timestampUtc":"2026-12-17T00:00:00.000Z","ipcOk":true,"status":{"state":"Running","uptimeSeconds":1},"statistics":{}}'
} 'サンプル: statistics.totalBytesSent 欠如は例外'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: 正常系はイベント 0 件
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -Seq 3)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 0 $events.Count 'イベント: 正常サンプル列では 0 件'

$events = @(Get-LongRunEvents -Samples @())
Assert-Equal 0 $events.Count 'イベント: 空サンプル列 → 0 件'

$events = @(Get-LongRunEvents -Samples (Convert-Samples @((New-SyntheticSampleJson -Seq 1))))
Assert-Equal 0 $events.Count 'イベント: サンプル 1 件では 0 件'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: サービス状態遷移
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -State 'Running' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -State 'Error' -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 1 $events.Count 'イベント: 状態遷移は 1 件'
Assert-Equal 'service-state-change' $events[0].Type 'イベント: 種別 service-state-change'
Assert-Equal 'Error' $events[0].Severity 'イベント: Error 遷移は Severity=Error'
Assert-Equal 'Running' $events[0].From 'イベント: From=Running'
Assert-Equal 'Error' $events[0].To 'イベント: To=Error'

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -State 'Running' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -State 'Stopped' -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 'Warning' $events[0].Severity 'イベント: Stopped は既定で Warning'
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines) -ExpectRestart)
Assert-Equal 'Info' $events[0].Severity 'イベント: ExpectRestart 時は Stopped が Info'

# 連続する 2 回の変化 → ちょうど 2 件（重複計上されない）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -State 'Running' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -State 'Stopping' -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -State 'Stopped' -Seq 3)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines) -ExpectRestart)
Assert-Equal 2 $events.Count 'イベント: 2 回の変化はちょうど 2 件（重複なし）'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: uptime / stats リセット
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 100 -TotalBytesSent 5000 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 5 -TotalBytesSent 0 -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$uptimeEvents = @($events | Where-Object { $_.Type -eq 'uptime-reset' })
$statsEvents = @($events | Where-Object { $_.Type -eq 'stats-reset' })
Assert-Equal 1 $uptimeEvents.Count 'イベント: uptime 減少 → uptime-reset 1 件'
Assert-Equal 'Warning' $uptimeEvents[0].Severity 'イベント: uptime-reset は既定で Warning'
Assert-Equal 1 $statsEvents.Count 'イベント: 統計減少 → stats-reset 1 件'
Assert-Equal $true $statsEvents[0].Explained 'イベント: 再起動を伴う stats-reset は Explained=true'
Assert-Equal 'Info' $statsEvents[0].Severity 'イベント: 説明あり stats-reset は Info'

$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines) -ExpectRestart)
$uptimeEvents = @($events | Where-Object { $_.Type -eq 'uptime-reset' })
Assert-Equal 'Info' $uptimeEvents[0].Severity 'イベント: ExpectRestart 時の uptime-reset は Info'

# 再起動を伴わない stats リセット（エンジン再構築の兆候）→ Warning + Explained=false
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 100 -TotalBytesSent 5000 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 110 -TotalBytesSent 0 -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$statsEvents = @($events | Where-Object { $_.Type -eq 'stats-reset' })
Assert-Equal 1 $statsEvents.Count 'イベント: 再起動なしの統計減少 → stats-reset 1 件'
Assert-Equal $false $statsEvents[0].Explained 'イベント: 説明なし stats-reset は Explained=false'
Assert-Equal 'Warning' $statsEvents[0].Severity 'イベント: 説明なし stats-reset は Warning'

# 統計の増加はイベントにならない
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 100 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 200 -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 0 $events.Count 'イベント: 統計増加では 0 件'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: IPC gap
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'timeout' -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -IpcOk $false -IpcError 'timeout' -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -IpcOk $false -IpcError 'timeout' -Seq 4),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:40.000Z' -UptimeSeconds 50 -Seq 5)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$gaps = @($events | Where-Object { $_.Type -eq 'ipc-gap' })
Assert-Equal 1 $gaps.Count 'イベント: 連続 3 失敗 → ipc-gap 1 件（集約）'
Assert-Equal 3 ([int]$gaps[0].Count) 'イベント: gap の Count=3'
Assert-Equal 30 ([double]$gaps[0].DurationSec) 'イベント: gap の DurationSec=30（初回失敗 00:10 → 復旧確認 00:40）'

# 実行終了時点で進行中の gap も記録される
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'timeout' -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$gaps = @($events | Where-Object { $_.Type -eq 'ipc-gap' })
Assert-Equal 1 $gaps.Count 'イベント: 終端の進行中 gap も 1 件記録'

# gap を挟んでも状態/統計の誤イベントが出ない（前後の正常サンプル間で比較）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 100 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'timeout' -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -TotalBytesSent 300 -Seq 3)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$nonGap = @($events | Where-Object { $_.Type -ne 'ipc-gap' })
Assert-Equal 0 $nonGap.Count 'イベント: gap 前後の増加では状態/統計イベント 0 件'
Assert-Equal 1 $events.Count 'イベント: gap のみ 1 件'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: NIC 健康状態とインベントリ増減
# ---------------------------------------------------------------------------

# 単一 NIC の健康状態遷移（2 回変化 → 2 件。NIC 名は一意）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -HealthState 'Available' -NicNames @('Ethernet') -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -HealthState 'Stopped' -HealthReason 'link down' -NicNames @('Ethernet') -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -HealthState 'Available' -HealthReason 'probe ok' -NicNames @('Ethernet') -Seq 3)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$health = @($events | Where-Object { $_.Type -eq 'health-change' })
Assert-Equal 2 $health.Count 'イベント: 健康状態の 2 回変化 → 2 件'
Assert-Equal 'Available' $health[0].From 'イベント: health-change From'
Assert-Equal 'Stopped' $health[0].To 'イベント: health-change To'
Assert-Equal 'Ethernet' $health[0].Nic 'イベント: health-change の NIC 名'

# 複数 NIC は NIC ごとに独立して遷移を検出する（2 NIC × 2 遷移 = 4 件）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -HealthState 'Available' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -HealthState 'Stopped' -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 2 @($events | Where-Object { $_.Type -eq 'health-change' }).Count 'イベント: 2 NIC の同時遷移 → NIC ごとに 1 件ずつ（計 2 件）'

# 同じ健康状態の繰り返しではイベントにならない
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -HealthState 'Available' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -HealthState 'Available' -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 0 $events.Count 'イベント: 健康状態の変化なしでは 0 件'

# インベントリ増減（先頭サンプルの cold start では added を出さない）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -NicNames @('Ethernet') -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -NicNames @('Ethernet', 'USB LAN') -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -NicNames @('Ethernet') -Seq 3)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$added = @($events | Where-Object { $_.Type -eq 'nic-added' })
$removed = @($events | Where-Object { $_.Type -eq 'nic-removed' })
Assert-Equal 1 $added.Count 'イベント: NIC 追加 → nic-added 1 件'
Assert-Equal 1 $removed.Count 'イベント: NIC 削除 → nic-removed 1 件'

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -NicNames @('Ethernet', 'USB LAN') -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -NicNames @('Ethernet') -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 0 @($events | Where-Object { $_.Type -eq 'nic-added' }).Count 'イベント: 先頭サンプルの NIC は added にならない（cold start）'

# ---------------------------------------------------------------------------
# Get-LongRunEvents: プロセス生死と時刻逆行
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -ProcessAlive $true -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'gone' -ProcessAlive $false -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -IpcOk $false -IpcError 'gone' -ProcessAlive $false -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -UptimeSeconds 5 -ProcessAlive $true -Seq 4)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 1 @($events | Where-Object { $_.Type -eq 'process-gone' }).Count 'イベント: process-gone 1 件'
Assert-Equal 1 @($events | Where-Object { $_.Type -eq 'process-back' }).Count 'イベント: process-back 1 件'

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -Seq 2)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
Assert-Equal 1 @($events | Where-Object { $_.Type -eq 'timestamp-regression' }).Count 'イベント: 時刻逆行 → 1 件'
Assert-Equal 'Error' @($events | Where-Object { $_.Type -eq 'timestamp-regression' })[0].Severity 'イベント: 時刻逆行は Severity=Error'

# イベントの形状が全種別で一致（Export-Csv の列安定）
$expectedProps = @('Index', 'TimestampUtc', 'Type', 'Severity', 'Detail', 'From', 'To', 'Nic', 'DurationSec', 'Count', 'Explained')
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -HealthState 'Available' -ProcessAlive $true -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 5 -HealthState 'Stopped' -ProcessAlive $false -TotalBytesSent 0 -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -IpcOk $false -IpcError 'x' -ProcessAlive $false -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -UptimeSeconds 60 -HealthState 'Available' -ProcessAlive $true -TotalBytesSent 10 -Seq 4)
)
$events = @(Get-LongRunEvents -Samples (Convert-Samples $lines))
$shapeOk = $true
foreach ($e in $events) {
    $names = @($e.PSObject.Properties | ForEach-Object { $_.Name })
    if (@(Compare-Object $expectedProps $names -SyncWindow 0).Count -gt 0) { $shapeOk = $false }
}
Assert-True $shapeOk 'イベント: 全イベントが共通形状（11 プロパティ）'
Assert-True ($events.Count -gt 3) 'イベント: 複合シナリオで複数種別が検出される'

# ---------------------------------------------------------------------------
# Get-LongRunSummary
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 1000 -WorkingSetMB 100 -ProcessAlive $true -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'x' -WorkingSetMB 101 -ProcessAlive $true -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -TotalBytesSent 2000 -WorkingSetMB 102 -ProcessAlive $true -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -UptimeSeconds 40 -TotalBytesSent 3000 -WorkingSetMB 202 -ProcessAlive $true -HealthState 'Available' -Seq 4)
)
$sampleList = Convert-Samples $lines
$events = @(Get-LongRunEvents -Samples $sampleList)
$sum = Get-LongRunSummary -Samples $sampleList -Events $events
Assert-Equal 4 $sum.SampleCount 'サマリー: SampleCount'
Assert-Equal 3 $sum.OkSampleCount 'サマリー: OkSampleCount'
Assert-Equal 1 $sum.FailedSampleCount 'サマリー: FailedSampleCount'
Assert-Equal 75 $sum.AvailabilityPercent 'サマリー: 可用性 75 %'
Assert-Equal 30 $sum.ObservedDurationSec 'サマリー: 観測時間 30 s'
Assert-Equal 1 $sum.IpcGapCount 'サマリー: gap 1 件'
Assert-Equal 10 $sum.LongestGapSec 'サマリー: 最長 gap 10 s'
Assert-Equal 2000 ([long]$sum.TotalBytesSentDelta) 'サマリー: 統計デルタ（連続）'
Assert-Equal $true $sum.StatsContinuityOk 'サマリー: 統計連続'
Assert-Equal 100 ([double]$sum.MemoryWorkingSetFirstMB) 'サマリー: メモリ開始値'
Assert-Equal 202 ([double]$sum.MemoryWorkingSetLastMB) 'サマリー: メモリ終了値'
# (202-100) MB / (30/3600) h = 12240 MB/h
Assert-Equal 12240 ([double]$sum.MemoryGrowthMBPerHour) 'サマリー: メモリ増加 MB/h'
Assert-Equal 'Available' $sum.FinalHealth[0].HealthState 'サマリー: 最終健康状態'
Assert-True ($sum.EventCounts.PSObject.Properties.Name -contains 'ipc-gap') 'サマリー: EventCounts に全既知種別'
Assert-Equal 0 ([int]$sum.EventCounts.'uptime-reset') 'サマリー: EventCounts のゼロ種別'

# リセットがあるときは TotalBytesSentDelta = null（二重計上防止）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 5000 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 100 -Seq 2)
)
$sampleList = Convert-Samples $lines
$events = @(Get-LongRunEvents -Samples $sampleList)
$sum = Get-LongRunSummary -Samples $sampleList -Events $events
Assert-Equal $null $sum.TotalBytesSentDelta 'サマリー: リセットありではデルタ null'
Assert-Equal $false $sum.StatsContinuityOk 'サマリー: StatsContinuityOk=false'
Assert-Equal 1 $sum.StatsResetCount 'サマリー: StatsResetCount'
Assert-Equal 1 $sum.StatsResetUnexplainedCount 'サマリー: StatsResetUnexplainedCount'

# 空サンプル列は安全
$sum = Get-LongRunSummary -Samples @() -Events @()
Assert-Equal 0 $sum.SampleCount 'サマリー: 空列でも SampleCount=0'
Assert-Equal 0 $sum.AvailabilityPercent 'サマリー: 空列でも可用性 0'
Assert-Equal $null $sum.TotalBytesSentDelta 'サマリー: 空列ではデルタ null'

# ---------------------------------------------------------------------------
# Get-LongRunThroughputIntervals / Get-LongRunIntervalStats
# ---------------------------------------------------------------------------

$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 0 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 83886080 -Seq 2)  # 80 MiB / 10 s
)
$sampleList = Convert-Samples $lines
$intervals = @(Get-LongRunThroughputIntervals -Samples $sampleList)
Assert-Equal 1 $intervals.Count 'インターバル: 2 サンプル → 1 行'
Assert-Equal $true $intervals[0].Valid 'インターバル: 正常行は Valid'
$expectedGbps = [math]::Round(83886080 * 8 / 10 / 1e9, 3)
Assert-Equal $expectedGbps ([double]$intervals[0].Gbps) 'インターバル: Gbps = Bytes x 8 / s / 1e9'

# リセット行は Valid=false で残る（静かに除外しない）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 5000 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 100 -Seq 2)
)
$intervals = @(Get-LongRunThroughputIntervals -Samples (Convert-Samples $lines))
Assert-Equal 1 $intervals.Count 'インターバル: リセットでも行は残る'
Assert-Equal $false $intervals[0].Valid 'インターバル: リセット行は Valid=false'
Assert-True ($intervals[0].Note -like '*stats-reset*') 'インターバル: リセット行は Note に理由'

# gap を挟む行は Valid=false
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 0 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'x' -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -TotalBytesSent 83886080 -Seq 3)
)
$intervals = @(Get-LongRunThroughputIntervals -Samples (Convert-Samples $lines))
Assert-Equal 1 $intervals.Count 'インターバル: gap しても 1 行'
Assert-Equal $false $intervals[0].Valid 'インターバル: gap 行は Valid=false'

# 行数 = IPC 成功ペア数（重複なし）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 0 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 1000 -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -TotalBytesSent 2000 -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -IpcOk $false -IpcError 'x' -Seq 4),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:40.000Z' -UptimeSeconds 50 -TotalBytesSent 3000 -Seq 5)
)
$intervals = @(Get-LongRunThroughputIntervals -Samples (Convert-Samples $lines))
Assert-Equal 3 $intervals.Count 'インターバル: 成功 4 サンプル + 失敗 1 → 3 行（ペア数と一致）'

$stats = Get-LongRunIntervalStats -Intervals $intervals
Assert-Equal 3 $stats.IntervalCount 'インターバル統計: IntervalCount'
Assert-Equal 2 $stats.ValidCount 'インターバル統計: ValidCount（gap 行除外）'
Assert-Equal 1 $stats.ExcludedCount 'インターバル統計: ExcludedCount'
$stats = Get-LongRunIntervalStats -Intervals @()
Assert-Equal $null $stats.MeanGbps 'インターバル統計: 空列では null'

# ---------------------------------------------------------------------------
# Get-LongRunVerdict
# ---------------------------------------------------------------------------

function New-CleanSummary {
    $lines = @(
        (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -Seq 1),
        (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -Seq 2),
        (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 30 -Seq 3)
    )
    $sampleList = Convert-Samples $lines
    $events = @(Get-LongRunEvents -Samples $sampleList)
    return (Get-LongRunSummary -Samples $sampleList -Events $events)
}

$v = Get-LongRunVerdict -Summary (New-CleanSummary)
Assert-Equal 'PASS' $v.Verdict '判定: クリーンな観測 → PASS'
Assert-True (($v.Notes -join ' ') -like '*長時間安定性*') '判定: 注記にスコープ限定（長時間安定性の証明ではない）'

# 成功サンプル 0 件 → FAIL
$sum = Get-LongRunSummary -Samples @() -Events @()
$v = Get-LongRunVerdict -Summary $sum
Assert-Equal 'FAIL' $v.Verdict '判定: サンプル 0 件 → FAIL'

# 可用性不足 → FAIL
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -IpcOk $false -IpcError 'x' -Seq 2),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -IpcOk $false -IpcError 'x' -Seq 3),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:30.000Z' -IpcOk $false -IpcError 'x' -Seq 4)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum -MinAvailabilityPercent 99
Assert-Equal 'FAIL' $v.Verdict '判定: 可用性 25 % < 99 % → FAIL'

# Error 状態 → FAIL
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -State 'Running' -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -State 'Error' -Seq 2)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum
Assert-Equal 'FAIL' $v.Verdict '判定: Error 状態の観測 → FAIL'

# 予期しない再起動 → FAIL / ExpectRestart なら PASS
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 100 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 5 -Seq 2)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum
Assert-Equal 'FAIL' $v.Verdict '判定: 予期しない再起動 → FAIL'
$v = Get-LongRunVerdict -Summary $sum -ExpectRestart
Assert-Equal 'PASS' $v.Verdict '判定: ExpectRestart 時の再起動 → PASS'
Assert-True (($v.Notes -join ' ') -like '*予期イベント*') '判定: ExpectRestart の注記'

# VELO-97: -ExpectRestart 指定 + 再起動観測 0 件 → FAIL（B3 の偽 PASS 防止 —
# 実施されていない再起動シナリオを PASS にしない）
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -ExpectRestart
Assert-Equal 'FAIL' $v.Verdict '判定: ExpectRestart + 再起動観測 0 件 → FAIL（偽 PASS 防止）'
$restartChecks = @($v.Checks | Where-Object { $_.Item -like '再起動シナリオ*' })
Assert-Equal 1 $restartChecks.Count '判定: 再起動シナリオチェックが存在'
Assert-Equal $false $restartChecks[0].Pass '判定: 再起動シナリオチェック Pass=false'

# VELO-101: B3 の可用性下限（docs/ACCEPTANCE_RUNBOOK.md §6.1 の表）。
# 600 秒 / 10 秒間隔で、再起動中の失敗サンプルも分母に含めて判定する。
function New-B3Summary {
    param([int]$SampleCount, [int]$FailedCount, [switch]$NoRestart)
    $t0 = [DateTime]::new(2026, 12, 17, 0, 0, 0, [DateTimeKind]::Utc)
    $lines = @(for ($i = 0; $i -lt $SampleCount; $i++) {
            $ts = $t0.AddSeconds(10 * $i).ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
            # サンプル 18（180 秒）で停止し、FailedCount 件の失敗後に復帰する。
            if ($i -ge 18 -and $i -lt (18 + $FailedCount)) {
                New-SyntheticSampleJson -TimestampUtc $ts -IpcOk $false -IpcError 'x' -Seq ($i + 1)
            }
            else {
                $uptime = if ($NoRestart -or $i -lt 18) { 1000 + 10 * $i } else { 10 * ($i - 18 - $FailedCount) + 1 }
                New-SyntheticSampleJson -TimestampUtc $ts -UptimeSeconds $uptime -Seq ($i + 1)
            }
        })
    $sampleList = Convert-Samples $lines
    return (Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList -ExpectRestart))
}

foreach ($case in @(
        @{ N = 60; Failed = 1; Min = 99; Pct = 98.33; Verdict = 'FAIL' }   # 既定 99 は B3 に使えない
        @{ N = 60; Failed = 0; Min = 93; Pct = 100; Verdict = 'PASS' }     # 間隔内に再起動が完了
        @{ N = 60; Failed = 1; Min = 93; Pct = 98.33; Verdict = 'PASS' }
        @{ N = 60; Failed = 4; Min = 93; Pct = 93.33; Verdict = 'PASS' }   # B3-a の上限
        @{ N = 60; Failed = 5; Min = 93; Pct = 91.67; Verdict = 'FAIL' }
        @{ N = 61; Failed = 4; Min = 93; Pct = 93.44; Verdict = 'PASS' }
        @{ N = 61; Failed = 5; Min = 93; Pct = 91.8; Verdict = 'FAIL' }
        @{ N = 60; Failed = 10; Min = 83; Pct = 83.33; Verdict = 'PASS' }  # B3-b の上限
        @{ N = 60; Failed = 11; Min = 83; Pct = 81.67; Verdict = 'FAIL' }
        @{ N = 61; Failed = 10; Min = 83; Pct = 83.61; Verdict = 'PASS' }
        @{ N = 61; Failed = 11; Min = 83; Pct = 81.97; Verdict = 'FAIL' }
    )) {
    $label = "B3: N=$($case.N) 失敗=$($case.Failed) 下限=$($case.Min)"
    $sum = New-B3Summary -SampleCount $case.N -FailedCount $case.Failed
    Assert-Equal $case.Pct $sum.AvailabilityPercent "$label → 可用性 $($case.Pct) %（失敗も分母に含む）"
    Assert-Equal 1 $sum.RestartCount "$label → uptime-reset 1 件"
    # 480 = observe-longrun.ps1 の下限式 max(600 / 2, 600 - max(2 x 10, 120))
    $v = Get-LongRunVerdict -Summary $sum -ExpectRestart -MinAvailabilityPercent $case.Min -MinObservedDurationSec 480
    Assert-Equal $case.Verdict $v.Verdict "$label → $($case.Verdict)"
}
# 下限を下げても、再起動が観測されなければ PASS にならない
$v = Get-LongRunVerdict -Summary (New-B3Summary -SampleCount 60 -FailedCount 4 -NoRestart) -ExpectRestart -MinAvailabilityPercent 83
Assert-Equal 'FAIL' $v.Verdict 'B3: 再起動の観測 0 件 → 下限 83 でも FAIL'

# VELO-101 レビュー修正: 復帰時間の期限（操作 → 最初の Running 復帰）
foreach ($case in @(
        @{ S = 'B3-a'; Sec = 5; Verdict = 'PASS' }
        @{ S = 'B3-a'; Sec = 30; Verdict = 'PASS' }
        @{ S = 'B3-a'; Sec = 30.0004; Verdict = 'FAIL' }
        @{ S = 'B3-a'; Sec = 60; Verdict = 'FAIL' }      # 停止 30 秒 + 起動 30 秒は期限超過
        @{ S = 'B3-b'; Sec = 90; Verdict = 'PASS' }
        @{ S = 'B3-b'; Sec = 90.0004; Verdict = 'FAIL' }
        @{ S = 'B3-b'; Sec = $null; Verdict = 'FAIL' }   # 復帰未確認
        @{ S = 'B3-a'; Sec = -1; Verdict = 'FAIL' }      # 時刻の異常
    )) {
    Assert-Equal $case.Verdict (Get-RestartRecoveryVerdict -Scenario $case.S -ElapsedSec $case.Sec).Verdict "復帰時間: $($case.S) $($case.Sec) 秒 → $($case.Verdict)"
}
# 可用性が下限以上でも、復帰が期限を超えれば復帰時間の判定は FAIL（B3 は両方の PASS が必要）
$v = Get-LongRunVerdict -Summary (New-B3Summary -SampleCount 60 -FailedCount 10) -ExpectRestart -MinAvailabilityPercent 83
Assert-Equal 'PASS' $v.Verdict '復帰時間: 失敗 10 件は可用性だけなら PASS'
Assert-Equal 'FAIL' (Get-RestartRecoveryVerdict -Scenario 'B3-b' -ElapsedSec 95).Verdict '復帰時間: 同じ失敗 10 件でも 95 秒なら FAIL'

Assert-True (Test-RestartedInstanceRunning -State 'Running' -UptimeSeconds 2 -SecondsSinceOperation 5) '復帰: 操作後に起動した Running'
Assert-True (-not (Test-RestartedInstanceRunning -State 'Running' -UptimeSeconds 180 -SecondsSinceOperation 1)) '復帰: 再起動前の Running は数えない'
Assert-True (-not (Test-RestartedInstanceRunning -State 'Starting' -UptimeSeconds 1 -SecondsSinceOperation 5)) '復帰: Starting は数えない'
Assert-True (-not (Test-RestartedInstanceRunning -State 'Running' -UptimeSeconds $null -SecondsSinceOperation 5)) '復帰: uptime 不明は数えない'

# VELO-154: 有効な稼働秒数（0 以上の有限値）でない uptime は復帰の根拠にしない（例外にもしない）
foreach ($case in @(
        @{ Label = '-1'; Uptime = -1 }
        @{ Label = '-0.5'; Uptime = -0.5 }
        @{ Label = "文字列 '-1'"; Uptime = '-1' }
        @{ Label = 'long の最小値'; Uptime = [long]::MinValue }
        @{ Label = 'NaN'; Uptime = [double]::NaN }
        @{ Label = '+Infinity'; Uptime = [double]::PositiveInfinity }
        @{ Label = '-Infinity'; Uptime = [double]::NegativeInfinity }
        @{ Label = "文字列 'NaN'"; Uptime = 'NaN' }
        @{ Label = "文字列 '-Infinity'"; Uptime = '-Infinity' }
        @{ Label = '空文字'; Uptime = '' }
        @{ Label = '空白のみ'; Uptime = '  ' }
        @{ Label = '数値でない文字列'; Uptime = 'abc' }
        @{ Label = "桁区切り '0,,,'"; Uptime = '0,,,' }
        @{ Label = "桁区切り '0,,1'"; Uptime = '0,,1' }
        @{ Label = "桁区切り '0,1'"; Uptime = '0,1' }
        @{ Label = "16 進数 '0x1'"; Uptime = '0x1' }
        @{ Label = "負のゼロに丸められる '-1e-400'"; Uptime = '-1e-400' }
        @{ Label = "負のゼロに丸められる '-0.1e-999'"; Uptime = '-0.1e-999' }
        @{ Label = "負のゼロに丸められる ' -.01E-400 '"; Uptime = ' -.01E-400 ' }
        @{ Label = 'double の負のゼロ（元の値が負か判別できない）'; Uptime = [BitConverter]::Int64BitsToDouble([long]::MinValue) }
        @{ Label = '末尾に NUL'; Uptime = "0$([char]0)" }
        @{ Label = '末尾に NUL 2 個'; Uptime = "0$([char]0)$([char]0)" }
        @{ Label = '先頭に NUL'; Uptime = "$([char]0)0" }
        @{ Label = 'NUL のみ'; Uptime = "$([char]0)" }
        @{ Label = '全角数字'; Uptime = "$([char]0xFF10)" }
        @{ Label = '要素 1 個の配列'; Uptime = @(1) }
        @{ Label = '真偽値 false'; Uptime = $false }
        @{ Label = '真偽値 true'; Uptime = $true }
        @{ Label = '空配列'; Uptime = @() }
        @{ Label = '配列'; Uptime = @(1, 2) }
        @{ Label = 'オブジェクト'; Uptime = [PSCustomObject]@{ value = 1 } }
    )) {
    $actual = try { Test-RestartedInstanceRunning -State 'Running' -UptimeSeconds $case.Uptime -SecondsSinceOperation 2 }
    catch { "例外: $($_.Exception.Message)" }
    Assert-Equal $false $actual "復帰: 不正な uptime（$($case.Label)）は数えない"
}

# 有効な値と境界（経過秒と等しければ復帰、超えれば起動前のインスタンス）。従来の入力形式も維持する
foreach ($case in @(
        @{ Label = '0'; Uptime = 0; Expected = $true }
        @{ Label = 'long 2'; Uptime = [long]2; Expected = $true }
        @{ Label = 'double 2.5（経過秒と同じ）'; Uptime = 2.5; Expected = $true }
        @{ Label = 'decimal 2.5（経過秒と同じ）'; Uptime = [decimal]2.5; Expected = $true }
        @{ Label = "文字列 '2'"; Uptime = '2'; Expected = $true }
        @{ Label = "文字列 '2.5'（経過秒と同じ）"; Uptime = '2.5'; Expected = $true }
        @{ Label = "文字列 ' 2 '（前後の空白）"; Uptime = ' 2 '; Expected = $true }
        @{ Label = "文字列 '1e0'（指数表記）"; Uptime = '1e0'; Expected = $true }
        @{ Label = "文字列 '-0'"; Uptime = '-0'; Expected = $true }
        @{ Label = "文字列 '-0.0e3'"; Uptime = '-0.0e3'; Expected = $true }
        @{ Label = "文字列 '-0e5'（指数だけが 0 以外）"; Uptime = '-0e5'; Expected = $true }
        @{ Label = 'double 0'; Uptime = [double]0; Expected = $true }
        @{ Label = "文字列 '+2'"; Uptime = '+2'; Expected = $true }
        @{ Label = "文字列 '.5'"; Uptime = '.5'; Expected = $true }
        @{ Label = "文字列 '2.'"; Uptime = '2.'; Expected = $true }
        @{ Label = '2.501（経過秒を超過）'; Uptime = 2.501; Expected = $false }
        @{ Label = '3（経過秒を超過）'; Uptime = 3; Expected = $false }
        @{ Label = "文字列 '3'（経過秒を超過）"; Uptime = '3'; Expected = $false }
    )) {
    Assert-Equal $case.Expected (Test-RestartedInstanceRunning -State 'Running' -UptimeSeconds $case.Uptime -SecondsSinceOperation 2.5) "復帰: uptime $($case.Label) → $($case.Expected)"
}

# 不正な応答が続いた後でも、最初の正しい応答で復帰を観測する（IPC 応答と同じ JSON 経由）
$observedAt = $null
$elapsedSec = 0
foreach ($json in @(
        '{"state":"Running","uptimeSeconds":180}'
        '{"state":"Running","uptimeSeconds":-1}'
        '{"state":"Running","uptimeSeconds":""}'
        '{"state":"Running","uptimeSeconds":null}'
        '{"state":"Running"}'
        '{"state":"Running","uptimeSeconds":1}'
        '{"state":"Running","uptimeSeconds":2}'
    )) {
    $elapsedSec++
    $status = $json | ConvertFrom-Json
    if (Test-RestartedInstanceRunning -State $status.state -UptimeSeconds $status.uptimeSeconds -SecondsSinceOperation $elapsedSec) {
        $observedAt = $elapsedSec
        break
    }
}
Assert-Equal 6 $observedAt '復帰: 不正な応答を飛ばし、最初の正しい応答（6 件目）で観測する'

# PR #106 レビュー: 不正な桁区切り・NUL・負のゼロに丸められる負値の応答を飛ばし、続く正しい 0 で初めて観測する
$observedAt = $null
$elapsedSec = 1
foreach ($json in @(
        '{"state":"Running","uptimeSeconds":"0,,,"}'
        '{"state":"Running","uptimeSeconds":"0,,1"}'
        '{"state":"Running","uptimeSeconds":"0\u0000"}'
        '{"state":"Running","uptimeSeconds":"-1e-400"}'
        '{"state":"Running","uptimeSeconds":0}'
    )) {
    $elapsedSec++
    $status = $json | ConvertFrom-Json
    if (Test-RestartedInstanceRunning -State $status.state -UptimeSeconds $status.uptimeSeconds -SecondsSinceOperation $elapsedSec) {
        $observedAt = $elapsedSec
        break
    }
}
Assert-Equal 6 $observedAt '復帰: 不正な桁区切り・NUL・丸められる負値の応答を飛ばし、続く正しい 0（経過 6 秒）で観測する'

# VELO-155: 同じシナリオ・同じ秒に保存が重なっても、既存の JSON 証跡を書き換えず別名で保存する。
# 一時ディレクトリだけを使う。操作時刻を測定打ち切りより前にして、測定スクリプトのポーリングを
# 1 回も実行させない（SCM・IPC に触れず、必ず「復帰未確認」の FAIL / exit 1 になる）。
$reportRoot = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-restart-report-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $reportRoot | Out-Null
try {
    $measureScript = Join-Path $PSScriptRoot '../measure-restart-recovery.ps1'
    $fixedStamp = '20261227-120000'
    $baseName = "restart_recovery_B3-b_$fixedStamp"

    function Invoke-MeasureAtFixedStamp {
        param([string]$OutputDir, [int]$PreviousPid)
        # ファイル名の時刻を固定し、同じ秒での保存を決定論的に再現する（子スコープの関数が優先される）。
        function Get-Date { param([string]$Format) return '20261227-120000' }
        $global:LASTEXITCODE = $null
        & $measureScript -Scenario B3-b -OperatedAtUtc ([DateTime]::UtcNow.AddHours(-1)) `
            -PreviousPid $PreviousPid -OutputDir $OutputDir 6>$null
        return $LASTEXITCODE
    }

    # 測定スクリプト全体: 3 回とも同じ秒に保存する
    $runDir = Join-Path $reportRoot 'run'
    Assert-Equal 1 (Invoke-MeasureAtFixedStamp -OutputDir $runDir -PreviousPid 101) '同時保存: 1 回目の終了コードは 1（復帰未確認）'
    $firstPath = Join-Path $runDir "$baseName.json"
    Assert-True (Test-Path -LiteralPath $firstPath) '同時保存: 衝突がなければ従来の名前で保存する'
    $firstBytes = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($firstPath))
    Assert-Equal 1 (Invoke-MeasureAtFixedStamp -OutputDir $runDir -PreviousPid 102) '同時保存: 2 回目の終了コードも 1'
    Assert-Equal 1 (Invoke-MeasureAtFixedStamp -OutputDir $runDir -PreviousPid 103) '同時保存: 3 回目の終了コードも 1'

    Assert-True ($firstBytes -ceq [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($firstPath))) '同時保存: 1 回目のファイルのバイト列は変わらない'
    $saved = @(Get-ChildItem -Path (Join-Path $runDir 'restart_recovery_B3-b_*.json'))
    Assert-Equal 3 $saved.Count '同時保存: 既存の探索パターンで 3 件すべて見つかる'
    Assert-Equal 3 @(Get-ChildItem -LiteralPath $runDir -Force).Count '同時保存: 余分なファイルを残さない'
    $reports = @($saved | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json })
    Assert-Equal '101,102,103' ((@($reports | ForEach-Object { $_.PreviousPid }) | Sort-Object) -join ',') '同時保存: 3 回の内容がそれぞれ残る'
    Assert-Equal 3 @($reports | Where-Object { $_.Scenario -eq 'B3-b' -and $_.Verdict -eq 'FAIL' -and $_.LimitSec -eq 90 }).Count '同時保存: 判定は 3 件とも FAIL / 期限 90 秒'
    Assert-Equal 'Scenario,Verdict,ElapsedSec,LimitSec,Detail,OperatedAtUtc,StoppedAtUtc,StartedAtUtc,ScmRunningAtUtc,IpcRunningAtUtc,RecoveredAtUtc,ScmChecked,PreviousPid,GiveUpSec,LastIpcError,Caveat' `
        (@($reports[0].PSObject.Properties | ForEach-Object { $_.Name }) -join ',') '同時保存: JSON のフィールドと順序は従来どおり'

    # JSON でない既存ファイルも保護する
    $foreignDir = Join-Path $reportRoot 'foreign'
    New-Item -ItemType Directory -Path $foreignDir | Out-Null
    $foreignPath = Join-Path $foreignDir "$baseName.json"
    [System.IO.File]::WriteAllBytes($foreignPath, [byte[]](0, 255, 13, 10, 254, 1))
    Assert-Equal 1 (Invoke-MeasureAtFixedStamp -OutputDir $foreignDir -PreviousPid 104) '既存ファイル: 終了コードは 1'
    Assert-True ('00-FF-0D-0A-FE-01' -ceq [BitConverter]::ToString([System.IO.File]::ReadAllBytes($foreignPath))) '既存ファイル: バイト列は変わらない'
    Assert-Equal 2 @(Get-ChildItem -Path (Join-Path $foreignDir 'restart_recovery_*.json')).Count '既存ファイル: 新しい証跡は別名で保存する'

    if (Get-Command Save-RestartRecoveryReport -ErrorAction SilentlyContinue) {
        # ファイルのバイト列は従来の Set-Content -Encoding UTF8 と同じ（5.1 は BOM あり・7 は BOM なし）
        $formatDir = Join-Path $reportRoot 'format'
        New-Item -ItemType Directory -Path $formatDir | Out-Null
        $json = [PSCustomObject]@{ Detail = '復帰を確認できなかった' } | ConvertTo-Json
        $newPath = Save-RestartRecoveryReport -Json $json -OutputDir $formatDir -Scenario 'B3-a' -Stamp $fixedStamp
        $oldPath = Join-Path $formatDir 'set-content.json'
        $json | Set-Content -LiteralPath $oldPath -Encoding UTF8
        Assert-Equal ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($oldPath))) `
            ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($newPath))) '保存形式: 従来の Set-Content とバイト単位で同じ'

        # 名前の衝突以外の失敗は、別名を探し続けずに例外にする
        Assert-Throws { Save-RestartRecoveryReport -Json $json -OutputDir (Join-Path $reportRoot 'missing') -Scenario 'B3-a' -Stamp $fixedStamp } '保存失敗: 出力先がなければ例外'

        # 複数の実行空間から同じ名前へ一斉に保存する（全員が揃うまでゲートで待たせる）
        $parallelDir = Join-Path $reportRoot 'parallel'
        New-Item -ItemType Directory -Path $parallelDir | Out-Null
        $writerCount = 12
        $ready = New-Object System.Threading.CountdownEvent($writerCount)
        $gate = New-Object System.Threading.ManualResetEventSlim($false)
        $pool = [runspacefactory]::CreateRunspacePool($writerCount, $writerCount)
        $writers = @()
        try {
            $pool.Open()
            $writers = @(1..$writerCount | ForEach-Object {
                    $ps = [powershell]::Create()
                    $ps.RunspacePool = $pool
                    [void]$ps.AddScript({
                            param($Lib, $Dir, $Stamp, $Id, $Ready, $Gate)
                            $ErrorActionPreference = 'Stop'
                            . $Lib
                            [void]$Ready.Signal()
                            if (-not $Gate.Wait(60000)) { throw 'ゲートが開かない' }
                            Save-RestartRecoveryReport -Json "{`"Id`":$Id}" -OutputDir $Dir -Scenario 'B3-a' -Stamp $Stamp
                        }).AddArgument((Join-Path $PSScriptRoot '../lib/VelocixLongRun.ps1')).AddArgument($parallelDir).
                        AddArgument($fixedStamp).AddArgument($_).AddArgument($ready).AddArgument($gate)
                    @{ Ps = $ps; Async = $ps.BeginInvoke() }
                })
            Assert-True ($ready.Wait(60000)) '並行保存: 全員が保存直前で揃う'
            $gate.Set()
            $paths = @($writers | ForEach-Object { $_.Ps.EndInvoke($_.Async) })
        }
        finally {
            $gate.Set()
            foreach ($w in $writers) { $w.Ps.Dispose() }
            $pool.Dispose()
            $gate.Dispose()
            $ready.Dispose()
        }
        Assert-Equal $writerCount @($paths | Sort-Object -Unique).Count '並行保存: 返したパスはすべて異なる'
        $ids = @(Get-ChildItem -Path (Join-Path $parallelDir 'restart_recovery_B3-a_*.json') |
                ForEach-Object { (Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).Id } | Sort-Object)
        Assert-Equal ((1..$writerCount) -join ',') ($ids -join ',') '並行保存: 全員の内容が有効な JSON で 1 件ずつ残る'
    }
    else { Assert-True $false '同時保存: Save-RestartRecoveryReport がない' }
}
finally { Remove-Item -LiteralPath $reportRoot -Recurse -Force }

# VELO-97: IPC 成功 0 件のとき、証拠依存チェック（Error 状態 / 再起動 /
# 時刻単調）は「未観測」を充足と扱わない（空集合での自明に真を塞ぐ）
$sum = Get-LongRunSummary -Samples @() -Events @()
$v = Get-LongRunVerdict -Summary $sum
$evidenceChecks = @($v.Checks | Where-Object {
        ($_.Item -like '*Error 状態*') -or ($_.Item -like '*再起動*') -or ($_.Item -like '*単調増加*')
    })
Assert-Equal 3 $evidenceChecks.Count '判定: 証拠依存チェックは 3 項目'
foreach ($c in $evidenceChecks) {
    Assert-Equal $false $c.Pass "判定: IPC 成功 0 件 → '$($c.Item)' は自明に Pass=true にならない"
}

# VELO-97: 観測時間下限（MinObservedDurationSec）— 不足 → FAIL /
# 境界一致 → PASS / 未指定（既定 0）→ チェック追加なし（後方互換）
$clean = New-CleanSummary   # ObservedDurationSec = 20 s（10 秒間隔 3 サンプル）
Assert-Equal 20 ([double]$clean.ObservedDurationSec) '判定: clean summary の観測時間 = 20 s'
$v = Get-LongRunVerdict -Summary $clean -MinObservedDurationSec 60
Assert-Equal 'FAIL' $v.Verdict '判定: 観測時間 20 s < 下限 60 s → FAIL'
$durationChecks = @($v.Checks | Where-Object { $_.Item -like '観測時間 >=*' })
Assert-Equal 1 $durationChecks.Count '判定: 観測時間チェックが存在'
Assert-Equal $false $durationChecks[0].Pass '判定: 観測時間チェック Pass=false'
$v = Get-LongRunVerdict -Summary $clean -MinObservedDurationSec 20
Assert-Equal 'PASS' $v.Verdict '判定: 観測時間 == 下限 → PASS（境界含む）'
$durationChecks = @($v.Checks | Where-Object { $_.Item -like '観測時間 >=*' })
Assert-Equal 1 $durationChecks.Count '判定: 下限指定時もチェックが存在'
Assert-Equal $true $durationChecks[0].Pass '判定: 観測時間チェック Pass=true'
$v = Get-LongRunVerdict -Summary $clean
$durationChecks = @($v.Checks | Where-Object { $_.Item -like '観測時間 >=*' })
Assert-Equal 0 $durationChecks.Count '判定: MinObservedDurationSec 未指定（既定 0）→ チェック追加なし'

# VELO-97 レビュー修正（Claude-mac 独立レビュー）: EarlyServiceExit=true（サービスが
# 観測の完走前に終了）は終了コード 0 でも FAIL — 打ち切り観測を完全な観測として
# PASS にしない（実機レビュー再現: 100 s 観測を約 25 s で打ち切りでも PASS）。
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -EarlyServiceExit $true
Assert-Equal 'FAIL' $v.Verdict '判定: EarlyServiceExit=true → FAIL（打ち切り観測）'
$earlyChecks = @($v.Checks | Where-Object { $_.Item -like 'サービスが観測中に早期終了*' })
Assert-Equal 1 $earlyChecks.Count '判定: 早期終了チェックが存在'
Assert-Equal $false $earlyChecks[0].Pass '判定: 早期終了チェック Pass=false'
Assert-True (($earlyChecks[0].Detail) -like '*EarlyServiceExit=true*') '判定: 早期終了チェックの Detail に理由'
# 制御: 既定（未指定）と明示 $false はチェックを追加しない（後方互換 — 偽陽性なし）
$v = Get-LongRunVerdict -Summary (New-CleanSummary)
$earlyChecks = @($v.Checks | Where-Object { $_.Item -like 'サービスが観測中に早期終了*' })
Assert-Equal 0 $earlyChecks.Count '判定: EarlyServiceExit 未指定（既定 false）→ チェック追加なし'
Assert-Equal 'PASS' $v.Verdict '判定: EarlyServiceExit 未指定のクリーン観測 → PASS 維持'
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -EarlyServiceExit:$false
$earlyChecks = @($v.Checks | Where-Object { $_.Item -like 'サービスが観測中に早期終了*' })
Assert-Equal 0 $earlyChecks.Count '判定: EarlyServiceExit:$false → チェック追加なし'
Assert-Equal 'PASS' $v.Verdict '判定: EarlyServiceExit:$false → PASS 維持'

# 時刻逆行 → FAIL
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:20.000Z' -UptimeSeconds 10 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -Seq 2)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum
Assert-Equal 'FAIL' $v.Verdict '判定: 時刻逆行 → FAIL'

# パースエラー → FAIL
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -ParseErrors @('bad line 3')
Assert-Equal 'FAIL' $v.Verdict '判定: パースエラー → FAIL'

# managed 終了コード → FAIL / 0 なら PASS
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -ManagedMode $true -ManagedExitCode 1
Assert-Equal 'FAIL' $v.Verdict '判定: managed 終了コード 1 → FAIL'
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -ManagedMode $true -ManagedExitCode 0
Assert-Equal 'PASS' $v.Verdict '判定: managed 終了コード 0 → PASS'
$v = Get-LongRunVerdict -Summary (New-CleanSummary) -ManagedMode $false -ManagedExitCode 1
Assert-Equal 'PASS' $v.Verdict '判定: attach モードでは終了コードチェックなし'

# メモリ増加は注記のみ（FAIL にしない）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -WorkingSetMB 100 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:01:40.000Z' -UptimeSeconds 110 -WorkingSetMB 600 -Seq 2)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum -MaxMemoryGrowthMBPerHour 50
Assert-Equal 'PASS' $v.Verdict '判定: メモリ増加超過でも PASS（注記のみ — ヒューリスティック）'
Assert-True (($v.Notes -join ' ') -like '*MB/h*') '判定: メモリ増加の注記'

# 説明なし stats-reset は注記のみ（PASS）
$lines = @(
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:00.000Z' -UptimeSeconds 10 -TotalBytesSent 5000 -Seq 1),
    (New-SyntheticSampleJson -TimestampUtc '2026-12-17T00:00:10.000Z' -UptimeSeconds 20 -TotalBytesSent 0 -Seq 2)
)
$sampleList = Convert-Samples $lines
$sum = Get-LongRunSummary -Samples $sampleList -Events @(Get-LongRunEvents -Samples $sampleList)
$v = Get-LongRunVerdict -Summary $sum
Assert-Equal 'PASS' $v.Verdict '判定: 説明なし stats-reset は PASS（エンジン再構築は既知の挙動）'
Assert-True (($v.Notes -join ' ') -like '*stats-reset*') '判定: stats-reset の注記'

# ---------------------------------------------------------------------------
# NIC 候補フラグ: 採取 → JSONL 保存 → 読み戻し（VELO-319）
# ---------------------------------------------------------------------------

function Assert-CandidateFlag {
    # 型も確認する（Assert-Equal の -eq は 'False' や 0 を $false と同一視し得る）。
    param($Expected, $Actual, [string]$Name)
    $same = if ($null -eq $Expected) { $null -eq $Actual }
            else { $Actual -is [bool] -and $Actual -eq $Expected }
    Assert-True $same "$Name (期待: '$Expected' / 実際: '$Actual')"
}

# 観測スクリプト本体は実行せず、採取関数だけを AST から取り出す。IPC は合成応答に差し替える。
$observePath = (Resolve-Path (Join-Path $PSScriptRoot '../observe-longrun.ps1')).Path
$observeAst = [System.Management.Automation.Language.Parser]::ParseFile($observePath, [ref]$null, [ref]$null)
$collector = @($observeAst.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Get-LongRunSampleRecord'
        }, $true))
Assert-Equal 1 $collector.Count '候補フラグ: 採取関数を取り出せる'
. ([scriptblock]::Create($collector[0].Extent.Text))

$flagCases = @(
    @{ Name = 'true'; Json = ',"isCandidate":true'; Expected = $true }
    @{ Name = 'false'; Json = ',"isCandidate":false'; Expected = $false }
    @{ Name = '欠落'; Json = ''; Expected = $null }
    @{ Name = 'null'; Json = ',"isCandidate":null'; Expected = $null }
    @{ Name = '文字列 false'; Json = ',"isCandidate":"false"'; Expected = $null }
    @{ Name = '文字列 true'; Json = ',"isCandidate":"true"'; Expected = $null }
    @{ Name = '空文字列'; Json = ',"isCandidate":""'; Expected = $null }
    @{ Name = '数値 0'; Json = ',"isCandidate":0'; Expected = $null }
    @{ Name = '数値 1'; Json = ',"isCandidate":1'; Expected = $null }
    @{ Name = '配列 [true]'; Json = ',"isCandidate":[true]'; Expected = $null }
    @{ Name = '空配列'; Json = ',"isCandidate":[]'; Expected = $null }
    @{ Name = 'オブジェクト'; Json = ',"isCandidate":{}'; Expected = $null }
)
$flagNicsJson = '[' + (@($flagCases | ForEach-Object {
            '{"name":"' + $_.Name + '"' + $_.Json + ',"healthState":"Healthy","healthReason":"ok"}'
        }) -join ',') + ']'
$flagStatusJson = '{"state":"Running","uptimeSeconds":100}'
$flagStatisticsJson = '{"totalBytesSent":0}'

function Invoke-VelocixIpcMethods {
    param($PipeName, $Methods, $ConnectTimeoutMs, $ReadTimeoutMs)
    return @{
        status     = $flagStatusJson | ConvertFrom-Json
        nics       = ('{"nics":' + $flagNicsJson + '}') | ConvertFrom-Json
        statistics = $flagStatisticsJson | ConvertFrom-Json
    }
}
$PipeName = 'synthetic'; $ConnectTimeoutMs = 500; $IpcReadTimeoutMs = 500

$flagRecord = Get-LongRunSampleRecord -Seq 1 -ObservePid 0
Assert-Equal $null $flagRecord.ipcError '候補フラグ: 採取でエラーなし'
$flagFile = [System.IO.Path]::GetTempFileName()
try {
    # 観測スクリプトと同じ ConvertTo-Json の引数で保存する。
    [System.IO.File]::WriteAllText($flagFile, ($flagRecord | ConvertTo-Json -Compress -Depth 6))
    $flagLine = [System.IO.File]::ReadAllText($flagFile)
}
finally { Remove-Item -LiteralPath $flagFile -Force }
$flagSaved = @(($flagLine | ConvertFrom-Json).nics)
$flagSample = ConvertFrom-LongRunSample -Json $flagLine
# 保存済み JSONL に Boolean 以外が直接入っている場合（採取側の正規化を経ない）。
$flagDirect = ConvertFrom-LongRunSample -Json (
    '{"timestampUtc":"2027-01-02T00:00:00.000Z","ipcOk":true,"status":' + $flagStatusJson +
    ',"statistics":' + $flagStatisticsJson + ',"nics":' + $flagNicsJson + '}')

Assert-Equal $flagCases.Count $flagSaved.Count '候補フラグ: 保存した NIC 件数'
Assert-Equal $flagCases.Count $flagSample.Nics.Count '候補フラグ: 読み戻した NIC 件数'
Assert-Equal $flagCases.Count $flagDirect.Nics.Count '候補フラグ: 直接解析した NIC 件数'
for ($i = 0; $i -lt $flagCases.Count; $i++) {
    $case = $flagCases[$i]
    Assert-True ($null -ne $flagSaved[$i].PSObject.Properties['isCandidate']) "候補フラグ: $($case.Name) → JSONL に isCandidate が残る"
    Assert-CandidateFlag $case.Expected $flagRecord.nics[$i].isCandidate "候補フラグ: $($case.Name) → 採取"
    Assert-CandidateFlag $case.Expected $flagSaved[$i].isCandidate "候補フラグ: $($case.Name) → JSONL"
    Assert-CandidateFlag $case.Expected $flagSample.Nics[$i].IsCandidate "候補フラグ: $($case.Name) → 読み戻し"
    Assert-CandidateFlag $case.Expected $flagDirect.Nics[$i].IsCandidate "候補フラグ: $($case.Name) → 直接解析"
    Assert-Equal 'Healthy' $flagSample.Nics[$i].HealthState "候補フラグ: $($case.Name) → 健康状態は不変"
}
Assert-Equal 1 @($flagSample.Nics | Where-Object { $false -eq $_.IsCandidate }).Count '候補フラグ: 確認済みの除外は false の 1 件だけ'
Assert-Equal 1 @($flagSample.Nics | Where-Object IsCandidate).Count '候補フラグ: 確認済みの候補は true の 1 件だけ'

# ---------------------------------------------------------------------------
# Measure-ServiceLogEvidence
# ---------------------------------------------------------------------------

$evidence = Measure-ServiceLogEvidence -Lines @(
    '12:00:00.000 info: MultiLAN.Service.MultiLANServiceHost[0] MultiLAN service host started (version 1.0.0.0, pipe ''MultiLAN.Ipc.v1'', 2 candidate NIC(s), engine active)',
    '12:00:01.000 info: MultiLAN.Service.Engine.EngineSession[0] Engine session created with 2 NIC binding(s)',
    '12:00:31.000 info: MultiLAN.Service.MultiLANServiceHost[0] NIC inventory changed (periodic): 2 candidate(s), engine rebuilt',
    '12:00:31.100 info: MultiLAN.Service.Engine.EngineSession[0] Engine session disposed',
    '12:00:31.200 info: MultiLAN.Service.Engine.EngineSession[0] Engine session created with 2 NIC binding(s)'
)
Assert-Equal 5 $evidence.TotalLines 'ログ: TotalLines'
Assert-Equal 1 ([int]$evidence.Counts.HostStarted) 'ログ: host started 1 件'
Assert-Equal 2 ([int]$evidence.Counts.EngineCreated) 'ログ: engine created 2 件'
Assert-Equal 1 ([int]$evidence.Counts.InventoryChanged) 'ログ: inventory changed 1 件'
Assert-Equal 1 ([int]$evidence.Counts.EngineDisposed) 'ログ: engine disposed 1 件'
Assert-Equal 0 ([int]$evidence.Counts.DetectionFailed) 'ログ: detection failed 0 件'
Assert-Equal 0 ([int]$evidence.Counts.IpcFatalError) 'ログ: ipc fatal 0 件'
Assert-True ($evidence.FirstMatch.HostStarted -like '*host started*') 'ログ: FirstMatch 取得'

$evidence = Measure-ServiceLogEvidence -Lines @('NIC detection failed (periodic); keeping the previous inventory')
Assert-Equal 1 ([int]$evidence.Counts.DetectionFailed) 'ログ: 検出失敗パターン'

$evidence = Measure-ServiceLogEvidence -Lines @()
Assert-Equal 0 $evidence.TotalLines 'ログ: 空列でも安全'
Assert-Equal 0 ([int]$evidence.Counts.HostStarted) 'ログ: 空列ではカウント 0'

# ---------------------------------------------------------------------------
# 保存済み JSONL からの NIC 候補除外の確認（VELO-320。事例は専用テストにある）
# ---------------------------------------------------------------------------

Write-Host '--- Test-ConfirmNicExclusion.ps1'
& (Join-Path $PSScriptRoot 'Test-ConfirmNicExclusion.ps1')
Assert-Equal 0 $LASTEXITCODE 'NIC 候補除外の確認: 専用テストが合格'

# ---------------------------------------------------------------------------
# 保存済み証跡からの NIC 再参加の照合（VELO-322。事例は専用テストにある）
# ---------------------------------------------------------------------------

Write-Host '--- Test-ConfirmNicRejoin.ps1'
& (Join-Path $PSScriptRoot 'Test-ConfirmNicRejoin.ps1')
Assert-Equal 0 $LASTEXITCODE 'NIC 再参加の照合: 専用テストが合格'

# ---------------------------------------------------------------------------
# 保存済みサービスログからの電源通知後の NIC 再検出の集計（VELO-326。事例は専用テストにある）
# ---------------------------------------------------------------------------

Write-Host '--- Test-SummarizePowerRedetection.ps1'
& (Join-Path $PSScriptRoot 'Test-SummarizePowerRedetection.ps1')
Assert-Equal 0 $LASTEXITCODE '電源通知後の NIC 再検出の集計: 専用テストが合格'

# ---------------------------------------------------------------------------
# 保存済み JSONL からの NIC 健康状態の遷移と欠測の集計（VELO-328。事例は専用テストにある）
# ---------------------------------------------------------------------------

Write-Host '--- Test-SummarizeNicHealth.ps1'
& (Join-Path $PSScriptRoot 'Test-SummarizeNicHealth.ps1')
Assert-Equal 0 $LASTEXITCODE 'NIC 健康状態の集計: 専用テストが合格'

# ---------------------------------------------------------------------------
# B1 の保存済み JSONL と summary の照合（VELO-329。事例は専用テストにある）
# ---------------------------------------------------------------------------

Write-Host '--- Test-ConfirmLongRunSummary.ps1'
& (Join-Path $PSScriptRoot 'Test-ConfirmLongRunSummary.ps1')
Assert-Equal 0 $LASTEXITCODE 'B1 の summary の照合: 専用テストが合格'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) {
    Write-Host 'FAIL あり — ロジックの修正が必要です（合成データによる検証であり実機検証ではない）。' -ForegroundColor Red
    exit 1
}
Write-Host '全項目合格（合成データによるロジック検証 — 実機での長時間運転は docs/BUILD_GUIDE.md セクション 11 の実機ゲートが正本）。' -ForegroundColor Green
exit 0
