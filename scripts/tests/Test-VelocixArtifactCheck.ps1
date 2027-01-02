<#
.SYNOPSIS
    VELOCIX — lib/VelocixArtifactCheck.ps1 のロジック検証（クロスプラットフォーム・VELO-78）

.DESCRIPTION
    scripts/lib/VelocixArtifactCheck.ps1 の純粋関数を合成フィクスチャで検証する
    テストハーネス。Windows 固有情報を一切使わないため macOS / Linux の
    pwsh 7 でも実行でき、CI (.github/workflows/windows-ci.yml) にも組み込める。

    検証対象（issue VELO-78 の完了条件に対応）:
      - Get-/Resolve-ArtifactKind       : ファイル名パターン + 中身 sniff による種別解決
      - Test-VelocixVerifyArtifact      : 欠落フィールド / 不正 verdict / 単独・合算混同 /
                                          不完全証跡の PASS 扱い禁止（INCONSISTENT_PASS）
      - Acceptance 検査（VELO-93）      : T2b / T7 未実施フラグの PASS 化 / 5 回未満 /
                                          CoV 閾値超過 / T2b・T7 欠落の検出 +
                                          Get-M1AcceptanceComposition（M1 受入構成チェック）
      - Test-VelocixPernicCsvArtifact   : CSV カラム欠落 / 三値 enum 検証
      - Get-ArtifactCsvColumns /        : CSV ヘッダの引用符対応パース（Export-Csv 形状 —
        Split-ArtifactCsvLine           :   VELO-84 偽陽性修正の回帰・列欠落/終端引用符なし制御を含む）
      - Test-LongRun*Artifact           : summary / events / intervals / samples の検査 +
                                          summary の偽 PASS 防止（VELO-97: OkSampleCount=0 /
                                          ExpectRestart + RestartCount=0 / 観測時間不足 /
                                          レビュー修正: EarlyServiceExit=true / 短時間要求の
                                          下限 / 突き合わせフィールド欠落・Null の MISSING_FIELD /
                                          再レビュー修正: OkSampleCount・Summary・Parameters 自体・
                                          ExpectRestart・EarlyServiceExit の Null・欠落）
      - Test-BrowserProxyArtifact       : SettingsUnchanged=false の安全境界違反検出
                                          + 有効反復数のモード別照合（VELO-148）
      - Test-NicInventoryArtifact       : CandidateCount と実行数の整合
      - Test-NicStatisticsDiagnosisArtifact
      - Test-MultilanBenchmarkArtifact  : 測定方向・PerNic・命名ヒント（single/agg）の検査
      - Test-ArtifactText               : ディスパッチ + unknown は WARN のみ
      - Get-ArtifactVerdict             : ERROR → FAIL / WARN のみ → PASS
      - Extract                         : 測定方向・NIC・判定根拠の区別報告

    注意（誠実な報告）:
      このテストは「成果物検査ロジック」を検証するもので、Windows 実機での
      成果物生成そのもの・数値の再計算・独立レビュー（runbook §7.5）を
      検証するものではない。期待値はすべて合成フィクスチャ由来（実測値ではない）。
      ここでの PASS は「成果物の整合性」であり、ゲート判定の PASS ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixArtifactCheck.ps1
    pwsh -File scripts/tests/Test-VelocixArtifactCheck.ps1 -Verbose

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    更新: VELO-84 — 引用符付き CSV ヘッダパースの回帰テスト + 独立レビュー指摘の
     終端引用符なし回帰テストを追加（2026-12-23）。
    更新: VELO-93 — Acceptance ブロック検査（T2b / T7 / 反復充足）の回帰テストと
     M1 受入構成チェックのテストを追加（2026-12-24）。
     更新: VELO-93 レビュー修正（Claude-mac 独立レビュー）— 固定基準値判定 /
     Acceptance PASS の T2b・T7 必須化 / T7 Evidence 再検証 / MultiConn 行の
     必須フィールド / グループ網羅 / 構成チェックの ERROR 除外の回帰テストを
     追加（2026-12-24）。
     更新: VELO-97 レビュー修正（Claude-mac 独立レビュー）— longrun summary の
     EarlyServiceExit=true / 短時間要求（120 s 以下）の下限 / PASS 突き合わせ
     フィールド欠落・Null の MISSING_FIELD の回帰テストを追加（2026-12-24）。
     更新: VELO-97 再レビュー修正（Claude-mac 再レビュー）— OkSampleCount の
     Null（フラグ反転バグ）/ Summary・Parameters 自体の Null / ExpectRestart の
     欠落・Null / EarlyServiceExit の欠落・Null の回帰テストを追加（2026-12-24）。
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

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

# 列一覧の比較（個数 + 順序 + 内容・大小区別）。Assert-Equal の -eq は配列で
# 要素一致のため部分一致でも通ることがあり、列一覧にはこちらを使う（VELO-84）。
function Assert-Columns {
    param([string[]]$Expected, [string[]]$Actual, [string]$Name)
    $eq = ($null -ne $Expected -and $null -ne $Actual -and $Expected.Count -eq $Actual.Count)
    if ($eq) {
        for ($i = 0; $i -lt $Expected.Count; $i++) {
            if ($Expected[$i] -cne $Actual[$i]) { $eq = $false; break }
        }
    }
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$($Expected -join '|')' / 実際: '$($Actual -join '|')')" -ForegroundColor Red
    }
}

# Code 一致の finding が 1 件以上あるか
function Test-HasCode {
    param($Findings, [string]$Code)
    return (@($Findings | Where-Object { $_.Code -eq $Code }).Count -gt 0)
}

# Code + Level 一致の finding があるか
function Test-HasFinding {
    param($Findings, [string]$Level, [string]$Code)
    return (@($Findings | Where-Object { $_.Code -eq $Code -and $_.Level -eq $Level }).Count -gt 0)
}

Write-Host '=== lib/VelocixArtifactCheck.ps1 ロジック検証（合成フィクスチャ）===' -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# Get-ArtifactKind（ファイル名パターン）
# ---------------------------------------------------------------------------
Assert-Equal 'velocix-verify' (Get-ArtifactKind -FileName 'velocix-verify_20261222_101010.json') 'velocix-verify_<stamp>.json'
Assert-Equal 'velocix-verify-pernic' (Get-ArtifactKind -FileName 'velocix-verify_pernic_20261222.csv') 'velocix-verify_pernic_<stamp>.csv'
Assert-Equal 'longrun-summary' (Get-ArtifactKind -FileName 'longrun_summary_20261222.json') 'longrun_summary_<stamp>.json'
Assert-Equal 'longrun-events' (Get-ArtifactKind -FileName 'longrun_events_20261222.csv') 'longrun_events_<stamp>.csv'
Assert-Equal 'longrun-intervals' (Get-ArtifactKind -FileName 'longrun_intervals_20261222.csv') 'longrun_intervals_<stamp>.csv'
Assert-Equal 'longrun-samples' (Get-ArtifactKind -FileName 'longrun_samples_20261222.jsonl') 'longrun_samples_<stamp>.jsonl'
Assert-Equal 'verify-browser-proxy' (Get-ArtifactKind -FileName 'verify-browser-proxy.json') 'verify-browser-proxy.json'
Assert-Equal 'nic-inventory' (Get-ArtifactKind -FileName 'nic-inventory_20261222.json') 'nic-inventory_<stamp>.json'
Assert-Equal 'nic-statistics-diagnosis' (Get-ArtifactKind -FileName 'nic-statistics-diagnosis_20261222.json') 'nic-statistics-diagnosis'
Assert-Equal 'candidate-json' (Get-ArtifactKind -FileName 'whatever.json') 'その他の .json は candidate'
Assert-Equal 'candidate-csv' (Get-ArtifactKind -FileName 'whatever.csv') 'その他の .csv は candidate'
Assert-Equal 'unknown' (Get-ArtifactKind -FileName 'notes.txt') '.txt は unknown'
Assert-Equal 'velocix-verify' (Get-ArtifactKind -FileName 'C:\artifacts\velocix-verify_x.json') 'パス付きでもファイル名で判定'

# ---------------------------------------------------------------------------
# Resolve-ArtifactKind（中身 sniff — multilan benchmark ダンプ）
# ---------------------------------------------------------------------------
$benchJson = @'
{
  "StartedAtUtc": "2026-12-22T10:00:00Z",
  "DurationSeconds": 30,
  "Host": "192.168.0.53",
  "Port": 5201,
  "Strategy": "RoundRobin",
  "Direction": "Download",
  "MeasurementBasis": "AppBytes",
  "Totals": {
    "TotalBytesSent": 0,
    "TotalBytesReceived": 3750000000,
    "TotalTransferredBytes": 3750000000,
    "TotalMbitsPerSecond": 1000.0,
    "TotalConnectionsEstablished": 16
  },
  "PerNic": [
    {
      "NicName": "Ethernet",
      "LocalAddress": "192.168.1.10",
      "InterfaceIndex": 12,
      "ConnectionsPlanned": 8,
      "ConnectionsEstablished": 8,
      "UnicastInterfaceApplied": true,
      "BytesSent": 0,
      "BytesReceived": 1875000000,
      "TransferredBytes": 1875000000,
      "Direction": "Download",
      "MbitsPerSecond": 500.0,
      "Errors": []
    },
    {
      "NicName": "Ethernet 2",
      "LocalAddress": "192.168.1.11",
      "InterfaceIndex": 13,
      "ConnectionsPlanned": 8,
      "ConnectionsEstablished": 8,
      "UnicastInterfaceApplied": true,
      "BytesSent": 0,
      "BytesReceived": 1875000000,
      "TransferredBytes": 1875000000,
      "Direction": "Download",
      "MbitsPerSecond": 500.0,
      "Errors": []
    }
  ]
}
'@
Assert-Equal 'multilan-benchmark' (Resolve-ArtifactKind -FileName 'run-dump.json' -Text $benchJson) 'StartedAtUtc+PerNic+Direction → multilan-benchmark'
Assert-Equal 'unknown' (Resolve-ArtifactKind -FileName 'run-dump.json' -Text '{"foo":1}') 'マーカーなし → unknown'
Assert-Equal 'velocix-verify' (Resolve-ArtifactKind -FileName 'velocix-verify_x.json' -Text $benchJson) '名前パターンは sniff より優先'

# ---------------------------------------------------------------------------
# velocix-verify JSON — 整合した PASS 成果物（Gate の正本形状）
# ---------------------------------------------------------------------------
$verifyGood = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Parameters": { "Mode": "Both", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 3, "Reverse": false },
  "Candidates": [
    { "Name": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10" },
    { "Name": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11" }
  ],
  "Gate": {
    "Evaluated": true,
    "Verdict": "PASS",
    "Checks": [
      { "Item": "Aggregate 平均 >= 1.8x", "Pass": true, "Result": "PASS", "Detail": "2.1x" },
      { "Item": "反復の CoV <= 0.1", "Pass": true, "Result": "PASS", "Detail": "0.02" }
    ],
    "CandidateNicCount": 2,
    "SendCheckCounts": { "PASS": 6, "FAIL": 0, "NOT_OBSERVABLE": 0 },
    "RunsComplete": true
  },
  "Results": [
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 }
  ]
}
'@
$rGood = Test-VelocixVerifyArtifact -Text $verifyGood -FileName 'velocix-verify_20261222.json'
Assert-Equal 'velocix-verify' $rGood.Kind '種別 = velocix-verify'
# VELO-93: $verifyGood は VELO-93 以前（Acceptance ブロックなし）の成果物。
# 中核ゲートの証跡としては引き続き有効 — ACCEPTANCE_MISSING は WARN のみで、
# verdict を FAIL にしない（旧成果物への後方互換）。
Assert-Equal 0 @($rGood.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count '整合 PASS 成果物 → ERROR 0 件（旧スキーマ）'
Assert-True (Test-HasFinding $rGood.Findings 'WARN' 'ACCEPTANCE_MISSING') 'VELO-93 以前の成果物 → ACCEPTANCE_MISSING WARN（ERROR ではない）'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rGood.Findings) '整合 PASS 成果物 → 整合性 PASS'
# Extract — 測定方向・NIC・判定根拠の区別（完了条件）
Assert-Equal 'Upload' $rGood.Extract.Direction 'Extract: 測定方向'
Assert-Equal 'Both' $rGood.Extract.Mode 'Extract: Mode'
Assert-Equal 2 $rGood.Extract.NicCount 'Extract: NIC 数（Candidates）'
Assert-Equal 3 $rGood.Extract.ResultRows 'Extract: results 行数'
Assert-True ($rGood.Extract.Basis -match 'Gate\.Verdict=PASS') 'Extract: 判定根拠に verdict'
Assert-True ($rGood.Extract.Basis -match 'SendCheckCounts') 'Extract: 判定根拠に SendCheckCounts'
Assert-True ($rGood.Extract.Basis -match 'RunsComplete') 'Extract: 判定根拠に RunsComplete'

# 欠落フィールド
$rNoRuns = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"RunsComplete": true', '"RunsX": true'))
Assert-True (Test-HasFinding $rNoRuns.Findings 'ERROR' 'MISSING_FIELD') 'Gate.RunsComplete 欠落 → MISSING_FIELD ERROR'

# 不正 verdict
$rBadVerdict = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Verdict": "PASS"', '"Verdict": "GREEN"'))
Assert-True (Test-HasFinding $rBadVerdict.Findings 'ERROR' 'INVALID_VERDICT') '不正 verdict → INVALID_VERDICT ERROR'

# INCONSISTENT_PASS — 不完全な証跡を PASS 扱いしない（5 形状）
$rEval = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Evaluated": true', '"Evaluated": false'))
Assert-True (Test-HasFinding $rEval.Findings 'ERROR' 'INCONSISTENT_PASS') 'Evaluated=false + PASS → INCONSISTENT_PASS'
$rNoChecks = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Checks": [', '"ChecksX": ['))
Assert-True (Test-HasFinding $rNoChecks.Findings 'ERROR' 'INCONSISTENT_PASS') 'Checks 欠落 + PASS → INCONSISTENT_PASS'
$rFailCheck = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Pass": true, "Result": "PASS", "Detail": "0.02"', '"Pass": false, "Result": "FAIL", "Detail": "0.3"'))
Assert-True (Test-HasFinding $rFailCheck.Findings 'ERROR' 'INCONSISTENT_PASS') 'Pass=false の check + PASS → INCONSISTENT_PASS'
$rSendFail = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"FAIL": 0, "NOT_OBSERVABLE": 0', '"FAIL": 1, "NOT_OBSERVABLE": 1'))
Assert-True (Test-HasFinding $rSendFail.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts FAIL/NOT_OBSERVABLE + PASS → INCONSISTENT_PASS'

# VELO-78 独立レビュー修正回帰（Codex-mac 再現）: SendCheckCounts オブジェクトが存在
# しても内部必須フィールド（PASS / FAIL / NOT_OBSERVABLE）の欠落・null・不正値は
# 証跡不完全 → INCONSISTENT_PASS（旧実装は [int]$null = 0 で通し、非整数は
# [int] キャストでクラッシュしていた）。
$scc = '"SendCheckCounts": { "PASS": 6, "FAIL": 0, "NOT_OBSERVABLE": 0 }'
$rScMissing = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace($scc, '"SendCheckCounts": { "PASS": 6 }'))
Assert-True (Test-HasFinding $rScMissing.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts から FAIL/NOT_OBSERVABLE 欠落 + PASS → INCONSISTENT_PASS（レビュー再現 { "PASS": 6 }）'
$rScNull = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace($scc, '"SendCheckCounts": null'))
Assert-True (Test-HasFinding $rScNull.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts null + PASS → INCONSISTENT_PASS'
$rScBadType = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace($scc, '"SendCheckCounts": { "PASS": 6, "FAIL": "zero", "NOT_OBSERVABLE": 0 }'))
Assert-True (Test-HasFinding $rScBadType.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts 非整数値 → INCONSISTENT_PASS（クラッシュしない）'
$rScNeg = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace($scc, '"SendCheckCounts": { "PASS": 6, "FAIL": -1, "NOT_OBSERVABLE": 0 }'))
Assert-True (Test-HasFinding $rScNeg.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts 負値 → INCONSISTENT_PASS'
$rScFloat = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace($scc, '"SendCheckCounts": { "PASS": 6.5, "FAIL": 0, "NOT_OBSERVABLE": 0 }'))
Assert-True (Test-HasFinding $rScFloat.Findings 'ERROR' 'INCONSISTENT_PASS') 'SendCheckCounts 浮動小数 → INCONSISTENT_PASS'
# 制御: 3 フィールド揃いの非負整数（FAIL=0 / NOT_OBSERVABLE=0）は INCONSISTENT_PASS にしない
$scControl = @($rGood.Findings | Where-Object { $_.Code -eq 'INCONSISTENT_PASS' })
Assert-Equal 0 $scControl.Count '制御: 完全な SendCheckCounts → INCONSISTENT_PASS なし'
$rIncomplete = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"RunsComplete": true', '"RunsComplete": false'))
Assert-True (Test-HasFinding $rIncomplete.Findings 'ERROR' 'INCONSISTENT_PASS') 'RunsComplete=false + PASS → INCONSISTENT_PASS'

# 単独測定と合算測定の混同（Single のみの results にゲート PASS）
# NOTE: 直前行の末尾カンマごと削除する。残すと JSON として不正になり、Windows PowerShell 5.1 は
#       解析に失敗する（PowerShell 7 は許容）。改行は LF / CRLF のどちらでもよい。
$singleOnlyText = $verifyGood -replace ',\s*\{ "Mode": "Aggregate"[^}]*\}', ''
$rSingleOnly = Test-VelocixVerifyArtifact -Text $singleOnlyText
Assert-True (Test-HasFinding $rSingleOnly.Findings 'ERROR' 'MODE_CONFLICT') 'PASS + Single のみ → MODE_CONFLICT ERROR（単独/合算混同）'

# verdict ↔ CandidateNicCount の整合（Get-M1GateVerdict: PASS は 2 本のみ）
$rNic3 = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"CandidateNicCount": 2', '"CandidateNicCount": 3'))
Assert-True (Test-HasFinding $rNic3.Findings 'ERROR' 'VERDICT_NIC_COUNT_MISMATCH') 'PASS + NIC 3 本 → VERDICT_NIC_COUNT_MISMATCH ERROR'
$rNote2 = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Verdict": "PASS"', '"Verdict": "PASS_WITH_NOTE"'))
Assert-True (Test-HasFinding $rNote2.Findings 'WARN' 'VERDICT_NIC_COUNT_MISMATCH') 'PASS_WITH_NOTE + NIC 2 本 → WARN（unexpected）'

# Direction の行内矛盾
$rDirConflict = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Nic": "Ethernet", "Direction": "Upload"', '"Nic": "Ethernet", "Direction": "Download (-R)"'))
Assert-True (Test-HasFinding $rDirConflict.Findings 'ERROR' 'DIRECTION_CONFLICT') '行 Direction ≠ Parameters.Direction → DIRECTION_CONFLICT'

# 不正 enum（Mode / 三値 SendCheck）
$rBadMode = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Mode": "Single", "Nic": "Ethernet"', '"Mode": "Both", "Nic": "Ethernet"'))
Assert-True (Test-HasFinding $rBadMode.Findings 'ERROR' 'INVALID_ENUM') 'Results.Mode 不正 → INVALID_ENUM'
$rBadSend = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3', '"SendCheck": "MAYBE", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3'))
Assert-True (Test-HasFinding $rBadSend.Findings 'ERROR' 'INVALID_ENUM') 'SendCheck 不正 → INVALID_ENUM'

# Single 行の Nic 欠落
$rNoNic = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Mode": "Single", "Nic": "Ethernet",', '"Mode": "Single",'))
Assert-True (Test-HasFinding $rNoNic.Findings 'ERROR' 'MISSING_FIELD') 'Single 行の Nic 欠落 → MISSING_FIELD'

# パース不能
$rBroken = Test-VelocixVerifyArtifact -Text '{ "GeneratedAt": '
Assert-True (Test-HasFinding $rBroken.Findings 'ERROR' 'UNPARSEABLE_JSON') '壊れた JSON → UNPARSEABLE_JSON ERROR'
Assert-Equal 'FAIL' (Get-ArtifactVerdict -Findings $rBroken.Findings) '壊れた JSON → 整合性 FAIL'

# ---------------------------------------------------------------------------
# VELO-93: Acceptance ブロック（T2b / T7 / 反復充足）の検査 + 回帰
#   issue VELO-93 の回帰要点:
#     (a) 5 回未満（反復不足）を PASS にしない → INSUFFICIENT_RUNS
#     (b) T2b / T7 ブロック欠落 → ACCEPTANCE_SCHEMA
#     (c) CoV 閾値超過を PASS にしない → COV_THRESHOLD
#     (d) 未実施フラグ（Executed=false）の PASS 化 → INCONSISTENT_PASS
#     (e) Gate.Checks の内部矛盾（Result=PASS / Pass=false）→ INCONSISTENT_CHECK
# ---------------------------------------------------------------------------

# 誠実な Both 実行（5 回 / 30 秒・Acceptance 完備・T2b/T7 は未実施のまま）
# → T2b/T7 NOT_EXECUTED を正直に記録した PARTIAL 成果物 = finding 0（ERROR も WARN もなし）。
#   ※ 単一実行で Acceptance PASS になることは構造的にない（MultiConn は upload のみ・
#     T7 は物理スリープ操作）。完全な M1 受入は成果物一式で構成する（runbook §4.4）。
$verifyFull = @'
{
  "GeneratedAt": "2026-12-24T10:00:00",
  "Parameters": { "Mode": "Both", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 5, "Reverse": false, "MaxCoV": 0.10, "MinSentRatio": 0.9, "MinAggregationRatio": 1.8, "QuietThresholdMB": 1.0, "QuietRelativePercent": 0.5 },
  "Candidates": [
    { "Name": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10" },
    { "Name": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11" }
  ],
  "Gate": {
    "Evaluated": true,
    "Verdict": "PASS",
    "Checks": [
      { "Item": "Aggregate 平均 >= 1.8x", "Pass": true, "Result": "PASS", "Detail": "2.1x" },
      { "Item": "反復の CoV <= 0.1", "Pass": true, "Result": "PASS", "Detail": "0.02" },
      { "Item": "全 run 完了", "Pass": true, "Result": "PASS", "Detail": "5/5" },
      { "Item": "送出検証", "Pass": true, "Result": "PASS", "Detail": "0 FAIL" }
    ],
    "CandidateNicCount": 2,
    "SendCheckCounts": { "PASS": 15, "FAIL": 0, "NOT_OBSERVABLE": 0 },
    "RunsComplete": true
  },
  "Acceptance": {
    "SchemaVersion": 1,
    "RequiredRuns": 5,
    "RequiredDurationSec": 30,
    "T2bRequiredRuns": 3,
    "MaxCoV": 0.10,
    "CoreVerdict": "PASS",
    "Iterations": [
      { "Group": "Single/Ethernet", "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Count": 5, "Mean": 2.3, "Median": 2.3, "StdDev": 0.05, "Min": 2.2, "Max": 2.4, "CoV": 0.02, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true },
      { "Group": "Single/Ethernet 2", "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Count": 5, "Mean": 2.2, "Median": 2.2, "StdDev": 0.04, "Min": 2.1, "Max": 2.3, "CoV": 0.03, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true },
      { "Group": "Aggregate/ALL", "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Count": 5, "Mean": 4.5, "Median": 4.5, "StdDev": 0.09, "Min": 4.4, "Max": 4.7, "CoV": 0.025, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true }
    ],
    "T2b": { "Executed": false, "Verdict": "NOT_EXECUTED", "Runs": 0, "RequiredRuns": 3, "ConnectionsPerNic": 4, "ServerIp": null, "ServerPort": null, "AllNicsCarried": false, "AllConnectionsCarried": false, "PerRun": [], "Reason": "この実行で MultiConn モードを実施していない" },
    "T7": { "Executed": false, "Verdict": "NOT_EXECUTED", "Procedure": "docs/ACCEPTANCE_RUNBOOK.md §10", "Reason": "スリープ復帰操作を実施していない", "Evidence": null },
    "Verdict": "PARTIAL",
    "Reasons": ["T2b 未実施", "T7 未実施"],
    "Scope": "単一成果物で判定できる範囲"
  },
  "Results": [
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 }
  ]
}
'@
$rFull = Test-VelocixVerifyArtifact -Text $verifyFull -FileName 'velocix-verify_full.json'
Assert-Equal 0 $rFull.Findings.Count 'Acceptance 完備の誠実 PARTIAL 成果物 → finding 0'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rFull.Findings) '誠実 PARTIAL 成果物 → 整合性 PASS（NOT_EXECUTED の正直な記録は finding ではない）'
Assert-Equal 'PARTIAL' $rFull.Extract.AcceptanceVerdict 'Extract: Acceptance verdict'
Assert-Equal 'NOT_EXECUTED' $rFull.Extract.T2bVerdict 'Extract: T2b verdict'
Assert-Equal 'NOT_EXECUTED' $rFull.Extract.T7Verdict 'Extract: T7 verdict'
Assert-Equal $true $rFull.Extract.IterationsSufficient 'Extract: 反復充足'
Assert-True ($rFull.Extract.Basis -match 'Acceptance=PARTIAL') 'Extract: 判定根拠に Acceptance'
Assert-Equal $null $rGood.Extract.AcceptanceVerdict 'Extract: 旧スキーマ → AcceptanceVerdict=null'
Assert-Equal $null $rGood.Extract.IterationsSufficient 'Extract: 旧スキーマ → IterationsSufficient=null'

