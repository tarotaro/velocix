<#
.SYNOPSIS
    VELOCIX — Phase 7 長時間観測 解析ヘルパー（純粋関数のみ・VELO-16）

.DESCRIPTION
    observe-longrun.ps1 が生成したサンプル（JSONL 1 行 = 1 サンプル）を
    解析するための OS 中立の純粋関数集。ファイル I/O・ネットワーク・
    Windows 固有情報を一切行わないため、どの OS でも
    scripts/tests/Test-VelocixLongRun.ps1 によるロジック検証（合成データ）が可能。

    サンプルスキーマ（observe-longrun.ps1 が書き出す JSONL 行と一致させること）:
      seq / timestampUtc / ipcOk / ipcError / processAlive /
      status{state,version,uptimeSeconds,candidateNicCount,accelerationActive,detail} /
      statistics{totalBytesSent,totalBytesReceived,totalConnections,established,
                 closed,failed,cancelled,pending,strategy} /
      nics[]{name,isCandidate,healthState,healthReason} /   （isCandidate: null = 不明）
      process{pid,workingSetMB}
    フィールドは IPC（IpcProtocol / IpcJson = camelCase・文字列 enum）の
    レスポンス形状をそのまま写像する。

    含まれる関数:
      - ConvertFrom-LongRunSample       : JSONL 1 行の検証・正規化（異常系は例外）
      - Get-LongRunEvents               : 隣接サンプルからイベント抽出（状態遷移/
                                          uptime・統計リセット/IPC gap/健康状態/
                                          プロセス生死/時刻逆行）
      - Get-LongRunSummary              : 観測要約（可用性・継続性・メモリ傾向・
                                          イベント種別カウント）
      - Get-LongRunThroughputIntervals  : インターバルスループット（無効行は
                                          Valid=false で残し監査可能にする）
      - Get-LongRunIntervalStats        : 有効インターバルの平均・中央値・最大
      - Get-LongRunVerdict              : 判定（PASS/FAIL）+ チェック一覧 + 注記
      - Measure-ServiceLogEvidence      : サービスコンソールログの既知パターン集計

    二重計上防止の設計原則（docs/BUILD_GUIDE.md セクション 11.5 と対応）:
      - イベントとデルタは「隣接サンプルペア」からのみ算出する
        （各遷移はちょうど 1 回だけ記録される）。
      - 統計リセット / IPC gap を挟むインターバルはスループット統計から
        除外する（行自体は Valid=false / Note 付きで残し、静かに消さない）。
      - 要約はインターバル速率の「合計」を出さない（平均・中央値・最大のみ。
        総バイト数は stats の最初〜最後のデルタであり、連続のときのみ）。
      - uptime / 統計のリセットは「負のデルタ」ではなくイベントとして記録する。

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-17 (VELO-16)
    更新: VELO-97 — Get-LongRunVerdict の偽 PASS 防止:
      - ExpectRestart 指定時に再起動観測 0 件を FAIL 化（B3 の偽 PASS 防止）
      - IPC 成功 0 件のときに証拠依存チェック（Error 状態 / 再起動 / 時刻単調）を
        Pass=false に（未観測を充足と扱わない）
      - MinObservedDurationSec 追加（観測時間不足を FAIL 化）
      更新: VELO-97 レビュー修正（Claude-mac 独立レビュー）:
      - EarlyServiceExit 追加（managed でサービスが観測完走前に終了したら
        必ず FAIL — 打ち切り観測の PASS 化を塞ぐ）
      - MinObservedDurationSec の呼び出し側下限式に「要求時間 / 2」の
        下限追加（要求時間 120 秒以下でも下限が効く — 同期側は
        VelocixArtifactCheck.ps1 / observe-longrun.ps1）
      正本: docs/BUILD_GUIDE.md セクション 11.5 / docs/ACCEPTANCE_RUNBOOK.md §6。
    エンコーディング: UTF-8 (BOM 付き) / LF — VELO-123: 日本語 Windows PowerShell 5.1 は BOM なしファイルを ANSI (CP932) として解析し構文エラーになるため BOM 必須（scripts/tests/Test-LongRunPs51Compat.ps1 で検査）。
    このファイルは「ドットソースして関数定義のみを使う」ことを前提としており、
    単独実行しても何も実行しない。
#>

# ---------------------------------------------------------------------------
# 内部ヘルパー（先頭が Get-LongRun / ConvertFrom-LongRun のみ公開想定）
# ---------------------------------------------------------------------------

function Format-LongRunUtc {
    param([DateTime]$Value)
    return $Value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
}

function Get-LongRunMean {
    param([double[]]$Values)
    $v = @($Values)
    if ($v.Count -eq 0) { return $null }
    return [math]::Round(($v | Measure-Object -Average).Average, 3)
}