# 合成された「内部整合な full-PASS 主張」成果物（PASS 経路の検査対象）。
# ※ 実際の verify-bandwidth.ps1 は単一実行でこの形状を生成しない（MultiConn は
#   upload のみ・T7 は物理操作）。手編集/改ざんされた PASS 主張を弾くためのFixture。
$verifyFullPass = @'
{
  "GeneratedAt": "2026-12-24T10:00:00",
  "Parameters": { "Mode": "Both", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 5, "Reverse": false, "MaxCoV": 0.10, "MinSentRatio": 0.9, "MinAggregationRatio": 1.8, "QuietThresholdMB": 1.0, "QuietRelativePercent": 0.5 },
  "Candidates": [
    { "Name": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10" },
    { "Name": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11" }
  ],
  "Gate": { "Evaluated": true, "Verdict": "PASS", "Checks": [ { "Item": "Aggregate 平均 >= 1.8x", "Pass": true, "Result": "PASS", "Detail": "2.1x" }, { "Item": "反復の CoV <= 0.1", "Pass": true, "Result": "PASS", "Detail": "0.02" }, { "Item": "全 run 完了", "Pass": true, "Result": "PASS", "Detail": "5/5" }, { "Item": "送出検証", "Pass": true, "Result": "PASS", "Detail": "0 FAIL" } ], "CandidateNicCount": 2, "AggregateCoV": 0.02, "SendCheckCounts": { "PASS": 15, "FAIL": 0, "NOT_OBSERVABLE": 0 }, "RunsComplete": true },
  "Acceptance": {
    "SchemaVersion": 1,
    "RequiredRuns": 5,
    "RequiredDurationSec": 30,
    "T2bRequiredRuns": 3,
    "MaxCoV": 0.10,
    "CoreVerdict": "PASS",
    "Iterations": [
      { "Group": "Single/Ethernet", "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Count": 5, "Mean": 2.3, "Median": 2.3, "StdDev": 0.05, "Min": 2.2, "Max": 2.4, "CoV": 0.02, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true },
      { "Group": "Single/Ethernet 2", "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Count": 5, "Mean": 2.2, "Median": 2.2, "StdDev": 0.04, "Min": 2.1, "Max": 2.3, "CoV": 0.03, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true },
      { "Group": "Aggregate/ALL", "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Count": 5, "Mean": 4.5, "Median": 4.5, "StdDev": 0.09, "Min": 4.4, "Max": 4.7, "CoV": 0.025, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true }
    ],
    "T2b": { "Executed": true, "Verdict": "PASS", "Runs": 3, "RequiredRuns": 3, "ConnectionsPerNic": 4, "DurationSec": 30, "RequiredDurationSec": 30, "NicCount": 2, "RequiredNicCount": 2, "RequiredConnectionsPerNic": 4, "MinSentRatio": 0.9, "ServerIp": "192.168.0.53", "ServerPort": 5301, "AllNicsCarried": true, "AllConnectionsCarried": true, "PerRun": [ { "Run": 1, "ConnectionCount": 8, "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true }, { "Run": 2, "ConnectionCount": 8, "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true }, { "Run": 3, "ConnectionCount": 8, "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true } ], "Reason": "同一宛先への複数接続が NIC ごとに分散し、全 NIC のカウンタで実転送を確認" },
    "T7": { "Executed": true, "Verdict": "PASS", "Procedure": "docs/ACCEPTANCE_RUNBOOK.md §10", "Reason": "スリープ復帰後の再検出・再送出を確認", "Evidence": { "SchemaVersion": 1, "Executed": true, "ResumedAt": "2026-12-24T09:00:00", "SleepStartedAt": "2026-12-24T08:55:00", "Redetect": { "Ok": true, "NicsBefore": ["Ethernet", "Ethernet 2"], "NicsAfter": ["Ethernet", "Ethernet 2"], "Missing": [] }, "Resend": { "Ok": true, "ServerIp": "192.168.0.53", "Mode": "MultiConn", "Connections": 8, "DurationSec": 60, "BytesWritten": 30000000000, "Gbps": 4.0, "SendCheck": "PASS" }, "Notes": "合成 Fixture（実測ではない）" } },
    "Verdict": "PASS",
    "Reasons": [],
    "Scope": "単一成果物で判定できる範囲"
  },
  "Results": [
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.2 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 4, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.5 },
    { "Mode": "MultiConn", "Nic": "ALL", "Direction": "Upload", "Run": 1, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 0.0, "ServerPort": 5301, "Streams": 8, "DurationSec": 30, "TotalGbps": 0.008, "AppMB": 28.61, "PerNic": [ { "Nic": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 }, { "Nic": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 } ], "AllNicsCarried": true, "Verified": true, "Connections": [ { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null } ], "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true, "ConnectionDistribution": { "Count": 8, "Mean": 3750000, "Median": 3750000, "StdDev": 0, "Min": 3750000, "Max": 3750000, "CoV": 0, "ImbalanceRatio": 1.0, "AllPositive": true } },
    { "Mode": "MultiConn", "Nic": "ALL", "Direction": "Upload", "Run": 2, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 0.0, "ServerPort": 5301, "Streams": 8, "DurationSec": 30, "TotalGbps": 0.008, "AppMB": 28.61, "PerNic": [ { "Nic": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 }, { "Nic": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 } ], "AllNicsCarried": true, "Verified": true, "Connections": [ { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null } ], "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true, "ConnectionDistribution": { "Count": 8, "Mean": 3750000, "Median": 3750000, "StdDev": 0, "Min": 3750000, "Max": 3750000, "CoV": 0, "ImbalanceRatio": 1.0, "AllPositive": true } },
    { "Mode": "MultiConn", "Nic": "ALL", "Direction": "Upload", "Run": 3, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 0.0, "ServerPort": 5301, "Streams": 8, "DurationSec": 30, "TotalGbps": 0.008, "AppMB": 28.61, "PerNic": [ { "Nic": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 }, { "Nic": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 } ], "AllNicsCarried": true, "Verified": true, "Connections": [ { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.10", "IfIndex": 12, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null }, { "BindIp": "192.168.1.11", "IfIndex": 13, "BytesWritten": 3750000, "Gbps": 0.001, "Seconds": 30.0, "Error": null } ], "ExpectedConnections": 8, "ConnectionErrors": 0, "AllConnectionsCarried": true, "ConnectionDistribution": { "Count": 8, "Mean": 3750000, "Median": 3750000, "StdDev": 0, "Min": 3750000, "Max": 3750000, "CoV": 0, "ImbalanceRatio": 1.0, "AllPositive": true } }
  ]
}
'@
$rFullPass = Test-VelocixVerifyArtifact -Text $verifyFullPass -FileName 'velocix-verify_fullpass.json'
Assert-Equal 0 $rFullPass.Findings.Count '内部整合な full-PASS 主張 → finding 0（PASS 経路の検査が通る）'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rFullPass.Findings) '内部整合な full-PASS 主張 → 整合性 PASS'
Assert-Equal 'PASS' $rFullPass.Extract.AcceptanceVerdict 'Extract: Acceptance PASS'
Assert-Equal 'PASS' $rFullPass.Extract.T2bVerdict 'Extract: T2b PASS'
Assert-Equal 'PASS' $rFullPass.Extract.T7Verdict 'Extract: T7 PASS'

# --- (d) 未実施フラグの PASS 化 → INCONSISTENT_PASS -------------------------
$rT2bFake = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"T2b": { "Executed": false, "Verdict": "NOT_EXECUTED"', '"T2b": { "Executed": false, "Verdict": "PASS"'))
Assert-True (Test-HasFinding $rT2bFake.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b 未実施（Executed=false）の PASS 化 → INCONSISTENT_PASS（VELO-93 回帰要点）'
$rT7Fake = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"T7": { "Executed": false, "Verdict": "NOT_EXECUTED"', '"T7": { "Executed": false, "Verdict": "PASS"'))
Assert-True (Test-HasFinding $rT7Fake.Findings 'ERROR' 'INCONSISTENT_PASS') 'T7 未実施（Executed=false）の PASS 化 → INCONSISTENT_PASS（VELO-93 回帰要点）'
$rT2bFake2 = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"T2b": { "Executed": false, "Verdict": "NOT_EXECUTED"', '"T2b": { "Executed": true, "Verdict": "PASS"'))
Assert-True (Test-HasFinding $rT2bFake2.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが MultiConn 行なし（分散証跡欠落）→ INCONSISTENT_PASS'
$rT2bUnrecorded = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T2b": { "Executed": true', '"T2b": { "Executed": false'))
Assert-True (Test-HasFinding $rT2bUnrecorded.Findings 'ERROR' 'INCONSISTENT_PASS') 'MultiConn 行があるのに T2b.Executed=false → INCONSISTENT_PASS（実施したが未記録）'

# --- (b) T2b / T7 ブロック欠落 → ACCEPTANCE_SCHEMA --------------------------
$rNoT2b = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"T2b": {', '"T2bX": {'))
Assert-True (Test-HasFinding $rNoT2b.Findings 'ERROR' 'ACCEPTANCE_SCHEMA') 'Acceptance.T2b 欠落 → ACCEPTANCE_SCHEMA ERROR（VELO-93 回帰要点）'
$rNoT7 = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"T7": {', '"T7X": {'))
Assert-True (Test-HasFinding $rNoT7.Findings 'ERROR' 'ACCEPTANCE_SCHEMA') 'Acceptance.T7 欠落 → ACCEPTANCE_SCHEMA ERROR（VELO-93 回帰要点）'
$rNoIters = Test-VelocixVerifyArtifact -Text ($verifyFull.Replace('"Iterations": [', '"IterationsX": [').Replace('"IterationsX": [', '"Iterations": [], "IterationsX": ['))
Assert-True (Test-HasFinding $rNoIters.Findings 'ERROR' 'ACCEPTANCE_SCHEMA') 'Acceptance.Iterations 空 → ACCEPTANCE_SCHEMA ERROR'

# --- (a) 5 回未満を PASS にしない → INSUFFICIENT_RUNS -----------------------
$aggLine = '{ "Group": "Aggregate/ALL", "Mode": "Aggregate", "Nic": "ALL", "Direction": "Upload", "Count": 5, "Mean": 4.5, "Median": 4.5, "StdDev": 0.09, "Min": 4.4, "Max": 4.7, "CoV": 0.025, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true }'
$aggLineShort = $aggLine.Replace('"Count": 5', '"Count": 3').Replace('"RunsSufficient": true', '"RunsSufficient": false')
$rShortRuns = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($aggLine, $aggLineShort))
Assert-True (Test-HasFinding $rShortRuns.Findings 'ERROR' 'INSUFFICIENT_RUNS') '反復 3 < 5 回のまま Acceptance PASS → INSUFFICIENT_RUNS（VELO-93 回帰要点）'
$aggLineShortDur = $aggLine.Replace('"DurationSec": 30', '"DurationSec": 15').Replace('"DurationSufficient": true', '"DurationSufficient": false')
$rShortDur = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($aggLine, $aggLineShortDur))
Assert-True (Test-HasFinding $rShortDur.Findings 'ERROR' 'INSUFFICIENT_RUNS') '測定時間 15 秒 < 30 秒のまま PASS → INSUFFICIENT_RUNS'
$rIterLie = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Count": 5, "Mean": 4.5', '"Count": 3, "Mean": 4.5'))
Assert-True (Test-HasFinding $rIterLie.Findings 'ERROR' 'INCONSISTENT_PASS') 'Count=3 なのに RunsSufficient=true → INCONSISTENT_PASS（内部矛盾）'

# --- (c) CoV 閾値超過を PASS にしない → COV_THRESHOLD -----------------------
$rCovHigh = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"CoV": 0.025', '"CoV": 0.25'))
Assert-True (Test-HasFinding $rCovHigh.Findings 'ERROR' 'COV_THRESHOLD') 'CoV 0.25 > 0.10 のまま Acceptance PASS → COV_THRESHOLD（VELO-93 回帰要点）'
$rCovGate = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AggregateCoV": 0.02', '"AggregateCoV": 0.25'))
Assert-True (Test-HasFinding $rCovGate.Findings 'ERROR' 'COV_THRESHOLD') 'Gate.AggregateCoV=0.25 超過なのに CoV check PASS → COV_THRESHOLD'

# --- VELO-140: 最速単独 NIC 比と PASS 主張の突合 → RATIO_THRESHOLD ----------
$withRatio = { param($Fields) Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AggregateCoV": 0.02', "$Fields, `"AggregateCoV`": 0.02")) }
$r = & $withRatio '"AggregationRatioVsBest": 1.8, "AggregationRatioVsBestUnrounded": 1.7996'
Assert-True (Test-HasFinding $r.Findings 'ERROR' 'RATIO_THRESHOLD') '未丸めの比 1.7996 のまま PASS → RATIO_THRESHOLD'
$r = & $withRatio '"AggregationRatioVsBest": 1.8, "AggregationRatioVsBestUnrounded": 1.8'
Assert-Equal 0 $r.Findings.Count '未丸めの比 1.8 ちょうど → 指摘なし'
$r = & $withRatio '"AggregationRatioVsBest": null, "AggregationRatioVsBestUnrounded": null'
Assert-True (Test-HasFinding $r.Findings 'ERROR' 'RATIO_THRESHOLD') '比が算出不能（基準ゼロ）のまま PASS → RATIO_THRESHOLD'
foreach ($bps in '', '"BestSingleMeanBitsPerSecond": 400000, ') {
    $r = & $withRatio ($bps + '"BestSingleMeanGbps": 0, "AggregationRatioVsBest": 2, "AggregationRatioVsBestUnrounded": 2')
    Assert-Equal 0 $r.Findings.Count "新形式: 基準の表示だけが 0 で未丸めの比が有効 → 指摘なし（$bps）"
}
$r = & $withRatio '"BestSingleMeanBitsPerSecond": 0, "BestSingleMeanGbps": 0, "AggregationRatioVsBest": 2, "AggregationRatioVsBestUnrounded": 2'
Assert-True (Test-HasFinding $r.Findings 'ERROR' 'RATIO_THRESHOLD') '新形式: 未丸めの基準が 0 のまま PASS → RATIO_THRESHOLD'
$r = & $withRatio '"BestSingleMeanGbps": 0, "AggregationRatioVsBest": 4500'
Assert-True (Test-HasFinding $r.Findings 'ERROR' 'RATIO_THRESHOLD') '旧形式: 基準ゼロのまま PASS → RATIO_THRESHOLD'
$r = & $withRatio '"BestSingleMeanGbps": 2.373, "AggregationRatioVsBest": 1.999'
Assert-Equal 0 $r.Findings.Count '旧形式: 比 1.999 → 指摘なし（読み取り互換）'
$r = & $withRatio '"BestSingleMeanGbps": 2.5, "AggregationRatioVsBest": 1.8'
Assert-True (Test-HasFinding $r.Findings 'WARN' 'RATIO_ROUNDED') '旧形式: 丸め後の比が 1.8 → RATIO_ROUNDED（WARN）'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $r.Findings) '旧形式: RATIO_ROUNDED だけでは FAIL にしない'

# --- (e) Gate.Checks の内部矛盾 → INCONSISTENT_CHECK ------------------------
$rCheckLie = Test-VelocixVerifyArtifact -Text ($verifyGood.Replace('"Pass": true, "Result": "PASS", "Detail": "0.02"', '"Pass": false, "Result": "PASS", "Detail": "0.02"'))
Assert-True (Test-HasFinding $rCheckLie.Findings 'ERROR' 'INCONSISTENT_CHECK') 'Checks の Result=PASS / Pass=false → INCONSISTENT_CHECK（VELO-93 回帰要点）'

# --- Acceptance PASS の中核整合 ----------------------------------------------
$rGateFail = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Evaluated": true, "Verdict": "PASS"', '"Evaluated": true, "Verdict": "FAIL"'))
Assert-True (Test-HasFinding $rGateFail.Findings 'ERROR' 'INCONSISTENT_PASS') 'Gate FAIL なのに Acceptance PASS → INCONSISTENT_PASS'
$rReasons = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Reasons": []', '"Reasons": ["T7 未実施"]'))
Assert-True (Test-HasFinding $rReasons.Findings 'ERROR' 'INCONSISTENT_PASS') 'Reasons 非空なのに Acceptance PASS → INCONSISTENT_PASS'
$rT7NoEvidence = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ResumedAt": "2026-12-24T09:00:00"', '"ResumedAtX": "2026-12-24T09:00:00"'))
Assert-True (Test-HasFinding $rT7NoEvidence.Findings 'ERROR' 'MISSING_FIELD') 'T7 PASS で Evidence.ResumedAt 欠落 → MISSING_FIELD'
$rT7SendFail = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"SendCheck": "PASS" }, "Notes"', '"SendCheck": "FAIL" }, "Notes"'))
Assert-True (Test-HasFinding $rT7SendFail.Findings 'ERROR' 'INCONSISTENT_PASS') 'T7 PASS で Resend.SendCheck=FAIL → INCONSISTENT_PASS'

# --- T2b PASS の反復不足（Runs < 3）→ INSUFFICIENT_RUNS ----------------------
$rT2bShort = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Runs": 3, "RequiredRuns": 3', '"Runs": 2, "RequiredRuns": 3'))
Assert-True (Test-HasFinding $rT2bShort.Findings 'ERROR' 'INSUFFICIENT_RUNS') 'T2b PASS だが Runs=2 < 3 → INSUFFICIENT_RUNS（VELO-93 回帰要点）'

# --- VELO-334: T2b PASS エビデンスの厳密検証（IPv4 書式 / JSON 真偽値 / 数値）------
# 保存済みエビデンスの不正値は素通りさせない。再現パターン 3 種（main 6109b45 で再現済み）:
#   (1) bad-ipv4 等の不正 IPv4 を候補 NIC / PerNic / 接続レコード一貫して不正値
#       → 旧実装は文字列一致のみで素通りしていた。
#   (2) MultiConn 行の AllConnectionsCarried を JSON 文字列 "false" に
#       → 旧実装は [bool]"false" = $true となり素通りしていた。
#   (3) Acceptance.T2b.DurationSec に解析不能値 "bad"
#       → 旧実装は [double] キャストで例外を送出し finding を返していなかった。
# フィクスチャは内部整合な full-PASS 主張への .Replace 変形で突く（VELO-93 回帰と同じ方針）。

# (1) IPv4 書式: 厳密点字四つ組み（0-255・先頭 0 禁止・空白なし・4 parts）
$rBadIp = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('192.168.1.10', 'bad-ipv4'))
Assert-Equal 18 @($rBadIp.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'bad-ipv4 を候補/PerNic/接続レコード一貫して不正 → ERROR 18 件（MultiConn 行あたり候補 1 + PerNic 1 + BindIp 4 × 3 行）'
Assert-True (Test-HasFinding $rBadIp.Findings 'ERROR' 'INCONSISTENT_PASS') 'IPv4 書式違反 → INCONSISTENT_PASS（VELO-334 回帰要点）'
# BindIp のみ不正（候補側は有効）: 書式検査と候補不一致検査が同時に発火する
$rBindBad = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"BindIp": "192.168.1.11"', '"BindIp": "192.168.1.999"'))
Assert-True (Test-HasFinding $rBindBad.Findings 'ERROR' 'INCONSISTENT_PASS') 'BindIp=192.168.1.999（octet 256 超）で候補側が有効 → ERROR（書式 + 候補不一致）'

# Test-ArtifactStrictIPv4 の直接ユニット検査（ IPAddress.TryParse を使わない決定論的な実装）
foreach ($okIp in '192.168.1.10', '0.0.0.0', '255.255.255.255', '10.0.0.1') {
    Assert-True (Test-ArtifactStrictIPv4 -Value $okIp) "Test-ArtifactStrictIPv4 有効形式を受理: $okIp"
}
foreach ($badIp in 'bad-ipv4', '', '192.168.1.256', '0192.168.1.10', '192.168.01.10', '192.168.1', '192.168.1.1.1', ' 192.168.1.10', '192.168.1.10 ', '192.168.1.-10') {
    Assert-True (-not (Test-ArtifactStrictIPv4 -Value $badIp)) "Test-ArtifactStrictIPv4 不正形式を拒否: '$badIp'"
}
Assert-True (-not (Test-ArtifactStrictIPv4 -Value $null)) 'Test-ArtifactStrictIPv4 は $null を拒否'
Assert-True (-not (Test-ArtifactStrictIPv4 -Value 12345)) 'Test-ArtifactStrictIPv4 は非文字列（int）を拒否'

# (2) JSON 真偽値の厳密性: boolean の true のみ受理（文字列や JSON false は通さない）
$rStrFalse = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllConnectionsCarried": true, "ConnectionDistribution', '"AllConnectionsCarried": "false", "ConnectionDistribution'))
Assert-Equal 3 @($rStrFalse.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn AllConnectionsCarried="false"（文字列）→ ERROR 3 件（[bool]"false"=$true の穴を塞いだ、VELO-334 回帰要点）'
$rJsonFalse = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllConnectionsCarried": true, "ConnectionDistribution', '"AllConnectionsCarried": false, "ConnectionDistribution'))
Assert-Equal 3 @($rJsonFalse.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn AllConnectionsCarried=false（JSON boolean false）→ ERROR 3 件（true のみ受理）'
$rStrTrue = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllPositive": true', '"AllPositive": "true"'))
Assert-Equal 3 @($rStrTrue.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'ConnectionDistribution.AllPositive="true"（文字列）→ ERROR 3 件'

# (3) 数値: 解析不能値は例外を投げず ERROR finding にする。数値文字列は受理する
#     （MinSentRatio の Get-VelocixNumericOrNull 扱いですり合わせ）。
$rDurBadThrew = $false
$rDurBad = $null
try {
    $rDurBad = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": "bad"'))
}
catch {
    $rDurBadThrew = $true
}
Assert-True (-not $rDurBadThrew) 'DurationSec="bad" → 例外を送出しない（旧実装は [double] キャストで投げていた）'
Assert-Equal 1 @($rDurBad.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'DurationSec="bad" → ERROR 1 件（数値検証の失敗を finding で報告）'
$rDurStr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": "30"'))
Assert-Equal 0 $rDurStr.Findings.Count 'DurationSec="30"（数値文字列）→ finding なし（MinSentRatio と同じく数値文字列は受理）'
$rRunsBad = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Runs": 3, "RequiredRuns": 3', '"Runs": "bad", "RequiredRuns": 3'))
Assert-Equal 1 @($rRunsBad.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b Runs="bad" → ERROR 1 件（例外なし・Runs と行数の突合はスキップ）'
$rNicBad = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"NicCount": 2, "RequiredNicCount": 2', '"NicCount": "bad", "RequiredNicCount": 2'))
Assert-Equal 4 @($rNicBad.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b NicCount="bad" → ERROR 4 件（ブロック 1 + MultiConn 行あたり 3）'
$rConnErrBad = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionErrors": 0, "AllConnectionsCarried": true, "ConnectionDistribution', '"ConnectionErrors": "bad", "AllConnectionsCarried": true, "ConnectionDistribution'))
Assert-Equal 6 @($rConnErrBad.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn ConnectionErrors="bad" → ERROR 6 件（行レベル 3 + 接続レコード突合 3）'

# (4) VELO-334 独立レビュー指摘（Codex-win）: 単一要素 JSON 配列と非数値文字列の通し穴
#     修正前の穴: Get-ArtifactJsonField は単一要素配列をアンラップするため [true] が
#     厳密 bool 検査を素通りし、Get-VelocixNumericOrNull は配列を文字列化して
#     [double]::TryParse が "NaN"/"Infinity" も受理するため、固定基準（30 秒 / 0.9）を
#     素通りした。修正後は Get-ArtifactRawField（配列を素のまま返す）で取得し、
#     Get-ArtifactFiniteNumberOrNull が配列・NaN・Infinity を $null にする。
#     注意: Edit-T2bFixture は JSON 再シリアライズで単一要素配列を潰すため、
#     この節はフィクスチャの文字列置換（.Replace — 全 occurrence 置換）で変異を作る。

# T2b.Executed = [true]: 厳密 bool 検査を素通りできない → primary（T2b 検査）と
# 行ループ外 secondary（MultiConn 行と Executed フラグの整合）の 2 件を検出。
$rArrExec = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T2b": { "Executed": true', '"T2b": { "Executed": [true]'))
Assert-Equal 2 @($rArrExec.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b.Executed=[true] → ERROR 2 件（単一要素配列アンラップで厳密 bool を素通りできない — primary + secondary）'
Assert-True (Test-HasFinding $rArrExec.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b.Executed=[true] → INCONSISTENT_PASS（PASS 主張と矛盾）'

# MultiConn 行 AllConnectionsCarried = [true]（3 行すべて）: 行ごとの厳密 bool 検査で 3 件。
$rArrCarried = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllConnectionsCarried": true, "ConnectionDistribution', '"AllConnectionsCarried": [true], "ConnectionDistribution'))
Assert-Equal 3 @($rArrCarried.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn 行 AllConnectionsCarried=[true] x3 → ERROR 3 件（配列アンラップの穴を塞いだ）'
Assert-True (Test-HasFinding $rArrCarried.Findings 'ERROR' 'INCONSISTENT_PASS') 'MultiConn 行 AllConnectionsCarried=[true] → INCONSISTENT_PASS'

# MultiConn 行 ConnectionDistribution.AllPositive = [true]（3 行すべて）: 同上 3 件。
$rArrAllPos = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllPositive": true', '"AllPositive": [true]'))
Assert-Equal 3 @($rArrAllPos.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn 行 AllPositive=[true] x3 → ERROR 3 件'
Assert-True (Test-HasFinding $rArrAllPos.Findings 'ERROR' 'INCONSISTENT_PASS') 'MultiConn 行 AllPositive=[true] → INCONSISTENT_PASS'

# VELO-335: ConnectionDistribution は JSON オブジェクトだけを受け入れる。値を丸ごと置き換え、
# 3 行それぞれで形状と Count の 2 件を検出する（例外なし）。8 要素の配列は、配列自身の
# Count が接続数 8 と一致しても通さない。
$distributionPattern = '"ConnectionDistribution": (\{[^{}]*\})'
$distributionObject = [regex]::Match($verifyFullPass, $distributionPattern).Groups[1].Value
Assert-Equal 3 ([regex]::Matches($verifyFullPass, $distributionPattern).Count) 'VELO-335: 変形の対象は MultiConn 3 行'
$distributionCases = [ordered]@{
    '単一要素配列'       = "[$distributionObject]"
    '8 要素の配列'       = '[' + ((@($distributionObject) * 8) -join ', ') + ']'
    '入れ子の配列'       = "[[$distributionObject]]"
    '空配列'             = '[]'
    'null だけの配列'    = '[null]'
    'null'               = 'null'
    '文字列'             = '"bad"'
    '数値'               = '8'
    '真偽値'             = 'true'
}
foreach ($case in $distributionCases.GetEnumerator()) {
    $text = $verifyFullPass.Replace("""ConnectionDistribution"": $distributionObject", """ConnectionDistribution"": $($case.Value)")
    $caught = $null
    $errors = @()
    try { $errors = @((Test-VelocixVerifyArtifact -Text $text).Findings | Where-Object { $_.Level -eq 'ERROR' -and $_.Code -eq 'INCONSISTENT_PASS' }) }
    catch { $caught = $_.Exception.Message }
    Assert-Equal $null $caught "VELO-335: ConnectionDistribution=$($case.Key) → 例外なし"
    Assert-Equal 3 @($errors | Where-Object { $_.Message -match 'ConnectionDistribution is not a JSON object' }).Count "VELO-335: ConnectionDistribution=$($case.Key) → 形状の ERROR 3 件"
    Assert-Equal 3 @($errors | Where-Object { $_.Message -match "ConnectionDistribution\.Count='' disagrees" }).Count "VELO-335: ConnectionDistribution=$($case.Key) → Count を読み取らず ERROR 3 件"
    Assert-Equal 6 $errors.Count "VELO-335: ConnectionDistribution=$($case.Key) → ERROR は計 6 件"
}
# 正常なオブジェクトは通り、中身の照合（AllPositive / Count）も従来どおり働く
Assert-Equal 0 (Test-VelocixVerifyArtifact -Text $verifyFullPass).Findings.Count 'VELO-335: 正常なオブジェクト → finding 0'
$rDistFalse = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllPositive": true', '"AllPositive": false'))
Assert-Equal 3 @($rDistFalse.Findings | Where-Object { $_.Message -match 'AllPositive is not strictly true' }).Count 'VELO-335: オブジェクトの AllPositive=false → ERROR 3 件'
$rDistCount = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionDistribution": { "Count": 8', '"ConnectionDistribution": { "Count": 7'))
Assert-Equal 3 @($rDistCount.Findings | Where-Object { $_.Message -match "ConnectionDistribution\.Count='7' disagrees" }).Count 'VELO-335: オブジェクトの Count=7 → ERROR 3 件'
$rDistEmpty = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($distributionObject, '{}'))
Assert-Equal 3 @($rDistEmpty.Findings | Where-Object { $_.Message -match 'AllPositive is not strictly true' }).Count 'VELO-335: 空のオブジェクト → 形状ではなく AllPositive の ERROR 3 件'

# T2b DurationSec = "NaN" / "Infinity" / [30]: [double]::TryParse が受理する非数値と
# 配列を、欠落・不正値と同じく固定基準（>= 30 秒）未充足の ERROR 1 件で検出。
$rDurNan = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": "NaN"'))
Assert-Equal 1 @($rDurNan.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b DurationSec="NaN" → ERROR 1 件（NaN は有限数でない — TryParse の穴を塞いだ）'
$rDurInf = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": "Infinity"'))
Assert-Equal 1 @($rDurInf.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b DurationSec="Infinity" → ERROR 1 件'
$rDurArr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": [30]'))
Assert-Equal 1 @($rDurArr.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b DurationSec=[30] → ERROR 1 件（単一要素配列アンラップで素通りできない）'

# MultiConn 行 DurationSec = "NaN" / [30]: 行ごとの下限突合で 3 件検出。
$rRowDurNan = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Streams": 8, "DurationSec": 30', '"Streams": 8, "DurationSec": "NaN"'))
Assert-Equal 3 @($rRowDurNan.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn 行 DurationSec="NaN" x3 → ERROR 3 件'
$rRowDurArr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Streams": 8, "DurationSec": 30', '"Streams": 8, "DurationSec": [30]'))
Assert-Equal 3 @($rRowDurArr.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'MultiConn 行 DurationSec=[30] x3 → ERROR 3 件'

# T2b MinSentRatio = "Infinity" / [0.9]: 固定基準 0.9（条件 7）の欠落・未充足と同じ
# 規約で ERROR 1 件。数値文字列 "0.9" は従来どおり受理する。
$rRatioInf = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MinSentRatio": 0.9, "ServerIp"', '"MinSentRatio": "Infinity", "ServerIp"'))
Assert-Equal 1 @($rRatioInf.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b MinSentRatio="Infinity" → ERROR 1 件（Infinity は有限数でない）'
$rRatioArr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MinSentRatio": 0.9, "ServerIp"', '"MinSentRatio": [0.9], "ServerIp"'))
Assert-Equal 1 @($rRatioArr.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count 'T2b MinSentRatio=[0.9] → ERROR 1 件（配列アンラップの穴を塞いだ）'
$rRatioStr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MinSentRatio": 0.9, "ServerIp"', '"MinSentRatio": "0.9", "ServerIp"'))
Assert-Equal 0 $rRatioStr.Findings.Count 'T2b MinSentRatio="0.9"（数値文字列）→ finding なし（有限数の文字列は受理）'

# ---------------------------------------------------------------------------
# VELO-93 独立レビュー修正の回帰（Claude-mac レビュー指摘 1〜6 + 軽微項目）
#   共通方針: バリデーターは成果物の自己申告値を信用せず、固定基準値
#   （5/3 回・30 秒・CoV 0.10・2 NIC・4 接続/NIC — VALIDATION_PLAN §3.2/§3.3）
#   で判定する。偽 PASS の道をふさぐ。
# ---------------------------------------------------------------------------

# (レビュー 1) Acceptance PASS に T2b / T7 の PASS を必須化
$rAccT2bNe = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T2b": { "Executed": true, "Verdict": "PASS"', '"T2b": { "Executed": true, "Verdict": "NOT_EXECUTED"'))
Assert-True (Test-HasFinding $rAccT2bNe.Findings 'ERROR' 'INCONSISTENT_PASS') 'Acceptance PASS なのに T2b NOT_EXECUTED → INCONSISTENT_PASS（レビュー 1）'
$rAccT7Ne = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T7": { "Executed": true, "Verdict": "PASS"', '"T7": { "Executed": true, "Verdict": "NOT_EXECUTED"'))
Assert-True (Test-HasFinding $rAccT7Ne.Findings 'ERROR' 'INCONSISTENT_PASS') 'Acceptance PASS なのに T7 NOT_EXECUTED → INCONSISTENT_PASS（レビュー 1）'
$rAccT7Missing = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T7": { "Executed": true', '"T7X": { "Executed": true'))
Assert-True (Test-HasFinding $rAccT7Missing.Findings 'ERROR' 'ACCEPTANCE_SCHEMA') 'T7 ブロック欠落 + Acceptance PASS → ACCEPTANCE_SCHEMA（レビュー 1 — 欠落も PASS 不可）'

# (レビュー 2) 固定基準値 — 実行時パラメータの緩和（-MaxCoV 0.5 等）で判定を緩めない
$rRelaxed = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MaxCoV": 0.10', '"MaxCoV": 0.5').Replace('"CoV": 0.025', '"CoV": 0.25'))
Assert-True (Test-HasFinding $rRelaxed.Findings 'ERROR' 'COV_THRESHOLD') 'MaxCoV を 0.5 に緩和した成果物の CoV 0.25 → COV_THRESHOLD（固定 0.10 で判定 — レビュー 2）'
Assert-True (Test-HasFinding $rRelaxed.Findings 'WARN' 'THRESHOLD_RELAXED') '自己申告 MaxCoV ≠ 固定基準 → THRESHOLD_RELAXED WARN（情報）'
$rRunsMismatch = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Runs": 3, "RequiredRuns": 3', '"Runs": 4, "RequiredRuns": 3'))
Assert-True (Test-HasFinding $rRunsMismatch.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b.Runs=4 ≠ Results の MultiConn 行数 3 → INCONSISTENT_PASS（レビュー 2 — ブロックと実証跡の突合）'
$rModeGap = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Group": "Single/Ethernet", "Mode": "Single"', '"Group": "Single/Ethernet", "Mode": "SingleX"').Replace('"Group": "Single/Ethernet 2", "Mode": "Single"', '"Group": "Single/Ethernet 2", "Mode": "SingleX"'))
Assert-True (Test-HasFinding $rModeGap.Findings 'ERROR' 'INCONSISTENT_PASS') 'Parameters.Mode=Both なのに Iterations に Single グループなし → INCONSISTENT_PASS（レビュー 2 — グループ網羅）'

# (レビュー 3) T2b criteria（固定値）+ MultiConn 行の必須フィールド
$rConnLow = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 2, "DurationSec": 30'))
Assert-True (Test-HasFinding $rConnLow.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが ConnectionsPerNic=2 < 4 → INCONSISTENT_PASS（レビュー 3 — 通常実行の偽 PASS）'
$rDurLow = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"ConnectionsPerNic": 4, "DurationSec": 30', '"ConnectionsPerNic": 4, "DurationSec": 10'))
Assert-True (Test-HasFinding $rDurLow.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが DurationSec=10 < 30 → INCONSISTENT_PASS（レビュー 3）'
$rNicLow = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"NicCount": 2, "RequiredNicCount": 2', '"NicCount": 1, "RequiredNicCount": 2'))
Assert-True (Test-HasFinding $rNicLow.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが NicCount=1 < 2 → INCONSISTENT_PASS（レビュー 3）'
$perNicFull = '"PerNic": [ { "Nic": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 }, { "Nic": "Ethernet 2", "ifIndex": 13, "IPv4": "192.168.1.11", "Connections": 4, "SendCheck": "PASS", "AppMB": 14.31 } ]'
$rPerNicOne = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($perNicFull, '"PerNic": [ { "Nic": "Ethernet", "ifIndex": 12, "IPv4": "192.168.1.10", "Connections": 8, "SendCheck": "PASS", "AppMB": 28.61 } ]'))
Assert-True (Test-HasFinding $rPerNicOne.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが PerNic が 1 NIC のみ（接続集中）→ INCONSISTENT_PASS（レビュー 3）'
$rNoCarried = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"AllConnectionsCarried": true, "ConnectionDistribution"', '"ConnectionDistribution"'))
Assert-True (Test-HasFinding $rNoCarried.Findings 'ERROR' 'INCONSISTENT_PASS') 'MultiConn 行に AllConnectionsCarried フィールド欠落 → INCONSISTENT_PASS（レビュー 3 — 欠落を黙って通さない）'

# (レビュー 4) T7 Evidence の再検証（Get-T7EvidenceOutcome と記録 verdict の突合）
$rNicLost = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"NicsAfter": ["Ethernet", "Ethernet 2"], "Missing": []', '"NicsAfter": ["Ethernet"], "Missing": []'))
Assert-True (Test-HasFinding $rNicLost.Findings 'ERROR' 'INCONSISTENT_PASS') '復帰後 NIC 消失（2→1 + Missing:[]）で T7 PASS 記録 → INCONSISTENT_PASS（レビュー 4 — 再検証の検出）'
$rStrBool = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Ok": true, "NicsBefore"', '"Ok": "false", "NicsBefore"'))
Assert-True (Test-HasFinding $rStrBool.Findings 'ERROR' 'INCONSISTENT_PASS') 'Redetect.Ok="false"（文字列）で T7 PASS 記録 → INCONSISTENT_PASS（レビュー 4 — 厳密 bool + 再検証）'

# (軽微項目) Basis の Checks 数値化（".Count" リテラル出力の修正）
Assert-True ($rFullPass.Extract.Basis -match 'Checks=4') 'Basis: Checks は数値（4）— ".Count" リテラルではない（軽微項目）'
Assert-True (-not ($rFullPass.Extract.Basis -match 'Checks=4\.Count')) 'Basis: "Checks=4.Count" のようなリテラル混入なし（軽微項目）'

# ---------------------------------------------------------------------------
# VELO-93 再レビュー修正の回帰（Claude-mac 再レビュー — 必須 1・必須 2 + 推奨項目）
#   必須 1: 緩和された実行時しきい値（-MinAggregationRatio / -MinSentRatio）に
#           支えられた PASS 主張を ERROR（RELAXED_THRESHOLD_PASS）化する。
#   必須 2: T7 NicsBefore の空 / 1 本は Get-T7EvidenceOutcome 側（INVALID /
#           PARTIAL）で塞ぎ、再検証の突合 ERROR が記録 PASS を弾く。
#   推奨:   Executed 厳密 bool / MultiConn 行 DurationSec 突合 /
#           Iterations の Count と Results 行数の突合 / Single 群の候補 NIC
#           カバー。
# ---------------------------------------------------------------------------

# (必須 1) 緩和された MinAggregationRatio に支えられた PASS 主張 → ERROR
$rRelaxedAgg = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MinAggregationRatio": 1.8', '"MinAggregationRatio": 1.0'))
Assert-True (Test-HasFinding $rRelaxedAgg.Findings 'WARN' 'THRESHOLD_RELAXED') 'Parameters.MinAggregationRatio=1.0 < 固定 1.8 → THRESHOLD_RELAXED WARN（必須 1）'
Assert-True (Test-HasFinding $rRelaxedAgg.Findings 'ERROR' 'RELAXED_THRESHOLD_PASS') '緩和された MinAggregationRatio=1.0 のまま Gate PASS → RELAXED_THRESHOLD_PASS ERROR（必須 1 — 実行時ノブでの受入緩和なし）'
# PASS 主張のない成果物（Gate NOT_EVALUATED・Acceptance なし）→ WARN のみ
$relaxedNoPass = @'
{
  "GeneratedAt": "2026-12-24T10:00:00",
  "Parameters": { "Mode": "Single", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 1, "Reverse": false, "MinSentRatio": 0.5 },
  "Candidates": [],
  "Gate": { "Evaluated": false, "Verdict": "NOT_EVALUATED", "Checks": [], "CandidateNicCount": 1, "SendCheckCounts": null, "RunsComplete": false },
  "Results": []
}
'@
$rRelaxedNoPass = Test-VelocixVerifyArtifact -Text $relaxedNoPass
Assert-True (Test-HasFinding $rRelaxedNoPass.Findings 'WARN' 'THRESHOLD_RELAXED') '緩和しきい値 + PASS 主張なし → THRESHOLD_RELAXED WARN（必須 1 — 情報）'
Assert-True (-not (Test-HasFinding $rRelaxedNoPass.Findings 'ERROR' 'RELAXED_THRESHOLD_PASS')) '緩和しきい値 + PASS 主張なし → RELAXED_THRESHOLD_PASS ERROR なし（ truthful な「未達」記録は ERROR にしない）'
# 緩和された MinSentRatio に支えられた T2b / Acceptance PASS → ERROR
$rRelaxedSent = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MaxCoV": 0.10, "MinSentRatio": 0.9', '"MaxCoV": 0.10, "MinSentRatio": 0.5'))
Assert-True (Test-HasFinding $rRelaxedSent.Findings 'WARN' 'THRESHOLD_RELAXED') 'Parameters.MinSentRatio=0.5 < 固定 0.9 → THRESHOLD_RELAXED WARN（必須 1）'
Assert-True (Test-HasFinding $rRelaxedSent.Findings 'ERROR' 'RELAXED_THRESHOLD_PASS') '緩和された MinSentRatio=0.5 のまま T2b / Acceptance PASS → RELAXED_THRESHOLD_PASS ERROR（必須 1 — 条件 7）'

# ---------------------------------------------------------------------------
# VELO-337: Parameters.MinSentRatio の型と有限性。有限数でない値に依拠する PASS は
# ERROR 1 件、PASS 主張がなければ WARN 1 件。T2b 側の MinSentRatio は 0.9 のまま。
# ---------------------------------------------------------------------------
$paramRatio = '"MaxCoV": 0.10, "MinSentRatio": 0.9'
Assert-True ($verifyFullPass.Contains($paramRatio)) 'VELO-337: フィクスチャに置換対象の Parameters.MinSentRatio がある'
$noPassRatio = '"Reverse": false, "MinSentRatio": 0.5'
Assert-True ($relaxedNoPass.Contains($noPassRatio)) 'VELO-337: PASS 主張なしのフィクスチャに置換対象がある'
$invalidRatios = @(
    'NaN', '"NaN"', 'Infinity', '"Infinity"', '-Infinity', '"-Infinity"',
    '[0.9]', '[[0.9]]', '[0.5]', '[0.9, 0.9]', '["0.9"]', '[]', '{}', 'true', '"abc"', '""', '"0,9"', 'null'
)
foreach ($value in $invalidRatios) {
    $caught = $null
    $found = @()
    $foundNoPass = @()
    try {
        $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($paramRatio, """MaxCoV"": 0.10, ""MinSentRatio"": $value"))).Findings)
        $foundNoPass = @((Test-VelocixVerifyArtifact -Text ($relaxedNoPass.Replace($noPassRatio, """Reverse"": false, ""MinSentRatio"": $value"))).Findings)
    }
    catch { $caught = $_.Exception.Message }
    Assert-Equal $null $caught "VELO-337: Parameters.MinSentRatio=$value → 例外なし"
    Assert-Equal 'ERROR/INCONSISTENT_PASS' (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-337: Parameters.MinSentRatio=$value + PASS → ERROR 1 件のみ"
    Assert-Equal 1 @($found | Where-Object { $_.Message -match 'Parameters\.MinSentRatio=.*is not a single finite number' }).Count "VELO-337: Parameters.MinSentRatio=$value → 指摘が対象フィールドを示す"
    Assert-Equal 'WARN/ACCEPTANCE_MISSING,WARN/THRESHOLD_INVALID' (@($foundNoPass | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-337: Parameters.MinSentRatio=$value + PASS 主張なし → 旧スキーマの WARN に WARN 1 件を追加"
}
# 固定基準以上の有限数（数値文字列を含む）は指摘なし、緩和した有限数は従来の 2 件
foreach ($value in '0.9', '0.95', '1', '"0.9"') {
    $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($paramRatio, """MaxCoV"": 0.10, ""MinSentRatio"": $value"))).Findings)
    Assert-Equal 0 $found.Count "VELO-337: Parameters.MinSentRatio=$value → finding なし"
}
foreach ($value in '0.5', '"0.5"', '0', '-1') {
    $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($paramRatio, """MaxCoV"": 0.10, ""MinSentRatio"": $value"))).Findings)
    Assert-Equal 'WARN/THRESHOLD_RELAXED,ERROR/RELAXED_THRESHOLD_PASS' (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-337: Parameters.MinSentRatio=$value → 従来の緩和 WARN と PASS 拒否 ERROR"
}
# 欠落は従来どおり指摘しない（PASS 主張の有無を問わない）
Assert-Equal 0 (Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($paramRatio, '"MaxCoV": 0.10'))).Findings.Count 'VELO-337: Parameters.MinSentRatio 欠落 + PASS → finding なし（互換性）'
Assert-Equal 'ACCEPTANCE_MISSING' (@((Test-VelocixVerifyArtifact -Text ($relaxedNoPass.Replace($noPassRatio, '"Reverse": false'))).Findings | ForEach-Object { $_.Code }) -join ',') 'VELO-337: Parameters.MinSentRatio 欠落 + PASS 主張なし → 旧スキーマの WARN のみ（互換性）'
# PASS 主張が Gate / T2b / Acceptance のどれか 1 つだけでも ERROR になる
$ratioNan = $verifyFullPass.Replace($paramRatio, '"MaxCoV": 0.10, "MinSentRatio": "NaN"')
$claimCases = [ordered]@{
    'Gate'                  = @('PASS', 'PARTIAL', 'PARTIAL')
    'Gate (PASS_WITH_NOTE)' = @('PASS_WITH_NOTE', 'PARTIAL', 'PARTIAL')
    'T2b'                   = @('PARTIAL', 'PASS', 'PARTIAL')
    'Acceptance'            = @('PARTIAL', 'PARTIAL', 'PASS')
    'なし'                  = @('PARTIAL', 'PARTIAL', 'PARTIAL')
}
foreach ($case in $claimCases.GetEnumerator()) {
    $json = $ratioNan | ConvertFrom-Json
    $json.Gate.Verdict = $case.Value[0]
    $json.Acceptance.T2b.Verdict = $case.Value[1]
    $json.Acceptance.Verdict = $case.Value[2]
    $found = @((Test-VelocixVerifyArtifact -Text ($json | ConvertTo-Json -Depth 20)).Findings | Where-Object { $_.Message -match 'Parameters\.MinSentRatio=' })
    $expected = if ($case.Key -eq 'なし') { 'WARN/THRESHOLD_INVALID' } else { 'ERROR/INCONSISTENT_PASS' }
    Assert-Equal $expected (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-337: PASS 主張=$($case.Key) → $expected"
}

# ---------------------------------------------------------------------------
# VELO-338: 合算比と静寂しきい値 2 項目も MinSentRatio と同じ規約で検証する。ただし T2b は
# これらを使わないため、T2b だけの PASS 主張は WARN にとどまる（緩和時の既存判定と同じ）。
# ---------------------------------------------------------------------------
$thresholdCases = @(
    @{ Name = 'MinAggregationRatio'; Current = '1.8'; Valid = @('1.8', '1.80001', '2', '"1.8"'); Relaxed = @('1.79999', '1', '"1.0"', '0', '-1') }
    @{ Name = 'QuietThresholdMB'; Current = '1.0'; Valid = @('1.0', '0.99999', '0', '-1', '"1.0"'); Relaxed = @('1.00001', '100000', '"2"') }
    @{ Name = 'QuietRelativePercent'; Current = '0.5'; Valid = @('0.5', '0.49999', '0', '-1', '"0.5"'); Relaxed = @('0.50001', '100', '"1"') }
)
foreach ($threshold in $thresholdCases) {
    $name = $threshold.Name
    $current = $threshold.Current
    $field = """$name"": $current"
    Assert-Equal 1 ([regex]::Matches($verifyFullPass, [regex]::Escape($field)).Count) "VELO-338: 変形の対象は Parameters.$name の 1 箇所"
    $invalidValues = @(
        'NaN', '"NaN"', 'Infinity', '"Infinity"', '-Infinity', '"-Infinity"',
        "[$current]", "[[$current]]", "[$current, $current]", "[""$current""]", '[]', '{}', 'true', 'false', '"abc"', '""', '"1,8"', 'null'
    )
    foreach ($value in $invalidValues) {
        $caught = $null
        $found = @()
        $foundNoPass = @()
        try {
            $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($field, """$name"": $value"))).Findings)
            $foundNoPass = @((Test-VelocixVerifyArtifact -Text ($relaxedNoPass.Replace($noPassRatio, """Reverse"": false, ""$name"": $value"))).Findings)
        }
        catch { $caught = $_.Exception.Message }
        Assert-Equal $null $caught "VELO-338: Parameters.$name=$value → 例外なし"
        Assert-Equal 'ERROR/INCONSISTENT_PASS' (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-338: Parameters.$name=$value + PASS → ERROR 1 件のみ"
        Assert-Equal 1 @($found | Where-Object { $_.Message -match "Parameters\.$name=.*is not a single finite number" }).Count "VELO-338: Parameters.$name=$value → 指摘が対象フィールドを示す"
        Assert-Equal 'WARN/ACCEPTANCE_MISSING,WARN/THRESHOLD_INVALID' (@($foundNoPass | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-338: Parameters.$name=$value + PASS 主張なし → 旧スキーマの WARN に WARN 1 件を追加"
    }
    foreach ($value in $threshold.Valid) {
        $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($field, """$name"": $value"))).Findings)
        Assert-Equal 0 $found.Count "VELO-338: Parameters.$name=$value → finding なし"
    }
    foreach ($value in $threshold.Relaxed) {
        $found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace($field, """$name"": $value"))).Findings)
        Assert-Equal 'WARN/THRESHOLD_RELAXED,ERROR/RELAXED_THRESHOLD_PASS' (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-338: Parameters.$name=$value → 従来の緩和 WARN と PASS 拒否 ERROR"
        $foundNoPass = @((Test-VelocixVerifyArtifact -Text ($relaxedNoPass.Replace($noPassRatio, """Reverse"": false, ""$name"": $value"))).Findings)
        Assert-Equal 'WARN/ACCEPTANCE_MISSING,WARN/THRESHOLD_RELAXED' (@($foundNoPass | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-338: Parameters.$name=$value + PASS 主張なし → 従来の緩和 WARN のみ"
    }
    # 欠落は従来どおり指摘しない（PASS 主張なしの欠落は VELO-337 の検査が 4 項目とも欠いた形で確認済み）
    $json = $verifyFullPass | ConvertFrom-Json
    $json.Parameters.PSObject.Properties.Remove($name)
    Assert-Equal 0 (Test-VelocixVerifyArtifact -Text ($json | ConvertTo-Json -Depth 20)).Findings.Count "VELO-338: Parameters.$name 欠落 + PASS → finding なし（互換性）"
    foreach ($case in $claimCases.GetEnumerator()) {
        $json = $verifyFullPass.Replace($field, """$name"": ""NaN""") | ConvertFrom-Json
        $json.Gate.Verdict = $case.Value[0]
        $json.Acceptance.T2b.Verdict = $case.Value[1]
        $json.Acceptance.Verdict = $case.Value[2]
        $found = @((Test-VelocixVerifyArtifact -Text ($json | ConvertTo-Json -Depth 20)).Findings | Where-Object { $_.Message -match "Parameters\.$name=" })
        $expected = if (@('T2b', 'なし') -contains $case.Key) { 'WARN/THRESHOLD_INVALID' } else { 'ERROR/INCONSISTENT_PASS' }
        Assert-Equal $expected (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') "VELO-338: $name=NaN / PASS 主張=$($case.Key) → $expected"
    }
}
# 静寂しきい値の一方が不正、他方が緩和でも、両方を診断する
$found = @((Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"QuietThresholdMB": 1.0, "QuietRelativePercent": 0.5', '"QuietThresholdMB": "NaN", "QuietRelativePercent": 100'))).Findings)
Assert-Equal 'ERROR/INCONSISTENT_PASS,WARN/THRESHOLD_RELAXED,ERROR/RELAXED_THRESHOLD_PASS' (@($found | ForEach-Object { "$($_.Level)/$($_.Code)" }) -join ',') 'VELO-338: 静寂しきい値の不正と緩和の併存 → 両方を指摘'

# (必須 1b) T2b criteria の MinSentRatio（条件 7）— 欠落も未充足
$rT2bNoSent = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"RequiredConnectionsPerNic": 4, "MinSentRatio": 0.9, "ServerIp"', '"RequiredConnectionsPerNic": 4, "ServerIp"'))
Assert-True (Test-HasFinding $rT2bNoSent.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが MinSentRatio フィールド欠落 → INCONSISTENT_PASS（必須 1b — 基準を証明できない = 未充足）'
$rT2bSentLow = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"MinSentRatio": 0.9, "ServerIp"', '"MinSentRatio": 0.5, "ServerIp"'))
Assert-True (Test-HasFinding $rT2bSentLow.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが MinSentRatio=0.5 < 0.9 → INCONSISTENT_PASS（必須 1b — 実行時ノブの緩和は criteria 未充足）'

# (必須 2) T7 NicsBefore の空 / 1 本 → 再検証の突合 ERROR（記録 PASS を弾く）
$rT7OneNic = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"NicsBefore": ["Ethernet", "Ethernet 2"], "NicsAfter"', '"NicsBefore": ["Ethernet"], "NicsAfter"'))
Assert-True (Test-HasFinding $rT7OneNic.Findings 'ERROR' 'INCONSISTENT_PASS') 'T7 PASS 記録 + NicsBefore 1 本 → 再検証 PARTIAL と不一致 → INCONSISTENT_PASS（必須 2 — 1 本でも PASS にならない）'
$rT7EmptyNics = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"NicsBefore": ["Ethernet", "Ethernet 2"], "NicsAfter"', '"NicsBefore": [], "NicsAfter"'))
Assert-True (Test-HasFinding $rT7EmptyNics.Findings 'ERROR' 'INCONSISTENT_PASS') 'T7 PASS 記録 + NicsBefore:[]（空）→ 再検証 INVALID と不一致 → INCONSISTENT_PASS（必須 2 — 復帰前の NIC 記録なし）'

# (推奨 a) Executed フラグの厳密 bool（"false" 文字列の PASS 化を防止）
$rT2bStrExec = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T2b": { "Executed": true', '"T2b": { "Executed": "false"'))
Assert-True (Test-HasFinding $rT2bStrExec.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b.Executed="false"（文字列）+ Verdict=PASS → INCONSISTENT_PASS（推奨 a — 厳密 bool）'
$rT7StrExec = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"T7": { "Executed": true', '"T7": { "Executed": "false"'))
Assert-True (Test-HasFinding $rT7StrExec.Findings 'ERROR' 'INCONSISTENT_PASS') 'T7.Executed="false"（文字列）+ Verdict=PASS → INCONSISTENT_PASS（推奨 a — 厳密 bool）'

# VELO-336: T7.Executed は JSON の真偽値 true だけを受け入れる。Executed だけを置き換え、
# 既存の ERROR がちょうど 1 件になることを確認する（他の項目は正常なまま・例外なし）。
$t7ExecutedField = '"T7": { "Executed": true, '
Assert-Equal 1 ([regex]::Matches($verifyFullPass, [regex]::Escape($t7ExecutedField)).Count) 'VELO-336: 変形の対象は T7 の 1 箇所'
$t7ExecutedCases = [ordered]@{
    '[true]'       = '"Executed": [true], '
    '[[true]]'     = '"Executed": [[true]], '
    '[true, true]' = '"Executed": [true, true], '
    '[false]'      = '"Executed": [false], '
    '[]'           = '"Executed": [], '
    'false'        = '"Executed": false, '
    '欠落'         = ''
    'null'         = '"Executed": null, '
    '"true"'       = '"Executed": "true", '
    '1'            = '"Executed": 1, '
}
foreach ($case in $t7ExecutedCases.GetEnumerator()) {
    $text = $verifyFullPass.Replace($t7ExecutedField, '"T7": { ' + $case.Value)
    $caught = $null
    $errors = @()
    try { $errors = @((Test-VelocixVerifyArtifact -Text $text).Findings | Where-Object { $_.Level -eq 'ERROR' }) }
    catch { $caught = $_.Exception.Message }
    Assert-Equal $null $caught "VELO-336: T7.Executed=$($case.Key) → 例外なし"
    Assert-Equal 1 $errors.Count "VELO-336: T7.Executed=$($case.Key) → ERROR は 1 件だけ"
    Assert-Equal 1 @($errors | Where-Object { $_.Code -eq 'INCONSISTENT_PASS' -and $_.Message -match 'T7\.Executed is not strictly true' }).Count "VELO-336: T7.Executed=$($case.Key) → INCONSISTENT_PASS"
}
Assert-Equal 0 (Test-VelocixVerifyArtifact -Text $verifyFullPass).Findings.Count 'VELO-336: T7.Executed=true → finding 0'

# VELO-339: PASS / PASS_WITH_NOTE の Gate.Evaluated は JSON の真偽値 true だけを受け入れる。
# Evaluated だけを置き換え、指摘が過不足なく出ることを確認する（欠落は従来どおり MISSING_FIELD も出る）。
$gateEvaluatedField = '"Gate": { "Evaluated": true, "Verdict": "PASS", '
Assert-Equal 1 ([regex]::Matches($verifyFullPass, [regex]::Escape($gateEvaluatedField)).Count) 'VELO-339: 変形の対象は Gate の 1 箇所'
$gateEvaluatedInvalid = @(
    'false', 'null', '"true"', '"false"', '""', '1', '0', '1.0', '{}', '{ "Value": true }',
    '[true]', '[[true]]', '[true, true]', '[false]', '[]', '[null]'
)
foreach ($gateVerdict in 'PASS', 'PASS_WITH_NOTE') {
    # Evaluated 以外に由来する指摘（PASS_WITH_NOTE と Acceptance の突合など）は基準として差し引く
    $findingsOf = {
        param($Evaluated)
        $text = $verifyFullPass.Replace($gateEvaluatedField, '"Gate": { ' + $Evaluated + '"Verdict": "' + $gateVerdict + '", ')
        , @((Test-VelocixVerifyArtifact -Text $text).Findings)
    }
    $baseline = & $findingsOf '"Evaluated": true, '
    Assert-Equal 0 @($baseline | Where-Object { $_.Message -match 'Evaluated' }).Count "VELO-339: $gateVerdict / Evaluated=true → Evaluated の指摘なし"
    if ($gateVerdict -eq 'PASS') { Assert-Equal 0 $baseline.Count 'VELO-339: PASS / Evaluated=true → finding 0' }
    foreach ($value in $gateEvaluatedInvalid) {
        $caught = $null
        $found = @()
        try { $found = & $findingsOf """Evaluated"": $value, " }
        catch { $caught = $_.Exception.Message }
        Assert-Equal $null $caught "VELO-339: $gateVerdict / Evaluated=$value → 例外なし"
        Assert-Equal ($baseline.Count + 1) $found.Count "VELO-339: $gateVerdict / Evaluated=$value → 指摘は 1 件だけ増える"
        Assert-Equal 1 @($found | Where-Object { $_.Level -eq 'ERROR' -and $_.Code -eq 'INCONSISTENT_PASS' -and $_.Message -match 'Gate\.Evaluated is not strictly true' }).Count "VELO-339: $gateVerdict / Evaluated=$value → INCONSISTENT_PASS"
    }
    $found = & $findingsOf ''
    Assert-Equal ($baseline.Count + 2) $found.Count "VELO-339: $gateVerdict / Evaluated 欠落 → 指摘は 2 件増える"
    Assert-Equal 'ERROR/INCONSISTENT_PASS,ERROR/MISSING_FIELD' (@($found | Where-Object { $_.Message -match 'Evaluated' } | ForEach-Object { "$($_.Level)/$($_.Code)" } | Sort-Object) -join ',') "VELO-339: $gateVerdict / Evaluated 欠落 → MISSING_FIELD と INCONSISTENT_PASS"
}
# PASS を主張しない証跡は、従来どおり Evaluated の値を問わない
foreach ($gateVerdict in 'PARTIAL', 'FAIL', 'NOT_EVALUATED') {
    foreach ($value in @('true') + $gateEvaluatedInvalid) {
        $text = $verifyFullPass.Replace($gateEvaluatedField, """Gate"": { ""Evaluated"": $value, ""Verdict"": ""$gateVerdict"", ")
        Assert-Equal 0 @((Test-VelocixVerifyArtifact -Text $text).Findings | Where-Object { $_.Message -match 'Gate\.Evaluated' }).Count "VELO-339: $gateVerdict / Evaluated=$value → Evaluated の指摘なし（互換性）"
    }
}

# VELO-340: PASS / PASS_WITH_NOTE の Gate.RunsComplete と Gate.Checks[].Pass も JSON の真偽値 true だけを受け入れる。
$gateVerdictField = '"Gate": { "Evaluated": true, "Verdict": "PASS", '
$runsCompleteField = '"NOT_OBSERVABLE": 0 }, "RunsComplete": true }'
$checkPassFields = @('"Pass": true, "Result": "PASS", "Detail": "2.1x"', '"Pass": true, "Result": "PASS", "Detail": "0 FAIL"')
foreach ($target in @($gateVerdictField, $runsCompleteField) + $checkPassFields) {
    Assert-Equal 1 ([regex]::Matches($verifyFullPass, [regex]::Escape($target)).Count) "VELO-340: 変形の対象は 1 箇所（$target）"
}
# [bool] で偽になる値。Result=PASS の項目では、従来どおり INCONSISTENT_CHECK も出る
$gateFlagFalsy = @('false', 'null', '""', '0', '[]', '[false]', '[null]')
# [bool] で真になり、修正前は素通りしていた値
$gateFlagTruthy = @('"true"', '"false"', '1', '1.0', '{}', '{ "Value": true }', '[true]', '[[true]]', '[true, true]')
$verifyFindings = {
    param($Text)
    , @((Test-VelocixVerifyArtifact -Text $Text).Findings)
}
foreach ($gateVerdict in 'PASS', 'PASS_WITH_NOTE') {
    $base = $verifyFullPass.Replace($gateVerdictField, '"Gate": { "Evaluated": true, "Verdict": "' + $gateVerdict + '", ')
    $baseline = & $verifyFindings $base
    Assert-Equal 0 @($baseline | Where-Object { $_.Message -match 'RunsComplete|Pass not strictly|Gate\.Checks' }).Count "VELO-340: $gateVerdict / すべて true → 該当する指摘なし"
    if ($gateVerdict -eq 'PASS') { Assert-Equal 0 $baseline.Count 'VELO-340: PASS / すべて true → finding 0' }

    foreach ($value in $gateFlagFalsy + $gateFlagTruthy) {
        $found = & $verifyFindings $base.Replace($runsCompleteField, '"NOT_OBSERVABLE": 0 }, "RunsComplete": ' + $value + ' }')
        Assert-Equal ($baseline.Count + 1) $found.Count "VELO-340: $gateVerdict / RunsComplete=$value → 指摘は 1 件だけ増える"
        Assert-Equal 1 @($found | Where-Object { $_.Level -eq 'ERROR' -and $_.Code -eq 'INCONSISTENT_PASS' -and $_.Message -match 'Gate\.RunsComplete is not strictly true' }).Count "VELO-340: $gateVerdict / RunsComplete=$value → INCONSISTENT_PASS"
    }
    $found = & $verifyFindings $base.Replace($runsCompleteField, '"NOT_OBSERVABLE": 0 } }')
    Assert-Equal ($baseline.Count + 2) $found.Count "VELO-340: $gateVerdict / RunsComplete 欠落 → 指摘は 2 件増える"
    Assert-Equal 'ERROR/INCONSISTENT_PASS,ERROR/MISSING_FIELD' (@($found | Where-Object { $_.Message -match 'RunsComplete' } | ForEach-Object { "$($_.Level)/$($_.Code)" } | Sort-Object) -join ',') "VELO-340: $gateVerdict / RunsComplete 欠落 → MISSING_FIELD と INCONSISTENT_PASS"

    # 先頭の項目だけを無効にする（残りの項目は有効 = 混在）
    $passCases = @($gateFlagFalsy | ForEach-Object { @{ Name = $_; Json = """Pass"": $_, "; Contradiction = 1 } }) +
        @($gateFlagTruthy | ForEach-Object { @{ Name = $_; Json = """Pass"": $_, "; Contradiction = 0 } }) +
        @(@{ Name = '欠落'; Json = ''; Contradiction = 1 })
    foreach ($case in $passCases) {
        $found = & $verifyFindings $base.Replace($checkPassFields[0], $case.Json + '"Result": "PASS", "Detail": "2.1x"')
        Assert-Equal ($baseline.Count + 1 + $case.Contradiction) $found.Count "VELO-340: $gateVerdict / Checks[1].Pass=$($case.Name) → 指摘の増分"
        Assert-Equal 1 @($found | Where-Object { $_.Level -eq 'ERROR' -and $_.Code -eq 'INCONSISTENT_PASS' -and $_.Message -match '1 check\(s\) have Pass not strictly true .*: Aggregate 平均 >= 1\.8x$' }).Count "VELO-340: $gateVerdict / Checks[1].Pass=$($case.Name) → 該当する 1 項目だけを INCONSISTENT_PASS"
        Assert-Equal $case.Contradiction @($found | Where-Object { $_.Code -eq 'INCONSISTENT_CHECK' }).Count "VELO-340: $gateVerdict / Checks[1].Pass=$($case.Name) → INCONSISTENT_CHECK は従来どおり"
    }
    # 無効な項目が複数ある場合は、有効な項目を除いてすべて挙げる
    $found = & $verifyFindings $base.Replace($checkPassFields[0], '"Pass": "true", "Result": "PASS", "Detail": "2.1x"').Replace($checkPassFields[1], '"Pass": [true], "Result": "PASS", "Detail": "0 FAIL"')
    Assert-Equal 1 @($found | Where-Object { $_.Message -match '2 check\(s\) have Pass not strictly true .*: Aggregate 平均 >= 1\.8x \| 送出検証$' }).Count "VELO-340: $gateVerdict / 無効な 2 項目が混在 → 2 項目を挙げる"
}
# PASS を主張しない証跡は、従来どおり値の型を問わない。Result=PASS と偽の値の矛盾は引き続き検出する
foreach ($gateVerdict in 'PARTIAL', 'FAIL', 'NOT_EVALUATED') {
    $base = $verifyFullPass.Replace($gateVerdictField, '"Gate": { "Evaluated": true, "Verdict": "' + $gateVerdict + '", ')
    $baseline = & $verifyFindings $base
    foreach ($value in $gateFlagFalsy + $gateFlagTruthy) {
        $found = & $verifyFindings $base.Replace($runsCompleteField, '"NOT_OBSERVABLE": 0 }, "RunsComplete": ' + $value + ' }')
        Assert-Equal $baseline.Count $found.Count "VELO-340: $gateVerdict / RunsComplete=$value → 指摘は増えない（互換性）"
        $expected = if ($gateFlagFalsy -contains $value) { 1 } else { 0 }
        $found = & $verifyFindings $base.Replace($checkPassFields[0], '"Pass": ' + $value + ', "Result": "PASS", "Detail": "2.1x"')
        Assert-Equal ($baseline.Count + $expected) $found.Count "VELO-340: $gateVerdict / Checks[1].Pass=$value → 指摘の増分（互換性）"
        Assert-Equal $expected @($found | Where-Object { $_.Code -eq 'INCONSISTENT_CHECK' }).Count "VELO-340: $gateVerdict / Checks[1].Pass=$value → INCONSISTENT_CHECK（互換性）"
    }
}

# (推奨 b) MultiConn 行の DurationSec 突合（ブロック 30 秒でも行が 5 秒なら矛盾）
$rMcShortDur = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Streams": 8, "DurationSec": 30, "TotalGbps": 0.008', '"Streams": 8, "DurationSec": 5, "TotalGbps": 0.008'))
Assert-True (Test-HasFinding $rMcShortDur.Findings 'ERROR' 'INCONSISTENT_PASS') 'T2b PASS だが MultiConn 行の DurationSec=5 < 30 → INCONSISTENT_PASS（推奨 b — 行レベルの突合）'

# (推奨 c) Iterations の Count と Results 行数の突合
$rIterRecon = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('{ "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "Run": 5, "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 },', ''))
Assert-True (Test-HasFinding $rIterRecon.Findings 'ERROR' 'INCONSISTENT_PASS') 'Single/Ethernet 群 Count=5 なのに Results の行数 4 → INCONSISTENT_PASS（推奨 c — ブロック記録と実証跡の不一致）'
$rIterNoNic = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"Group": "Single/Ethernet", "Mode": "Single", "Nic": "Ethernet", "Direction"', '"Group": "Single/Ethernet", "Mode": "Single", "Direction"'))
Assert-True (Test-HasFinding $rIterNoNic.Findings 'ERROR' 'INCONSISTENT_PASS') 'Single 群の Nic フィールド欠落 + Acceptance PASS → INCONSISTENT_PASS（推奨 c — 突合不能）'

# (推奨 d) Single 反復群の候補 NIC カバー（不完全な T1 マトリクスの偽 PASS 防止）
$rCoverage = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('{ "Group": "Single/Ethernet 2", "Mode": "Single", "Nic": "Ethernet 2", "Direction": "Upload", "Count": 5, "Mean": 2.2, "Median": 2.2, "StdDev": 0.04, "Min": 2.1, "Max": 2.3, "CoV": 0.03, "RequiredCount": 5, "RunsSufficient": true, "DurationSec": 30, "RequiredDurationSec": 30, "DurationSufficient": true },', ''))
Assert-True (Test-HasFinding $rCoverage.Findings 'ERROR' 'INCONSISTENT_PASS') '候補 2 NIC に対し Single 群が Ethernet のみ → INCONSISTENT_PASS（推奨 d — 未カバー NIC Ethernet 2）'

# ---------------------------------------------------------------------------
# VELO-93 再々レビュー修正の回帰（Claude-mac 再々レビュー — 必須 1 件）
#   条件 7: Single 測定で対象外 NIC の増分 <= max(1 MB, 転送量 x 0.5%)。
#   -QuietThresholdMB / -QuietRelativePercent の緩和（値を大きくする方向）では
#   QuietCheck 自体が緩むため、PASS 主張の根拠にしない。T2b は静寂確認を使わない
#   ため対象外（Gate / Acceptance の PASS 主張のみを検査）。
# ---------------------------------------------------------------------------
$rQuietThr = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"QuietThresholdMB": 1.0', '"QuietThresholdMB": 100000'))
Assert-True (Test-HasFinding $rQuietThr.Findings 'WARN' 'THRESHOLD_RELAXED') 'Parameters.QuietThresholdMB=100000 > 固定 1.0 → THRESHOLD_RELAXED WARN（再々レビュー — 静寂閾値の緩和）'
Assert-True (Test-HasFinding $rQuietThr.Findings 'ERROR' 'RELAXED_THRESHOLD_PASS') 'QuietThresholdMB=100000 のまま Gate PASS → RELAXED_THRESHOLD_PASS ERROR（再々レビュー — 対象外 NIC に大量転送でも QuietCheck=PASS になる）'
$rQuietRel = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"QuietRelativePercent": 0.5', '"QuietRelativePercent": 100'))
Assert-True (Test-HasFinding $rQuietRel.Findings 'WARN' 'THRESHOLD_RELAXED') 'Parameters.QuietRelativePercent=100 > 固定 0.5 → THRESHOLD_RELAXED WARN（再々レビュー）'
Assert-True (Test-HasFinding $rQuietRel.Findings 'ERROR' 'RELAXED_THRESHOLD_PASS') 'QuietRelativePercent=100 のまま Gate PASS → RELAXED_THRESHOLD_PASS ERROR（再々レビュー）'
# 基準より厳しいしきい値 → 誤検出なし（finding 0）
$rQuietStrict = Test-VelocixVerifyArtifact -Text ($verifyFullPass.Replace('"QuietThresholdMB": 1.0, "QuietRelativePercent": 0.5', '"QuietThresholdMB": 0.5, "QuietRelativePercent": 0.1'))
Assert-Equal 0 $rQuietStrict.Findings.Count '静寂閾値が基準より厳しい（0.5 MB / 0.1%）→ finding 0（再々レビュー — 誤検出なし）'

# ---------------------------------------------------------------------------
# VELO-300: T2b PASS の NIC ごとの実接続数を接続レコードから再計算する
#   $verifyFullPass（2 NIC x 4 接続）を変形する。負例は「どの検査が検出したか」まで
#   メッセージで確認する — INCONSISTENT_PASS の有無だけでは別の検査の検出と区別できない。
# ---------------------------------------------------------------------------
function Edit-T2bFixture {
    # $Edit は (成果物, MultiConn 行の配列) を受け取り、その場で変更する
    param([scriptblock]$Edit, [string]$Text = $verifyFullPass)
    $artifact = $Text | ConvertFrom-Json
    $rows = @($artifact.Results | Where-Object { $_.Mode -eq 'MultiConn' })
    & $Edit $artifact $rows | Out-Null
    return ($artifact | ConvertTo-Json -Depth 12)
}
function Assert-T2bProblem {
    param([scriptblock]$Edit, [string]$Pattern, [string]$Name, [string]$Text = $verifyFullPass)
    $r = Test-VelocixVerifyArtifact -Text (Edit-T2bFixture -Edit $Edit -Text $Text)
    $hit = @($r.Findings | Where-Object { $_.Level -eq 'ERROR' -and $_.Code -eq 'INCONSISTENT_PASS' -and $_.Message -match $Pattern })
    Assert-True ($hit.Count -gt 0) "VELO-300: $Name → INCONSISTENT_PASS"
}
# 各 NIC の接続数を変える。$Consistent なら集計の宣言もすべて同じ数に合わせる
function Set-T2bConnectionCount {
    param($Artifact, $Rows, [int[]]$Counts, [switch]$Consistent)
    foreach ($row in $Rows) {
        $records = @()
        for ($n = 0; $n -lt $Counts.Count; $n++) {
            $c = $Artifact.Candidates[$n]
            for ($k = 0; $k -lt $Counts[$n]; $k++) {
                $records += [PSCustomObject]@{ BindIp = $c.IPv4; IfIndex = $c.ifIndex; BytesWritten = 3750000; Gbps = 0.001; Seconds = 30.0; Error = $null }
            }
            if ($Consistent) { $row.PerNic[$n].Connections = $Counts[$n] }
        }
        $row.Connections = $records
        if ($Consistent) {
            $row.Streams = $records.Count
            $row.ExpectedConnections = $records.Count
            $row.ConnectionDistribution.Count = $records.Count
            foreach ($pr in $Artifact.Acceptance.T2b.PerRun) { $pr.ConnectionCount = $records.Count; $pr.ExpectedConnections = $records.Count }
        }
    }
}

# 正例: 2 NIC x 4（変形なしの往復）/ 3 NIC x 4 / 2 NIC x 8
$rT2b2x4 = Test-VelocixVerifyArtifact -Text (Edit-T2bFixture -Edit { })
Assert-Equal 0 $rT2b2x4.Findings.Count 'VELO-300: 2 NIC x 4 接続 → finding 0'
$t2b3x4 = Edit-T2bFixture -Edit {
    param($a, $rows)
    $a.Candidates += [PSCustomObject]@{ Name = 'Ethernet 3'; ifIndex = 14; IPv4 = '192.168.1.12' }
    # 候補が 2 本以外の中核ゲートは PASS_WITH_NOTE、受入判定は PARTIAL になる（T2b は PASS のまま）
    $a.Gate.CandidateNicCount = 3; $a.Gate.Verdict = 'PASS_WITH_NOTE'
    $a.Acceptance.CoreVerdict = 'PASS_WITH_NOTE'; $a.Acceptance.Verdict = 'PARTIAL'
    $a.Acceptance.T2b.NicCount = 3
    foreach ($row in $rows) { $row.PerNic += [PSCustomObject]@{ Nic = 'Ethernet 3'; ifIndex = 14; IPv4 = '192.168.1.12'; Connections = 4; SendCheck = 'PASS'; AppMB = 14.31 } }
    Set-T2bConnectionCount $a $rows @(4, 4, 4) -Consistent
}
$rT2b3x4 = Test-VelocixVerifyArtifact -Text $t2b3x4
Assert-Equal 0 $rT2b3x4.Findings.Count 'VELO-300: 3 NIC x 4 接続 → finding 0'
$rT2b2x8 = Test-VelocixVerifyArtifact -Text (Edit-T2bFixture -Edit { param($a, $rows) $a.Acceptance.T2b.ConnectionsPerNic = 8; Set-T2bConnectionCount $a $rows @(8, 8) -Consistent })
Assert-Equal 0 $rT2b2x8.Findings.Count 'VELO-300: 2 NIC x 8 接続（宣言も 8）→ finding 0'

# 旧フィクスチャの形: 2 NIC x 4 と宣言し、行の集計も実レコードも合計 4（各 NIC 2）で一致
Assert-T2bProblem { param($a, $rows) Set-T2bConnectionCount $a $rows @(2, 2) -Consistent } 'ifIndex 12 has only 2 connection record' '宣言 4 接続/NIC・実際は各 2 接続（修正前に合格していた形）'
Assert-T2bProblem { param($a, $rows) Set-T2bConnectionCount $a $rows @(2, 2) -Consistent } 'Connections has 4 record\(s\), expected 8' '合計不足（4 < 2 x 4）'
Assert-T2bProblem { param($a, $rows) Set-T2bConnectionCount $a $rows @(5, 3) -Consistent } 'ifIndex 13 has only 3 connection record' '合計 8 でも 5 + 3 に偏る（PerNic も 5 / 3 と申告）'
Assert-T2bProblem { param($a, $rows) Set-T2bConnectionCount $a $rows @(5, 3) } 'ifIndex 12 has 5 connection record\(s\) but PerNic\.Connections=4' '合計 8 でも 5 + 3 に偏る（PerNic は 4 / 4 と申告）'
Assert-T2bProblem -Text $t2b3x4 { param($a, $rows) Set-T2bConnectionCount $a $rows @(6, 6, 0) -Consistent } 'ifIndex 14 has only 0 connection record' '3 NIC・合計 12 でも 1 NIC が 0 接続'
Assert-T2bProblem { param($a, $rows) $a.Acceptance.T2b.ConnectionsPerNic = 8 } 'only 4 connection record\(s\) < required 8' '宣言 8 接続/NIC・実際は各 4 接続'
Assert-T2bProblem { param($a, $rows) $a.Parameters | Add-Member ConnectionsPerNic 8 } 'Parameters\.ConnectionsPerNic=''8'' disagrees' 'Parameters と T2b の ConnectionsPerNic の矛盾'
Assert-T2bProblem { param($a, $rows) Set-T2bConnectionCount $a @($rows[2]) @(4, 3) } 'row\[3\] ifIndex 13 has only 3 connection record' '3 回目の行だけ接続が 1 件欠落'

# レコードの欠落・空・帰属・エラー・転送量
Assert-T2bProblem { param($a, $rows) $rows[0].PSObject.Properties.Remove('Connections') } 'row\[1\] ifIndex 12 has only 0 connection record' 'Connections フィールド欠落'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections = @() } 'row\[1\] ifIndex 12 has only 0 connection record' 'Connections が空'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].IfIndex = 99 } 'Connections\[8\] IfIndex ''99'' is not a candidate' '未知 NIC の接続'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].PSObject.Properties.Remove('IfIndex') } 'Connections\[8\] IfIndex '''' is not a candidate' '接続の IfIndex 欠落'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].BindIp = '192.168.1.10' } 'Connections\[8\] BindIp ''192\.168\.1\.10'' disagrees' 'IfIndex と BindIp が別の NIC'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].Error = 'timeout' } 'Connections\[8\] recorded an error' '接続エラーのレコード'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].Error = 'timeout' } 'ConnectionErrors=''0'' disagrees with the connection records \(1\)' 'エラーのレコードがあるのに ConnectionErrors=0'
foreach ($value in @(' ', '', $false)) {
    Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].Error = $value } 'Connections\[8\] recorded an error' "Error が null 以外（'$value'）"
}
# 配列は PowerShell の出力で展開されるため、null や中の値に化けないこと
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].Error = @() } 'Connections\[8\] recorded an error' 'Error が空配列 []'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].Error = @($null) } 'Connections\[8\] recorded an error' 'Error が [null]'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].BytesWritten = @(3750000) } 'Connections\[8\] BytesWritten is not positive' 'BytesWritten が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].IfIndex = @(13) } 'Connections\[8\] IfIndex ''13'' is not a candidate' 'IfIndex が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].BindIp = @('192.168.1.11') } 'Connections\[8\] BindIp' 'BindIp が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].IPv4 = @('192.168.1.11') } 'PerNic ifIndex 13 Nic / IPv4 disagrees' 'PerNic の IPv4 が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].Connections = @(4) } 'PerNic ''Ethernet 2'' has no valid ifIndex / Connections' 'PerNic の接続数が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].ExpectedConnections = @(8) } 'ExpectedConnections='''' disagrees' 'ExpectedConnections が配列'
Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].PSObject.Properties.Remove('Error') } 'Connections\[8\] has no Error field' '接続の Error フィールド欠落'
foreach ($bytes in @(0, -1, $null)) {
    Assert-T2bProblem { param($a, $rows) $rows[0].Connections[7].BytesWritten = $bytes } 'Connections\[8\] BytesWritten is not positive' "転送なし（BytesWritten='$bytes'）"
}

# PerNic / Candidates / 件数の宣言
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].ifIndex = 12 } 'PerNic has duplicate ifIndex 12' 'PerNic の NIC 重複'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].ifIndex = 99 } 'PerNic ifIndex 99 is not a candidate' 'PerNic の未知 NIC'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].PSObject.Properties.Remove('ifIndex') } 'PerNic ''Ethernet 2'' has no valid ifIndex' 'PerNic の ifIndex 欠落'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].Connections = 4.4 } 'PerNic ''Ethernet 2'' has no valid ifIndex / Connections' 'PerNic の接続数が整数でない'
Assert-T2bProblem { param($a, $rows) $rows[0].PerNic[1].IPv4 = '192.168.1.99' } 'PerNic ifIndex 13 Nic / IPv4 disagrees' 'PerNic と Candidates の IPv4 の矛盾'
Assert-T2bProblem -Text $t2b3x4 { param($a, $rows) $rows[0].PerNic = @($rows[0].PerNic[0, 1]) } 'candidate ifIndex 14 has no valid PerNic entry' '3 NIC 中 1 NIC の PerNic 欠落'
Assert-T2bProblem { param($a, $rows) $a.Candidates[1].ifIndex = 12 } 'Candidates has duplicate ifIndex 12' 'Candidates の NIC 重複'
Assert-T2bProblem { param($a, $rows) $a.Acceptance.T2b.NicCount = 3 } 'T2b\.NicCount=''3'' disagrees' 'NicCount と候補 NIC 数の矛盾'
foreach ($field in @('ExpectedConnections', 'ConnectionErrors', 'Streams')) {
    Assert-T2bProblem { param($a, $rows) $rows[0].$field = 7 } "$field='7' disagrees" "$field と実レコードの矛盾"
}
foreach ($field in @('ExpectedConnections', 'ConnectionErrors')) {
    Assert-T2bProblem { param($a, $rows) $rows[0].PSObject.Properties.Remove($field) } "$field='' disagrees" "$field 欠落"
}
Assert-T2bProblem { param($a, $rows) $rows[0].ConnectionDistribution.Count = 7 } 'ConnectionDistribution\.Count=''7'' disagrees' 'ConnectionDistribution.Count と実レコードの矛盾'
Assert-T2bProblem { param($a, $rows) $a.Acceptance.T2b.PerRun[0].ConnectionCount = 4 } 'T2b\.PerRun ConnectionCount=''4'' disagrees' 'T2b.PerRun と実レコードの矛盾'
Assert-T2bProblem { param($a, $rows) $a.Acceptance.T2b.PerRun = @($a.Acceptance.T2b.PerRun[0, 1]) } 'row\[3\] T2b\.PerRun has 0 entries' 'T2b.PerRun の Run 欠落'

# Run は MultiConn 行と T2b.PerRun で重複なく 1 対 1
Assert-T2bProblem { param($a, $rows) $rows[2].Run = 1 } '3 MultiConn row\(s\) have 2 distinct Run' '同じ Run の行を 3 回分に数える（1, 2, 1）'
Assert-T2bProblem { param($a, $rows) $rows[2].Run = 1; $a.Acceptance.T2b.PerRun[2].Run = 1 } 'T2b\.PerRun has 2 entries for Run ''1''' 'T2b.PerRun の Run 重複'
Assert-T2bProblem { param($a, $rows) $a.Acceptance.T2b.PerRun += [PSCustomObject]@{ Run = 4; ConnectionCount = 8; ExpectedConnections = 8; ConnectionErrors = 0 } } 'T2b\.PerRun has 4 entries' 'T2b.PerRun に行のない Run'
Assert-T2bProblem { param($a, $rows) $rows[2].PSObject.Properties.Remove('Run') } '3 MultiConn row\(s\) have 2 distinct Run' 'MultiConn 行の Run 欠落'

# 診断用の FAIL / PARTIAL: PASS を主張しない限り、不足・エラー・偏りの記録は矛盾ではない
foreach ($diagnostic in @('FAIL', 'PARTIAL')) {
    $rDiag = Test-VelocixVerifyArtifact -Text (Edit-T2bFixture -Edit {
            param($a, $rows)
            $a.Acceptance.Verdict = $diagnostic
            $a.Acceptance.T2b.Verdict = $diagnostic
            Set-T2bConnectionCount $a $rows @(4, 1)
            $rows[0].Connections[4].Error = 'timeout'
            $rows[0].Connections[4].BytesWritten = 0
            $rows[0].ConnectionErrors = 1
            $rows[0].AllConnectionsCarried = $false
        })
    Assert-Equal 0 $rDiag.Findings.Count "VELO-300: T2b $diagnostic + 接続不足・エラー・無転送の記録 → finding 0"
}

# ---------------------------------------------------------------------------
# VELO-93: Get-M1AcceptanceComposition — M1 受入の構成チェック（情報的）
# ---------------------------------------------------------------------------
# 旧スキーマのみ → 全項目 UNKNOWN（機械判定不能）
$compLegacy = Get-M1AcceptanceComposition -Entries @([PSCustomObject]@{ File = 'old.json'; Extract = $rGood.Extract })
Assert-Equal 4 $compLegacy.Items.Count '構成チェック: 4 項目'
Assert-Equal 'UNKNOWN' (@($compLegacy.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: 旧スキーマのみ → core-upload UNKNOWN（機械判定不能）'
Assert-Equal 'GAP' (@($compLegacy.Items | Where-Object { $_.Item -eq 'core-download' }).Status) '構成: download 成果物ゼロ → core-download GAP（証跡欠落）'
Assert-Equal 'UNKNOWN' (@($compLegacy.Items | Where-Object { $_.Item -eq 't2b' }).Status) '構成: 旧スキーマのみ → t2b UNKNOWN'
Assert-Equal 'UNKNOWN' (@($compLegacy.Items | Where-Object { $_.Item -eq 't7' }).Status) '構成: 旧スキーマのみ → t7 UNKNOWN'
Assert-Equal $false $compLegacy.Complete '構成: 旧スキーマのみ → Complete=false'

# 誠実な upload Both 実行（T2b/T7 未実施）→ core-upload OK・他 GAP
$compUpload = Get-M1AcceptanceComposition -Entries @([PSCustomObject]@{ File = 'up.json'; Extract = $rFull.Extract })
Assert-Equal 'OK' (@($compUpload.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: Gate PASS + 反復充足 → core-upload OK'
Assert-Equal 'GAP' (@($compUpload.Items | Where-Object { $_.Item -eq 'core-download' }).Status) '構成: download 成果物なし → core-download GAP'
Assert-Equal 'GAP' (@($compUpload.Items | Where-Object { $_.Item -eq 't2b' }).Status) '構成: T2b NOT_EXECUTED → t2b GAP'
Assert-Equal 'GAP' (@($compUpload.Items | Where-Object { $_.Item -eq 't7' }).Status) '構成: T7 NOT_EXECUTED → t7 GAP'
Assert-Equal $false $compUpload.Complete '構成: T2b/T7 欠落 → Complete=false'

# upload（全項目 PASS）+ download（中核のみ PASS）→ 全項目 OK / Complete=true
$compComplete = Get-M1AcceptanceComposition -Entries @(
    [PSCustomObject]@{ File = 'up.json'; Extract = [PSCustomObject]@{ Verdict = 'PASS'; Direction = 'Upload'; IterationsSufficient = $true; IterationsCovOk = $true; T2bVerdict = 'PASS'; T7Verdict = 'PASS' } },
    [PSCustomObject]@{ File = 'down.json'; Extract = [PSCustomObject]@{ Verdict = 'PASS'; Direction = 'Download (-R)'; IterationsSufficient = $true; IterationsCovOk = $true; T2bVerdict = 'NOT_EXECUTED'; T7Verdict = 'NOT_EXECUTED' } }
)
Assert-Equal 'OK' (@($compComplete.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: upload 中核 PASS → OK'
Assert-Equal 'OK' (@($compComplete.Items | Where-Object { $_.Item -eq 'core-download' }).Status) '構成: download 中核 PASS → OK'
Assert-Equal 'OK' (@($compComplete.Items | Where-Object { $_.Item -eq 't2b' }).Status) '構成: T2b PASS あり → t2b OK'
Assert-Equal 'OK' (@($compComplete.Items | Where-Object { $_.Item -eq 't7' }).Status) '構成: T7 PASS あり → t7 OK'
Assert-Equal $true $compComplete.Complete '構成: 4 項目揃い → Complete=true'

# --- VELO-93 レビュー修正 5 の回帰: ERROR finding / CoV 超過 / Acceptance FAIL
#     を持つ成果物を OK の証跡に使わない ---------------------------------------
# ERROR finding あり（T2b/T7 verdict=PASS でも）→ どの項目も OK にならない
$rErrFindings = @(
    [PSCustomObject]@{ File = 'bad.json'
        Findings = @([PSCustomObject]@{ Level = 'ERROR'; Code = 'COV_THRESHOLD'; Message = '合成 ERROR' })
        Extract  = [PSCustomObject]@{ Verdict = 'PASS'; Direction = 'Upload'; IterationsSufficient = $true; IterationsCovOk = $true; AcceptanceVerdict = 'PASS'; T2bVerdict = 'PASS'; T7Verdict = 'PASS' } }
)
$compErr = Get-M1AcceptanceComposition -Entries $rErrFindings
Assert-True (@($compErr.Items | Where-Object { $_.Status -eq 'OK' }).Count -eq 0) '構成: ERROR finding ありの成果物 → 全項目 OK なし（レビュー 5）'
Assert-Equal 'GAP' (@($compErr.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: ERROR finding + 中核 PASS → core-upload GAP（レビュー 5）'
Assert-Equal 'GAP' (@($compErr.Items | Where-Object { $_.Item -eq 't2b' }).Status) '構成: ERROR finding + T2b PASS → t2b GAP（レビュー 5）'
Assert-Equal 'GAP' (@($compErr.Items | Where-Object { $_.Item -eq 't7' }).Status) '構成: ERROR finding + T7 PASS → t7 GAP（レビュー 5）'
Assert-Equal $false $compErr.Complete '構成: ERROR finding あり → Complete=false（レビュー 5）'

# 中核 OK の追加条件: CoV 超過（IterationsCovOk=false）/ AcceptanceVerdict=FAIL
$rCovBad = [PSCustomObject]@{ File = 'cov.json'
    Extract = [PSCustomObject]@{ Verdict = 'PASS'; Direction = 'Upload'; IterationsSufficient = $true; IterationsCovOk = $false; AcceptanceVerdict = 'PARTIAL'; T2bVerdict = $null; T7Verdict = $null } }
$compCovBad = Get-M1AcceptanceComposition -Entries @($rCovBad)
Assert-Equal 'GAP' (@($compCovBad.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: CoV 超過（IterationsCovOk=false）→ core-upload GAP（レビュー 5 — NIC ごとの CoV 0.4 のケース）'
$rAccFail = [PSCustomObject]@{ File = 'accfail.json'
    Extract = [PSCustomObject]@{ Verdict = 'PASS'; Direction = 'Upload'; IterationsSufficient = $true; IterationsCovOk = $true; AcceptanceVerdict = 'FAIL'; T2bVerdict = $null; T7Verdict = $null } }
$compAccFail = Get-M1AcceptanceComposition -Entries @($rAccFail)
Assert-Equal 'GAP' (@($compAccFail.Items | Where-Object { $_.Item -eq 'core-upload' }).Status) '構成: AcceptanceVerdict=FAIL → core-upload GAP（レビュー 5 — 中核 OK と Acceptance FAIL の両立禁止）'

# 補助 WARN: MultiConn + Reverse / Both 不完全 / download データなし
$mcNote = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Parameters": { "Mode": "MultiConn", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 1, "Reverse": true },
  "Candidates": [],
  "Gate": { "Evaluated": false, "Verdict": "NOT_EVALUATED", "Checks": [], "CandidateNicCount": 2, "SendCheckCounts": null, "RunsComplete": false },
  "Results": [
    { "Mode": "MultiConn", "Nic": "ALL", "Direction": "Upload", "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 4.0 }
  ]
}
'@
$rMc = Test-VelocixVerifyArtifact -Text $mcNote
Assert-True (Test-HasFinding $rMc.Findings 'WARN' 'MODE_NOTE') 'MultiConn + Reverse → WARN MODE_NOTE'
$bothIncomplete = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Parameters": { "Mode": "Both", "Direction": "Upload", "ServerIp": "192.168.0.53", "Runs": 3, "Reverse": false },
  "Candidates": [],
  "Gate": { "Evaluated": false, "Verdict": "NOT_EVALUATED", "Checks": [], "CandidateNicCount": 2, "SendCheckCounts": null, "RunsComplete": false },
  "Results": [
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Upload", "SendCheck": "PASS", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 2.3 }
  ]
}
'@
$rBi = Test-VelocixVerifyArtifact -Text $bothIncomplete
Assert-True (Test-HasFinding $rBi.Findings 'WARN' 'MODE_INCOMPLETE') 'Mode=Both + Single のみ → WARN MODE_INCOMPLETE（run 不完全）'
$dlNoData = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Parameters": { "Mode": "Single", "Direction": "Download (-R)", "ServerIp": "192.168.0.53", "Runs": 1, "Reverse": true },
  "Candidates": [],
  "Gate": { "Evaluated": false, "Verdict": "NOT_EVALUATED", "Checks": [], "CandidateNicCount": 2, "SendCheckCounts": null, "RunsComplete": false },
  "Results": [
    { "Mode": "Single", "Nic": "Ethernet", "Direction": "Download (-R)", "SendCheck": "NOT_OBSERVABLE", "QuietCheck": "PASS", "RecvGbps": 0.0, "SentGbps": 0.0 }
  ]
}
'@
$rDl = Test-VelocixVerifyArtifact -Text $dlNoData
Assert-True (Test-HasFinding $rDl.Findings 'WARN' 'NO_TRANSFER_DATA') 'download で RecvGbps ゼロ → WARN NO_TRANSFER_DATA（PASS の証跡にならない）'
Assert-Equal 'Download (-R)' $rDl.Extract.Direction 'Extract: download 方向'

# ---------------------------------------------------------------------------
# velocix-verify_pernic CSV
# ---------------------------------------------------------------------------
$pernicGood = @'
Mode,Direction,Run,Nic,ifIndex,ServerPort,AppMB,Gbps,CounterSource,BytesSentDelta,BytesReceivedDelta,Ratio,SendCheck,Reason
Single,Upload,1,Ethernet,12,5201,860.5,2.3,NIC,902000000,0,1.05,PASS,ok
Single,Upload,1,Ethernet 2,13,5201,820.1,2.2,NIC,859000000,0,1.04,PASS,ok
Aggregate,Upload,1,Ethernet,12,5201,1700.2,4.5,NIC,1780000000,0,1.04,PASS,ok
'@
$rPernic = Test-VelocixPernicCsvArtifact -Text $pernicGood -FileName 'velocix-verify_pernic_20261222.csv'
Assert-Equal 0 $rPernic.Findings.Count '整合 pernic CSV → finding 0'
Assert-Equal 2 $rPernic.Extract.NicCount 'Extract: 一意 NIC 数'
Assert-Equal 'Upload' $rPernic.Extract.Direction 'Extract: 方向'
$rPernicCol = Test-VelocixPernicCsvArtifact -Text ($pernicGood.Replace(',Ratio,', ',RatioX,')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicCol.Findings 'ERROR' 'MISSING_COLUMN') 'カラム欠落 → MISSING_COLUMN'
$rPernicEnum = Test-VelocixPernicCsvArtifact -Text ($pernicGood.Replace(',PASS,ok', ',MAYBE,ok')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicEnum.Findings 'ERROR' 'INVALID_ENUM') 'SendCheck 不正 → INVALID_ENUM'
$rPernicMode = Test-VelocixPernicCsvArtifact -Text ($pernicGood.Replace('Single,Upload,1,Ethernet,12', 'Both,Upload,1,Ethernet,12')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicMode.Findings 'ERROR' 'INVALID_ENUM') 'Mode 不正 → INVALID_ENUM'
$rPernicEmpty = Test-VelocixPernicCsvArtifact -Text ($pernicGood.Split("`n")[0]) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicEmpty.Findings 'WARN' 'EMPTY_ARTIFACT') 'ヘッダのみ → WARN EMPTY_ARTIFACT'
$rPernicNoText = Test-VelocixPernicCsvArtifact -Text '' -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicNoText.Findings 'ERROR' 'UNPARSEABLE_CSV') '空ファイル → UNPARSEABLE_CSV ERROR'

# ---------------------------------------------------------------------------
# Get-ArtifactCsvColumns / Split-ArtifactCsvLine — 引用符付きヘッダ（VELO-84 回帰）
# ---------------------------------------------------------------------------
# runbook 付録F.5 / VELO-10 証跡検証の偽陽性再現: Export-Csv（Windows PowerShell
# 5.1 は全フィールドを引用符で囲む）出力の "Mode","Direction",... ヘッダを単純
# Split(',') が "Mode" 等の引用符付き列名と誤読し、必須 14 列すべてを「missing」と
# 報告していた（28 ERROR / 2 FAIL — 両ファイルとも実データは完全）。引用符対応パース
# で偽陽性を除去する。必須列の存在確認・列名の比較・エラー分類の契約は不変 —
# 本セクションは「実際に列が欠落している場合に MISSING_COLUMN が従来どおり発火する
# 制御」も含む（検出能力の緩和なし）。

# 直接検証: 通常のヘッダ（旧契約の維持 — カンマ分割 + Trim）
Assert-Columns @('Mode', 'Direction', 'Run') `
    @(Get-ArtifactCsvColumns -Text "Mode,Direction,Run`nSingle,Upload,1") `
    '通常ヘッダ → 3 列（旧契約維持）'
Assert-Columns @('Mode', 'Direction') `
    @(Get-ArtifactCsvColumns -Text " Mode , Direction ") `
    '通常ヘッダの空白 → Trim（旧契約維持）'
Assert-Columns @('A', '', 'B') `
    @(Get-ArtifactCsvColumns -Text 'A,,B') `
    '空フィールド → 空列として維持（旧契約維持）'

# 直接検証: 全フィールド引用符（Export-Csv Windows PowerShell 5.1 形状 — F.5 再現）
$colsQuoted = @(Get-ArtifactCsvColumns -Text '"Mode","Direction","Run","Nic","ifIndex","ServerPort","AppMB","Gbps","CounterSource","BytesSentDelta","BytesReceivedDelta","Ratio","SendCheck","Reason"')
Assert-Equal 14 $colsQuoted.Count '引用符付きヘッダ → 14 列（偽陽性修正の核心）'
Assert-Equal 'Mode' $colsQuoted[0] '引用符付きヘッダ → 先頭列に引用符文字が残らない'
Assert-Equal 'Reason' $colsQuoted[13] '引用符付きヘッダ → 末尾列に引用符文字が残らない'

# 直接検証: 引用符内のカンマ / "" エスケープ / 混在 + CRLF / 引用符閉じ後の裸文字列
Assert-Columns @('Mode', 'Note,Detail', 'Run') `
    @(Get-ArtifactCsvColumns -Text '"Mode","Note,Detail","Run"') `
    '引用符内カンマ → 分割しない'
Assert-Columns @('Mo"de', 'X') `
    @(Get-ArtifactCsvColumns -Text '"Mo""de",X') `
    '"" エスケープ → リテラル " に復元'
Assert-Columns @('Mode', 'Direction') `
    @(Get-ArtifactCsvColumns -Text "`"Mode`",Direction`r`nSingle,Upload") `
    '引用符・非引用符の混在 + CRLF'
$colsMidQuoteClose = @(Get-ArtifactCsvColumns -Text '"Mode,"Direction,Run')
Assert-Columns @('Mode,Direction', 'Run') $colsMidQuoteClose `
    '引用符閉じ後の裸文字列 → 同一フィールドにマージ（寛容パース・クラッシュしない）'

# 空・不正入力（旧契約の維持）
Assert-Equal 0 @(Get-ArtifactCsvColumns -Text $null).Count 'null → 0 列（旧契約維持）'
Assert-Equal 0 @(Get-ArtifactCsvColumns -Text '').Count '空文字列 → 0 列（旧契約維持）'
Assert-Equal 0 @(Get-ArtifactCsvColumns -Text "  `n  ").Count '空白のみ → 0 列（旧契約維持）'

# エンドツーエンド: Export-Csv 形状の引用符ヘッダ pernic CSV（F.5 の 2 FAIL /
# 28 ERROR を再現した形状）→ finding 0（偽陽性の解消）。データ行は引用符付き
# カンマ値（"ok, verified"）も含む — 本文は ConvertFrom-Csv（引用符対応）のまま。
$pernicQuotedGood = @'
"Mode","Direction","Run","Nic","ifIndex","ServerPort","AppMB","Gbps","CounterSource","BytesSentDelta","BytesReceivedDelta","Ratio","SendCheck","Reason"
"Single","Upload","1","Ethernet","12","5201","860.5","2.3","NIC","902000000","0","1.05","PASS","ok"
"Single","Upload","1","Ethernet 2","13","5201","820.1","2.2","NIC","859000000","0","1.04","PASS","ok"
"Aggregate","Upload","1","Ethernet","12","5201","1700.2","4.5","NIC","1780000000","0","1.04","PASS","ok, verified"
'@
$rPernicQuoted = Test-VelocixPernicCsvArtifact -Text $pernicQuotedGood -FileName 'velocix-verify_pernic_20261222.csv'
Assert-Equal 0 $rPernicQuoted.Findings.Count '引用符付きヘッダ pernic CSV → finding 0（F.5 偽陽性の解消）'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rPernicQuoted.Findings) '引用符付きヘッダ pernic CSV → 整合性 PASS'
Assert-Equal 3 $rPernicQuoted.Extract.ResultRows 'Extract: 引用符付き pernic 行数'
Assert-Equal 2 $rPernicQuoted.Extract.NicCount 'Extract: 引用符付き pernic 一意 NIC 数'

# 制御（VELO-84 独立レビュー — Claude-mac）: 実 Export-Csv 形状のヘッダから末尾の
# 閉じ引用符のみ除去した壊れたヘッダは偽 PASS にならない（行全体を 1 列として扱い
# 必須 14 列すべて MISSING_COLUMN になる）。
$rPernicUnterminated = Test-VelocixPernicCsvArtifact -Text ($pernicQuotedGood.Split("`n")[0].TrimEnd().TrimEnd('"')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicUnterminated.Findings 'ERROR' 'MISSING_COLUMN') '末尾列の終端引用符なし → MISSING_COLUMN'
Assert-Equal 'FAIL' (Get-ArtifactVerdict -Findings $rPernicUnterminated.Findings) '末尾列の終端引用符なし → 整合性 FAIL'

# 制御: 検出能力の緩和なし — 引用符付きでも実際に列が欠落すれば MISSING_COLUMN が
# 従来どおり発火する（ヘッダの "Ratio" のみ置換 — データ行は不変）。
$rPernicQuotedCol = Test-VelocixPernicCsvArtifact -Text ($pernicQuotedGood.Replace('"Ratio"', '"RatioX"')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicQuotedCol.Findings 'ERROR' 'MISSING_COLUMN') '引用符付き + 列欠落 → MISSING_COLUMN 従来どおり発火（緩和なし）'
Assert-Equal 'FAIL' (Get-ArtifactVerdict -Findings $rPernicQuotedCol.Findings) '引用符付き + 列欠落 → 整合性 FAIL'

# 制御: 終端引用符なしの不正ヘッダは偽 PASS にならない（行全体を 1 列として扱う）
$rPernicBrokenQuote = Test-VelocixPernicCsvArtifact -Text '"Mode,"Direction,"Run' -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicBrokenQuote.Findings 'ERROR' 'MISSING_COLUMN') '終端引用符なしヘッダ → MISSING_COLUMN（偽 PASS にならない）'
Assert-Equal 'FAIL' (Get-ArtifactVerdict -Findings $rPernicBrokenQuote.Findings) '終端引用符なしヘッダ → 整合性 FAIL'

# 制御: 引用符付きヘッダのみ（0 行）は従来どおり WARN EMPTY_ARTIFACT（PASS 系の WARN）
$rPernicQuotedHeaderOnly = Test-VelocixPernicCsvArtifact -Text ($pernicQuotedGood.Split("`n")[0]) -FileName 'x.csv'
Assert-True (Test-HasFinding $rPernicQuotedHeaderOnly.Findings 'WARN' 'EMPTY_ARTIFACT') '引用符付きヘッダのみ → WARN EMPTY_ARTIFACT（経路維持）'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rPernicQuotedHeaderOnly.Findings) '引用符付きヘッダのみ → 整合性 PASS（WARN は FAIL にしない）'

# エンドツーエンド: 引用符付きヘッダの longrun events CSV（同じヘッダパーサを使う
# 2 件目の検査器 — F.5 と同じ Export-Csv 形状）
$eventsQuoted = @'
"Index","TimestampUtc","Type","Severity","Detail","From","To","Nic","DurationSec","Count","Explained"
"1","2026-12-22T10:05:00Z","ipc-fail","Warning","IPC read timeout, retry","","","Ethernet","30","1","True"
'@
$rEvQuoted = Test-LongRunEventsCsvArtifact -Text $eventsQuoted -FileName 'longrun_events_x.csv'
Assert-Equal 0 $rEvQuoted.Findings.Count '引用符付きヘッダ events CSV → finding 0'
Assert-Equal 1 $rEvQuoted.Extract.ResultRows 'Extract: 引用符付き events 行数'

# ---------------------------------------------------------------------------
# longrun summary / events / intervals / samples
# ---------------------------------------------------------------------------
$longrunGood = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [
    { "Item": "有効な観測サンプル（IPC 成功 1 件以上）", "Pass": true, "Detail": "サンプル 3600 件" },
    { "Item": "IPC 可用性 >= 99 %", "Pass": true, "Detail": "100 %" }
  ],
  "Notes": [],
  "Mode": "managed",
  "EarlyServiceExit": false,
  "Parameters": { "DurationSec": 3600, "SampleIntervalSec": 10, "ExpectRestart": false, "MinAvailabilityPercent": 99 },
  "ServiceExitCode": 0,
  "Summary": { "SampleCount": 3600, "OkSampleCount": 3600, "FailedSampleCount": 0, "AvailabilityPercent": 100.0, "ObservedDurationSec": 3590.0, "ObservedDurationTicks": 35900000000 },
  "Throughput": [],
  "Artifacts": {
    "Samples": "artifacts\\longrun\\longrun_samples_x.jsonl",
    "Events": "artifacts\\longrun\\longrun_events_x.csv",
    "Intervals": "artifacts\\longrun\\longrun_intervals_x.csv",
    "Summary": "artifacts\\longrun\\longrun_summary_x.json",
    "ServiceLog": null,
    "ServiceLogErr": null
  },
  "Caveats": []
}
'@
$rLr = Test-LongRunSummaryArtifact -Text $longrunGood -FileName 'longrun_summary_20261222.json'
Assert-Equal 0 $rLr.Findings.Count '整合 longrun summary → finding 0'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rLr.Findings) '整合 longrun summary → 整合性 PASS'
$rLrVerdict = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"Verdict": "PASS"', '"Verdict": "PARTIAL"')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrVerdict.Findings 'ERROR' 'INVALID_VERDICT') 'longrun verdict PARTIAL → INVALID_VERDICT（2 値のみ）'
$rLrMode = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"Mode": "managed"', '"Mode": "daemon"')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrMode.Findings 'ERROR' 'INVALID_ENUM') 'longrun Mode 不正 → INVALID_ENUM'
# 明示的な別フィクスチャ（文字列置換より崩れない）
$rLrBadPass2 = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [ { "Item": "IPC 可用性", "Pass": false, "Detail": "95 %" } ],
  "Notes": [],
  "Mode": "managed",
  "Parameters": { "DurationSec": 3600 },
  "Summary": { "SampleCount": 100, "OkSampleCount": 95, "AvailabilityPercent": 95.0 },
  "Artifacts": { "Samples": "a", "Events": "b", "Intervals": "c", "Summary": "d" }
}
'@
$rLrBP = Test-LongRunSummaryArtifact -Text $rLrBadPass2 -FileName 'x.json'
Assert-True (Test-HasFinding $rLrBP.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + Pass=false → INCONSISTENT_PASS'
$rLrFailNote = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"Notes": []', '"Notes": ["FAIL: IPC 可用性 — 95 %"]')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrFailNote.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + FAIL note → INCONSISTENT_PASS'
$rLrNoSum = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"SampleCount": 3600', '"SampleCountX": 3600')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNoSum.Findings 'ERROR' 'MISSING_FIELD') 'Summary.SampleCount 欠落 → MISSING_FIELD'

# VELO-97: PASS 主張と記録済み Summary/Parameters の突き合わせ（偽 PASS 防止）。
# Checks 側は全て Pass=true でも、記録値が「観測成立・再起動実施・時間充足」を
# 裏付けなければ PASS を受け入れない（harness のバージョンによらない独立性）。
$rLrIpc0 = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [ { "Item": "有効な観測サンプル", "Pass": true, "Detail": "サンプル 0 件" } ],
  "Notes": [],
  "Mode": "managed",
  "EarlyServiceExit": false,
  "Parameters": { "DurationSec": 600, "SampleIntervalSec": 10, "ExpectRestart": false, "MinAvailabilityPercent": 99 },
  "Summary": { "SampleCount": 60, "OkSampleCount": 0, "AvailabilityPercent": 0.0, "ObservedDurationSec": 590.0, "ObservedDurationTicks": 5900000000 },
  "Artifacts": { "Samples": "a", "Events": "b", "Intervals": "c", "Summary": "d" }
}
'@
$rLrIpc0Res = Test-LongRunSummaryArtifact -Text $rLrIpc0 -FileName 'x.json'
Assert-True (Test-HasFinding $rLrIpc0Res.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + OkSampleCount=0 → INCONSISTENT_PASS（観測未成立）'
$rLrIpc0Ok = Test-LongRunSummaryArtifact -Text ($rLrIpc0.Replace('"OkSampleCount": 0', '"OkSampleCount": 60').Replace('"AvailabilityPercent": 0.0', '"AvailabilityPercent": 100.0')) -FileName 'x.json'
Assert-Equal 0 $rLrIpc0Ok.Findings.Count 'longrun OkSampleCount>0 → finding 0（偽陽性なし）'

$rLrRestart0 = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [ { "Item": "再起動シナリオ", "Pass": true, "Detail": "0 件" } ],
  "Notes": [],
  "Mode": "attach",
  "EarlyServiceExit": false,
  "Parameters": { "DurationSec": 600, "SampleIntervalSec": 10, "ExpectRestart": true, "MinAvailabilityPercent": 99 },
  "Summary": { "SampleCount": 60, "OkSampleCount": 60, "AvailabilityPercent": 100.0, "RestartCount": 0, "ObservedDurationSec": 590.0, "ObservedDurationTicks": 5900000000 },
  "Artifacts": { "Samples": "a", "Events": "b", "Intervals": "c", "Summary": "d" }
}
'@
$rLrRestart0Res = Test-LongRunSummaryArtifact -Text $rLrRestart0 -FileName 'x.json'
Assert-True (Test-HasFinding $rLrRestart0Res.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + ExpectRestart=true かつ RestartCount=0 → INCONSISTENT_PASS（B3 偽 PASS）'
$rLrRestartOk = Test-LongRunSummaryArtifact -Text ($rLrRestart0.Replace('"RestartCount": 0', '"RestartCount": 1')) -FileName 'x.json'
Assert-Equal 0 $rLrRestartOk.Findings.Count 'longrun ExpectRestart + RestartCount=1 → finding 0（偽陽性なし）'

# 観測時間下限 = max(DurationSec / 2, DurationSec - max(2 x SampleIntervalSec, 120))
#             = max(1800, 3480) = 3480 s（VELO-97 レビュー修正後の式 — 3600 s では
#             旧式と同じ値。/ 2 項の効き方は下の短時間フィクスチャで検証する）
$rLrShortRun = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [ { "Item": "観測時間", "Pass": true, "Detail": "30 s" } ],
  "Notes": [],
  "Mode": "attach",
  "EarlyServiceExit": false,
  "Parameters": { "DurationSec": 3600, "SampleIntervalSec": 10, "ExpectRestart": false, "MinAvailabilityPercent": 99 },
  "Summary": { "SampleCount": 4, "OkSampleCount": 4, "AvailabilityPercent": 100.0, "ObservedDurationSec": 30.0, "ObservedDurationTicks": 300000000 },
  "Artifacts": { "Samples": "a", "Events": "b", "Intervals": "c", "Summary": "d" }
}
'@
$rLrShortRes = Test-LongRunSummaryArtifact -Text $rLrShortRun -FileName 'x.json'
Assert-True (Test-HasFinding $rLrShortRes.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + 観測 30 s < 下限 3480 s → INCONSISTENT_PASS（早期終了）'
$rLrFullRun = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace('"ObservedDurationSec": 30.0, "ObservedDurationTicks": 300000000', '"ObservedDurationSec": 3590.0, "ObservedDurationTicks": 35900000000')) -FileName 'x.json'
Assert-Equal 0 $rLrFullRun.Findings.Count 'longrun 観測 3590 s >= 下限 3480 s → finding 0（偽陽性なし）'
# 境界（== 下限）は不合格にしない
$rLrEdgeRun = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace('"ObservedDurationSec": 30.0, "ObservedDurationTicks": 300000000', '"ObservedDurationSec": 3480.0, "ObservedDurationTicks": 34800000000')) -FileName 'x.json'
Assert-Equal 0 $rLrEdgeRun.Findings.Count 'longrun 観測 3480 s == 下限 → finding 0（境界含む）'

# VELO-97 レビュー修正 1（Claude-mac 独立レビュー）: EarlyServiceExit=true（サービスが
# 観測完走前に終了）と PASS の同居は INCONSISTENT_PASS — 打ち切り観測を完全な観測として
# PASS にしない。実機レビュー再現: 100 s 要求の観測を約 25 s で打ち切っても PASS。
# フィクスチャは観測時間 50 s == 下限（max(100/2, 100-120)=50）に一致させて
# 時間チェックを発火させず、EarlyServiceExit 検出だけを分離して検証する。
$rLrEarlyExit = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Verdict": "PASS",
  "Checks": [ { "Item": "IPC 可用性", "Pass": true, "Detail": "100 %" } ],
  "Notes": [],
  "Mode": "managed",
  "Parameters": { "DurationSec": 100, "SampleIntervalSec": 1, "ExpectRestart": false, "MinAvailabilityPercent": 99 },
  "EarlyServiceExit": true,
  "Summary": { "SampleCount": 50, "OkSampleCount": 50, "AvailabilityPercent": 100.0, "ObservedDurationSec": 50.0, "ObservedDurationTicks": 500000000 },
  "Artifacts": { "Samples": "a", "Events": "b", "Intervals": "c", "Summary": "d" }
}
'@
$rLrEarlyExitRes = Test-LongRunSummaryArtifact -Text $rLrEarlyExit -FileName 'x.json'
Assert-True (Test-HasFinding $rLrEarlyExitRes.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun PASS + EarlyServiceExit=true → INCONSISTENT_PASS（打ち切り観測）'
# 制御: EarlyServiceExit=false は従来どおり finding 0（偽陽性なし）
$rLrEarlyExitFalseText = $rLrEarlyExit.Replace('"EarlyServiceExit": true', '"EarlyServiceExit": false')
$rLrEarlyExitFalse = Test-LongRunSummaryArtifact -Text $rLrEarlyExitFalseText -FileName 'x.json'
Assert-Equal 0 $rLrEarlyExitFalse.Findings.Count 'longrun EarlyServiceExit=false → finding 0（偽陽性なし）'

# VELO-97 レビュー修正 1b: 短時間要求（120 s 以下）でも下限が効く —
# 旧式 max(0, 100 - max(2, 120)) = 0 でチェックが消えていた（実機レビューの再現条件:
# 100 s 要求を約 25 s で打ち切りでも PASS）。新式 max(100 / 2, 100 - 120) = 50 s →
# 観測 25 s は INCONSISTENT_PASS（EarlyServiceExit フラグなしでも検出）。
$rLrShortReqText = $rLrEarlyExitFalseText.Replace('"ObservedDurationSec": 50.0, "ObservedDurationTicks": 500000000', '"ObservedDurationSec": 25.0, "ObservedDurationTicks": 250000000')
$rLrShortReq = Test-LongRunSummaryArtifact -Text $rLrShortReqText -FileName 'x.json'
Assert-True (Test-HasFinding $rLrShortReq.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun 短時間要求 100 s + 観測 25 s < 下限 50 s → INCONSISTENT_PASS（/2 下限・フラグなし）'
# 境界（== 50 s）は不合格にしない（$rLrEarlyExitFalse が 50 s == 下限の境界兼制御）
$rLrShortReqEdge = Test-LongRunSummaryArtifact -Text ($rLrShortReqText.Replace('"ObservedDurationSec": 25.0, "ObservedDurationTicks": 250000000', '"ObservedDurationSec": 49.0, "ObservedDurationTicks": 490000000')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrShortReqEdge.Findings 'ERROR' 'INCONSISTENT_PASS') 'longrun 短時間要求 観測 49 s < 下限 50 s → INCONSISTENT_PASS（境界の直下）'

# VELO-97 レビュー修正 2: PASS の突き合わせに使うフィールドの欠落/Null は
# MISSING_FIELD ERROR（旧実装はスキップして finding 0 だった — 実機レビューで
# RestartCount / ObservedDurationSec / SampleIntervalSec すべて指摘 0 の穴を確認）。
$rLrNoObsDur = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace(', "ObservedDurationSec": 30.0, "ObservedDurationTicks": 300000000', '')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNoObsDur.Findings 'ERROR' 'MISSING_FIELD') 'longrun PASS + Summary.ObservedDurationSec 欠落 → MISSING_FIELD'
$rLrNoInterval = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"SampleIntervalSec": 10, ', '')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNoInterval.Findings 'ERROR' 'MISSING_FIELD') 'longrun PASS + Parameters.SampleIntervalSec 欠落 → MISSING_FIELD'
$rLrNoDuration = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace('"DurationSec": 3600, ', '')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNoDuration.Findings 'ERROR' 'MISSING_FIELD') 'longrun PASS + Parameters.DurationSec 欠落 → MISSING_FIELD'
$rLrNoRestartCountRes = Test-LongRunSummaryArtifact -Text ($rLrRestart0.Replace(', "RestartCount": 0', '')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNoRestartCountRes.Findings 'ERROR' 'MISSING_FIELD') 'longrun PASS + ExpectRestart=true + Summary.RestartCount 欠落 → MISSING_FIELD'
# Null（フィールドは存在するが値が null）も証跡不完全として検出
$rLrNullObsDur = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace('"ObservedDurationSec": 30.0, "ObservedDurationTicks": 300000000', '"ObservedDurationSec": null')) -FileName 'x.json'
Assert-True (Test-HasFinding $rLrNullObsDur.Findings 'ERROR' 'MISSING_FIELD') 'longrun PASS + Summary.ObservedDurationSec=null → MISSING_FIELD'
# 制御: FAIL のときは突き合わせ必須フィールドの欠落で MISSING_FIELD を追加しない
# （OkSampleCount 等の中核必須は従来どおり報告されるが、PASS 限定の追加要求ではない）
$rLrFailNoObsDur = Test-LongRunSummaryArtifact -Text ($rLrShortRun.Replace('"Verdict": "PASS"', '"Verdict": "FAIL"')) -FileName 'x.json'
$failMissingObsDur = @($rLrFailNoObsDur.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like '*ObservedDurationSec*' -and $_.Message -like '*Verdict=PASS requires*' })
Assert-Equal 0 $failMissingObsDur.Count 'longrun FAIL + ObservedDurationSec 欠落 → PASS 限定の MISSING_FIELD は出さない'

# VELO-97 再レビュー修正（Claude-mac 再レビュー）: OkSampleCount / Summary /
# Parameters 自体 / Parameters.ExpectRestart / EarlyServiceExit の Null・欠落も
# Verdict=PASS では MISSING_FIELD ERROR（旧実装はすべて finding 0 —
# OkSampleCount の null はフラグ反転で報告条件が常に偽、他はオブジェクト自体の
# Null / フィールド欠落で丸ごとスキップしていた）。
$rLrNullOkCount = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"OkSampleCount": 3600', '"OkSampleCount": null')) -FileName 'x.json'
$nullOkFindings = @($rLrNullOkCount.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'OkSampleCount'*" })
Assert-Equal 1 $nullOkFindings.Count 'longrun PASS + Summary.OkSampleCount=null → MISSING_FIELD'
$rLrNullSummary = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"Summary": { "SampleCount": 3600, "OkSampleCount": 3600, "FailedSampleCount": 0, "AvailabilityPercent": 100.0, "ObservedDurationSec": 3590.0, "ObservedDurationTicks": 35900000000 }', '"Summary": null')) -FileName 'x.json'
$nullSummaryFindings = @($rLrNullSummary.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'Summary'*" })
Assert-Equal 1 $nullSummaryFindings.Count 'longrun PASS + Summary=null → MISSING_FIELD（Summary 自体）'
$rLrNullParams = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"Parameters": { "DurationSec": 3600, "SampleIntervalSec": 10, "ExpectRestart": false, "MinAvailabilityPercent": 99 }', '"Parameters": null')) -FileName 'x.json'
$nullParamsFindings = @($rLrNullParams.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'Parameters'*" })
Assert-Equal 1 $nullParamsFindings.Count 'longrun PASS + Parameters=null → MISSING_FIELD（Parameters 自体）'
$rLrNoExpectRestart = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"ExpectRestart": false, ', '')) -FileName 'x.json'
$noExpectFindings = @($rLrNoExpectRestart.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'ExpectRestart'*" })
Assert-Equal 1 $noExpectFindings.Count 'longrun PASS + Parameters.ExpectRestart 欠落 → MISSING_FIELD（再起動チェックの黙り防止）'
$rLrNullExpectRestart = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"ExpectRestart": false', '"ExpectRestart": null')) -FileName 'x.json'
$nullExpectFindings = @($rLrNullExpectRestart.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'ExpectRestart'*" })
Assert-Equal 1 $nullExpectFindings.Count 'longrun PASS + Parameters.ExpectRestart=null → MISSING_FIELD'
$rLrNoEarlyFlag = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"EarlyServiceExit": false,', '')) -FileName 'x.json'
$noEarlyFindings = @($rLrNoEarlyFlag.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'EarlyServiceExit'*" })
Assert-Equal 1 $noEarlyFindings.Count 'longrun PASS + EarlyServiceExit 欠落 → MISSING_FIELD'
$rLrNullEarlyFlag = Test-LongRunSummaryArtifact -Text ($longrunGood.Replace('"EarlyServiceExit": false', '"EarlyServiceExit": null')) -FileName 'x.json'
$nullEarlyFindings = @($rLrNullEarlyFlag.Findings | Where-Object { $_.Code -eq 'MISSING_FIELD' -and $_.Message -like "*longrun-summary: field 'EarlyServiceExit'*" })
Assert-Equal 1 $nullEarlyFindings.Count 'longrun PASS + EarlyServiceExit=null → MISSING_FIELD'
# 制御: ExpectRestart=false（明示）なら RestartCount は必須ではない（finding 0 —
# $longrunGood 自身がこの制御。ExpectRestart=true のときだけ RestartCount を要求する）

$eventsGood = @'
Index,TimestampUtc,Type,Severity,Detail,From,To,Nic,DurationSec,Count,Explained
1,2026-12-22T10:05:00Z,ipc-fail,Warning,IPC read timeout,,,Ethernet,30,1,True
2,2026-12-22T10:06:00Z,nic-flap,Info,NIC down,,,Ethernet,,1,False
'@
$rEv = Test-LongRunEventsCsvArtifact -Text $eventsGood -FileName 'longrun_events_x.csv'
Assert-Equal 0 $rEv.Findings.Count '整合 events CSV → finding 0'
Assert-Equal 2 $rEv.Extract.ResultRows 'Extract: events 行数'
$rEvCol = Test-LongRunEventsCsvArtifact -Text ($eventsGood.Split("`n")[0].Replace(',Explained', ',ExplainedX')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rEvCol.Findings 'ERROR' 'MISSING_COLUMN') 'events カラム欠落 → MISSING_COLUMN'
$rEvEmpty = Test-LongRunEventsCsvArtifact -Text '' -FileName 'x.csv'
Assert-True (Test-HasFinding $rEvEmpty.Findings 'ERROR' 'UNPARSEABLE_CSV') 'events 空ファイル → UNPARSEABLE_CSV ERROR'
$rEvHeader = Test-LongRunEventsCsvArtifact -Text ($eventsGood.Split("`n")[0]) -FileName 'x.csv'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rEvHeader.Findings) 'events ヘッダのみ → 整合 PASS（0 行は正常形状）'
$rEvDup = Test-LongRunEventsCsvArtifact -Text ($eventsGood + "`n1,2026-12-22T10:07:00Z,ipc-fail,Warning,dup,,,Ethernet,30,1,") -FileName 'x.csv'
Assert-True (Test-HasFinding $rEvDup.Findings 'WARN' 'DUPLICATE_INDEX') 'events Index 重複 → WARN'

$intervalsGood = @'
FromUtc,ToUtc,Seconds,BytesDelta,Gbps,Valid,Note
2026-12-22T10:00:00Z,2026-12-22T10:01:00Z,60,750000000,100.0,True,
2026-12-22T10:01:00Z,2026-12-22T10:02:00Z,60,0,0.0,False,counter reset
'@
$rInt = Test-LongRunIntervalsCsvArtifact -Text $intervalsGood -FileName 'longrun_intervals_x.csv'
Assert-Equal 0 $rInt.Findings.Count '整合 intervals CSV → finding 0'
$rIntBad = Test-LongRunIntervalsCsvArtifact -Text ($intervalsGood.Replace(',True,', ',Yes,')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rIntBad.Findings 'ERROR' 'INVALID_ENUM') 'intervals Valid 不正 → INVALID_ENUM'
$rIntCol = Test-LongRunIntervalsCsvArtifact -Text ($intervalsGood.Split("`n")[0].Replace(',Note', ',NoteX')) -FileName 'x.csv'
Assert-True (Test-HasFinding $rIntCol.Findings 'ERROR' 'MISSING_COLUMN') 'intervals カラム欠落 → MISSING_COLUMN'

$samplesGood = @'
{"seq":1,"timestampUtc":"2026-12-22T10:00:00Z","ipcOk":true,"status":"Running"}
{"seq":2,"timestampUtc":"2026-12-22T10:00:30Z","ipcOk":false,"ipcError":"read timeout","status":"Unknown"}
{"seq":3,"timestampUtc":"2026-12-22T10:01:00Z","ipcOk":true,"status":"Running"}
'@
$rSm = Test-LongRunSamplesJsonlArtifact -Text $samplesGood -FileName 'longrun_samples_x.jsonl'
Assert-Equal 0 $rSm.Findings.Count '整合 samples JSONL → finding 0'
Assert-True ($rSm.Extract.Basis -match 'ipcOk=2') 'Extract: ipcOk 件数'
Assert-True ($rSm.Extract.Basis -match 'ipcFail=1') 'Extract: ipcFail 件数'
$rSmBroken = Test-LongRunSamplesJsonlArtifact -Text ($samplesGood + "`n{ broken") -FileName 'x.jsonl'
Assert-True (Test-HasFinding $rSmBroken.Findings 'ERROR' 'UNPARSEABLE_JSONL') 'samples 壊れた行 → UNPARSEABLE_JSONL'
$rSmNoSeq = Test-LongRunSamplesJsonlArtifact -Text '{"timestampUtc":"x","ipcOk":true}' -FileName 'x.jsonl'
Assert-True (Test-HasFinding $rSmNoSeq.Findings 'ERROR' 'MISSING_FIELD') 'samples seq 欠落 → MISSING_FIELD'
$rSmNoErr = Test-LongRunSamplesJsonlArtifact -Text '{"seq":1,"timestampUtc":"x","ipcOk":false}' -FileName 'x.jsonl'
Assert-True (Test-HasFinding $rSmNoErr.Findings 'WARN' 'MISSING_IPC_ERROR') 'samples 失敗理由欠落 → WARN MISSING_IPC_ERROR'
$rSmEmpty = Test-LongRunSamplesJsonlArtifact -Text '' -FileName 'x.jsonl'
Assert-True (Test-HasFinding $rSmEmpty.Findings 'ERROR' 'UNPARSEABLE_JSONL') 'samples 空 → UNPARSEABLE_JSONL ERROR'

# ---------------------------------------------------------------------------
# verify-browser-proxy.json
# ---------------------------------------------------------------------------
$proxyGood = @'
{
  "Url": "http://example.com/",
  "Connections": 8,
  "Repeat": 3,
  "Results": [
    { "Mode": "direct", "Connections": 8, "Seconds": 5.0, "AppBytes": 12500000, "Mbps": 20.0, "PerNic": [] },
    { "Mode": "proxy", "Connections": 8, "Seconds": 5.0, "AppBytes": 25000000, "Mbps": 40.0, "PerNic": [] }
  ],
  "Summary": [
    { "Mode": "direct", "Runs": 3, "AvgMbps": 20.0, "MedianMbps": 20.0, "StdDevMbps": 0.5 },
    { "Mode": "proxy", "Runs": 3, "AvgMbps": 40.0, "MedianMbps": 40.0, "StdDevMbps": 0.4 }
  ],
  "SettingsUnchanged": true,
  "SettingsBefore": "",
  "SettingsAfter": ""
}
'@
$rPx = Test-BrowserProxyArtifact -Text $proxyGood -FileName 'verify-browser-proxy.json'
Assert-Equal 0 $rPx.Findings.Count '整合 browser-proxy → finding 0'
$rPxChanged = Test-BrowserProxyArtifact -Text ($proxyGood.Replace('"SettingsUnchanged": true', '"SettingsUnchanged": false')) -FileName 'x.json'
Assert-True (Test-HasFinding $rPxChanged.Findings 'ERROR' 'SETTINGS_CHANGED') 'SettingsUnchanged=false → SETTINGS_CHANGED ERROR（安全境界）'
$rPxNoRes = Test-BrowserProxyArtifact -Text ($proxyGood.Replace('"Results": [', '"ResultsX": [')) -FileName 'x.json'
Assert-True (Test-HasFinding $rPxNoRes.Findings 'ERROR' 'MISSING_FIELD') 'Results 欠落 → MISSING_FIELD'
$rPxMode = Test-BrowserProxyArtifact -Text ($proxyGood.Replace('"Mode": "direct"', '"Mode": "vpn"')) -FileName 'x.json'
Assert-True (Test-HasFinding $rPxMode.Findings 'ERROR' 'INVALID_ENUM') 'Mode 不正 → INVALID_ENUM'
$rPxSummary = @'
{
  "Url": "http://example.com/", "Connections": 8, "Repeat": 1,
  "Results": [ { "Mode": "proxy", "Connections": 8, "Seconds": 5.0, "AppBytes": 1, "Mbps": 1.0, "PerNic": [] } ],
  "Summary": [ { "Mode": "proxy-1nic", "Runs": 1, "AvgMbps": 1.0 } ],
  "SettingsUnchanged": true
}
'@
$rPxSum = Test-BrowserProxyArtifact -Text $rPxSummary -FileName 'x.json'
Assert-True (Test-HasFinding $rPxSum.Findings 'WARN' 'SUMMARY_MODE_MISMATCH') 'Summary/Results mode 不整合 → WARN'

# VELO-148: 有効反復数（Results.Valid）と Summary.Runs / FailedRuns のモード別照合。
# $Modes = 順序付き @{ モード = 各反復の Valid }。Summary は一致する値で作り、
# 不整合は戻り値を書き換えて作る。JSON の形は verify-browser-proxy.ps1 の出力に合わせる。
function New-ProxyRunArtifact {
    param([System.Collections.Specialized.OrderedDictionary]$Modes)
    $rows = @()
    $summary = @()
    foreach ($mode in $Modes.Keys) {
        $flags = @($Modes[$mode])
        for ($i = 0; $i -lt $flags.Count; $i++) {
            $mbps = $null
            $failures = @()
            if ($flags[$i]) { $mbps = 40.0 }
            else { $failures = @([PSCustomObject]@{ Connection = 1; ExitCode = 18; HttpStatus = '200'; Bytes = 10; Reason = 'curl exit code 18' }) }
            $rows += [PSCustomObject]@{
                Mode = $mode; Connections = 1; Seconds = 5.0; AppBytes = 25000000; Mbps = $mbps
                PerNic = @(); Valid = $flags[$i]; Failures = $failures; Repeat = $i + 1
            }
        }
        $ok = @($flags | Where-Object { $_ }).Count
        $avg = $null
        if ($ok -gt 0) { $avg = 40.0 }
        $summary += [PSCustomObject]@{ Mode = $mode; Runs = $ok; AvgMbps = $avg; MedianMbps = $avg; StdDevMbps = $avg; FailedRuns = $flags.Count - $ok }
    }
    return [PSCustomObject]@{
        Url = 'http://example.com/'; Connections = 1; Repeat = 3
        Results = $rows; Summary = $summary; SettingsUnchanged = $true
    }
}
function Get-FindingText { param($Findings) return (@($Findings | ForEach-Object { "$($_.Level) $($_.Code) $($_.Message)" }) -join "`n") }

$pxOk = New-ProxyRunArtifact ([ordered]@{ 'direct' = @($true, $true, $true); 'proxy-1nic' = @($true, $true, $true); 'proxy' = @($true, $true, $true) })
$pxPartial = New-ProxyRunArtifact ([ordered]@{ 'direct' = @($true, $true, $true); 'proxy' = @($true, $false, $true) })
$pxNone = New-ProxyRunArtifact ([ordered]@{ 'direct' = @($true, $true, $true); 'proxy' = @($false, $false, $false) })
$pxCount = New-ProxyRunArtifact ([ordered]@{ 'direct' = @($true, $true, $true); 'proxy' = @($true, $false, $true) })
$pxCount.Summary[1].Runs = 3
$pxCount.Summary[1].FailedRuns = 0
# 値は正しいが 1 要素の配列になっている成果物（スカラーに展開して通さない）。
$pxArray = @{}
foreach ($field in @('Valid', 'Runs', 'FailedRuns')) {
    $pxArray[$field] = New-ProxyRunArtifact ([ordered]@{ 'direct' = @($true) })
    $target = if ($field -eq 'Valid') { $pxArray[$field].Results[0] } else { $pxArray[$field].Summary[0] }
    $target.$field = @(, $target.$field)
}

# 通常の入口（validate-artifacts.ps1）を子プロセスで実行し、終了コードと診断を確認する。
$pxDir = Join-Path ([System.IO.Path]::GetTempPath()) ("velo148-" + [guid]::NewGuid().ToString('N'))
$pxShell = (Get-Process -Id $PID).Path
$pxValidate = Join-Path $PSScriptRoot '../validate-artifacts.ps1'
New-Item -ItemType Directory -Path $pxDir | Out-Null
try {
    $pxCases = @(
        @{ Name = '全成功'; Json = ($pxOk | ConvertTo-Json -Depth 6); Exit = 0; Verdict = 'PASS'; Codes = '' }
        @{ Name = '一部失敗'; Json = ($pxPartial | ConvertTo-Json -Depth 6); Exit = 0; Verdict = 'PASS'; Codes = 'WARN FAILED_RUNS' }
        @{ Name = '全失敗'; Json = ($pxNone | ConvertTo-Json -Depth 6); Exit = 1; Verdict = 'FAIL'; Codes = 'ERROR NO_VALID_RUNS' }
        @{ Name = '集計不一致'; Json = ($pxCount | ConvertTo-Json -Depth 6); Exit = 1; Verdict = 'FAIL'; Codes = 'WARN FAILED_RUNS,ERROR RUN_COUNT_MISMATCH,ERROR RUN_COUNT_MISMATCH' }
        @{ Name = 'Valid が配列'; Json = ($pxArray['Valid'] | ConvertTo-Json -Depth 6); Exit = 1; Verdict = 'FAIL'; Codes = 'ERROR INVALID_VALID_FLAG,ERROR NO_VALID_RUNS' }
        @{ Name = 'Runs が配列'; Json = ($pxArray['Runs'] | ConvertTo-Json -Depth 6); Exit = 1; Verdict = 'FAIL'; Codes = 'ERROR RUN_COUNT_MISMATCH' }
        @{ Name = 'FailedRuns が配列'; Json = ($pxArray['FailedRuns'] | ConvertTo-Json -Depth 6); Exit = 1; Verdict = 'FAIL'; Codes = 'ERROR RUN_COUNT_MISMATCH' }
        @{ Name = '旧形式'; Json = $proxyGood; Exit = 0; Verdict = 'PASS'; Codes = '' }
    )
    foreach ($case in $pxCases) {
        $pxFile = Join-Path $pxDir 'verify-browser-proxy.json'
        $pxReport = Join-Path $pxDir 'report.txt'
        Remove-Item -LiteralPath $pxReport -ErrorAction SilentlyContinue
        [System.IO.File]::WriteAllText($pxFile, $case.Json)
        $null = & $pxShell -NoProfile -ExecutionPolicy Bypass -File $pxValidate -Path $pxFile -ReportPath $pxReport
        Assert-Equal $case.Exit $LASTEXITCODE "validate-artifacts $($case.Name) → 終了コード"
        $entry = ([System.IO.File]::ReadAllText($pxReport) | ConvertFrom-Json).Results[0]
        Assert-Equal $case.Verdict $entry.Verdict "validate-artifacts $($case.Name) → 整合性"
        Assert-Equal $case.Codes (@($entry.Findings | Where-Object { $_ } | ForEach-Object { "$($_.Level) $($_.Code)" }) -join ',') "validate-artifacts $($case.Name) → 診断"
    }
}
finally { Remove-Item -LiteralPath $pxDir -Recurse -Force }

$rPxPartial = Test-BrowserProxyArtifact -Text ($pxPartial | ConvertTo-Json -Depth 6)
Assert-True ((Get-FindingText $rPxPartial.Findings) -like "*mode 'proxy' has 1 failed repeat(s): Results``[5``] (repeat 2); the 2 valid*") '一部失敗 → 失敗した反復と有効反復数を示す'
Assert-True ($rPxPartial.Extract.Basis -like '*direct valid=3/failed=0, proxy valid=2/failed=1*') '一部失敗 → 根拠にモード別の件数'
$rPxNone = Test-BrowserProxyArtifact -Text ($pxNone | ConvertTo-Json -Depth 6)
Assert-True ((Get-FindingText $rPxNone.Findings) -like "*mode 'proxy' has no valid repeat (failed=3)*not comparable*") '全失敗 → 該当モードを比較不能と明示'
Assert-True ((Get-FindingText $rPxNone.Findings) -notlike "*mode 'direct'*") '全失敗モード以外は指摘しない'
Assert-True (-not $rPx.Extract.Basis.Contains('runs:')) '旧形式 → 件数を推測して報告しない'

# 記録の破損: いずれも黙って通さない。
$pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
$pxBad.Results[0].Valid = 'false'
$rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'INVALID_VALID_FLAG') 'Valid が文字列 "false" → ERROR（true 扱いしない）'
$pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
$pxBad.Results[0].PSObject.Properties.Remove('Valid')
$rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'INVALID_VALID_FLAG') '現行形式で一部の Valid 欠落 → ERROR（旧形式扱いしない）'
$pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
foreach ($row in $pxBad.Results) { $row.PSObject.Properties.Remove('Valid') }
$rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'INVALID_VALID_FLAG') 'FailedRuns があり Valid が全行欠落 → ERROR'
foreach ($field in @('Runs', 'FailedRuns')) {
    $pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
    $pxBad.Summary[0].PSObject.Properties.Remove($field)
    $rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
    Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'RUN_COUNT_MISMATCH') "Summary.$field 欠落 → RUN_COUNT_MISMATCH"
}
$pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
$pxBad.Summary = @($pxBad.Summary | Where-Object { $_.Mode -ne 'proxy' })
$rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'RUN_COUNT_MISMATCH') 'Summary にモードがない → RUN_COUNT_MISMATCH'
$pxBad = $pxOk | ConvertTo-Json -Depth 6 | ConvertFrom-Json
$pxBad.Results = @($pxBad.Results | Where-Object { $_.Mode -ne 'proxy' })
$rPxBad = Test-BrowserProxyArtifact -Text ($pxBad | ConvertTo-Json -Depth 6)
Assert-True (Test-HasFinding $rPxBad.Findings 'ERROR' 'NO_VALID_RUNS') 'Summary だけにあるモード → NO_VALID_RUNS'

# ---------------------------------------------------------------------------
# nic-inventory / nic-statistics-diagnosis
# ---------------------------------------------------------------------------
$nicGood = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "Summary": { "TotalCount": 5, "CandidateCount": 2 },
  "Adapters": [
    { "Name": "Ethernet", "Candidate": true },
    { "Name": "Ethernet 2", "Candidate": true },
    { "Name": "vEthernet (WSL)", "Candidate": false }
  ]
}
'@
$rNic = Test-NicInventoryArtifact -Text $nicGood -FileName 'nic-inventory_20261222.json'
Assert-Equal 0 $rNic.Findings.Count '整合 nic-inventory → finding 0'
Assert-Equal 2 $rNic.Extract.NicCount 'Extract: candidate NIC 数'
$rNicMismatch = Test-NicInventoryArtifact -Text ($nicGood.Replace('"CandidateCount": 2', '"CandidateCount": 3')) -FileName 'x.json'
Assert-True (Test-HasFinding $rNicMismatch.Findings 'WARN' 'COUNT_MISMATCH') 'CandidateCount 不整合 → WARN'
$rNicNoGen = Test-NicInventoryArtifact -Text ($nicGood.Replace('"GeneratedAt"', '"GeneratedAtX"')) -FileName 'x.json'
Assert-True (Test-HasFinding $rNicNoGen.Findings 'ERROR' 'MISSING_FIELD') 'GeneratedAt 欠落 → MISSING_FIELD'

$diagGood = @'
{
  "GeneratedAt": "2026-12-22T10:00:00",
  "StatisticsPlan": { "Primary": "NetAdapter" },
  "PerfCounterClass": { "Available": true },
  "Adapters": [ { "Name": "Ethernet" } ]
}
'@
$rDiag = Test-NicStatisticsDiagnosisArtifact -Text $diagGood -FileName 'nic-statistics-diagnosis_20261222.json'
Assert-Equal 0 $rDiag.Findings.Count '整合 diagnosis → finding 0'
$rDiagNoPlan = Test-NicStatisticsDiagnosisArtifact -Text ($diagGood.Replace('"StatisticsPlan"', '"StatisticsPlanX"')) -FileName 'x.json'
Assert-True (Test-HasFinding $rDiagNoPlan.Findings 'ERROR' 'MISSING_FIELD') 'StatisticsPlan 欠落 → MISSING_FIELD'

# ---------------------------------------------------------------------------
# multilan benchmark ダンプ（M1 download 経路）
# ---------------------------------------------------------------------------
$rBm = Test-MultilanBenchmarkArtifact -Text $benchJson -FileName 'down_agg_run1.json'
Assert-Equal 0 $rBm.Findings.Count '整合 benchmark download → finding 0'
Assert-Equal 'Download' $rBm.Extract.Direction 'Extract: 測定方向 Download'
Assert-Equal 'Aggregate' $rBm.Extract.Mode 'Extract: 命名ヒントから Mode=Aggregate'
Assert-Equal 2 $rBm.Extract.NicCount 'Extract: PerNic NIC 数'
# トップレベルの Direction のみ置換（PerNic 行は Download のまま → 方向矛盾も併発）。
# MeasurementBasis に続くもの = トップレベル行のみ（regex で文脈指定）。
$rBmDirText = $benchJson -replace '"Direction": "Download",(\s*"MeasurementBasis")', '"Direction": "Sideways",$1'
$rBmDir = Test-MultilanBenchmarkArtifact -Text $rBmDirText -FileName 'x.json'
Assert-True (Test-HasFinding $rBmDir.Findings 'ERROR' 'INVALID_ENUM') 'Direction 不正 → INVALID_ENUM'
Assert-True (Test-HasFinding $rBmDir.Findings 'ERROR' 'DIRECTION_CONFLICT') 'トップレベル/PerNic の Direction 矛盾 → DIRECTION_CONFLICT'
$rBmNoPerNic = Test-MultilanBenchmarkArtifact -Text ($benchJson.Replace('"PerNic": [', '"PerNicX": [')) -FileName 'x.json'
Assert-True (Test-HasFinding $rBmNoPerNic.Findings 'ERROR' 'MISSING_FIELD') 'PerNic 欠落 → MISSING_FIELD'
$rBmEmptyPerNic = @'
{
  "StartedAtUtc": "2026-12-22T10:00:00Z", "DurationSeconds": 30, "Host": "h", "Port": 5201,
  "Strategy": "RoundRobin", "Direction": "Upload",
  "Totals": { "TotalBytesSent": 0, "TotalBytesReceived": 0 },
  "PerNic": []
}
'@
$rBmE = Test-MultilanBenchmarkArtifact -Text $rBmEmptyPerNic -FileName 'x.json'
Assert-True (Test-HasFinding $rBmE.Findings 'ERROR' 'NO_PER_NIC_DATA') 'PerNic 空 → NO_PER_NIC_DATA ERROR'
# PerNic 行の Direction がトップレベルと矛盾（明示フィクスチャ —
# 既存行に Direction キーを重複追加すると JSON 重複キーで曖昧になるため）
$benchDirConflict = @'
{
  "StartedAtUtc": "2026-12-22T10:00:00Z", "DurationSeconds": 30, "Host": "h", "Port": 5201,
  "Strategy": "RoundRobin", "Direction": "Download", "MeasurementBasis": "AppBytes",
  "Totals": { "TotalBytesSent": 0, "TotalBytesReceived": 1875000000 },
  "PerNic": [
    { "NicName": "Ethernet", "InterfaceIndex": 12, "BytesSent": 0, "BytesReceived": 1875000000, "Direction": "Upload", "Errors": [] }
  ]
}
'@
$rBmRowDir = Test-MultilanBenchmarkArtifact -Text $benchDirConflict -FileName 'x.json'
Assert-True (Test-HasFinding $rBmRowDir.Findings 'ERROR' 'DIRECTION_CONFLICT') 'PerNic 行 Direction 矛盾 → DIRECTION_CONFLICT'
$rBmErr = Test-MultilanBenchmarkArtifact -Text ($benchJson.Replace('"Errors": []', '"Errors": ["connect timeout"]')) -FileName 'x.json'
Assert-True (Test-HasFinding $rBmErr.Findings 'WARN' 'PER_NIC_ERRORS') 'PerNic Errors → WARN'
$rBmZero = Test-MultilanBenchmarkArtifact -Text ($benchJson.Replace('"TotalBytesReceived": 3750000000', '"TotalBytesReceived": 0')) -FileName 'x.json'
Assert-True (Test-HasFinding $rBmZero.Findings 'WARN' 'NO_TRANSFER_DATA') 'download + TotalBytesReceived=0 → WARN（PASS 証跡にならない）'
# 命名ヒント: single 命名に複数 NIC → ERROR（単独/合算混同）
$rBmSingle2 = Test-MultilanBenchmarkArtifact -Text $benchJson -FileName 'down_single_Ethernet_run1.json'
Assert-True (Test-HasFinding $rBmSingle2.Findings 'ERROR' 'MODE_CONFLICT') 'single 命名 + PerNic 2 NIC → MODE_CONFLICT ERROR'
# agg 命名に 1 NIC → WARN（1 NIC 版は明示フィクスチャ）
$bench1Nic = @'
{
  "StartedAtUtc": "2026-12-22T10:00:00Z", "DurationSeconds": 30, "Host": "h", "Port": 5201,
  "Strategy": "RoundRobin", "Direction": "Upload", "MeasurementBasis": "AppBytes",
  "Totals": { "TotalBytesSent": 1875000000, "TotalBytesReceived": 0 },
  "PerNic": [
    { "NicName": "Ethernet", "InterfaceIndex": 12, "BytesSent": 1875000000, "BytesReceived": 0, "Direction": "Upload", "Errors": [] }
  ]
}
'@
$rBmAgg1 = Test-MultilanBenchmarkArtifact -Text $bench1Nic -FileName 'down_agg_run1.json'
Assert-True (Test-HasFinding $rBmAgg1.Findings 'WARN' 'MODE_CONFLICT') 'agg 命名 + PerNic 1 NIC → WARN MODE_CONFLICT'
$rBmUpload = Test-MultilanBenchmarkArtifact -Text $bench1Nic -FileName 'up_single_Ethernet_run1.json'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rBmUpload.Findings) '整合 upload single → 整合性 PASS'

# ---------------------------------------------------------------------------
# Test-ArtifactText ディスパッチ + Get-ArtifactVerdict
# ---------------------------------------------------------------------------
$rUnknown = Test-ArtifactText -FileName 'notes.txt' -Text 'hello'
Assert-Equal 'unknown' $rUnknown.Kind '未知拡張子 → unknown'
Assert-True (Test-HasFinding $rUnknown.Findings 'WARN' 'UNKNOWN_ARTIFACT') 'unknown → WARN のみ'
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $rUnknown.Findings) 'WARN のみ → 整合性 PASS（ERROR にしない）'
$rUnknownEmpty = Test-ArtifactText -FileName 'notes.txt' -Text ''
Assert-Equal 0 $rUnknownEmpty.Findings.Count 'unknown 空テキスト → finding 0'
$rSniff = Test-ArtifactText -FileName 'run-dump.json' -Text $benchJson
Assert-Equal 'multilan-benchmark' $rSniff.Kind '中身 sniff で種別解決（名前なし .json）'
$rDispatchVerify = Test-ArtifactText -FileName 'velocix-verify_20261222.json' -Text $verifyGood
Assert-Equal 'velocix-verify' $rDispatchVerify.Kind 'ディスパッチ: velocix-verify'
$rDispatchLr = Test-ArtifactText -FileName 'longrun_summary_20261222.json' -Text $longrunGood
Assert-Equal 'longrun-summary' $rDispatchLr.Kind 'ディスパッチ: longrun-summary'

# Exercise discovery, exit code and per-file results through the public CLI.
$fixtureDir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
[void][IO.Directory]::CreateDirectory($fixtureDir)
function Write-PhysicalFixture($name, $record) {
    $record | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $fixtureDir $name) -Encoding utf8
}
try {
    $rows = foreach ($scope in 'A','B','ALL') {
        @{ Mode = $(if ($scope -eq 'ALL') { 'Aggregate' } else { 'Single' })
           Timestamp = '2026-12-28T12:00:00'; ElapsedSeconds = 1; Connections = $(if ($scope -eq 'ALL') { 2 } else { 1 })
           AppMB = 10; TotalGbps = 0.08; Established = 0; Failed = 0; Note = ''
           Scope = $scope; Run = 1; Verified = $true; RealFailure = $false; SendCheck = 'PASS' }
    }
    $report = @{
        GeneratedAt = '2026-12-28T12:00:00'; Verdict = 'PASS'; VerdictNotes = @()
        Parameters = @{ Runs = 1; MinAggregationRatio = 1.8; MaxCoV = 0.1; CheckTailscale = $false }
        Candidates = @(@{ Name = 'A'; IfIndex = 10; FilterAmbiguous = $false }, @{ Name = 'B'; IfIndex = 11; FilterAmbiguous = $false })
        Cli = @{}; StatisticsSource = @{}; CrossCheck = @{}; Tailscale = $null; Caveats = @()
        Statistics = @{
            SinglePerNic = @{ A = @{ Mean = 0.08 }; B = @{ Mean = 0.08 } }
            Aggregate = @{ Mean = 0.16; CoV = $null }
            Comparison = @{ BestNic = 'A'; BestSingleMeanGbps = 0.08; AggregateMeanGbps = 0.16; AggregationRatioVsBest = 2 }
        }
        SendVerification = @{ Single = @{}; Aggregate = @{} }
        Restore = @{ Pass = $true; TcpReconnectOk = $true; DnsProbed = $false; DnsOk = $null }
        Runs = $rows; Checks = @(1..5 | ForEach-Object { @{ Item = "check $_"; Pass = $true; Detail = '' } })
    }
    $rows[2].TotalGbps = 0.16
    $rows[2].AppMB = 20
    foreach ($mode in 'Single','Aggregate') {
        foreach ($nic in $report.Candidates) {
            $report.SendVerification[$mode][$nic.Name] = @{
                IfIndex = $nic.IfIndex; Runs = 1; Pass = 1; Fail = 0; NotObservable = 0
                CounterSources = @('Get-NetAdapterStatistics')
            }
        }
    }
    Write-PhysicalFixture 'acceptance_20261228_120001.json' $report
    # Change one fact in a fresh copy each time, and check the public CLI
    # exit code for that file alone.
    $validator = Join-Path $PSScriptRoot '../validate-artifacts.ps1'
    $baseline = $report | ConvertTo-Json -Depth 10
    foreach ($defect in 'SingleCounts','FailedConnections','UnknownScope','MissingSpeed','TextSpeed','InflatedRatio','SuppressedRatio','DifferentAggregate') {
        $broken = $baseline | ConvertFrom-Json
        switch ($defect) {
            'MissingSpeed' { $broken.Runs[0].PSObject.Properties.Remove('TotalGbps') }
            'TextSpeed' { $broken.Runs[0].TotalGbps = 'broken' }
            'SuppressedRatio' {
                $broken.Statistics.Comparison.BestSingleMeanGbps = $null
                $broken.Statistics.Comparison.AggregationRatioVsBest = $null
                $broken.Checks = @($broken.Checks[0,1,2,4])
            }
            'DifferentAggregate' {
                $broken.Statistics.Comparison.AggregateMeanGbps = 0.32
                $broken.Statistics.Comparison.AggregationRatioVsBest = 4
            }
            'InflatedRatio' { $broken.Statistics.Comparison.AggregationRatioVsBest = 1000 }
            'SingleCounts' { $broken.SendVerification.Single.A.Pass = 0; $broken.SendVerification.Single.A.Fail = 1 }
            'FailedConnections' { $broken.Runs[0].Failed = 2 }
            'UnknownScope' { $broken.Runs[0].Scope = 'ghost' }
        }
        $caseName = 'acceptance_20261228_120008.json'
        Write-PhysicalFixture $caseName $broken
        & $validator -Path (Join-Path $fixtureDir $caseName)
        Assert-Equal 1 $LASTEXITCODE "$defect alone exits 1"
        Remove-Item -LiteralPath (Join-Path $fixtureDir $caseName)
    }
    foreach ($scenario in 'NoAggregate','ZeroBaseline') {
        $valid = $baseline | ConvertFrom-Json
        $cmp = $valid.Statistics.Comparison
        $cmp.AggregationRatioVsBest = $null
        if ($scenario -eq 'NoAggregate') {
            $valid.Candidates = @($valid.Candidates[0])
            $valid.Runs = @($valid.Runs[0])
            $valid.Statistics.SinglePerNic.PSObject.Properties.Remove('B')
            $valid.SendVerification.Single.PSObject.Properties.Remove('B')
            $valid.SendVerification.Aggregate = [pscustomobject]@{}
            $valid.Statistics.Aggregate = $null
            $cmp.AggregateMeanGbps = $null
            $cmp.BestSingleMeanGbps = $null
            $cmp.BestNic = $null
            $valid.Checks = @($valid.Checks[0,1,4])
            $valid.Checks[0].Pass = $false
            $valid.Verdict = 'PARTIAL'
            $valid.VerdictNotes = @('one candidate')
        } else {
            $valid.Statistics.SinglePerNic.A.Mean = 0
            $valid.Statistics.SinglePerNic.B.Mean = 0
            $valid.Runs[0].TotalGbps = 0
            $valid.Runs[1].TotalGbps = 0
            $cmp.BestSingleMeanGbps = 0
            $valid.Checks = @($valid.Checks[0,1,2,4])
        }
        Write-PhysicalFixture $caseName $valid
        & $validator -Path (Join-Path $fixtureDir $caseName)
        Assert-Equal 0 $LASTEXITCODE "$scenario with null ratio exits 0"
        Remove-Item -LiteralPath (Join-Path $fixtureDir $caseName)
    }
    $report.SendVerification.Single.A.Pass = 0
    $report.SendVerification.Single.A.NotObservable = 1
    $report.SendVerification.Single.A.CounterSources = @()
    $rows[0].Verified = $false
    $rows[0].SendCheck = 'NOT_OBSERVABLE'
    $report.Verdict = 'PARTIAL'
    $report.VerdictNotes = @('unobservable')
    Write-PhysicalFixture 'acceptance_20261228_120002.json' $report
    $report.Statistics.SinglePerNic.Remove('A')
    $report.Statistics.Comparison.BestNic = 'B'
    $report.SendVerification.Single.Remove('A')
    $rows[0].AppMB = 0
    $rows[0].TotalGbps = 0
    $rows[0].Note = 'CLI failure'
    $rows[0].RealFailure = $true
    $rows[0].SendCheck = ''
    $report.Checks[1].Pass = $false
    $report.Verdict = 'FAIL'
    $report.VerdictNotes = @('CLI failure')
    Write-PhysicalFixture 'acceptance_20261228_120003.json' $report
    Write-PhysicalFixture 'list_20261228_120000.json' @{ Adapters = @() }
    Write-PhysicalFixture 'transfer_20261228_120000.json' @{ PerNic = @() }
    $validator = Join-Path $PSScriptRoot '../validate-artifacts.ps1'
    & $validator -Path $fixtureDir
    Assert-Equal 0 $LASTEXITCODE 'consistent PASS/PARTIAL/FAIL reports exit 0'
    $report.Verdict = 'PASS'
    $report.VerdictNotes = @()
    Write-PhysicalFixture 'acceptance_20261228_120004.json' $report
    Write-PhysicalFixture 'acceptance_20261228_120005.json' @{ Verdict = 'PARTIAL' }
    $report.Verdict = 'FAIL'
    $report.VerdictNotes = @('CLI failure')
    $report.Checks[1].Pass = 'false'
    Write-PhysicalFixture 'acceptance_20261228_120006.json' $report
    # With every single baseline blocked, even a failed aggregate follows
    # the producer's earlier no-single-run PARTIAL branch.
    foreach ($i in 0,1) {
        $report.Candidates[$i].FilterAmbiguous = $true
        $rows[$i].Run = 0
        $rows[$i].Verified = $false
        $rows[$i].RealFailure = $false
        $rows[$i].SendCheck = ''
    }
    $report.SendVerification.Single.Clear()
    $report.SendVerification.Aggregate.A.Pass = 0
    $report.SendVerification.Aggregate.A.Fail = 1
    foreach ($row in $rows[0,1]) {
        $row.ElapsedSeconds = 0
        $row.Connections = 0
        $row.AppMB = 0
        $row.TotalGbps = 0
        $row.Note = 'BLOCKED'
    }
    $rows[2].RealFailure = $true
    $rows[2].Verified = $false
    $rows[2].SendCheck = 'FAIL'
    $report.Checks[1].Pass = $false
    $report.Checks[2].Pass = $false
    $report.Statistics.Comparison.BestNic = $null
    $report.Statistics.SinglePerNic.Clear()
    $report.Statistics.Comparison.BestSingleMeanGbps = $null
    $report.Statistics.Comparison.AggregationRatioVsBest = $null
    $report.Checks = @($report.Checks[0,1,2,4])
    $report.Verdict = 'PARTIAL'
    $report.VerdictNotes = @('all baselines blocked')
    Write-PhysicalFixture 'acceptance_20261228_120007.json' $report
    & $validator -Path (Join-Path $fixtureDir 'acceptance_20261228_120007.json')
    Assert-Equal 0 $LASTEXITCODE 'all single baselines blocked with null ratio exits 0'
    $resultsPath = Join-Path $fixtureDir 'results.json'
    & $validator -Path $fixtureDir -ReportPath $resultsPath
    Assert-Equal 1 $LASTEXITCODE 'corrupt reports exit 1'
    $files = (Get-Content -Raw $resultsPath | ConvertFrom-Json).Results
    $physical = @($files | Where-Object Kind -eq 'physical-nic-acceptance' | Sort-Object File)
    Assert-Equal 7 $physical.Count 'recognized physical summaries'
    Assert-Equal 'PASS,PASS,PASS,FAIL,FAIL,FAIL,PASS' ($physical.Verdict -join ',') 'file integrity by fixture'
    Assert-Equal 2 @($files | Where-Object Kind -eq 'unknown').Count 'raw list and transfer stay out of scope'
} finally {
    [IO.Directory]::Delete($fixtureDir, $true)
}

# Get-ArtifactVerdict の判定
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings @()) 'finding 0 → PASS'
$warnOnly = @(New-ArtifactFinding -Level 'WARN' -Code 'X' -Message 'w')
Assert-Equal 'PASS' (Get-ArtifactVerdict -Findings $warnOnly) 'WARN のみ → PASS'
$withError = @($warnOnly + (New-ArtifactFinding -Level 'ERROR' -Code 'Y' -Message 'e'))
Assert-Equal 'FAIL' (Get-ArtifactVerdict -Findings $withError) 'ERROR 1 件 → FAIL'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
Write-Host '注: このテストは合成フィクスチャによる検査ロジックの検証です。実機で生成された'
Write-Host '    成果物の再実行・数値の再計算は独立レビュー（docs/ACCEPTANCE_RUNBOOK.md §7.5）が正本。'

if ($script:Fail -gt 0) { exit 1 }
exit 0