function Get-LongRunMedian {
    param([double[]]$Values)
    $v = @($Values | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    if ($v.Count % 2 -eq 1) { return [math]::Round($v[[int](($v.Count - 1) / 2)], 3) }
    return [math]::Round(($v[$v.Count / 2 - 1] + $v[$v.Count / 2]) / 2, 3)
}

# 可用性の下限判定（VELO-142）。丸めた AvailabilityPercent ではなく件数で比べる。
# 件数が欠ける・サンプル 0 件・成功数が全数を超える要約は充足と扱わない。
function Test-LongRunAvailability {
    param($OkCount, $SampleCount, [double]$MinPercent)
    if ($null -eq $OkCount -or $null -eq $SampleCount) { return $false }
    if ([long]$SampleCount -le 0 -or [long]$OkCount -gt [long]$SampleCount) { return $false }
    return (100 * [decimal]$OkCount -ge [decimal]$MinPercent * [decimal]$SampleCount)
}

# 要約の観測時間を丸めずに 100 ns 単位で返す（VELO-142）。
# ObservedDurationTicks がない既存 JSON は先頭・末尾時刻（ミリ秒精度）の差を使う。
# どちらもなければ $null（丸めた ObservedDurationSec では代用しない）。
function Get-LongRunObservedTicks {
    param($Summary)
    if ($Summary.ObservedDurationTicks -is [ValueType]) { return [long]$Summary.ObservedDurationTicks }
    $utc = @()
    foreach ($value in @($Summary.FirstObservedUtc, $Summary.LastObservedUtc)) {
        # ConvertFrom-Json は pwsh 7 では DateTime、5.1 では文字列を返す。
        if ($value -is [DateTime]) { $utc += $value.ToUniversalTime(); continue }
        $dto = [DateTimeOffset]::MinValue
        if (-not [DateTimeOffset]::TryParse([string]$value, [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::RoundtripKind, [ref]$dto)) { return $null }
        $utc += $dto.UtcDateTime
    }
    return ($utc[1] - $utc[0]).Ticks
}

# 要求した観測時間に対する下限（秒）。max(要求 / 2, 要求 - max(2 x 間隔, 120))（VELO-97）。
function Get-LongRunMinObservedSec {
    param([double]$DurationSec, [double]$SampleIntervalSec)
    return [Math]::Max($DurationSec / 2, $DurationSec - [Math]::Max(2 * $SampleIntervalSec, 120))
}

# 観測時間の下限判定（VELO-142）。Ticks が $null（証拠なし）なら充足と扱わない。
function Test-LongRunObservedDuration {
    param($Ticks, [double]$MinSec)
    if ($null -eq $Ticks) { return $false }
    return ([decimal]$Ticks -ge [decimal]$MinSec * [TimeSpan]::TicksPerSecond)
}

function New-LongRunEvent {
    # 全イベント共通の形状（Export-Csv の列安定のため全プロパティを必ず持つ）
    param(
        [int]$Index,
        [DateTime]$TimestampUtc,
        [string]$Type,
        [string]$Severity,
        [string]$Detail,
        [string]$From = '',
        [string]$To = '',
        [string]$Nic = '',
        $DurationSec = $null,
        [int]$Count = 1,
        $Explained = $null
    )
    return [PSCustomObject]@{
        Index       = $Index
        TimestampUtc = (Format-LongRunUtc $TimestampUtc)
        Type        = $Type
        Severity    = $Severity
        Detail      = $Detail
        From        = $From
        To          = $To
        Nic         = $Nic
        DurationSec = $DurationSec
        Count       = $Count
        Explained   = $Explained
    }
}

# NIC エントリの候補フラグを返す（VELO-319）。採取と JSONL 解析の両方で使う。
# JSON の Boolean だけを $true / $false として返し、欠落・null・文字列・数値などは
# $null（不明）にする。$null は真偽値の文脈で偽になるため、除外の確認には
# 「-not IsCandidate」ではなく「$false -eq IsCandidate」を使うこと。
# 制限: VELO-319 より前に採取した JSONL では欠測も false と保存されている。元の値は
# 復元できないため、その false だけでは除外の証拠にならない。
function Get-LongRunCandidateFlag {
    param($Nic)
    $property = $Nic.PSObject.Properties['isCandidate']
    if ($null -ne $property -and $property.Value -is [bool]) { return $property.Value }
    return $null
}

# ---------------------------------------------------------------------------
# ConvertFrom-LongRunSample: JSONL 1 行の検証・正規化
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    observe-longrun.ps1 の JSONL 1 行を検証し、正規化サンプルへ変換する。
.DESCRIPTION
    必須: timestampUtc（解析可能な ISO 8601）。ipcOk=true のときは
    status.state / status.uptimeSeconds / statistics.totalBytesSent も必須
    （部分データで判定しない — VelocixAcceptance のパース関数と同じ方針）。
    ipcOk=false の行は status/statistics を持たなくてよい（IPC 到達失敗の記録）。
    異常系（空・不正 JSON・必須フィールド欠如・時刻解析失敗）は例外。
.OUTPUTS
    正規化サンプル（フラットな PSCustomObject）:
      Seq / TimestampUtc (DateTime, UTC) / IpcOk / IpcError / ProcessAlive /
      State / Version / UptimeSeconds / CandidateNicCount / AccelerationActive /
      Detail / TotalBytesSent / TotalBytesReceived / TotalConnections /
      Established / Closed / Failed / Cancelled / Pending / Strategy /
      Nics[] (Name, IsCandidate, HealthState, HealthReason) /   （IsCandidate: $null = 不明）
      WorkingSetMB / Pid
#>
function ConvertFrom-LongRunSample {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Json
    )

    if ([string]::IsNullOrWhiteSpace($Json)) {
        throw '長時間観測サンプルの JSON が空です。'
    }

    $obj = $null
    try { $obj = $Json | ConvertFrom-Json -ErrorAction Stop }
    catch { throw "サンプル JSON のパースに失敗: $($_.Exception.Message)" }

    if (-not $obj.PSObject.Properties['timestampUtc']) {
        throw "サンプルに必須プロパティ 'timestampUtc' がありません。"
    }
    # タイムスタンプ解析。PowerShell の ConvertFrom-Json は ISO 8601 文字列を
    # DateTime に自動変換する（'Z' 付き → Kind=Utc・値は UTC / オフセット付き →
    # Kind=Local・値は正しく変換されたローカル時刻 / ゾーンなし → Unspecified）。
    # 元のオフセットは失われるため Kind から復元する。文字列のまま残る環境
    # （変換を行わないパーサー）に備えて TryParse フォールバックも持つ。
    $tsRaw = $obj.timestampUtc
    $dto = [DateTimeOffset]::MinValue
    if ($null -eq $tsRaw) {
        throw "サンプルの 'timestampUtc' が null です。"
    }
    if ($tsRaw -is [DateTime]) {
        $offset = if ($tsRaw.Kind -eq [DateTimeKind]::Utc) { [TimeSpan]::Zero }
                  else { [System.TimeZoneInfo]::Local.GetUtcOffset($tsRaw) }
        $dto = New-Object DateTimeOffset ($tsRaw, $offset)
    }
    elseif ($tsRaw -is [string]) {
        if (-not [DateTimeOffset]::TryParse($tsRaw, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$dto)) {
            throw "サンプルの 'timestampUtc' を解析できません: '$tsRaw'"
        }
    }
    else {
        throw "サンプルの 'timestampUtc' が時刻ではありません: $($tsRaw.GetType().Name)"
    }

    $ipcOk = $false
    if ($obj.PSObject.Properties['ipcOk']) { $ipcOk = [bool]$obj.ipcOk }

    $ipcError = $null
    if ($obj.PSObject.Properties['ipcError'] -and $obj.ipcError) { $ipcError = [string]$obj.ipcError }

    $seq = 0
    if ($obj.PSObject.Properties['seq']) { $seq = [int]$obj.seq }

    $processAlive = $null
    if ($obj.PSObject.Properties['processAlive'] -and $null -ne $obj.processAlive) {
        $processAlive = [bool]$obj.processAlive
    }

    # IPC 失敗行は status/statistics を持たない（正常な形状）。
    $state = $null; $version = $null; $uptime = $null; $candidateCount = $null
    $accel = $null; $detail = $null
    $bytesSent = $null; $bytesRecv = $null; $totalConn = $null
    $established = $null; $closed = $null; $failed = $null
    $cancelled = $null; $pending = $null; $strategy = $null

    if ($ipcOk) {
        if (-not $obj.PSObject.Properties['status'] -or $null -eq $obj.status) {
            throw 'ipcOk=true のサンプルに status がありません。'
        }
        foreach ($required in @('state', 'uptimeSeconds')) {
            if (-not $obj.status.PSObject.Properties[$required]) {
                throw "status に必須プロパティ '$required' がありません。"
            }
        }
        if (-not $obj.PSObject.Properties['statistics'] -or $null -eq $obj.statistics) {
            throw 'ipcOk=true のサンプルに statistics がありません。'
        }
        if (-not $obj.statistics.PSObject.Properties['totalBytesSent']) {
            throw "statistics に必須プロパティ 'totalBytesSent' がありません。"
        }

        $state = [string]$obj.status.state
        if ($obj.status.PSObject.Properties['version']) { $version = [string]$obj.status.version }
        $uptime = [long]$obj.status.uptimeSeconds
        if ($obj.status.PSObject.Properties['candidateNicCount']) { $candidateCount = [int]$obj.status.candidateNicCount }
        if ($obj.status.PSObject.Properties['accelerationActive']) { $accel = [bool]$obj.status.accelerationActive }
        if ($obj.status.PSObject.Properties['detail']) { $detail = [string]$obj.status.detail }

        $bytesSent = [long]$obj.statistics.totalBytesSent
        if ($obj.statistics.PSObject.Properties['totalBytesReceived']) { $bytesRecv = [long]$obj.statistics.totalBytesReceived }
        if ($obj.statistics.PSObject.Properties['totalConnections']) { $totalConn = [int]$obj.statistics.totalConnections }
        if ($obj.statistics.PSObject.Properties['established']) { $established = [int]$obj.statistics.established }
        if ($obj.statistics.PSObject.Properties['closed']) { $closed = [int]$obj.statistics.closed }
        if ($obj.statistics.PSObject.Properties['failed']) { $failed = [int]$obj.statistics.failed }
        if ($obj.statistics.PSObject.Properties['cancelled']) { $cancelled = [int]$obj.statistics.cancelled }
        if ($obj.statistics.PSObject.Properties['pending']) { $pending = [int]$obj.statistics.pending }
        if ($obj.statistics.PSObject.Properties['strategy']) { $strategy = [string]$obj.statistics.strategy }
    }

    # nics（任意。ipcOk=false の行は null になり得る）
    $nics = @()
    if ($ipcOk -and $obj.PSObject.Properties['nics'] -and $obj.nics) {
        foreach ($n in @($obj.nics)) {
            if (-not $n.PSObject.Properties['name']) {
                throw 'nics エントリに必須プロパティ name がありません。'
            }
            $nics += [PSCustomObject]@{
                Name         = [string]$n.name
                IsCandidate  = Get-LongRunCandidateFlag $n
                HealthState  = if ($n.PSObject.Properties['healthState'] -and $n.healthState) { [string]$n.healthState } else { $null }
                HealthReason = if ($n.PSObject.Properties['healthReason'] -and $n.healthReason) { [string]$n.healthReason } else { '' }
            }
        }
    }

    # 注: $pid は PowerShell の組み込み読み取り専用変数のため procPid とする。
    $workingSetMB = $null; $procPid = $null
    if ($obj.PSObject.Properties['process'] -and $obj.process) {
        if ($obj.process.PSObject.Properties['workingSetMB'] -and $null -ne $obj.process.workingSetMB) {
            $workingSetMB = [double]$obj.process.workingSetMB
        }
        if ($obj.process.PSObject.Properties['pid'] -and $null -ne $obj.process.pid) {
            $procPid = [int]$obj.process.pid
        }
    }

    return [PSCustomObject]@{
        Seq                = $seq
        TimestampUtc       = $dto.UtcDateTime
        IpcOk              = $ipcOk
        IpcError           = $ipcError
        ProcessAlive       = $processAlive
        State              = $state
        Version            = $version
        UptimeSeconds      = $uptime
        CandidateNicCount  = $candidateCount
        AccelerationActive = $accel
        Detail             = $detail
        TotalBytesSent     = $bytesSent
        TotalBytesReceived = $bytesRecv
        TotalConnections   = $totalConn
        Established        = $established
        Closed             = $closed
        Failed             = $failed
        Cancelled          = $cancelled
        Pending            = $pending
        Strategy           = $strategy
        Nics               = $nics
        WorkingSetMB       = $workingSetMB
        Pid                = $procPid
    }
}

# ---------------------------------------------------------------------------
# Get-LongRunEvents: 隣接サンプルペアからのイベント抽出
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    正規化サンプル列から観測イベントを抽出する。
.DESCRIPTION
    比較は「隣接サンプルペア」からのみ行う（二重計上防止: 各遷移はちょうど
    1 回記録される）。IPC 失敗サンプルは状態比較の対象外（gap として記録）し、
    比較はその前後の正常サンプル間で行う。

    イベント種別:
      service-state-change — status.state の変化（Error は Severity=Error、
                              Stopping/Stopped は ExpectRestart なら Info、
                              さもなくば Warning、それ以外 Info）
      uptime-reset         — uptimeSeconds の減少（サービスプロセス再起動の
                              兆候。ExpectRestart なら Info・さもなくば Warning）
      stats-reset          — totalBytesSent の減少。VELO-60 以降（ADR 0015）は
                              エンジン再構築またぎに統計が累積保持されるため、
                              再起動を伴うリセットが主経路（再構築単独の減少は
                              回帰の疑い）。同一ペアで uptime-reset を伴えば
                              Explained=$true
      ipc-gap              — 連続する IPC 失敗（1 イベントに集約: Count +
                              DurationSec）
      process-gone /       — processAlive の反転（Info/Warning）
      process-back
      health-change        — NIC ごとの HealthState 変化（From/To/Nic/理由）
      nic-added /          — 候補インベントリの増減（先頭サンプルの
      nic-removed           cold start では emit しない）
      timestamp-regression — タイムスタンプの逆行（Observability 側の異常、
                              Severity=Error）
.PARAMETER Samples
    ConvertFrom-LongRunSample の戻り値（時系列順）。
.PARAMETER ExpectRestart
    再起動シナリオ検証中（observe-longrun -ExpectRestart 相当）:
    uptime-reset / Stopping・Stopped 状態を予期イベント（Info）として扱う。
    判定（Get-LongRunVerdict）もこの値を参照する。
#>
function Get-LongRunEvents {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][AllowNull()][object[]]$Samples,
        [switch]$ExpectRestart
    )

    $events = @()
    $all = @($Samples)

    $prevRaw = $null        # 直近のサンプル（時刻逆行チェック用・IPC 成否不問）
    $prevOk = $null         # 直近の IPC 成功サンプル（状態比較用）
    $prevNicNames = $null   # 直近の IPC 成功サンプルの NIC 名集合
    $health = @{}           # nic 名 → @{ State; Reason }
    $lastAlive = $null
    $gapStart = $null; $gapCount = 0; $gapEndTs = $null; $gapStartIdx = 0; $gapEndIdx = 0

    for ($i = 0; $i -lt $all.Count; $i++) {
        $s = $all[$i]

        # タイムスタンプ逆行（Observability 側の異常）
        if ($null -ne $prevRaw -and $s.TimestampUtc -lt $prevRaw.TimestampUtc) {
            $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                -Type 'timestamp-regression' -Severity 'Error' `
                -Detail ("サンプル時刻が逆行: {0} < {1}" -f `
                    (Format-LongRunUtc $s.TimestampUtc), (Format-LongRunUtc $prevRaw.TimestampUtc))
        }
        $prevRaw = $s

        # プロセス生死反転
        if ($null -ne $s.ProcessAlive) {
            if ($null -ne $lastAlive -and [bool]$s.ProcessAlive -ne [bool]$lastAlive) {
                if (-not $s.ProcessAlive) {
                    $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                        -Type 'process-gone' -Severity 'Warning' `
                        -Detail "サービスプロセス (pid $($s.Pid)) が消失"
                }
                else {
                    $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                        -Type 'process-back' -Severity 'Info' `
                        -Detail "サービスプロセス (pid $($s.Pid)) が観測可能に戻った"
                }
            }
            $lastAlive = [bool]$s.ProcessAlive
        }

        if (-not $s.IpcOk) {
            if ($null -eq $gapStart) {
                $gapStart = $s.TimestampUtc; $gapStartIdx = $i; $gapCount = 0
            }
            $gapCount++
            $gapEndTs = $s.TimestampUtc; $gapEndIdx = $i
            continue
        }

        # IPC 成功: 進行中の gap を 1 イベントとして確定。
        # DurationSec = 初回失敗 → 復旧確認（単発失敗では 0 — 失敗数は Count）。
        if ($null -ne $gapStart) {
            $events += New-LongRunEvent -Index $gapEndIdx -TimestampUtc $gapStart `
                -Type 'ipc-gap' -Severity 'Warning' `
                -Detail ("IPC 到達失敗 {0} サンプル（初回 {1} 〜 復旧確認 {2}）" -f $gapCount, `
                    (Format-LongRunUtc $gapStart), (Format-LongRunUtc $s.TimestampUtc)) `
                -DurationSec ([math]::Round(($s.TimestampUtc - $gapStart).TotalSeconds, 1)) `
                -Count $gapCount
            $gapStart = $null
        }

        # 今サンプルの NIC 名集合（比較と記録の両方で使う）
        $curNames = @{}
        foreach ($n in @($s.Nics)) { $curNames[$n.Name] = $true }

        if ($null -ne $prevOk) {
            # サービス状態遷移
            if ($s.State -ne $prevOk.State) {
                $sev = 'Info'
                if ($s.State -eq 'Error') { $sev = 'Error' }
                elseif ($s.State -in @('Stopping', 'Stopped')) {
                    if (-not $ExpectRestart) { $sev = 'Warning' }
                }
                $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                    -Type 'service-state-change' -Severity $sev `
                    -Detail ("サービス状態: {0} → {1}" -f $prevOk.State, $s.State) `
                    -From ([string]$prevOk.State) -To ([string]$s.State)
            }

            # uptime リセット（プロセス再起動の兆候）
            $uptimeReset = ($s.UptimeSeconds -lt $prevOk.UptimeSeconds)
            if ($uptimeReset) {
                $sev = if ($ExpectRestart) { 'Info' } else { 'Warning' }
                $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                    -Type 'uptime-reset' -Severity $sev `
                    -Detail ("uptime が減少: {0}s → {1}s（サービス再起動の兆候）" -f `
                        $prevOk.UptimeSeconds, $s.UptimeSeconds) `
                    -From ([string]$prevOk.UptimeSeconds) -To ([string]$s.UptimeSeconds)
            }

            # 統計リセット（エンジン再構築 / 再起動。負のデルタにせずイベント化）
            if ($s.TotalBytesSent -lt $prevOk.TotalBytesSent) {
                $explained = [bool]$uptimeReset
                $sev = if ($explained) { 'Info' } else { 'Warning' }
                $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                    -Type 'stats-reset' -Severity $sev `
                    -Detail ("総送信バイトが減少: {0} → {1}（{2}）" -f `
                        $prevOk.TotalBytesSent, $s.TotalBytesSent, `
                        $(if ($explained) { 'サービス再起動を伴う — 説明可能' } else { '再起動を伴わない — NIC インベントリ変化によるエンジン再構築（既知の挙動）か確認のこと' })) `
                    -From ([string]$prevOk.TotalBytesSent) -To ([string]$s.TotalBytesSent) `
                    -Explained $explained
            }

            # NIC 健康状態の変化（前サンプルの $health と比較）
            foreach ($n in @($s.Nics)) {
                if ($health.ContainsKey($n.Name)) {
                    $old = $health[$n.Name]
                    if ($old.State -and $n.HealthState -and $old.State -ne $n.HealthState) {
                        $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                            -Type 'health-change' -Severity 'Info' `
                            -Detail ("NIC 健康状態: {0} → {1}（理由: {2}）" -f $old.State, $n.HealthState, `
                                $(if ($n.HealthReason) { $n.HealthReason } else { 'なし' })) `
                            -From ([string]$old.State) -To ([string]$n.HealthState) -Nic $n.Name
                    }
                }
            }

            # 候補インベントリの増減
            if ($null -ne $prevNicNames) {
                foreach ($name in @($curNames.Keys)) {
                    if (-not $prevNicNames.ContainsKey($name)) {
                        $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                            -Type 'nic-added' -Severity 'Info' `
                            -Detail "NIC がインベントリに追加された: $name" -To $name -Nic $name
                    }
                }
                foreach ($name in @($prevNicNames.Keys)) {
                    if (-not $curNames.ContainsKey($name)) {
                        $events += New-LongRunEvent -Index $i -TimestampUtc $s.TimestampUtc `
                            -Type 'nic-removed' -Severity 'Info' `
                            -Detail "NIC がインベントリから削除された: $name" -From $name -Nic $name
                        [void]$health.Remove($name)
                    }
                }
            }
        }

        # NIC 健康状態の追跡を更新する（全 IPC 成功サンプルで行う。比較は
        # 2 件目以降のみ — 先頭サンプルは cold start の基準であり、そこに
        # 存在した NIC を nic-added として emit しない）。削除された NIC は
        # 上の nic-removed で既に $health から除去済み。
        foreach ($n in @($s.Nics)) {
            $health[$n.Name] = @{ State = $n.HealthState; Reason = $n.HealthReason }
        }
        $prevNicNames = $curNames

        $prevOk = $s
    }

    # 実行終了時点で進行中の gap も記録（静かに消さない）。
    # 未復旧 gap の DurationSec = 初回失敗 → 最後の失敗サンプル（復旧未確認）。
    if ($null -ne $gapStart) {
        $events += New-LongRunEvent -Index $gapEndIdx -TimestampUtc $gapStart `
            -Type 'ipc-gap' -Severity 'Warning' `
            -Detail ("IPC 到達失敗 {0} サンプル（{1} 〜 観測終了）" -f $gapCount, (Format-LongRunUtc $gapStart)) `
            -DurationSec ([math]::Round(($gapEndTs - $gapStart).TotalSeconds, 1)) `
            -Count $gapCount
    }

    return $events
}

# ---------------------------------------------------------------------------
# Get-LongRunSummary: 観測要約
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    サンプル列 + イベント列から観測要約を組み立てる。
.DESCRIPTION
    すべての値は時点サンプルからの導出値であり、速率の合計は出さない
    （二重計上防止 — docs/BUILD_GUIDE.md セクション 11.5）。
    AvailabilityPercent / ObservedDurationSec は表示用の丸め値で、下限判定には
    使わない（VELO-142 — 判定は件数と ObservedDurationTicks で行う）。
    TotalBytesSentDelta は stats-reset が 0 件のときのみ算出
    （最初〜最後の IPC 成功サンプルのデルタ）。リセットがある場合は $null。
    サンプル 0 件のときはすべて ゼロ / $null（安全）。
#>
function Get-LongRunSummary {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][AllowNull()][object[]]$Samples,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][AllowNull()][object[]]$Events
    )

    $all = @($Samples)
    $ok = @($all | Where-Object { $_.IpcOk })
    $events = @($Events)

    $sampleCount = $all.Count
    $okCount = $ok.Count
    $failCount = $sampleCount - $okCount
    $availability = if ($sampleCount -gt 0) { [math]::Round(100.0 * $okCount / $sampleCount, 2) } else { 0 }

    $firstTs = if ($sampleCount -gt 0) { $all[0].TimestampUtc } else { $null }
    $lastTs = if ($sampleCount -gt 0) { $all[$sampleCount - 1].TimestampUtc } else { $null }
    $durationSec = if ($firstTs -and $lastTs) { [math]::Round(($lastTs - $firstTs).TotalSeconds, 1) } else { 0 }

    $durationTicks = if ($firstTs -and $lastTs) { ($lastTs - $firstTs).Ticks } else { $null }

    $statesObserved = @()
    foreach ($s in $ok) {
        if ($s.State -and ($statesObserved -notcontains $s.State)) { $statesObserved += $s.State }
    }
    $finalState = if ($okCount -gt 0) { [string]$ok[$okCount - 1].State } else { $null }

    $uptimeFirst = if ($okCount -gt 0) { $ok[0].UptimeSeconds } else { $null }
    $uptimeLast = if ($okCount -gt 0) { $ok[$okCount - 1].UptimeSeconds } else { $null }

    # メモリ傾向（WorkingSetMB を持つサンプルのみ。先頭〜末尾の成長率）
    $mem = @($all | Where-Object { $null -ne $_.WorkingSetMB })
    $memFirst = if ($mem.Count -gt 0) { [double]$mem[0].WorkingSetMB } else { $null }
    $memLast = if ($mem.Count -gt 0) { [double]$mem[$mem.Count - 1].WorkingSetMB } else { $null }
    $memMin = if ($mem.Count -gt 0) { [math]::Round(($mem | ForEach-Object { [double]$_.WorkingSetMB } | Measure-Object -Minimum).Minimum, 1) } else { $null }
    $memMax = if ($mem.Count -gt 0) { [math]::Round(($mem | ForEach-Object { [double]$_.WorkingSetMB } | Measure-Object -Maximum).Maximum, 1) } else { $null }
    $memAvg = if ($mem.Count -gt 0) { [math]::Round(($mem | ForEach-Object { [double]$_.WorkingSetMB } | Measure-Object -Average).Average, 1) } else { $null }
    $memGrowthPerHour = $null
    if ($mem.Count -ge 2 -and $durationSec -gt 0) {
        $memGrowthPerHour = [math]::Round(($memLast - $memFirst) / ($durationSec / 3600.0), 1)
    }

    $gaps = @($events | Where-Object { $_.Type -eq 'ipc-gap' })
    $longestGap = if ($gaps.Count -gt 0) {
        [math]::Round((($gaps | ForEach-Object { [double]$_.DurationSec } | Measure-Object -Maximum).Maximum), 1)
    }
    else { $null }

    $errorStateObserved = $false
    foreach ($s in $ok) { if ($s.State -eq 'Error') { $errorStateObserved = $true } }
    foreach ($e in $events) {
        if ($e.Type -eq 'service-state-change' -and $e.To -eq 'Error') { $errorStateObserved = $true }
    }

    # 最終の健康状態（最後の IPC 成功サンプルから。追跡 NIC のみ）
    $finalHealth = @()
    if ($okCount -gt 0) {
        foreach ($n in @($ok[$okCount - 1].Nics)) {
            if ($n.HealthState) {
                $finalHealth += [PSCustomObject]@{
                    Nic          = $n.Name
                    HealthState  = $n.HealthState
                    HealthReason = $n.HealthReason
                }
            }
        }
        $finalHealth = @($finalHealth | Sort-Object -Property Nic)
    }

    # 統計の連続性（リセットがないときのみ総デルタを出す）
    $statsResets = @($events | Where-Object { $_.Type -eq 'stats-reset' })
    $bytesFirst = if ($okCount -gt 0) { $ok[0].TotalBytesSent } else { $null }
    $bytesLast = if ($okCount -gt 0) { $ok[$okCount - 1].TotalBytesSent } else { $null }
    $bytesDelta = if ($okCount -gt 0 -and $statsResets.Count -eq 0) { $bytesLast - $bytesFirst } else { $null }

    # イベント種別カウント（全既知種別を 0 込みで保持 — 出力形状の安定）
    $knownTypes = @(
        'service-state-change', 'uptime-reset', 'stats-reset', 'ipc-gap',
        'process-gone', 'process-back', 'health-change',
        'nic-added', 'nic-removed', 'timestamp-regression'
    )
    $eventCountsDict = [ordered]@{}
    foreach ($t in $knownTypes) { $eventCountsDict[$t] = 0 }
    foreach ($e in $events) {
        # OrderedDictionary は非ジェネリック IDictionary のため .Contains（キー存在）を使う。
        if ($eventCountsDict.Contains($e.Type)) { $eventCountsDict[$e.Type] = $eventCountsDict[$e.Type] + 1 }
        else { $eventCountsDict[$e.Type] = 1 }
    }
    # OrderedDictionary のままだと PSObject 経由でプロパティ名を列挙できず
    # テストや呼び出し側での参照が不安定になるため、PSCustomObject に
    # 変換して安定した形状にする（JSON 出力も通常のプロパティ列になる）。
    $eventCounts = [PSCustomObject]@{}
    foreach ($k in $eventCountsDict.Keys) {
        $eventCounts | Add-Member -MemberType NoteProperty -Name $k -Value $eventCountsDict[$k]
    }

    return [PSCustomObject]@{
        SampleCount                 = $sampleCount
        OkSampleCount               = $okCount
        FailedSampleCount           = $failCount
        AvailabilityPercent         = $availability
        FirstObservedUtc            = if ($firstTs) { Format-LongRunUtc $firstTs } else { $null }
        LastObservedUtc             = if ($lastTs) { Format-LongRunUtc $lastTs } else { $null }
        ObservedDurationSec         = $durationSec
        ObservedDurationTicks       = $durationTicks
        StatesObserved              = ($statesObserved -join ',')
        FinalState                  = $finalState
        UptimeFirstSeconds          = $uptimeFirst
        UptimeLastSeconds           = $uptimeLast
        RestartCount                = @($events | Where-Object { $_.Type -eq 'uptime-reset' }).Count
        StatsResetCount             = $statsResets.Count
        StatsResetUnexplainedCount  = @($statsResets | Where-Object { $_.Explained -ne $true }).Count
        IpcGapCount                 = $gaps.Count
        LongestGapSec               = $longestGap
        ErrorStateObserved          = $errorStateObserved
        TimestampRegressionCount    = @($events | Where-Object { $_.Type -eq 'timestamp-regression' }).Count
        HealthTransitionsCount      = @($events | Where-Object { $_.Type -eq 'health-change' }).Count
        FinalHealth                 = $finalHealth
        MemoryWorkingSetFirstMB     = $memFirst
        MemoryWorkingSetLastMB      = $memLast
        MemoryWorkingSetMinMB       = $memMin
        MemoryWorkingSetMaxMB       = $memMax
        MemoryWorkingSetAvgMB       = $memAvg
        MemoryGrowthMBPerHour       = $memGrowthPerHour
        StatsContinuityOk           = ($statsResets.Count -eq 0)
        TotalBytesSentFirst         = $bytesFirst
        TotalBytesSentLast          = $bytesLast
        TotalBytesSentDelta         = $bytesDelta
        EventCounts                 = $eventCounts
    }
}

# ---------------------------------------------------------------------------
# Get-LongRunThroughputIntervals / Get-LongRunIntervalStats
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    隣接する IPC 成功サンプルペアからインターバルスループット行を組み立てる。
.DESCRIPTION
    各ペアにつきちょうど 1 行（二重計上防止: 行数はペア数と一致し、監査可能）。
    統計リセットを挟む行 / IPC gap を挟む行 / 時刻差 <= 0 の行は
    Valid=$false + Note 付きで残る（静かに除外しない）。
    Gbps = BytesDelta x 8 / Seconds / 1e9（アプリレベルの総送信バイトベース）。
#>
function Get-LongRunThroughputIntervals {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][AllowNull()][object[]]$Samples
    )

    $rows = @()
    $prev = $null
    $gapPending = $false

    foreach ($s in @($Samples)) {
        if (-not $s.IpcOk) {
            if ($null -ne $prev) { $gapPending = $true }
            continue
        }
        if ($null -ne $prev) {
            $seconds = ($s.TimestampUtc - $prev.TimestampUtc).TotalSeconds
            $delta = $s.TotalBytesSent - $prev.TotalBytesSent
            $valid = $true
            $note = ''
            if ($delta -lt 0) { $valid = $false; $note = 'stats-reset（統計リセットを挟む — 統計から除外）' }
            elseif ($gapPending) { $valid = $false; $note = 'IPC gap 挟まる（タイミング不正確 — 統計から除外）' }
            elseif ($seconds -le 0) { $valid = $false; $note = '時刻差 <= 0（統計から除外）' }
            $gbps = if ($seconds -gt 0) { [math]::Round($delta * 8 / $seconds / 1e9, 3) } else { 0 }
            $rows += [PSCustomObject]@{
                FromUtc    = (Format-LongRunUtc $prev.TimestampUtc)
                ToUtc      = (Format-LongRunUtc $s.TimestampUtc)
                Seconds    = [math]::Round($seconds, 1)
                BytesDelta = $delta
                Gbps       = $gbps
                Valid      = $valid
                Note       = $note
            }
        }
        $prev = $s
        $gapPending = $false
    }
    return $rows
}

<#
.SYNOPSIS
    有効インターバルのみのスループット要約（平均・中央値・最大）。
.DESCRIPTION
    合計は出さない（二重計上防止）。無効行数は ExcludedCount として監査可能。
#>
function Get-LongRunIntervalStats {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][AllowNull()][object[]]$Intervals
    )

    $all = @($Intervals)
    $valid = @($all | Where-Object { $_.Valid })
    $gbps = @($valid | ForEach-Object { [double]$_.Gbps })

    return [PSCustomObject]@{
        IntervalCount = $all.Count
        ValidCount    = $valid.Count
        ExcludedCount = $all.Count - $valid.Count
        MeanGbps      = (Get-LongRunMean $gbps)
        MedianGbps    = (Get-LongRunMedian $gbps)
        MaxGbps       = if ($gbps.Count -gt 0) { [math]::Round(($gbps | Measure-Object -Maximum).Maximum, 3) } else { $null }
        Note          = '有効インターバルのみ。無効行は intervals CSV の Valid/Note で監査可能。合計は意図的に出さない（二重計上防止）。'
    }
}

# ---------------------------------------------------------------------------
# Get-LongRunVerdict: 判定
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    観測結果の判定（PASS / FAIL）+ チェック一覧 + 注記を組み立てる。
.DESCRIPTION
    FAIL 条件（いずれか）:
      - IPC 成功サンプルが 0 件（観測自体が成立していない — 他の証拠依存
        チェックも「未観測を充足」と扱わない: VELO-97）
      - IPC 可用性 < MinAvailabilityPercent（丸めた表示値ではなく
        OkSampleCount / SampleCount で比較 — VELO-142）
      - サービス Error 状態の観測
      - 予期しないサービス再起動（uptime-reset かつ ExpectRestart 未指定）
      - 再起動シナリオ（ExpectRestart 指定）で再起動の観測 0 件 —
        実施されたことのない再起動を PASS にしない（VELO-97・B3 の偽 PASS 防止）
      - 観測時間が MinObservedDurationSec 未満（指定時 — 大幅不足を
        PASS にしない: VELO-97）
      - サービスが観測中に早期終了（EarlyServiceExit=true — 完走前の
        打ち切り観測を PASS にしない: VELO-97 レビュー修正）
      - タイムスタンプ逆行
      - サンプル JSON パースエラー（harness の出力壊れ）
      - ManagedMode でサービス終了コードが 0 以外（指定された場合のみ）
    注記（FAIL にしないもの）:
      - メモリ増加がしきい値超過（GC 影響を含むヒューリスティック — 調査推奨）
      - 説明のない stats-reset（VELO-60 以降はエンジン再構築で統計はリセットされない
        ため、発生時は回帰の疑い — ログエビデンスと突き合わせて判断する）
      - IPC gap（可用性チェックが評価する。個々の gap は Info/Warning イベント）
    ※ 判定の性格: 短時間観測の PASS は「観測パイプラインとサービスライフサイクルが
      当該時間帯に健全だったこと」を示すものであり、5〜24 時間の長時間安定性の
      証明ではない（実機ゲートは別途 — docs/BUILD_GUIDE.md セクション 11）。
.PARAMETER MinObservedDurationSec
    観測時間（秒）の下限（VELO-97・既定 0 = チェック追加しない）。
    最初〜最後のサンプル間隔がこの値未満なら FAIL。丸めた
    Summary.ObservedDurationSec ではなく ObservedDurationTicks（ない場合は
    FirstObservedUtc / LastObservedUtc）で比較し、どちらもなければ FAIL
    （VELO-142）。observe-longrun.ps1 は
    「max(要求時間 / 2, 要求時間 - max(2 x サンプリング間隔, 120 秒))」
    を渡す（通常実行の観測時間は DurationSec - SampleIntervalSec 程度。
    要求時間 / 2 の下限は VELO-97 レビュー修正 — 旧式は要求時間が 120 秒
    以下だと下限 0 になりチェックが消えていた。式は
    Get-LongRunMinObservedSec にあり、成果物検査なども使う）。
.PARAMETER EarlyServiceExit
    サービスが観測の完走前に終了したフラグ（managed モード・既定 $false =
    チェック追加しない）。true なら必ず FAIL — 打ち切り観測を完全な観測
    として PASS にしない（VELO-97 レビュー修正・Claude-mac 独立レビュー）。
#>
function Get-LongRunVerdict {
   param(
        # 判定に必要な集計値はすべて Summary（Get-LongRunSummary の戻り値）
        # に含まれる — イベント列そのものは参照しない。
        [Parameter(Mandatory = $true)][object]$Summary,
        [switch]$ExpectRestart,
        [double]$MinAvailabilityPercent = 99,
        [double]$MaxMemoryGrowthMBPerHour = 0,
        [bool]$ManagedMode = $false,
        $ManagedExitCode = $null,
        [AllowEmptyCollection()][string[]]$ParseErrors = @(),
        [double]$MinObservedDurationSec = 0,
        [bool]$EarlyServiceExit = $false
    )

    $checks = @()
    # VELO-97: IPC 成功サンプルが 0 件のとき、Error 状態 / 再起動 / 時刻単調は
    # 「未観測」で埋まる（空集合では反例が存在しないため自明に真になる）。
    # 未観測を充足と扱わない — 証拠を要するチェックはすべて Pass=false。
    $hasEvidence = ($Summary.OkSampleCount -gt 0)
    $checks += [PSCustomObject]@{
        Item   = '有効な観測サンプル（IPC 成功 1 件以上）'
        Pass   = ($Summary.OkSampleCount -gt 0)
        Detail = "サンプル $($Summary.SampleCount) 件（成功 $($Summary.OkSampleCount) / 失敗 $($Summary.FailedSampleCount)）"
    }
    $gapSecText = if ($null -eq $Summary.LongestGapSec) { 'n/a' } else { "$($Summary.LongestGapSec) s" }
    $checks += [PSCustomObject]@{
        Item   = "IPC 可用性 >= $MinAvailabilityPercent %"
        Pass   = (Test-LongRunAvailability -OkCount $Summary.OkSampleCount -SampleCount $Summary.SampleCount -MinPercent $MinAvailabilityPercent)
        Detail = "可用性 $($Summary.AvailabilityPercent) %（成功 $($Summary.OkSampleCount) / 全 $($Summary.SampleCount)）/ gap $($Summary.IpcGapCount) 件（最長 $gapSecText）"
    }
    $checks += [PSCustomObject]@{
        Item   = 'サービス Error 状態の未観測'
        Pass   = ($hasEvidence -and (-not $Summary.ErrorStateObserved))
        Detail = $(if ($hasEvidence) { "Error 観測: $($Summary.ErrorStateObserved)" } else { 'IPC 成功サンプル 0 件 — 未検証（未観測を充足と扱わない）' })
    }
    if ($ExpectRestart) {
        # VELO-97: 再起動シナリオでは再起動の観測が必須（0 回は FAIL）。
        # 「予期イベント扱い」だけでは実施されていない再起動が PASS 化する穴を塞ぐ。
        $checks += [PSCustomObject]@{
            Item   = '再起動シナリオ: サービス再起動の観測（uptime-reset 1 件以上）'
            Pass   = ($hasEvidence -and ($Summary.RestartCount -gt 0))
            Detail = $(if ($hasEvidence) {
                    "uptime-reset $($Summary.RestartCount) 件（-ExpectRestart: 再起動の観測が必要 — 0 件は FAIL）"
                }
                else { 'IPC 成功サンプル 0 件 — 未検証（未観測を充足と扱わない）' })
        }
    }
    else {
        $checks += [PSCustomObject]@{
            Item   = '予期しないサービス再起動なし'
            Pass   = ($hasEvidence -and ($Summary.RestartCount -eq 0))
            Detail = "uptime-reset $($Summary.RestartCount) 件$(if (-not $hasEvidence) { '（IPC 成功サンプル 0 件 — 未検証）' })"
        }
    }
    $checks += [PSCustomObject]@{
        Item   = 'サンプルタイムスタンプの単調増加'
        Pass   = ($hasEvidence -and ($Summary.TimestampRegressionCount -eq 0))
        Detail = $(if ($hasEvidence) { "逆行 $($Summary.TimestampRegressionCount) 件" } else { 'IPC 成功サンプル 0 件 — 未検証（未観測を充足と扱わない）' })
    }
    $checks += [PSCustomObject]@{
        Item   = 'サンプル JSON パースエラーなし'
        Pass   = (@($ParseErrors).Count -eq 0)
        Detail = "パースエラー $(@($ParseErrors).Count) 件"
    }
    if ($MinObservedDurationSec -gt 0) {
        # VELO-97: 観測時間不足（大幅不足）を PASS にしない。
        $observedTicks = Get-LongRunObservedTicks -Summary $Summary
        $observedText = if ($null -eq $observedTicks) { '不明（先頭・末尾時刻なし — 未検証）' }
                        else { "$([decimal]$observedTicks / [TimeSpan]::TicksPerSecond) s" }
        $checks += [PSCustomObject]@{
            Item   = "観測時間 >= $MinObservedDurationSec s（要求観測時間の下限）"
            Pass   = (Test-LongRunObservedDuration -Ticks $observedTicks -MinSec $MinObservedDurationSec)
            Detail = "観測 $observedText / 下限 $MinObservedDurationSec s"
        }
    }
    if ($EarlyServiceExit) {
        # VELO-97 レビュー修正（Claude-mac 独立レビュー）: サービスが観測の
        # 完走前に終了した打ち切り観測は、終了コード 0（正常終了）でも
        # 完全な観測として PASS にできない。
        $checks += [PSCustomObject]@{
            Item   = 'サービスが観測中に早期終了していない（managed モード）'
            Pass   = $false
            Detail = 'EarlyServiceExit=true — サービスが観測の完走前に終了。打ち切り観測は完全な観測として PASS にできない'
        }
    }
    if ($ManagedMode -and $null -ne $ManagedExitCode) {
        $checks += [PSCustomObject]@{
            Item   = 'サービス終了コード 0（観測後の停止）'
            Pass   = ([int]$ManagedExitCode -eq 0)
            Detail = "exit $ManagedExitCode"
        }
    }

    $failed = @($checks | Where-Object { -not $_.Pass })
    $verdict = if ($failed.Count -eq 0) { 'PASS' } else { 'FAIL' }

    $notes = @()
    if ($failed.Count -gt 0) {
        foreach ($f in $failed) { $notes += "FAIL: $($f.Item) — $($f.Detail)" }
    }
    if ($MaxMemoryGrowthMBPerHour -gt 0 -and $null -ne $Summary.MemoryGrowthMBPerHour -and
        [double]$Summary.MemoryGrowthMBPerHour -gt $MaxMemoryGrowthMBPerHour) {
        $notes += (" Working set 増加 $($Summary.MemoryGrowthMBPerHour) MB/h がしきい値 $MaxMemoryGrowthMBPerHour MB/h を超過 — " +
            'リーク調査を推奨（GC 影響を含むヒューリスティックであり、単独での失敗判定には使わない）')
    }
    if ($Summary.StatsResetUnexplainedCount -gt 0) {
        $notes += "説明のない stats-reset $($Summary.StatsResetUnexplainedCount) 件 — VELO-60 以降はエンジン再構築またぎに統計は累積保持される（ADR 0015）ため、再起動を伴わない減少は回帰の疑い。ログエビデンス（LogEvidence）と突き合わせて確認のこと"
    }
    if ($ExpectRestart -and $Summary.RestartCount -gt 0) {
        $notes += "再起動 $($Summary.RestartCount) 回は -ExpectRestart により予期イベントとして扱い（Info）た"
    }
    $notes += '短時間観測の PASS は「観測パイプラインとサービスライフサイクルが当該時間帯に健全だったこと」を示す。5〜24 時間の長時間安定性・実機 NIC 挙動・帯域合算は別途実機ゲート（docs/BUILD_GUIDE.md セクション 11）が必要。'

    return [PSCustomObject]@{
        Verdict = $verdict
        Checks  = $checks
        Notes   = $notes
    }
}

# ---------------------------------------------------------------------------
# B3 の復帰時間（VELO-101・measure-restart-recovery.ps1 が使用）
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    IPC status の応答が、操作後に起動したインスタンスの Running かを判定する。
.DESCRIPTION
    再起動前のインスタンスの uptime は操作後の経過時間より必ず長いため、
    uptime が経過時間以下のものだけを再起動後と扱う。
    0 以上の有限値でない uptime（負値・NaN・空文字など）は復帰の根拠にせず $false を返す
    （例外にはしない — 呼び出し側は次の応答で判定を続ける。VELO-154）。
#>
function Test-RestartedInstanceRunning {
    param(
        [AllowNull()][AllowEmptyString()][string]$State,
        [AllowNull()]$UptimeSeconds,
        [Parameter(Mandatory = $true)][double]$SecondsSinceOperation
    )
    if ($State -ne 'Running') { return $false }
    $uptime = $null
    if ($UptimeSeconds -is [string]) {
        # [double] への変換は空文字や桁区切り（"0,,,"）を、TryParse は末尾の NUL を受け入れるため、
        # 通常の 10 進表記（前後の空白・符号・小数・指数）だけを変換する。
        # "-1e-400" は変換すると負のゼロに丸められるため、仮数が 0 でない負値は変換前に除外する。
        $parsed = 0.0
        if ($UptimeSeconds -cmatch '\A[ \t\r\n]*[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?[ \t\r\n]*\z' -and
            $UptimeSeconds -cnotmatch '\A[ \t\r\n]*-[0-9.]*[1-9]' -and
            [double]::TryParse($UptimeSeconds, [System.Globalization.NumberStyles]::Float,
                [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) { $uptime = $parsed }
    }
    elseif ($null -ne $UptimeSeconds -and $UptimeSeconds -isnot [bool]) {   # $null と $false も 0 に変換される
        $uptime = $UptimeSeconds -as [double]   # 数値に変換できなければ $null
        # double の負のゼロは、JSON の -1e-400 などが丸められた値と区別できないため根拠にしない。
        if ($UptimeSeconds -is [double] -and $uptime -eq 0 -and
            [BitConverter]::DoubleToInt64Bits($uptime) -lt 0) { return $false }
    }
    # NaN と -Infinity は 0 以上の比較で、+Infinity は経過時間との比較で除外される。
    return ($null -ne $uptime -and $uptime -ge 0 -and $uptime -le $SecondsSinceOperation)
}

<#
.SYNOPSIS
    B3 の復帰時間（操作 → 最初の Running 復帰）を期限と比べて判定する。
.DESCRIPTION
    期限は docs/ACCEPTANCE_RUNBOOK.md §6.1 と同じ値にすること（暫定基準 —
    Windows 実機での妥当性は未確認）。復帰を確認できなければ（$null）FAIL。
    可用性の判定（Get-LongRunVerdict）とは独立で、B3 は両方の PASS が必要。
#>
function Get-RestartRecoveryVerdict {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('B3-a', 'B3-b')][string]$Scenario,
        [AllowNull()]$ElapsedSec
    )
    $limitSec = if ($Scenario -eq 'B3-a') { 30 } else { 90 }
    if ($null -eq $ElapsedSec) {
        return [PSCustomObject]@{
            Verdict = 'FAIL'; ElapsedSec = $null; LimitSec = $limitSec
            Detail = "復帰を確認できなかった（期限 $limitSec 秒）"
        }
    }
    # 丸める前の値で判定する（30.0004 秒を 30 秒として PASS にしない）。
    $pass = ([double]$ElapsedSec -ge 0 -and [double]$ElapsedSec -le $limitSec)
    $shown = [math]::Round([double]$ElapsedSec, 3)
    return [PSCustomObject]@{
        Verdict    = $(if ($pass) { 'PASS' } else { 'FAIL' })
        ElapsedSec = $shown
        LimitSec   = $limitSec
        Detail     = "操作から復帰まで $shown 秒 / 期限 $limitSec 秒"
    }
}

<#
.SYNOPSIS
    B3 の復帰時間の JSON を、既存ファイルを書き換えずに保存し、そのパスを返す（VELO-155）。
.DESCRIPTION
    名前は restart_recovery_<シナリオ>_<stamp>.json。使用済みなら _2, _3, ... を <stamp> の後に付ける。
    名前の確保は FileMode.CreateNew で行う（存在確認と作成が不可分なので、同時に保存しても
    同じファイルを共有しない）。名前の衝突以外の失敗は例外にする。
    ファイルの内容は Set-Content -Encoding UTF8 と同じ（末尾に改行・5.1 では BOM あり）。
#>
function Save-RestartRecoveryReport {
    param(
        [Parameter(Mandatory = $true)][string]$Json,
        [Parameter(Mandatory = $true)][string]$OutputDir,
        [Parameter(Mandatory = $true)][ValidateSet('B3-a', 'B3-b')][string]$Scenario,
        [Parameter(Mandatory = $true)][string]$Stamp
    )
    $encoding = New-Object System.Text.UTF8Encoding($PSVersionTable.PSVersion.Major -lt 6)
    $bytes = [byte[]]($encoding.GetPreamble() + $encoding.GetBytes($Json + [Environment]::NewLine))
    for ($n = 1; ; $n++) {
        $suffix = if ($n -eq 1) { '' } else { "_$n" }
        $path = Join-Path $OutputDir "restart_recovery_${Scenario}_$Stamp$suffix.json"
        # .NET は PowerShell の現在位置を知らないため、絶対パスに直して渡す。
        $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path)
        try {
            $stream = New-Object System.IO.FileStream($fullPath, [System.IO.FileMode]::CreateNew,
                [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        }
        catch {
            if ([System.IO.File]::Exists($fullPath)) { continue }
            throw
        }
        try { $stream.Write($bytes, 0, $bytes.Length) }
        finally { $stream.Dispose() }
        return $path
    }
}

# ---------------------------------------------------------------------------
# Measure-ServiceLogEvidence: サービスコンソールログの既知パターン集計
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    サービスコンソールログ（observe-longrun が取得）の既知パターンを集計する。
.DESCRIPTION
    stats-reset / uptime-reset イベントの裏付け（エンジン再構築・検出失敗・
    IPC fatal error などのログ行）を突き合わせるための読み取り専用集計。
    MultiLANServiceHost / EngineSession / IpcServer が出力する英語メッセージに
    部分一致でマッチする（ログ文言の変更はここで検出漏れになる — 変更時は
    本関数と docs/BUILD_GUIDE.md セクション 11.5 を更新すること）。
.OUTPUTS
    @{ TotalLines; Counts（カテゴリ → 行数）; FirstMatch（カテゴリ → 最初の該当行）}
#>
function Measure-ServiceLogEvidence {
    param(
        [AllowEmptyCollection()][AllowNull()][string[]]$Lines
    )

    $l = @($Lines)
    $patterns = [ordered]@{
        HostStarted      = 'MultiLAN service host started'
        HostStopping     = 'MultiLAN service host stopping'
        HostStopped      = 'MultiLAN service host stopped'
        InventoryChanged = 'NIC inventory changed'
        EngineCreated    = 'Engine session created'
        EngineDisposed   = 'Engine session disposed'
        EngineInactive   = 'Engine session inactive'
        DetectionFailed  = 'NIC detection failed'
        IpcFatalError    = 'Transitioning to Error'
        RefreshCrash     = 'NIC refresh loop crashed'
    }

    $counts = [ordered]@{}
    $first = [ordered]@{}
    foreach ($k in $patterns.Keys) {
        $needle = $patterns[$k]
        $m = @($l | Where-Object { $_.Contains($needle) })
        $counts[$k] = $m.Count
        $first[$k] = if ($m.Count -gt 0) { $m[0] } else { $null }
    }

    return [PSCustomObject]@{
        TotalLines = $l.Count
        Counts     = $counts
        FirstMatch = $first
    }
}
