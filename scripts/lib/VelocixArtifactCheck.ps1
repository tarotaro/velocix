<#
.SYNOPSIS
    VELOCIX — 受入ゲート成果物（JSON/CSV/JSONL）の静的バリデーション（純粋関数のみ・VELO-78）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md §7 / §11.2 の成果物静的検査
    （scripts/validate-artifacts.ps1）の判定部分。このファイルは
    「ドットソースして関数定義のみを使う」ことを前提としており、単独実行しても
    ファイル読み書き・ネットワークアクセスを一切行わない（入力はすべてテキスト）。

    検査の目的（runbook §11.2 / issue VELO-78）:
      - 生成済み JSON/CSV 成果物の**欠落フィールド**を検出する。
      - **不正な verdict**（許容集合にない判定値）を検出する。
      - **単独測定と合算測定の混同**（Mode/Direction の不整合、Single のみの
       results にゲート PASS、single 命名のファイルに複数 NIC 等）を診断する。
      - **不完全な証跡を PASS 扱いしない**: 記録された verdict が PASS 系でも、
        根拠が不完全なら INCONSISTENT_PASS として ERROR にする。
        velocix-verify の PASS 証跡として必要なフィールド:
        - `Gate.Evaluated` = true
        - `Gate.Checks` が非空かつ全項目 `Pass` = true
        - `Gate.SendCheckCounts` に `PASS` / `FAIL` / `NOT_OBSERVABLE` の
          3 フィールドが揃い、いずれも非負整数で `FAIL` = 0 かつ
          `NOT_OBSERVABLE` = 0（生成元は評価時に 3 フィールドすべてを書く —
          内部フィールドの欠落・null・不正値も証跡不完全 — VELO-78 レビュー修正）
        - `Gate.RunsComplete` = true
        - `Results` に Single と Aggregate の両行（単独/合算混同禁止）
      - **Acceptance ブロックの偽 PASS 禁止（VELO-93）**: verify-bandwidth.ps1
        の `Acceptance`（T2b / T7 / 反復充足 — docs/VALIDATION_PLAN.md
        §3.2/§3.3）が存在する場合、記録された PASS 主張と証跡の一致を検査する:
        - `Acceptance.T2b` / `Acceptance.T7` の Verdict が PASS 系なのに
          `Executed` が true でない（未実行フラグの PASS 化）→ ERROR
        - `Acceptance.Verdict` = PASS なのに中核ゲート未 PASS / 反復不足
          （`Count` < `RequiredCount`・`RunsSufficient` / `DurationSufficient`
          が false）/ CoV > 閾値 / `Reasons` 非空 → ERROR
        - `Gate.Checks` の項目で `Result` = PASS なのに `Pass` = false → ERROR
        Acceptance ブロック自体の欠落（VELO-93 以前の成果物）は WARN のみ —
        中核ゲートの証跡としては引き続き有効（完全な M1 受入は構成されない）。
      - 各ファイルの**測定方向・NIC・判定根拠**を Extract として報告する
        （完了条件「成果物検査が測定方向・NIC・判定根拠を区別する」）。
      - **M1 受入の構成チェック（VELO-93・Get-M1AcceptanceComposition）**:
        複数の velocix-verify 成果物から「中核 upload / 中核 download / T2b /
        T7」の証跡の有無を項目別に報告する（runbook §4.4 / 付録F.2 の解除条件
        の機械チェック。ファイル単位の verdict は変更しない）。

    判定モデル:
      - finding は ERROR / WARN の 2 準位。
        ERROR = 成果物として信頼できない（欠落・不正・矛盾・変更の痕跡）。
        WARN  = 疑わしい点・補助情報（判定根拠の弱さ・空成果物・命名の疑い）。
      - ファイル判定（Get-ArtifactVerdict）: ERROR 1 件以上 → FAIL、
        さもなければ PASS（WARN は表示されるが FAIL にしない）。
      - **この PASS は「成果物の整合性」であり、ゲート判定の PASS ではない。**
        ゲート判定（M1 の PASS 等）は verify-bandwidth.ps1 等の正本出力であり、
        本検査はそれが記録上の矛盾なく保存されているかを確認するだけ。

    対応する成果物（ファイル名パターン → 種別 → 生成元）:
      velocix-verify_<stamp>.json          → velocix-verify          → verify-bandwidth.ps1
      velocix-verify_pernic_<stamp>.csv    → velocix-verify-pernic   → verify-bandwidth.ps1
      longrun_summary_<stamp>.json         → longrun-summary         → observe-longrun.ps1
      longrun_events_<stamp>.csv           → longrun-events          → observe-longrun.ps1
      longrun_intervals_<stamp>.csv        → longrun-intervals       → observe-longrun.ps1
      longrun_samples_<stamp>.jsonl        → longrun-samples         → observe-longrun.ps1
      verify-browser-proxy.json            → verify-browser-proxy    → verify-browser-proxy.ps1
      nic-inventory_<stamp>.json           → nic-inventory           → nic-inventory.ps1
      nic-statistics-diagnosis_<stamp>.json→ nic-statistics-diagnosis→ diagnose-nic-statistics.ps1
      （上記以外の *.json で StartedAtUtc + PerNic + Direction を持つもの）
                                           → multilan-benchmark      → multilan benchmark --json
      （それ以外）                          → unknown（WARN のみ・検査対象外）

    注意（誠実な報告）:
      このライブラリのテストは「検査ロジック」の検証であり、Windows 実機での
      成果物生成そのものの検証ではない。実機で生成された成果物の再実行・
      数値の再計算は独立レビュー（runbook §7.5）の役割。

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    更新: VELO-84 — Get-ArtifactCsvColumns の引用符対応パース（Export-Csv 形状の
      ヘッダによる MISSING_COLUMN 偽陽性の解消）+ 終端引用符なしヘッダの偽 PASS
      防止（独立レビュー指摘 — 2026-12-23）。
    更新: VELO-93 — velocix-verify の Acceptance ブロック（T2b / T7 / 反復充足）
      検査と M1 受入構成チェック（Get-M1AcceptanceComposition）を追加。
      正本基準: docs/VALIDATION_PLAN.md §3.2/§3.3・runbook §4.4 / 付録F.2。
    更新: VELO-93 レビュー修正（Claude-mac 独立レビュー）— 偽 PASS 穴の塞ぎ:
      固定基準値（5/3 回・30 秒・CoV 0.10・2 NIC・4 接続/NIC）で判定し成果物の
      自己申告値を信用しない / Acceptance PASS に T2b・T7 の PASS を必須化 /
      T7 Evidence を Get-T7EvidenceOutcome で再検証して記録 verdict と突合 /
      MultiConn 行の必須フィールド（PerNic >= 2 NIC 等）検査 / Iterations の
      Mode グループ網羅検査 / 構成チェックは ERROR finding ありの成果物を
      OK 証跡から除外 + CoV 超過・Acceptance FAIL を中核 OK に使わない /
      Basis の Checks 数値化（.Count リテラル出力の修正）。
    更新: VELO-93 再レビュー修正（Claude-mac 再レビュー）— 残る偽 OK 2 件の塞ぎ:
      緩和された実行時しきい値（Parameters.MinAggregationRatio < 1.8 /
      MinSentRatio < 0.9）に支えられた Gate / T2b / Acceptance の PASS 主張を
      ERROR（RELAXED_THRESHOLD_PASS）化し構成チェックの OK から除外 /
      T2b criteria に MinSentRatio（条件 7）を追加（欠落も未充足）/
      Executed フラグの厳密 bool 化（"false" 文字列の PASS 化を防止）/
      Iterations の Count と Results 行数の突合 + Single 群の候補 NIC
      カバー検査 / MultiConn 行の DurationSec 突合。
      T7 の NicsBefore 空・1 本は Get-T7EvidenceOutcome 側（INVALID /
      PARTIAL）で塞ぎ、再検証の突合 ERROR が記録 PASS を弾く。
    更新: VELO-93 再々レビュー修正（Claude-mac 再々レビュー）— 静寂閾値の
      緩和（Parameters.QuietThresholdMB > 1.0 / QuietRelativePercent > 0.5 —
      条件 7）に支えられた Gate / Acceptance の PASS 主張を
      RELAXED_THRESHOLD_PASS（ERROR）化。T2b は静寂確認を使わないため対象外。
    更新: VELO-97 — Test-LongRunSummaryArtifact の偽 PASS 防止:
      記録済み Summary/Parameters と PASS 主張の突き合わせ（OkSampleCount=0 /
      ExpectRestart=true かつ RestartCount=0 / ObservedDurationSec が
      下限式 DurationSec - max(2 x SampleIntervalSec, 120 秒) 未満 →
      INCONSISTENT_PASS ERROR）。下限式は observe-longrun.ps1 /
      Get-LongRunVerdict と同期（正本: BUILD_GUIDE §11.5・runbook §6）。
    エンコーディング: UTF-8 (BOM 付き) / LF（Windows PowerShell 5.1 対応）。
#>

# ---------------------------------------------------------------------------
# VELO-93: 判定ロジックの共有と固定基準値
# ---------------------------------------------------------------------------
# T7 証跡の再検証（Get-T7EvidenceOutcome）を validate-artifacts.ps1 で使うため、
# 純粋関数ライブラリ VelocixAcceptance.ps1 を共有する（関数定義のみ・副作用なし）。
. (Join-Path $PSScriptRoot 'VelocixAcceptance.ps1')
# VELO-142: 長時間観測の下限判定（丸め前の値）を生成元と共有する。
. (Join-Path $PSScriptRoot 'VelocixLongRun.ps1')

# VELO-93 レビュー修正（Claude-mac 独立レビュー）: バリデーターは成果物が
# 自己申告する RequiredCount / RequiredRuns / MaxCoV / DurationSufficient を
# 基準として使わない。判定は以下の固定値（docs/VALIDATION_PLAN.md §3.2 /
# §3.3 条件 4・6）で行う。自己申告値が異なる場合は WARN（情報）のみ —
# 判定は変わらない（実行時パラメータで緩めた成果物の偽 PASS をふさぐ）。
$script:VelocixM1RequiredRuns = 5               # T1/T2/T1d/T2d: 5 回反復
$script:VelocixM1MultiConnRequiredRuns = 3      # T2b: 3 回以上
$script:VelocixM1RequiredDurationSec = 30       # 30 秒
$script:VelocixM1MaxCoV = 0.10                  # 条件 6: CoV <= 0.10
$script:VelocixM1RequiredNicCount = 2           # T2b: NIC ごと分散（>= 2 NIC）
$script:VelocixM1RequiredConnectionsPerNic = 4  # T2b: ConnectionsPerNic=4/NIC
# VELO-93 再レビュー修正（Claude-mac）: 送出・合算のしきい値も固定基準。
# 実行時 -MinSentRatio / -MinAggregationRatio の緩和で受入 PASS にならない
# ようにする（runbook §4.4 — 条件 5: 合算比 >= 1.8 / 条件 7: 送出比 >= 0.9）。
$script:VelocixM1MinAggregationRatio = 1.8      # 条件 5: Aggregate >= 1.8x 最速単独
$script:VelocixM1MinSentRatio = 0.9             # 条件 7: 送出検証比 >= 0.9
# VELO-93 再々レビュー修正（Claude-mac）: 静寂閾値も固定基準（条件 7 — Single
# 測定で対象外 NIC の増分 <= max(1 MB, 転送量 x 0.5%)）。実行時
# -QuietThresholdMB / -QuietRelativePercent の緩和（値を大きくする方向）で
# QuietCheck 自体が甘くなるため、PASS 主張の根拠にしない（runbook §4.4）。
$script:VelocixM1QuietThresholdMB = 1.0         # 条件 7: 静寂閾値の固定 MB 側
$script:VelocixM1QuietRelativePercent = 0.5     # 条件 7: 静寂閾値の転送量比側 %

# ---------------------------------------------------------------------------
# 共通ヘルパー
# ---------------------------------------------------------------------------

function New-ArtifactFinding {
    param(
        [Parameter(Mandatory = $true)]
        [ValidateSet('ERROR', 'WARN')]
        [string]$Level,
        [Parameter(Mandatory = $true)][string]$Code,
        [Parameter(Mandatory = $true)][string]$Message
    )
    return [PSCustomObject]@{ Level = $Level; Code = $Code; Message = $Message }
}

# ファイル名パターン → 成果物種別。パターンに一致しない *.json は
# 'candidate-json'（中身による判定が必要 — Resolve-ArtifactKind）。
function Get-ArtifactKind {
    param([Parameter(Mandatory = $true)][string]$FileName)

    # バックスラッシュを '/' に正規化してからファイル名を取り出す —
    # Unix の Path.GetFileName は '\' を区切りとして扱わないため
    # （Windows パス指定でも全プラットフォームで同じ種別になるようにする）。
    # NOTE: -replace のカンマは呼び出し括弧内で引数区切りになるため、
    #       正規化は別文に切り出して渡す。
    $normalizedName = $FileName -replace '\\', '/'
    $name = [System.IO.Path]::GetFileName($normalizedName)
    if ($name -like 'velocix-verify_pernic_*.csv') { return 'velocix-verify-pernic' }
    if ($name -like 'velocix-verify_*.json') { return 'velocix-verify' }
    if ($name -like 'longrun_summary_*.json') { return 'longrun-summary' }
    if ($name -like 'longrun_events_*.csv') { return 'longrun-events' }
    if ($name -like 'longrun_intervals_*.csv') { return 'longrun-intervals' }
    if ($name -like 'longrun_samples_*.jsonl') { return 'longrun-samples' }
    if ($name -like 'verify-browser-proxy.json') { return 'verify-browser-proxy' }
    if ($name -match '^acceptance_[0-9]{8}_[0-9]{6}\.json$') { return 'physical-nic-acceptance' }
    if ($name -like 'nic-inventory_*.json') { return 'nic-inventory' }
    if ($name -like 'nic-statistics-diagnosis_*.json') { return 'nic-statistics-diagnosis' }
    if ($name -like '*.json') { return 'candidate-json' }
    if ($name -like '*.csv') { return 'candidate-csv' }
    return 'unknown'
}

# JSON テキストをパースする（失敗時 $null + 理由）。純粋関数（文字列 → オブジェクト）。
function ConvertFrom-ArtifactJsonText {
    param([AllowNull()][string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) {
        return [PSCustomObject]@{ Json = $null; Error = 'empty text' }
    }
    try {
        $json = $Text | ConvertFrom-Json -ErrorAction Stop
        return [PSCustomObject]@{ Json = $json; Error = $null }
    }
    catch {
        return [PSCustomObject]@{ Json = $null; Error = $_.Exception.Message }
    }
}

# candidate-json の中身から種別を解決する（multilan benchmark のダンプ判定）。
function Resolve-ArtifactKind {
    param(
        [Parameter(Mandatory = $true)][string]$FileName,
        [AllowNull()][string]$Text
    )
    $kind = Get-ArtifactKind -FileName $FileName
    if ($kind -ne 'candidate-json') { return $kind }
    if ([string]::IsNullOrWhiteSpace($Text)) { return 'unknown' }
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) { return 'unknown' }
    $json = $parsed.Json
    # NOTE: & スクリプトブロックは「式」の文脈（-and の右辺）で使えないため
    # プロパティ名一覧を直接判定する。
    $names = @()
    if ($null -ne $json.PSObject) { $names = @($json.PSObject.Properties.Name) }
    if (($names -contains 'StartedAtUtc') -and ($names -contains 'PerNic') -and ($names -contains 'Direction')) {
        return 'multilan-benchmark'
    }
    # Match the producer's envelope even when one required field is missing.
    if ($Text.TrimStart().StartsWith('{') -and
        ($names -contains 'Checks' -or $names -contains 'Counts') -and
        ($names -contains 'Scope' -or ($names -contains 'Mode' -and $names -contains 'Reverse')) -and
        ($names -contains 'Verdict' -or $names -contains 'ExitCode')) {
        return 'preflight'
    }
    return 'unknown'
}

# PSCustomObject のフィールド存在確認（値が null でも「フィールドがある」なら true）。
function Test-ArtifactJsonHasField {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    if ($null -eq $Object) { return $false }
    $ps = $Object.PSObject
    if ($null -eq $ps) { return $false }
    return ($ps.Properties.Name -contains $Name)
}

function Get-ArtifactJsonField {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    if (-not (Test-ArtifactJsonHasField -Object $Object -Name $Name)) { return $null }
    return $Object.PSObject.Properties[$Name].Value
}

# 配列フィールドの取得（配列で安全にラップ）。
# NOTE: @(Get-ArtifactJsonField ...) はフィールド欠落時 @($null)（1 要素の
#       null 配列）を返すため、foreach が null 行を回したり .Count が 1 になったり
#       する（VELO-78 実装時の回帰）。null を除外した空配列を返すこのヘルパーを使う。
function Get-ArtifactJsonArray {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    $value = Get-ArtifactJsonField -Object $Object -Name $Name
    if ($null -eq $value) { return , @() }
    return , @($value | Where-Object { $null -ne $_ })
}

# 必須フィールドの存在検査（欠落は MISSING_FIELD ERROR を返す配列に追加）。
function Add-MissingFieldFindings {
    param(
        [Parameter(Mandatory = $true)][object]$Object,
        [Parameter(Mandatory = $true)][string[]]$Fields,
        [Parameter(Mandatory = $true)][string]$Context,
        [Parameter(Mandatory = $true)][object]$Findings
    )
    foreach ($f in $Fields) {
        if (-not (Test-ArtifactJsonHasField -Object $Object -Name $f)) {
            $Findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                    -Message "${Context}: required field '$f' missing"))
        }
    }
}

# CSV 1 行を引用符対応で分割する（RFC 4180 準拠の分割 — VELO-84）。
# Export-Csv（Windows PowerShell 5.1 は全フィールドを引用符で囲む / pwsh 7 の
# -UseQuotes Always も同じ形状）が "Mode","Direction",... のヘッダを書くため、
# 単純な Split(',') では引用符付きの列名が "Mode" のように誤読され、必須列が
# すべて「missing」と報告される偽陽性になる（runbook 付録F.5 / VELO-10 証跡検証
# の 28 ERROR / 2 FAIL — velox-verify_pernic_*.csv）。
# 規則:
#   - "..." で囲まれたフィールド内のカンマは区切りとして扱わない。
#   - 引用符内の "" はリテラル " のエスケープ（Export-Csv の escaping 方式）。
#   - フィールド開始前の引用符手前の空白は許容（寛容パース）。
#   - 各フィールドは旧実装と同じく Trim する — 列名の存在確認・比較・エラー分類・
#     終了コードの契約は変更しない（Add-MissingCsvColumnFindings 側は不変）。
#   - 既知の境界（軽微 — VELO-84 独立レビュー所見・マージ条件外）: 引用符の内側に
#     空白を含む列名（" Mode " 等）は Trim で Mode と一致するが、ConvertFrom-Csv の
#     プロパティ名は空白残りの別名になる。Export-Csv 出力からは生じない形状。
#   - 終端引用符なしの行は不正ヘッダとして扱う: 行全体を 1 フィールドとして返し、
#     必須列すべてを MISSING_COLUMN にする（例外にしない — 独立レビュー指摘:
#     閉じ引用符の脱落で全列が揃ったように見える偽 PASS を防ぐ）。
function Split-ArtifactCsvLine {
    param([Parameter(Mandatory = $true)][string]$Line)

    $fields = [System.Collections.Generic.List[string]]::new()
    $sb = [System.Text.StringBuilder]::new()
    $inQuotes = $false
    $fieldStarted = $false  # 現フィールドに内容（引用符の開始を含む）が入り始めたか
    $i = 0
    $length = $Line.Length
    while ($i -lt $length) {
        $c = $Line[$i]
        if ($inQuotes) {
            if ($c -eq '"') {
                if (($i + 1) -lt $length -and $Line[$i + 1] -eq '"') {
                    [void]$sb.Append('"')  # "" → リテラル " （エスケープ）
                    $i += 2
                }
                else {
                    $inQuotes = $false     # 閉じ引用符
                    $i++
                }
            }
            else {
                [void]$sb.Append($c)       # 引用符内: カンマもリテラル
                $i++
            }
        }
        elseif ($c -eq ',') {
            $fields.Add($sb.ToString().Trim())
            [void]$sb.Clear()
            $fieldStarted = $false
            $i++
        }
        elseif (-not $fieldStarted -and ($c -eq ' ' -or $c -eq "`t")) {
            $i++                           # フィールド開始前の空白（Trim 契約と同等）
        }
        elseif (-not $fieldStarted -and $c -eq '"') {
            $inQuotes = $true
            $fieldStarted = $true
            $i++
        }
        else {
            [void]$sb.Append($c)
            $fieldStarted = $true
            $i++
        }
    }
    if ($inQuotes) { return @($Line) }  # 終端引用符なし: 行全体を 1 列とし MISSING_COLUMN にする
    $fields.Add($sb.ToString().Trim())
    # NOTE: 配列を単一パイプライン項目として出す `return , $arr` は使わない。
    # @(Split-ArtifactCsvLine ...) の呼び出し側では配列が 1 要素のラップ配列に
    # なり（@() は単一項目を平坦化しない）、列名比較が壊れる（VELO-84 実装時の
    # 回帰）。ToArray() はパイプラインで要素ごとに列挙されるため、呼び出し側の
    # @() がそのまま平坦な列一覧になる。
    return $fields.ToArray()
}

# CSV のヘッダー行のカラム名一覧（先頭の非空行を引用符対応で分割 — VELO-84）。
# Export-Csv 形状の引用符付きヘッダ（"Mode","Direction",...）も正しい列名として
# 解釈する。必須列の存在確認・列名の比較・エラー分類・終了コードの契約は不変。
function Get-ArtifactCsvColumns {
    param([AllowNull()][string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return @() }
    $lines = @($Text -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($lines.Count -eq 0) { return @() }
    return @(Split-ArtifactCsvLine -Line $lines[0])
}

function Add-MissingCsvColumnFindings {
    param(
        [Parameter(Mandatory = $true)][string[]]$Actual,
        [Parameter(Mandatory = $true)][string[]]$Required,
        [Parameter(Mandatory = $true)][string]$Context,
        [Parameter(Mandatory = $true)][object]$Findings
    )
    foreach ($c in $Required) {
        if ($Actual -notcontains $c) {
            $Findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_COLUMN' `
                    -Message "$Context : required column '$c' missing (header: $($Actual -join ','))"))
        }
    }
}

# CSV 本文を行オブジェクトへパースする（ConvertFrom-Csv・失敗時 null + 理由）。
function ConvertFrom-ArtifactCsvText {
    param([AllowNull()][string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) {
        return [PSCustomObject]@{ Rows = @(); Error = 'empty text' }
    }
    try {
        $rows = @($Text | ConvertFrom-Csv -ErrorAction Stop)
        return [PSCustomObject]@{ Rows = $rows; Error = $null }
    }
    catch {
        return [PSCustomObject]@{ Rows = @(); Error = $_.Exception.Message }
    }
}

function Get-ArtifactVerdict {
    param([Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Findings)
    $errors = @($Findings | Where-Object { $_.Level -eq 'ERROR' })
    if ($errors.Count -gt 0) { return 'FAIL' }
    return 'PASS'
}

# ---------------------------------------------------------------------------
# velocix-verify_<stamp>.json（verify-bandwidth.ps1 — M1 正本定量ゲート）
# ---------------------------------------------------------------------------

# JSON の値を配列も展開せずに返す（欠落は $null）。Get-ArtifactJsonField は戻り値の配列が
# 展開され、[] / [null] が $null に、[4] が 4 に見える。
function Get-ArtifactRawField {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    if (-not (Test-ArtifactJsonHasField -Object $Object -Name $Name)) { return $null }
    return , $Object.PSObject.Properties[$Name].Value
}

# JSON オブジェクトだけを返す（欠落・null・配列・スカラーは $null）。[PSCustomObject] は PSObject の
# 別名で、PSObject に包まれた配列やスカラーにも一致しうるため、実体の型名で判定する。
function Get-ArtifactJsonObjectOrNull {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    $value = Get-ArtifactRawField -Object $Object -Name $Name
    if ($value -is [System.Management.Automation.PSCustomObject]) { return $value }
    return $null
}

# 0 以上の整数として読める値だけを返す。欠落・配列・数値でない文字列・負値・小数は $null
# （[int] の丸めで 4.4 接続や ifIndex 12.4 を整数扱いしない）。
function Get-ArtifactWholeNumber {
    param($Object, [Parameter(Mandatory = $true)][string]$Name)
    $value = Get-ArtifactRawField -Object $Object -Name $Name
    if ($value -is [array]) { return $null }
    $number = Get-VelocixNumericOrNull -Value $value
    if ($null -eq $number -or $number -lt 0 -or $number -ge [double][long]::MaxValue -or
        $number -ne [math]::Floor($number)) { return $null }
    return [long]$number
}

# 数値フィールドを「有限数」としてだけ変換する（VELO-334 独立レビュー指摘の対策）。
# Get-VelocixNumericOrNull の 2 つの穴を塞ぐ: (1) 配列を渡されたら文字列化せず
# $null（[string]@([30]) は "30" になり TryParse を通る — 単一要素配列アンラップと
# 合わせて固定基準を素通りしていた）。(2) TryParse が受理する "NaN" / "Infinity" /
# "-Infinity" は有限数でないため $null（NaN は大小比較が常に false で固定基準
# 「>= 30 秒」を、Infinity は「>= 0.9」を素通りしていた）。数値文字列 "30" / "0.9"
# は従来どおり [double] に変換して受理する。Get-ArtifactRawField の戻り値用。
function Get-ArtifactFiniteNumberOrNull {
    param($Value)
    if ($Value -is [array]) { return $null }
    $number = Get-VelocixNumericOrNull -Value $Value
    if ($null -eq $number) { return $null }
    if ([double]::IsNaN($number) -or [double]::IsInfinity($number)) { return $null }
    return $number
}

# Parameters のしきい値が値を持つのに有限数でないときの指摘を返す（VELO-337 / VELO-338）。
# [double]::TryParse は "NaN" / "Infinity" と文字列化した [0.9] を受理し、解析できない値は
# 検査ごと飛ばしていた。null を含め有限数でない値は、固定基準で測った証明にならない。
# PASS 主張があれば ERROR、なければ WARN。有限数とフィールドの欠落では何も返さない。
function Get-ArtifactInvalidThresholdFinding {
    param(
        $Parameters,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][bool]$PassClaimed,
        [Parameter(Mandatory = $true)][string]$Claims,
        [Parameter(Mandatory = $true)][string]$Criterion
    )
    if (-not (Test-ArtifactJsonHasField -Object $Parameters -Name $Name)) { return }
    $raw = Get-ArtifactRawField -Object $Parameters -Name $Name
    if ($null -ne (Get-ArtifactFiniteNumberOrNull -Value $raw)) { return }
    New-ArtifactFinding -Level $(if ($PassClaimed) { 'ERROR' } else { 'WARN' }) `
        -Code $(if ($PassClaimed) { 'INCONSISTENT_PASS' } else { 'THRESHOLD_INVALID' }) `
        -Message "velocix-verify: Parameters.$Name='$raw' is not a single finite number ($Claims) — cannot show that $Criterion"
}

# 点字書式の IPv4 を厳密に検証する（VELO-334）。正規形式 0-255.0-255.0-255.0-255
# のみ受理: 各 octet は 1〜3 桁の数字・先頭 0 禁止・空白や改行を含まない・4 parts。
# IPAddress.TryParse は先頭 0（10 進/8 進/16 進）や短縮形式を受理しカルチャ依存の
# ため使わない。純粋関数・PS 5.1 / pwsh 7 で決定論的。
function Test-ArtifactStrictIPv4 {
    param($Value)
    if ($Value -isnot [string]) { return $false }
    $parts = $Value.Split('.')
    if ($parts.Count -ne 4) { return $false }
    foreach ($part in $parts) {
        if ($part.Length -lt 1 -or $part.Length -gt 3) { return $false }
        foreach ($ch in $part.ToCharArray()) {
            if ($ch -lt '0' -or $ch -gt '9') { return $false }
        }
        if ($part.Length -gt 1 -and $part[0] -eq '0') { return $false }
        if ([int]$part -gt 255) { return $false }
    }
    return $true
}

# T2b PASS を主張する MultiConn 行 1 件を、接続レコードから再計算して突合する（VELO-300）。
# 集計値（ConnectionsPerNic / PerNic.Connections / ExpectedConnections 等）は自己申告なので、
# Connections の各レコードを ifIndex で NIC に割り当てて数え直す。生成側は
# verify-bandwidth.ps1 の MultiConn 行: 候補 NIC ごとに PerNic が 1 件、レコードは接続 1 本ごと
# （Error キーは正常時も null で出力）。矛盾の説明を文字列で返し、整合していれば何も返さない。
function Get-T2bConnectionProblems {
    param($Row, $T2b, $Parameters, [object[]]$Candidates)

    $problems = [System.Collections.Generic.List[string]]::new()

    # 1 NIC あたりの必要数: 固定基準と、宣言された実行条件の大きい方
    $required = [long]$script:VelocixM1RequiredConnectionsPerNic
    $declaredPerNic = Get-ArtifactWholeNumber -Object $T2b -Name 'ConnectionsPerNic'
    if ($null -eq $declaredPerNic) {
        $problems.Add('T2b.ConnectionsPerNic is not a whole number')
    }
    elseif ($declaredPerNic -gt $required) { $required = $declaredPerNic }
    if (Test-ArtifactJsonHasField -Object $Parameters -Name 'ConnectionsPerNic') {
        $paramPerNic = Get-ArtifactWholeNumber -Object $Parameters -Name 'ConnectionsPerNic'
        if ($paramPerNic -ne $declaredPerNic) {
            $problems.Add("Parameters.ConnectionsPerNic='$paramPerNic' disagrees with T2b.ConnectionsPerNic='$declaredPerNic'")
        }
        if ($null -ne $paramPerNic -and $paramPerNic -gt $required) { $required = $paramPerNic }
    }

    # 候補 NIC（ifIndex が NIC の識別子）
    $nics = [ordered]@{}
    foreach ($candidate in $Candidates) {
        $ifIndex = Get-ArtifactWholeNumber -Object $candidate -Name 'ifIndex'
        if ($null -eq $ifIndex) { $problems.Add('a Candidates entry has no valid ifIndex'); continue }
        if ($nics.Contains("$ifIndex")) { $problems.Add("Candidates has duplicate ifIndex $ifIndex"); continue }
        # VELO-334: IPv4 は書式も検証する（同一不正値の一致で通さない — 厳密点字四つ組み）
        $candidateIp = Get-ArtifactRawField -Object $candidate -Name 'IPv4'
        if (-not (Test-ArtifactStrictIPv4 -Value $candidateIp)) {
            $problems.Add("Candidates entry ifIndex $ifIndex has invalid IPv4 '$candidateIp' (strict dotted-quad required)")
        }
        $nics["$ifIndex"] = [PSCustomObject]@{
            Name = [string](Get-ArtifactJsonField -Object $candidate -Name 'Name')
            IPv4 = [string](Get-ArtifactJsonField -Object $candidate -Name 'IPv4')
            Declared = $null; Actual = 0
        }
    }
    if ((Test-ArtifactJsonHasField -Object $T2b -Name 'NicCount') -and
        (Get-ArtifactWholeNumber -Object $T2b -Name 'NicCount') -ne $nics.Count) {
        $problems.Add("T2b.NicCount='$(Get-ArtifactJsonField -Object $T2b -Name 'NicCount')' disagrees with $($nics.Count) distinct candidate NIC(s)")
    }

    # PerNic: 候補 NIC と 1 対 1
    $perNicSeen = @{}
    foreach ($entry in (Get-ArtifactJsonArray -Object $Row -Name 'PerNic')) {
        $ifIndex = Get-ArtifactWholeNumber -Object $entry -Name 'ifIndex'
        $connections = Get-ArtifactWholeNumber -Object $entry -Name 'Connections'
        if ($null -eq $ifIndex -or $null -eq $connections) {
            $problems.Add("PerNic '$(Get-ArtifactJsonField -Object $entry -Name 'Nic')' has no valid ifIndex / Connections")
            continue
        }
        if (-not $nics.Contains("$ifIndex")) { $problems.Add("PerNic ifIndex $ifIndex is not a candidate NIC"); continue }
        if ($perNicSeen.ContainsKey("$ifIndex")) { $problems.Add("PerNic has duplicate ifIndex $ifIndex"); continue }
        $perNicSeen["$ifIndex"] = $true
        $nic = $nics["$ifIndex"]
        $nic.Declared = $connections
        $entryName = Get-ArtifactRawField -Object $entry -Name 'Nic'
        $entryIp = Get-ArtifactRawField -Object $entry -Name 'IPv4'
        # VELO-334: 候補との一致検査に依らず、PerNic 自身の IPv4 書式も検証する
        # （候補側も同じ不正値なら一致検査は素通りするため）。
        if (-not (Test-ArtifactStrictIPv4 -Value $entryIp)) {
            $problems.Add("PerNic ifIndex $ifIndex has invalid IPv4 '$entryIp' (strict dotted-quad required)")
        }
        if ($entryName -isnot [string] -or $entryIp -isnot [string] -or $entryName -ne $nic.Name -or $entryIp -ne $nic.IPv4) {
            $problems.Add("PerNic ifIndex $ifIndex Nic / IPv4 disagrees with Candidates")
        }
    }

    # 接続レコード: 帰属・エラー・転送量
    $records = Get-ArtifactJsonArray -Object $Row -Name 'Connections'
    $errorCount = 0
    $recordIndex = 0
    foreach ($record in $records) {
        $recordIndex++
        if (-not (Test-ArtifactJsonHasField -Object $record -Name 'Error')) {
            $problems.Add("Connections[$recordIndex] has no Error field (cannot show it was error-free)")
        }
        elseif ($null -ne (Get-ArtifactRawField -Object $record -Name 'Error')) {
            # 生成側の正常値は null だけ。空白文字列・false・配列も正常とみなさない
            $errorCount++
            $problems.Add("Connections[$recordIndex] recorded an error")
            continue
        }
        $bytes = Get-ArtifactWholeNumber -Object $record -Name 'BytesWritten'
        if ($null -eq $bytes -or $bytes -le 0) {
            $problems.Add("Connections[$recordIndex] BytesWritten is not positive (no transfer)")
        }
        $ifIndex = Get-ArtifactWholeNumber -Object $record -Name 'IfIndex'
        if ($null -eq $ifIndex -or -not $nics.Contains("$ifIndex")) {
            $problems.Add("Connections[$recordIndex] IfIndex '$(Get-ArtifactJsonField -Object $record -Name 'IfIndex')' is not a candidate NIC")
            continue
        }
        $nic = $nics["$ifIndex"]
        $nic.Actual++
        $bindIp = Get-ArtifactRawField -Object $record -Name 'BindIp'
        # VELO-334: BindIp の書式検証（一致検査は候補側が同じ不正値だと素通りする）
        if (-not (Test-ArtifactStrictIPv4 -Value $bindIp)) {
            $problems.Add("Connections[$recordIndex] BindIp '$bindIp' is not a strict dotted-quad IPv4")
        }
        if ($bindIp -isnot [string] -or [string]::IsNullOrWhiteSpace($bindIp) -or $bindIp -ne $nic.IPv4) {
            $problems.Add("Connections[$recordIndex] BindIp '$bindIp' disagrees with candidate ifIndex $ifIndex ('$($nic.IPv4)')")
        }
    }

    # NIC ごとの実接続数（合計が合っていても偏りを通さない）
    foreach ($ifIndex in $nics.Keys) {
        $nic = $nics[$ifIndex]
        if ($null -eq $nic.Declared) { $problems.Add("candidate ifIndex $ifIndex has no valid PerNic entry") }
        elseif ($nic.Declared -ne $nic.Actual) {
            $problems.Add("ifIndex $ifIndex has $($nic.Actual) connection record(s) but PerNic.Connections=$($nic.Declared)")
        }
        if ($nic.Actual -lt $required) {
            $problems.Add("ifIndex $ifIndex has only $($nic.Actual) connection record(s) < required $required per NIC")
        }
    }

    # 件数の宣言
    if ($null -ne $declaredPerNic) {
        $expected = $nics.Count * $declaredPerNic
        if ($records.Count -ne $expected) {
            $problems.Add("Connections has $($records.Count) record(s), expected $expected ($($nics.Count) NICs x $declaredPerNic)")
        }
    }
    $expectations = @(
        @{ Object = $Row; Label = 'ExpectedConnections'; Field = 'ExpectedConnections'; Value = $records.Count }
        @{ Object = $Row; Label = 'ConnectionErrors'; Field = 'ConnectionErrors'; Value = $errorCount }
        @{ Object = (Get-ArtifactJsonObjectOrNull -Object $Row -Name 'ConnectionDistribution'); Label = 'ConnectionDistribution.Count'; Field = 'Count'; Value = $records.Count - $errorCount }
    )
    if (Test-ArtifactJsonHasField -Object $Row -Name 'Streams') {
        $expectations += @{ Object = $Row; Label = 'Streams'; Field = 'Streams'; Value = $records.Count }
    }
    # T2b.PerRun の同じ Run の要約
    $run = Get-ArtifactWholeNumber -Object $Row -Name 'Run'
    $summaries = @((Get-ArtifactJsonArray -Object $T2b -Name 'PerRun') |
            Where-Object { $null -ne $run -and (Get-ArtifactWholeNumber -Object $_ -Name 'Run') -eq $run })
    if ($summaries.Count -ne 1) { $problems.Add("T2b.PerRun has $($summaries.Count) entries for Run '$run' (expected 1)") }
    else {
        $expectations += @{ Object = $summaries[0]; Label = 'T2b.PerRun ConnectionCount'; Field = 'ConnectionCount'; Value = $records.Count }
        $expectations += @{ Object = $summaries[0]; Label = 'T2b.PerRun ExpectedConnections'; Field = 'ExpectedConnections'; Value = $records.Count }
        $expectations += @{ Object = $summaries[0]; Label = 'T2b.PerRun ConnectionErrors'; Field = 'ConnectionErrors'; Value = $errorCount }
    }
    foreach ($e in $expectations) {
        $declared = Get-ArtifactWholeNumber -Object $e.Object -Name $e.Field
        if ($declared -ne $e.Value) {
            $problems.Add("$($e.Label)='$declared' disagrees with the connection records ($($e.Value))")
        }
    }

    return $problems.ToArray()
}

function Test-VelocixVerifyArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "velocix-verify: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'velocix-verify'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'velocix-verify' `
        -Fields @('GeneratedAt', 'Parameters', 'Candidates', 'Gate', 'Results') -Findings $findings

    $parameters = Get-ArtifactJsonField -Object $json -Name 'Parameters'
    $gate = Get-ArtifactJsonField -Object $json -Name 'Gate'
    $results = Get-ArtifactJsonArray -Object $json -Name 'Results'
    $candidates = Get-ArtifactJsonArray -Object $json -Name 'Candidates'

    if ($null -ne $parameters) {
        Add-MissingFieldFindings -Object $parameters -Context 'velocix-verify Parameters' `
            -Fields @('Mode', 'Direction', 'ServerIp', 'Runs', 'Reverse') -Findings $findings
    }
    if ($null -ne $gate) {
        Add-MissingFieldFindings -Object $gate -Context 'velocix-verify Gate' `
            -Fields @('Evaluated', 'Verdict', 'Checks', 'CandidateNicCount', 'SendCheckCounts', 'RunsComplete') -Findings $findings
    }

    # verdict の妥当性
    $verdict = if ($null -ne $gate) { [string](Get-ArtifactJsonField -Object $gate -Name 'Verdict') } else { $null }
    $validVerdicts = @('PASS', 'PASS_WITH_NOTE', 'PARTIAL', 'FAIL', 'NOT_EVALUATED')
    if ($null -ne $verdict -and $validVerdicts -notcontains $verdict) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_VERDICT' `
                -Message "velocix-verify: Gate.Verdict '$verdict' is not one of $($validVerdicts -join '/')"))
    }

    # Results 行の mode / direction / 三値 enum
    $modeValues = @('Single', 'Aggregate', 'MultiConn')
    $triValues = @('PASS', 'FAIL', 'NOT_OBSERVABLE')
    $paramDirection = if ($null -ne $parameters) { [string](Get-ArtifactJsonField -Object $parameters -Name 'Direction') } else { $null }
    $rowIndex = 0
    foreach ($row in $results) {
        $rowIndex++
        $rowMode = [string](Get-ArtifactJsonField -Object $row -Name 'Mode')
        if ($rowMode -and $modeValues -notcontains $rowMode) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                    -Message "velocix-verify Results[$rowIndex]: Mode '$rowMode' is not one of $($modeValues -join '/')"))
        }
        $rowDirection = Get-ArtifactJsonField -Object $row -Name 'Direction'
        if ($null -ne $rowDirection -and $null -ne $paramDirection -and
            ([string]$rowDirection -ne $paramDirection)) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'DIRECTION_CONFLICT' `
                    -Message "velocix-verify Results[$rowIndex]: Direction '$rowDirection' conflicts with Parameters.Direction '$paramDirection'"))
        }
        foreach ($field in @('SendCheck', 'QuietCheck')) {
            $v = Get-ArtifactJsonField -Object $row -Name $field
            if ($null -ne $v -and $v -and ($triValues -notcontains [string]$v)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                        -Message "velocix-verify Results[$rowIndex]: $field '$v' is not one of $($triValues -join '/')"))
            }
        }
        # Single 行は NIC 名を持つ必要がある（Aggregate/MultiConn は 'ALL'）
        if ($rowMode -eq 'Single') {
            $nic = Get-ArtifactJsonField -Object $row -Name 'Nic'
            if ([string]::IsNullOrWhiteSpace([string]$nic)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                        -Message "velocix-verify Results[$rowIndex]: Single row without Nic"))
            }
        }
    }

    # PASS 系 verdict の整合性（不完全な証跡を PASS 扱いしない — VELO-78）
    $passFamily = @('PASS', 'PASS_WITH_NOTE') -contains $verdict
    if ($passFamily -and $null -ne $gate) {
        # VELO-339: JSON の真偽値 true だけを受け入れる（"false" / 1 / {} / [true] は [bool] で真になる）
        $evaluated = Get-ArtifactRawField -Object $gate -Name 'Evaluated'
        if (-not ($evaluated -is [bool] -and $evaluated)) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.Evaluated is not strictly true (JSON boolean true required)"))
        }
        $singleRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Single' })
        $aggRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Aggregate' })
        if ($singleRows.Count -eq 0 -or $aggRows.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MODE_CONFLICT' `
                    -Message "velocix-verify: Gate.Verdict=$verdict requires both Single and Aggregate results, but found Single=$($singleRows.Count) / Aggregate=$($aggRows.Count) (single/aggregate measurement confusion)"))
        }
        $checks = Get-ArtifactJsonArray -Object $gate -Name 'Checks'
        # VELO-340: Evaluated と同じく、各項目の Pass も JSON の真偽値 true だけを受け入れる
        $failedChecks = @($checks | Where-Object {
                $checkPass = Get-ArtifactRawField -Object $_ -Name 'Pass'
                -not ($checkPass -is [bool] -and $checkPass)
            })
        if ($checks.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.Checks is empty"))
        }
        elseif ($failedChecks.Count -gt 0) {
            $items = ($failedChecks | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Item') }) -join ' | '
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but $($failedChecks.Count) check(s) have Pass not strictly true (JSON boolean true required): $items"))
        }
        # SendCheckCounts 内部検証（VELO-78 独立レビュー修正 — Codex-mac）:
        # PASS 証跡には PASS / FAIL / NOT_OBSERVABLE の 3 フィールドが揃り、
        # いずれも非負整数でなければならない（生成元 verify-bandwidth.ps1 の
        # Get-M1GateChecks は評価時に 3 フィールドすべてを必ず書き、未評価時の
        # み null を書く）。欠落・null・不正な型/値は証跡不完全 → INCONSISTENT_PASS。
        # 旧実装の穴: [int]$null = 0 となり内部フィールド欠落（再現: { "PASS": 6 }）
        # や null が黙って通っており、非整数値は [int] キャストで検査全体を
        # クラッシュさせていた。
        $sendCounts = Get-ArtifactJsonField -Object $gate -Name 'SendCheckCounts'
        if ($null -eq $sendCounts) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.SendCheckCounts is null/missing — PASS evidence requires SendCheckCounts {PASS, FAIL, NOT_OBSERVABLE}"))
        }
        else {
            $countFields = @('PASS', 'FAIL', 'NOT_OBSERVABLE')
            $missingFields = @()
            $invalidFields = @()
            $counts = @{}
            foreach ($key in $countFields) {
                $value = Get-ArtifactJsonField -Object $sendCounts -Name $key
                if ($null -eq $value) { $missingFields += $key; continue }
                # 型: 整数 CLR 型のみ受理（ConvertFrom-Json は JSON 整数を
                # Int32/Int64 等として返す）。文字列・ブール・浮動小数は証跡に
                # ならない — -or の短絡で非整数値では -lt 評価前に弾く（クラッシュ防止）。
                $isInteger = ($value -is [byte] -or $value -is [sbyte] -or $value -is [int16] -or
                        $value -is [uint16] -or $value -is [int] -or
                        $value -is [uint32] -or $value -is [long] -or $value -is [uint64])
                if (-not $isInteger -or $value -lt 0) { $invalidFields += "$key='$value'"; continue }
                $counts[$key] = [long]$value
            }
            if ($missingFields.Count -gt 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Gate.Verdict=$verdict but Gate.SendCheckCounts is missing field(s) $($missingFields -join '/') — PASS evidence requires all of PASS/FAIL/NOT_OBSERVABLE"))
            }
            if ($invalidFields.Count -gt 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Gate.Verdict=$verdict but Gate.SendCheckCounts has invalid value(s) $($invalidFields -join ', ') — must be non-negative integers"))
            }
            if ($missingFields.Count -eq 0 -and $invalidFields.Count -eq 0 -and
                ($counts['FAIL'] -gt 0 -or $counts['NOT_OBSERVABLE'] -gt 0)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Gate.Verdict=$verdict but SendCheckCounts shows FAIL=$($counts['FAIL']) / NOT_OBSERVABLE=$($counts['NOT_OBSERVABLE']) (incomplete evidence must not be PASS)"))
            }
        }
        # VELO-340: JSON の真偽値 true だけを受け入れる
        $runsComplete = Get-ArtifactRawField -Object $gate -Name 'RunsComplete'
        if (-not ($runsComplete -is [bool] -and $runsComplete)) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.RunsComplete is not strictly true (JSON boolean true required)"))
        }
        # Get-M1GateVerdict: PASS は候補 2 本のみ。PASS_WITH_NOTE は 2 本以外。
        $nicCount = [int](Get-ArtifactJsonField -Object $gate -Name 'CandidateNicCount')
        if ($verdict -eq 'PASS' -and $nicCount -ne 2) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'VERDICT_NIC_COUNT_MISMATCH' `
                    -Message "velocix-verify: Gate.Verdict=PASS requires CandidateNicCount=2 (Get-M1GateVerdict), found $nicCount"))
        }
        if ($verdict -eq 'PASS_WITH_NOTE' -and $nicCount -eq 2) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'VERDICT_NIC_COUNT_MISMATCH' `
                    -Message "velocix-verify: Gate.Verdict=PASS_WITH_NOTE with CandidateNicCount=2 is unexpected (PASS_WITH_NOTE is for != 2 NICs)"))
        }
    }

    # -----------------------------------------------------------------------
    # VELO-93: Acceptance ブロック（T2b / T7 / 反復充足）— 偽 PASS 禁止
    # 正本: docs/VALIDATION_PLAN.md §3.2/§3.3 + runbook §4.4 / 付録F.2。
    # Acceptance ブロック自体の欠落（VELO-93 以前の成果物）は WARN のみ —
    # 中核ゲートの証跡として引き続き有効。ただし根拠のない PASS 主張は常に ERROR。
    # -----------------------------------------------------------------------
    $accVerdictOut = $null
    $accPass = $false   # Acceptance 欠落時にも参照可能にする（後段の緩和閾値検査）
    $t2bVerdictOut = $null
    $t7VerdictOut = $null
    $iterSufficientOut = $null
    $iterCovOkOut = $null
    $acceptance = Get-ArtifactJsonField -Object $json -Name 'Acceptance'

    # CoV 検査の閾値 — 固定 0.10（VALIDATION_PLAN 条件 6）。
    # VELO-93 レビュー修正: 成果物自己申告の Parameters.MaxCoV を閾値として
    # 使わない（-MaxCoV を緩めた実行の CoV 超過が PASS 化するのを防ぐ）。
    # 自己申告値が固定基準と異なる場合は WARN（情報）だけを出す。
    $maxCovThreshold = $script:VelocixM1MaxCoV
    if ($null -ne $parameters) {
        $pmc = Get-ArtifactJsonField -Object $parameters -Name 'MaxCoV'
        if ($null -ne $pmc) {
            $parsedCov = 0.0
            if ([double]::TryParse([string]$pmc, [ref]$parsedCov) -and $parsedCov -ne $maxCovThreshold) {
                $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                        -Message "velocix-verify: Parameters.MaxCoV=$pmc differs from the fixed M1 criterion ($maxCovThreshold) — acceptance is judged at the fixed threshold (relaxing the runtime knob must not relax acceptance)"))
            }
        }
    }

    # Checks の内部矛盾（Result=PASS なのに Pass=false）— verdict に関係なく検査
    # 注意: Get-ArtifactJsonArray の結果を @() で包まないこと — この関数は配列を
    # 単一のパイプライン項目として返すため、@(Func) は「配列の配列」（1 要素）に
    # なり走査が壊れる。直接代入（または (Func)）で受け取る（VELO-93）。
    $gateChecksAll = Get-ArtifactJsonArray -Object $gate -Name 'Checks'
    $checkIndex = 0
    foreach ($chk in $gateChecksAll) {
        $checkIndex++
        if ([string](Get-ArtifactJsonField -Object $chk -Name 'Result') -eq 'PASS' -and
            -not [bool](Get-ArtifactJsonField -Object $chk -Name 'Pass')) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_CHECK' `
                    -Message "velocix-verify: Gate.Checks[$checkIndex] has Result=PASS but Pass=false (internal contradiction)"))
        }
    }

    # Gate.AggregateCoV と CoV チェック PASS の矛盾（記録値からの直接検査）
    $aggCovRecorded = if ($null -ne $gate) { Get-ArtifactJsonField -Object $gate -Name 'AggregateCoV' } else { $null }
    if ($null -ne $aggCovRecorded) {
        $aggCovNum = 0.0
        if ([double]::TryParse([string]$aggCovRecorded, [ref]$aggCovNum) -and $aggCovNum -gt $maxCovThreshold) {
            foreach ($chk in $gateChecksAll) {
                $itemText = [string](Get-ArtifactJsonField -Object $chk -Name 'Item')
                if ($itemText -like '*CoV*' -and [string](Get-ArtifactJsonField -Object $chk -Name 'Result') -eq 'PASS') {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'COV_THRESHOLD' `
                            -Message "velocix-verify: CoV check Result=PASS but Gate.AggregateCoV=$aggCovRecorded > $maxCovThreshold (threshold breach must not be PASS)"))
                }
            }
        }
    }

    # VELO-140: 最速単独 NIC 比（条件 5）と PASS 主張の突合。未丸めの比があればそれで、
    # なければ（VELO-140 より前の成果物）小数第3位の比で検査する。比の記録がない成果物は対象外。
    $ratioProp = $null
    if ($null -ne $gate) {
        $ratioProp = $gate.PSObject.Properties['AggregationRatioVsBestUnrounded']
        if ($null -eq $ratioProp) { $ratioProp = $gate.PSObject.Properties['AggregationRatioVsBest'] }
    }
    if ($null -ne $ratioProp -and @('PASS', 'PASS_WITH_NOTE') -contains $verdict) {
        # 新形式の BestSingleMeanGbps は表示用の丸め値なので、ゼロ判定には未丸めの基準を使う
        $bestMeanField = if ($ratioProp.Name -eq 'AggregationRatioVsBestUnrounded') { 'BestSingleMeanBitsPerSecond' } else { 'BestSingleMeanGbps' }
        $bestMean = Get-ArtifactJsonField -Object $gate -Name $bestMeanField
        if ($null -eq $ratioProp.Value -or ($null -ne $bestMean -and [double]$bestMean -le 0)) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RATIO_THRESHOLD' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but the best single-NIC baseline is zero or the ratio is not recorded (no valid aggregation ratio)"))
        }
        elseif ([double]$ratioProp.Value -lt $script:VelocixM1MinAggregationRatio) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RATIO_THRESHOLD' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.$($ratioProp.Name)=$($ratioProp.Value) < $($script:VelocixM1MinAggregationRatio) (condition 5 — threshold breach must not be PASS)"))
        }
        elseif ($ratioProp.Name -eq 'AggregationRatioVsBest' -and [double]$ratioProp.Value -eq $script:VelocixM1MinAggregationRatio) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'RATIO_ROUNDED' `
                    -Message "velocix-verify: Gate.AggregationRatioVsBest=$($ratioProp.Value) is rounded and equals the threshold (pre-VELO-140 artifact) — recompute from the raw iperf3 JSON before relying on this PASS"))
        }
    }

    if ($null -eq $acceptance) {
        # VELO-93 以前の成果物: 中核ゲートの証跡として引き続き有効（WARN のみ）
        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'ACCEPTANCE_MISSING' `
                -Message 'velocix-verify: Acceptance block missing (pre-VELO-93 artifact) — usable as core-gate evidence only; cannot support full M1 acceptance (T2b / T7 / 30s x 5-run CoV — runbook 付録F.2 解除条件)'))
    }
    else {
        Add-MissingFieldFindings -Object $acceptance -Context 'velocix-verify Acceptance' `
            -Fields @('Verdict', 'RequiredRuns', 'Iterations', 'T2b', 'T7') -Findings $findings

        # VELO-93 レビュー修正: 自己申告の充足基準（RequiredRuns / RequiredDurationSec /
        # T2bRequiredRuns / MaxCoV）と固定基準値の突合。判定は固定値で行い、
        # 差異は WARN（情報）のみ — 緩めた自己申告で判定を変えない。
        foreach ($spec in @(
                @{ Field = 'RequiredRuns'; Fixed = $script:VelocixM1RequiredRuns }
                @{ Field = 'RequiredDurationSec'; Fixed = $script:VelocixM1RequiredDurationSec }
                @{ Field = 'T2bRequiredRuns'; Fixed = $script:VelocixM1MultiConnRequiredRuns }
                @{ Field = 'MaxCoV'; Fixed = $script:VelocixM1MaxCoV }
            )) {
            $selfReported = Get-ArtifactJsonField -Object $acceptance -Name $spec.Field
            if ($null -ne $selfReported) {
                $num = 0.0
                if ([double]::TryParse([string]$selfReported, [ref]$num) -and $num -ne [double]$spec.Fixed) {
                    $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                            -Message "velocix-verify: Acceptance.$($spec.Field)=$selfReported differs from the fixed M1 criterion ($($spec.Fixed)) — acceptance is judged at the fixed threshold"))
                }
            }
        }

        $accVerdictOut = [string](Get-ArtifactJsonField -Object $acceptance -Name 'Verdict')
        $accPass = ($accVerdictOut -eq 'PASS')
        $validAccVerdicts = @('PASS', 'PARTIAL', 'FAIL', 'NOT_EVALUATED')
        if ($accVerdictOut -and $validAccVerdicts -notcontains $accVerdictOut) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_VERDICT' `
                    -Message "velocix-verify: Acceptance.Verdict '$accVerdictOut' is not one of $($validAccVerdicts -join '/')"))
        }

        # --- T2b（MultiConn: 同一宛先への接続単位分散 — 条件 4） -------------
        $t2b = Get-ArtifactJsonField -Object $acceptance -Name 'T2b'
        if ($null -eq $t2b) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'ACCEPTANCE_SCHEMA' `
                    -Message 'velocix-verify: Acceptance.T2b missing (M1 gate condition 4 evidence block)'))
        }
        else {
            $t2bVerdictOut = [string](Get-ArtifactJsonField -Object $t2b -Name 'Verdict')
            $validT2bVerdicts = @('PASS', 'FAIL', 'PARTIAL', 'NOT_EXECUTED')
            if ($t2bVerdictOut -and $validT2bVerdicts -notcontains $t2bVerdictOut) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                        -Message "velocix-verify: Acceptance.T2b.Verdict '$t2bVerdictOut' is not one of $($validT2bVerdicts -join '/')"))
            }
            # 未実行フラグの PASS 化（VELO-93 回帰要点）
            # 厳密 bool: [bool] キャストは "false" 文字列を $true に化けさせる
            # ため不可（VELO-93 再レビュー指摘 — Get-T7EvidenceOutcome と同じ規約）。
            # VELO-334 独立レビュー指摘: Get-ArtifactRawField で取得し、単一要素
            # 配列 [true] のアンラップで厳密 bool 検査を素通りするのを塞ぐ。
            $t2bExecVal = Get-ArtifactRawField -Object $t2b -Name 'Executed'
            if ($t2bVerdictOut -eq 'PASS' -and -not ($t2bExecVal -is [bool] -and $t2bExecVal)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message 'velocix-verify: Acceptance.T2b.Verdict=PASS but T2b.Executed is not strictly true (not-executed must not be PASS)'))
            }
            if ($t2bVerdictOut -eq 'PASS') {
                # 反復充足（T2b マトリクス: 3 回以上 — VALIDATION_PLAN §3.2）。
                # VELO-93 レビュー修正: 必要回数は固定値（成果物の自己申告
                # RequiredRuns を信用しない）。
                # VELO-334: [int] キャストは非数値文字列で例外を投げるため、
                # Get-ArtifactWholeNumber で検証し、不正値は ERROR finding にする。
                # 欠落時は従来どおり 0 扱い（INSUFFICIENT_RUNS を発火）。
                $t2bRunsRaw = Get-ArtifactRawField -Object $t2b -Name 'Runs'
                $t2bRuns = Get-ArtifactWholeNumber -Object $t2b -Name 'Runs'
                if ($null -ne $t2bRunsRaw -and $null -eq $t2bRuns) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: Acceptance.T2b.Verdict=PASS but Runs='$t2bRunsRaw' is not a whole number"))
                }
                elseif ($null -eq $t2bRuns) { $t2bRuns = 0 }
                $t2bRequired = $script:VelocixM1MultiConnRequiredRuns
                if ($null -ne $t2bRuns -and $t2bRuns -lt $t2bRequired) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INSUFFICIENT_RUNS' `
                            -Message "velocix-verify: Acceptance.T2b.Verdict=PASS but Runs=$t2bRuns < fixed RequiredRuns=$t2bRequired (T2b requires >= $t2bRequired runs)"))
                }
                # VELO-93 レビュー修正: T2b criteria（NIC 数 / 接続数/NIC /
                # 継続時間）を固定基準値で検査する（通常実行の偽 PASS を防ぐ —
                # -ConnectionsPerNic 1 / -DurationSec 5 / 候補 NIC 1 本）。
                # VELO-334: 欠落と不正値の両方を 1 件の finding で報告（MinSentRatio と同じ規約）。
                $t2bConnPerNicRaw = Get-ArtifactRawField -Object $t2b -Name 'ConnectionsPerNic'
                $t2bConnPerNic = Get-ArtifactWholeNumber -Object $t2b -Name 'ConnectionsPerNic'
                if ($null -eq $t2bConnPerNic -or $t2bConnPerNic -lt $script:VelocixM1RequiredConnectionsPerNic) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: T2b PASS but ConnectionsPerNic='$t2bConnPerNicRaw' is missing or not a whole number >= $($script:VelocixM1RequiredConnectionsPerNic) (VALIDATION_PLAN §3.2)"))
                }
                # VELO-334: [double] キャストは非数値文字列で例外を投げるため、
                # Get-ArtifactFiniteNumberOrNull で検証する（MinSentRatio と同じ規約）。
                # VELO-334 独立レビュー指摘: 配列と "NaN"/"Infinity"（TryParse が
                # 受理する）を有限数でなくして固定基準 30 秒の未充足として検出する。
                $t2bDurSecRaw = Get-ArtifactRawField -Object $t2b -Name 'DurationSec'
                $t2bDurSec = Get-ArtifactFiniteNumberOrNull -Value $t2bDurSecRaw
                if ($null -eq $t2bDurSec -or $t2bDurSec -lt $script:VelocixM1RequiredDurationSec) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: T2b PASS but DurationSec='$t2bDurSecRaw' is missing or not a number >= $($script:VelocixM1RequiredDurationSec)s (VALIDATION_PLAN §3.2)"))
                }
                # VELO-334: NicCount も整数として検証する（[int] キャストの例外防止）。
                # フィールド欠落時は従来どおり候補 NIC 数へフォールバックする。
                $t2bNicCountRaw = Get-ArtifactRawField -Object $t2b -Name 'NicCount'
                $t2bNicCount = Get-ArtifactWholeNumber -Object $t2b -Name 'NicCount'
                if ($null -eq $t2bNicCountRaw) { $t2bNicCount = $candidates.Count }
                if ($null -eq $t2bNicCount) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: T2b PASS but NicCount='$t2bNicCountRaw' is not a whole number"))
                }
                elseif ($t2bNicCount -lt $script:VelocixM1RequiredNicCount) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: T2b PASS but NicCount=$t2bNicCount < fixed criterion $($script:VelocixM1RequiredNicCount) (per-NIC distribution requires >= 2 NICs)"))
                }
                # VELO-93 再レビュー修正（Claude-mac）: 送出検証のしきい値（条件 7）
                # も固定 0.9。実行時 -MinSentRatio の緩和では SendCheck 自体が
                # 甘くなるため PASS にしない。フィールド欠落も未充足扱い
                # （ConnectionsPerNic / DurationSec と同じ規約 — 基準を証明できない）。
                # VELO-334 独立レビュー指摘: Get-ArtifactRawField +
                # Get-ArtifactFiniteNumberOrNull で配列 / "Infinity" の素通りを塞ぐ。
                $t2bMinSentRaw = Get-ArtifactRawField -Object $t2b -Name 'MinSentRatio'
                $t2bMinSent = Get-ArtifactFiniteNumberOrNull -Value $t2bMinSentRaw
                if ($null -eq $t2bMinSent -or $t2bMinSent -lt $script:VelocixM1MinSentRatio) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: T2b PASS but MinSentRatio='$t2bMinSentRaw' < fixed criterion $($script:VelocixM1MinSentRatio) (condition 7 — a relaxed send-verification threshold must not support PASS)"))
                }
                # 同一宛先への接続単位分散の証跡（Results の MultiConn 行）
                $mcRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'MultiConn' })
                if ($mcRows.Count -eq 0) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message 'velocix-verify: Acceptance.T2b.Verdict=PASS but Results has no MultiConn rows (per-connection distribution evidence missing)'))
                }
                else {
                    # VELO-93 レビュー修正: T2b.Runs と Results の MultiConn 行数の
                    # 突合（ブロック記録と実証跡の不一致 = 偽 PASS）
                    # VELO-334: Runs が不正値で未解決（$null）なら突合をスキップ
                    # （既に INCONSISTENT_PASS を報告済み — 二重報告を避ける）。
                    if ($null -ne $t2bRuns -and $t2bRuns -ne $mcRows.Count) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                -Message "velocix-verify: T2b PASS but T2b.Runs=$t2bRuns != MultiConn row count in Results ($($mcRows.Count)) (block record disagrees with evidence)"))
                    }
                    # VELO-300: 行と T2b.PerRun の Run を 1 対 1 にする（行ごとの要約照合だけでは、
                    # 同じ Run の行を複数回に数えても分からない）
                    $perRunCount = (Get-ArtifactJsonArray -Object $t2b -Name 'PerRun').Count
                    $distinctRuns = @($mcRows | ForEach-Object { Get-ArtifactWholeNumber -Object $_ -Name 'Run' } | Where-Object { $null -ne $_ } | Sort-Object -Unique)
                    if ($distinctRuns.Count -ne $mcRows.Count -or $perRunCount -ne $mcRows.Count) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                -Message "velocix-verify: T2b PASS but $($mcRows.Count) MultiConn row(s) have $($distinctRuns.Count) distinct Run(s) and T2b.PerRun has $perRunCount entries (must match one to one)"))
                    }
                    $mcRowIndex = 0
                    foreach ($mcRow in $mcRows) {
                        $mcRowIndex++
                        # VELO-334: [int] キャストの例外を防ぎ、不正値を ERROR finding にする。
                        # 欠落は接続レコードとの突合（Get-T2bConnectionProblems）が捕捉する。
                        $mcErrRaw = Get-ArtifactRawField -Object $mcRow -Name 'ConnectionErrors'
                        $mcErr = Get-ArtifactWholeNumber -Object $mcRow -Name 'ConnectionErrors'
                        if ($null -ne $mcErrRaw -and $null -eq $mcErr) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] ConnectionErrors='$mcErrRaw' is not a whole number"))
                        }
                        elseif ($null -ne $mcErr -and $mcErr -gt 0) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] has ConnectionErrors=$mcErr"))
                        }
                        # VELO-93 レビュー修正: 証跡必須フィールドの欠落を拒否する
                        # （旧実装はフィールド欠落を黙って通していた）
                        # VELO-334: 厳密な JSON 真偽値を検査する（[bool] キャストは
                        # 文字列 "false" を $true に化けさせる — VELO-334 の再現 2）。
                        # VELO-334 独立レビュー指摘: Get-ArtifactRawField で単一要素
                        # 配列 [true] のアンラップによる素通りを塞ぐ。
                        $mcCarried = Get-ArtifactRawField -Object $mcRow -Name 'AllConnectionsCarried'
                        if (-not (Test-ArtifactJsonHasField -Object $mcRow -Name 'AllConnectionsCarried')) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] has no AllConnectionsCarried field (distribution evidence incomplete)"))
                        }
                        elseif (-not ($mcCarried -is [bool] -and $mcCarried)) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] AllConnectionsCarried is not strictly true (JSON boolean true required; idle/errored connections present)"))
                        }
                        # VELO-334: AllPositive も厳密な JSON 真偽値を検査する。
                        # VELO-334 独立レビュー指摘: Get-ArtifactRawField で単一要素
                        # 配列 [true] のアンラップによる素通りを塞ぐ。
                        # VELO-335: ConnectionDistribution 自体も JSON オブジェクトに限る。
                        $mcDistribution = Get-ArtifactJsonObjectOrNull -Object $mcRow -Name 'ConnectionDistribution'
                        $mcAllPositive = Get-ArtifactRawField -Object $mcDistribution -Name 'AllPositive'
                        if (-not (Test-ArtifactJsonHasField -Object $mcRow -Name 'ConnectionDistribution')) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] has no ConnectionDistribution field (distribution evidence incomplete)"))
                        }
                        elseif ($null -eq $mcDistribution) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] ConnectionDistribution is not a JSON object (distribution evidence malformed)"))
                        }
                        elseif (-not ($mcAllPositive -is [bool] -and $mcAllPositive)) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] ConnectionDistribution.AllPositive is not strictly true (JSON boolean true required; distribution not established)"))
                        }
                        # PerNic: 必須 + 2 NIC 以上の接続分散（1 NIC 集中の偽 PASS を防ぐ）
                        if (-not (Test-ArtifactJsonHasField -Object $mcRow -Name 'PerNic')) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] has no PerNic field (per-NIC distribution evidence incomplete)"))
                        }
                        else {
                            $mcPerNic = Get-ArtifactJsonArray -Object $mcRow -Name 'PerNic'
                            if ($mcPerNic.Count -lt $script:VelocixM1RequiredNicCount) {
                                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                        -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] PerNic has only $($mcPerNic.Count) NIC(s) (< $($script:VelocixM1RequiredNicCount) — connections concentrated on one NIC)"))
                            }
                            foreach ($pn in $mcPerNic) {
                                $pnSend = [string](Get-ArtifactJsonField -Object $pn -Name 'SendCheck')
                                if ($pnSend -ne 'PASS') {
                                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                            -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] PerNic SendCheck='$pnSend' (all must be PASS)"))
                                }
                            }
                        }
                        # VELO-300: 接続レコードから NIC ごとの実接続数を再計算して突合する
                        foreach ($problem in (Get-T2bConnectionProblems -Row $mcRow -T2b $t2b -Parameters $parameters -Candidates $candidates)) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] $problem"))
                        }
                        # VELO-93 再レビュー修正（推奨項目）: MultiConn 行の
                        # 実測継続時間を固定 30 秒と突合する（ブロック記録が
                        # 30 秒でも行が 5 秒なら矛盾 — 内部矛盾 / 生成後の編集で
                        # 起こる偽 PASS をふさぐ）。欠落も未充足扱い。
                        # VELO-334 独立レビュー指摘: raw + 有限数変換で配列と
                        # "NaN"/"Infinity" の素通りを塞ぐ。
                        $mcRowDurRaw = Get-ArtifactRawField -Object $mcRow -Name 'DurationSec'
                        $mcRowDur = Get-ArtifactFiniteNumberOrNull -Value $mcRowDurRaw
                        if ($null -eq $mcRowDur -or $mcRowDur -lt $script:VelocixM1RequiredDurationSec) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T2b PASS but MultiConn row[$mcRowIndex] DurationSec='$mcRowDurRaw' < fixed criterion $($script:VelocixM1RequiredDurationSec)s (row-level duration must meet the criterion)"))
                        }
                    }
                }
            }
        }
        # MultiConn 行があるのに T2b が未実行記録 → 矛盾（実施したが記録していない）
        # 厳密 bool（"false" 文字列を $true に化けさせない — 再レビュー指摘）。
        # VELO-334 独立レビュー指摘: Get-ArtifactRawField で [true] のアンラップを塞ぐ。
        $mcRowsExist = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'MultiConn' })
        if ($mcRowsExist.Count -gt 0 -and $null -ne $t2b) {
            $t2bExecRecorded = Get-ArtifactRawField -Object $t2b -Name 'Executed'
            if (-not ($t2bExecRecorded -is [bool] -and $t2bExecRecorded)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Results has $($mcRowsExist.Count) MultiConn row(s) but Acceptance.T2b.Executed is not strictly true (executed but not recorded)"))
            }
        }

        # --- T7（スリープ復帰後の再検出・再送出） -----------------------------
        $t7 = Get-ArtifactJsonField -Object $acceptance -Name 'T7'
        if ($null -eq $t7) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'ACCEPTANCE_SCHEMA' `
                    -Message 'velocix-verify: Acceptance.T7 missing (post-sleep-resume evidence block — record NOT_EXECUTED when not executed)'))
        }
        else {
            $t7VerdictOut = [string](Get-ArtifactJsonField -Object $t7 -Name 'Verdict')
            $validT7Verdicts = @('PASS', 'FAIL', 'PARTIAL', 'NOT_EXECUTED')
            if ($t7VerdictOut -and $validT7Verdicts -notcontains $t7VerdictOut) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                        -Message "velocix-verify: Acceptance.T7.Verdict '$t7VerdictOut' is not one of $($validT7Verdicts -join '/')"))
            }
            # 未実行フラグの PASS 化（VELO-93 回帰要点 — T7 は物理的なスリープ復帰操作を要する）
            # 厳密 bool: [bool] キャストは "false" 文字列を $true に化けさせるため不可
            # （再レビュー指摘 — Get-T7EvidenceOutcome と同じ規約）。
            # VELO-336: T2b と同じく Get-ArtifactRawField で [true] のアンラップを塞ぐ。
            $t7ExecVal = Get-ArtifactRawField -Object $t7 -Name 'Executed'
            if ($t7VerdictOut -eq 'PASS' -and -not ($t7ExecVal -is [bool] -and $t7ExecVal)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message 'velocix-verify: Acceptance.T7.Verdict=PASS but T7.Executed is not strictly true (sleep-resume not executed must not be PASS)'))
            }
            if ($t7VerdictOut -eq 'PASS') {
                $t7Ev = Get-ArtifactJsonField -Object $t7 -Name 'Evidence'
                if ($null -eq $t7Ev) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message 'velocix-verify: Acceptance.T7.Verdict=PASS but T7.Evidence is missing (post-sleep-resume redetect/resend evidence required)'))
                }
                else {
                    Add-MissingFieldFindings -Object $t7Ev -Context 'velocix-verify Acceptance.T7.Evidence' `
                        -Fields @('ResumedAt', 'Redetect', 'Resend') -Findings $findings
                    $t7Rd = Get-ArtifactJsonField -Object $t7Ev -Name 'Redetect'
                    if ($null -ne $t7Rd) {
                        if (-not [bool](Get-ArtifactJsonField -Object $t7Rd -Name 'Ok')) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message 'velocix-verify: T7 PASS but Evidence.Redetect.Ok is not true (post-resume redetection failed)'))
                        }
                        $t7Missing = Get-ArtifactJsonArray -Object $t7Rd -Name 'Missing'
                        if ($t7Missing.Count -gt 0) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T7 PASS but NICs missing after resume: $($t7Missing -join ', ')"))
                        }
                    }
                    $t7Rs = Get-ArtifactJsonField -Object $t7Ev -Name 'Resend'
                    if ($null -ne $t7Rs) {
                        $t7Send = [string](Get-ArtifactJsonField -Object $t7Rs -Name 'SendCheck')
                        if ($t7Send -and @('PASS', 'FAIL', 'NOT_OBSERVABLE') -notcontains $t7Send) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                                    -Message "velocix-verify: T7 Evidence.Resend.SendCheck '$t7Send' is not one of PASS/FAIL/NOT_OBSERVABLE"))
                        }
                        if ($t7Send -ne 'PASS') {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message "velocix-verify: T7 PASS but Evidence.Resend.SendCheck='$t7Send' (must be PASS)"))
                        }
                        if (-not [bool](Get-ArtifactJsonField -Object $t7Rs -Name 'Ok')) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                    -Message 'velocix-verify: T7 PASS but Evidence.Resend.Ok is not true (resend failed)'))
                        }
                    }
                }
            }
            # VELO-93 レビュー修正: Evidence を Get-T7EvidenceOutcome（生成元と同一の
            # 純粋関数）で再検証し、記録された verdict と比較する。項目単位の
            # 上記検査は [bool] キャストの隙（文字列 "false" 等）や NIC 消失
            # （NicsBefore → NicsAfter）を取りこぼすため、再検証をcatch-allとする。
            $t7EvRecheck = Get-ArtifactJsonField -Object $t7 -Name 'Evidence'
            if ($t7VerdictOut -and $null -ne $t7EvRecheck) {
                $t7Recomputed = Get-T7EvidenceOutcome -Evidence $t7EvRecheck
                if ($t7Recomputed.Verdict -ne $t7VerdictOut) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: Acceptance.T7.Verdict='$t7VerdictOut' but re-validating Evidence with Get-T7EvidenceOutcome yields '$($t7Recomputed.Verdict)' ($($t7Recomputed.Errors -join ' / ')) — recorded verdict disagrees with evidence"))
                }
            }
        }

        # --- Iterations（平均 / 標準偏差 / CoV / 試行数 + 充足） --------------
        $iters = Get-ArtifactJsonArray -Object $acceptance -Name 'Iterations'
        if ($iters.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'ACCEPTANCE_SCHEMA' `
                    -Message 'velocix-verify: Acceptance.Iterations missing or empty'))
            if ($accPass) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message 'velocix-verify: Acceptance.Verdict=PASS but Iterations is empty (no iteration evidence)'))
            }
        }
        else {
            $iterSufficientOut = $true
            $iterCovOkOut = $true
            $groupIndex = 0
            foreach ($g in $iters) {
                $groupIndex++
                Add-MissingFieldFindings -Object $g -Context "velocix-verify Acceptance.Iterations[$groupIndex]" `
                    -Fields @('Group', 'Count', 'Mean', 'StdDev', 'CoV', 'RequiredCount', 'RunsSufficient', 'DurationSufficient') -Findings $findings
                $gLabel = [string](Get-ArtifactJsonField -Object $g -Name 'Group')
                $gCount = 0
                $gc = Get-ArtifactJsonField -Object $g -Name 'Count'
                if ($null -ne $gc) { $gCount = [int]$gc }
                $gRequired = 0
                $gr = Get-ArtifactJsonField -Object $g -Name 'RequiredCount'
                if ($null -ne $gr) { $gRequired = [int]$gr }
                $gRunsSuf = Get-ArtifactJsonField -Object $g -Name 'RunsSufficient'
                $gDurSuf = Get-ArtifactJsonField -Object $g -Name 'DurationSufficient'
                # VELO-93 レビュー修正: 充足は固定基準値で判定する（成果物の
                # 自己申告 RequiredCount / RunsSufficient / DurationSufficient を
                # 信用しない）。必要回数は Mode 別（MultiConn 3 / それ以外 5）、
                # 継続時間は固定 30 秒（DurationSec フィールドと突合）。
                $gMode = [string](Get-ArtifactJsonField -Object $g -Name 'Mode')
                $gRequiredFixed = if ($gMode -eq 'MultiConn') { $script:VelocixM1MultiConnRequiredRuns } else { $script:VelocixM1RequiredRuns }
                $gDurSec = Get-ArtifactJsonField -Object $g -Name 'DurationSec'
                $gRunsOk = ($gCount -ge $gRequiredFixed)
                $gDurOk = ($null -ne $gDurSec -and [double]$gDurSec -ge $script:VelocixM1RequiredDurationSec)
                if (-not $gRunsOk -or -not $gDurOk) { $iterSufficientOut = $false }
                # 自己申告 RequiredCount と固定基準の差異（WARN — 判定は固定値）
                if ($gRequired -ne $gRequiredFixed) {
                    $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                            -Message "velocix-verify: Iterations[$groupIndex] ($gLabel) RequiredCount=$gRequired differs from the fixed criterion ($gRequiredFixed) — judged at the fixed threshold"))
                }
                # RunsSufficient の内部矛盾（固定基準未達なのに true）
                if ([bool]$gRunsSuf -and -not $gRunsOk) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: Iterations[$groupIndex] ($gLabel) RunsSufficient=true but Count=$gCount < fixed RequiredCount=$gRequiredFixed"))
                }
                # VELO-140: 未丸めの CoV があればそれで判定する
                $gCov = Get-ArtifactJsonField -Object $g -Name 'CoVUnrounded'
                if ($null -eq $gCov) { $gCov = Get-ArtifactJsonField -Object $g -Name 'CoV' }
                $gCovOk = $true
                if ($gCount -ge 2) {
                    if ($null -eq $gCov) { $gCovOk = $false }
                    elseif ([double]$gCov -gt $maxCovThreshold) { $gCovOk = $false }
                }
                if (-not $gCovOk) { $iterCovOkOut = $false }
                if ($accPass) {
                    # 5 回未満（MultiConn は 3 回未満）を PASS にしない（issue VELO-93
                    # 回帰要点 + レビュー修正: 固定基準値で判定）
                    if (-not [bool]$gRunsSuf -or -not $gRunsOk) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INSUFFICIENT_RUNS' `
                                -Message "velocix-verify: Acceptance.Verdict=PASS but Iterations[$groupIndex] ($gLabel) has Count=$gCount / fixed RequiredCount=$gRequiredFixed / RunsSufficient=$gRunsSuf (insufficient runs must not be PASS)"))
                    }
                    if (-not [bool]$gDurSuf -or -not $gDurOk) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INSUFFICIENT_RUNS' `
                                -Message "velocix-verify: Acceptance.Verdict=PASS but Iterations[$groupIndex] ($gLabel) DurationSec='$gDurSec' / DurationSufficient=$gDurSuf (fixed criterion: >= $($script:VelocixM1RequiredDurationSec)s — insufficient duration must not be PASS)"))
                    }
                    if (-not $gCovOk) {
                        if ($null -eq $gCov) {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'COV_THRESHOLD' `
                                    -Message "velocix-verify: Acceptance.Verdict=PASS but Iterations[$groupIndex] ($gLabel) CoV is null (mean<=0 or data missing — must not be PASS)"))
                        }
                        else {
                            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'COV_THRESHOLD' `
                                    -Message "velocix-verify: Acceptance.Verdict=PASS but Iterations[$groupIndex] ($gLabel) CoV=$gCov > $maxCovThreshold (threshold breach must not be PASS)"))
                        }
                    }
                }
            }
            # VELO-93 レビュー修正: Iterations のグループ網羅を Parameters.Mode と
            # 突合する（Mode=Both なら Single + Aggregate 両方のグループが必要 —
            # グループ欠落した実行の PASS 化を防ぐ）。
            $coverMode = if ($null -ne $parameters) { [string](Get-ArtifactJsonField -Object $parameters -Name 'Mode') } else { $null }
            $requiredModes = switch ($coverMode) {
                'Both' { @('Single', 'Aggregate') }
                'Single' { @('Single') }
                'Aggregate' { @('Aggregate') }
                'MultiConn' { @('MultiConn') }
                default { @() }
            }
            if ($requiredModes.Count -gt 0) {
                $itModes = @($iters | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') }) | Select-Object -Unique
                $missingModes = @($requiredModes | Where-Object { $itModes -notcontains $_ })
                if ($missingModes.Count -gt 0) {
                    if ($accPass) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                -Message "velocix-verify: Acceptance.Verdict=PASS but Parameters.Mode=$coverMode requires iteration group(s) [$($missingModes -join ', ')] and Acceptance.Iterations has only [$($itModes -join ', ')] (missing mode coverage must not be PASS)"))
                    }
                    else {
                        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'MODE_INCOMPLETE' `
                                -Message "velocix-verify: Parameters.Mode=$coverMode expects iteration group(s) [$($missingModes -join ', ')] but Acceptance.Iterations has only [$($itModes -join ', ')] (run may be incomplete)"))
                    }
                }
            }
            # VELO-93 再レビュー修正（推奨項目）: Iterations 各群の Count と
            # Results の行数を突合する（T2b.Runs と同じ突合 — ブロック記録と
            # 実証跡の不一致での偽 PASS を防ぐ。IterationsSufficient は
            # Acceptance != PASS でも構成チェックの中核 OK 入力になるため、
            # verdict に関係なく検査する）。生成元の群は Results 行から作られる
            # ため常に一致する — 不一致は手書き / 生成後の編集のみで起こる。
            $reconSingleRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Single' })
            $reconAggRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Aggregate' })
            $reconMcRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'MultiConn' })
            $reconIndex = 0
            foreach ($g in $iters) {
                $reconIndex++
                $reconLabel = [string](Get-ArtifactJsonField -Object $g -Name 'Group')
                $reconMode = [string](Get-ArtifactJsonField -Object $g -Name 'Mode')
                $reconNic = Get-ArtifactJsonField -Object $g -Name 'Nic'
                $reconCount = 0
                $reconCountRaw = Get-ArtifactJsonField -Object $g -Name 'Count'
                if ($null -ne $reconCountRaw) { $reconCount = [int]$reconCountRaw }
                $reconExpected = $null
                if ($reconMode -eq 'Aggregate') { $reconExpected = $reconAggRows.Count }
                elseif ($reconMode -eq 'MultiConn') { $reconExpected = $reconMcRows.Count }
                elseif ($reconMode -eq 'Single') {
                    if ($null -ne $reconNic -and -not [string]::IsNullOrWhiteSpace([string]$reconNic)) {
                        $reconExpected = @($reconSingleRows | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Nic') -eq [string]$reconNic }).Count
                    }
                    elseif ($accPass) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                -Message "velocix-verify: Acceptance.Verdict=PASS but Iterations[$reconIndex] ($reconLabel) has no Nic field — Single group row-count reconciliation impossible"))
                    }
                }
                if ($null -ne $reconExpected -and $reconCount -ne $reconExpected) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "velocix-verify: Iterations[$reconIndex] ($reconLabel) Count=$reconCount != evidence rows in Results ($reconExpected) (block record disagrees with evidence — same reconciliation as T2b.Runs)"))
                }
            }
            # VELO-93 再レビュー修正（推奨項目）: 候補 NIC 2 本以上なら Single
            # 反復群が全候補をカバーすることを要求する（2 NIC 候補で Single
            # グループが 1 NIC 分だけの不完全な T1 マトリクスの偽 PASS 防止）。
            if ($accPass -and $candidates.Count -ge 2) {
                $singleGroups = @($iters | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Single' })
                if ($singleGroups.Count -gt 0) {
                    $coveredNics = @($singleGroups | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Nic') } |
                        Where-Object { $_ }) | Select-Object -Unique
                    $uncoveredNics = @($candidates | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Name') } |
                        Where-Object { $_ -and ($coveredNics -notcontains $_) })
                    if ($uncoveredNics.Count -gt 0) {
                        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                                -Message "velocix-verify: Acceptance.Verdict=PASS but Single iteration groups cover only [$($coveredNics -join ', ')] of $($candidates.Count) candidate NIC(s) — missing [$($uncoveredNics -join ', ')] (incomplete T1 matrix must not be PASS)"))
                    }
                }
            }
        }

        # --- Acceptance.Verdict=PASS の中核ゲート / T2b / T7 / Reasons 整合 ----
        if ($accPass) {
            if ($verdict -ne 'PASS') {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Acceptance.Verdict=PASS but Gate.Verdict='$verdict' (core gate must be PASS for full acceptance)"))
            }
            # VELO-93 レビュー修正: Acceptance PASS には T2b と T7 の PASS も
            # 必須（旧実装は中核ゲート + Reasons しか見ておらず、T2b/T7 が
            # NOT_EXECUTED / FAIL / Verdict 欠落のまま PASS 主張しても通した）。
            if ($t2bVerdictOut -ne 'PASS') {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Acceptance.Verdict=PASS but Acceptance.T2b.Verdict='$t2bVerdictOut' (T2b must be PASS — not-executed / partial / missing must not be PASS)"))
            }
            if ($t7VerdictOut -ne 'PASS') {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Acceptance.Verdict=PASS but Acceptance.T7.Verdict='$t7VerdictOut' (T7 must be PASS — not-executed / partial / missing must not be PASS)"))
            }
            $accReasons = Get-ArtifactJsonArray -Object $acceptance -Name 'Reasons'
            if ($accReasons.Count -gt 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "velocix-verify: Acceptance.Verdict=PASS but Reasons is not empty ($($accReasons -join ' | '))"))
            }
        }
    }

    # -----------------------------------------------------------------------
    # VELO-93 再レビュー修正（Claude-mac 必須 1）: 緩和された実行時しきい値に
    # 支えられた PASS 主張 → ERROR。固定基準は MinAggregationRatio >= 1.8
    # （条件 5）/ MinSentRatio >= 0.9・静寂閾値 max(1 MB, 転送量 x 0.5%)
    # （条件 7）。実行時 -MinAggregationRatio / -MinSentRatio / -QuietThresholdMB /
    # -QuietRelativePercent の緩和で受入判定を緩めない（runbook §4.4）。この
    # 成果物の Gate / T2b / Acceptance の PASS 主張は信頼できない証跡 → ERROR
    # （構成チェックは ERROR除外で OK 証跡から外す）。PASS 主張のない成果物は
    # WARN（情報）のみ — 緩和したしきい値での「未達」記録自体は truthful。
    # -----------------------------------------------------------------------
    if ($null -ne $parameters) {
        # 有限数でない値は Get-ArtifactInvalidThresholdFinding が指摘する（欠落は指摘しない）。
        # T2b は合算比と静寂確認を使わないため、T2b の PASS 主張は MinSentRatio だけで数える。
        $gatePassClaimed = @('PASS', 'PASS_WITH_NOTE') -contains $verdict -or $accPass
        $gateClaims = "Gate=$verdict / Acceptance=$accVerdictOut"
        $pAggRatioRaw = Get-ArtifactRawField -Object $parameters -Name 'MinAggregationRatio'
        $pAggRatio = Get-ArtifactFiniteNumberOrNull -Value $pAggRatioRaw
        foreach ($finding in @(Get-ArtifactInvalidThresholdFinding -Parameters $parameters -Name 'MinAggregationRatio' -PassClaimed $gatePassClaimed `
                    -Claims $gateClaims -Criterion "the aggregation ratio was judged at the fixed criterion $($script:VelocixM1MinAggregationRatio) (condition 5)")) {
            $findings.Add($finding)
        }
        if ($null -ne $pAggRatio -and $pAggRatio -lt $script:VelocixM1MinAggregationRatio) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                    -Message "velocix-verify: Parameters.MinAggregationRatio=$pAggRatioRaw < fixed M1 criterion $($script:VelocixM1MinAggregationRatio) (condition 5) — judged at the fixed threshold"))
            if (@('PASS', 'PASS_WITH_NOTE') -contains $verdict -or $accPass) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RELAXED_THRESHOLD_PASS' `
                        -Message "velocix-verify: Gate/Acceptance PASS is supported by relaxed MinAggregationRatio=$pAggRatioRaw (< fixed criterion $($script:VelocixM1MinAggregationRatio)) — relaxing the runtime knob must not relax acceptance (runbook §4.4)"))
            }
        }
        $pSentRatioRaw = Get-ArtifactRawField -Object $parameters -Name 'MinSentRatio'
        $pSentRatio = Get-ArtifactFiniteNumberOrNull -Value $pSentRatioRaw
        foreach ($finding in @(Get-ArtifactInvalidThresholdFinding -Parameters $parameters -Name 'MinSentRatio' -PassClaimed ($gatePassClaimed -or $t2bVerdictOut -eq 'PASS') `
                    -Claims "Gate=$verdict / T2b=$t2bVerdictOut / Acceptance=$accVerdictOut" -Criterion "send verification used the fixed criterion $($script:VelocixM1MinSentRatio) (condition 7)")) {
            $findings.Add($finding)
        }
        if ($null -ne $pSentRatio -and $pSentRatio -lt $script:VelocixM1MinSentRatio) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                    -Message "velocix-verify: Parameters.MinSentRatio=$pSentRatioRaw < fixed M1 criterion $($script:VelocixM1MinSentRatio) (condition 7) — judged at the fixed threshold"))
            if (@('PASS', 'PASS_WITH_NOTE') -contains $verdict -or $accPass -or $t2bVerdictOut -eq 'PASS') {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RELAXED_THRESHOLD_PASS' `
                        -Message "velocix-verify: Gate/T2b/Acceptance PASS is supported by relaxed MinSentRatio=$pSentRatioRaw (< fixed criterion $($script:VelocixM1MinSentRatio)) — a relaxed send-verification threshold must not support PASS (runbook §4.4)"))
            }
        }
        # VELO-93 再々レビュー修正（Claude-mac）: 静寂閾値（条件 7 — Single 測定の
        # 対象外 NIC 増分 <= max(1 MB, 転送量 x 0.5%)）も固定基準。緩和は値を
        # 大きくする方向（QuietThresholdMB > 1.0 / QuietRelativePercent > 0.5）。
        # T2b は静寂確認を使わないため対象外（Gate / Acceptance の PASS 主張のみ）。
        $pQuietThrRaw = Get-ArtifactRawField -Object $parameters -Name 'QuietThresholdMB'
        $pQuietThr = Get-ArtifactFiniteNumberOrNull -Value $pQuietThrRaw
        foreach ($finding in @(Get-ArtifactInvalidThresholdFinding -Parameters $parameters -Name 'QuietThresholdMB' -PassClaimed $gatePassClaimed `
                    -Claims $gateClaims -Criterion "the quiet-NIC check used the fixed criterion $($script:VelocixM1QuietThresholdMB) MB (condition 7)")) {
            $findings.Add($finding)
        }
        $quietRelaxed = $false
        if ($null -ne $pQuietThr -and $pQuietThr -gt $script:VelocixM1QuietThresholdMB) {
            $quietRelaxed = $true
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                    -Message "velocix-verify: Parameters.QuietThresholdMB=$pQuietThrRaw > fixed M1 criterion $($script:VelocixM1QuietThresholdMB) (condition 7) — judged at the fixed threshold"))
        }
        $pQuietRelRaw = Get-ArtifactRawField -Object $parameters -Name 'QuietRelativePercent'
        $pQuietRel = Get-ArtifactFiniteNumberOrNull -Value $pQuietRelRaw
        foreach ($finding in @(Get-ArtifactInvalidThresholdFinding -Parameters $parameters -Name 'QuietRelativePercent' -PassClaimed $gatePassClaimed `
                    -Claims $gateClaims -Criterion "the quiet-NIC check used the fixed criterion $($script:VelocixM1QuietRelativePercent)% (condition 7)")) {
            $findings.Add($finding)
        }
        if ($null -ne $pQuietRel -and $pQuietRel -gt $script:VelocixM1QuietRelativePercent) {
            $quietRelaxed = $true
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'THRESHOLD_RELAXED' `
                    -Message "velocix-verify: Parameters.QuietRelativePercent=$pQuietRelRaw > fixed M1 criterion $($script:VelocixM1QuietRelativePercent) (condition 7) — judged at the fixed threshold"))
        }
        if ($quietRelaxed -and (@('PASS', 'PASS_WITH_NOTE') -contains $verdict -or $accPass)) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RELAXED_THRESHOLD_PASS' `
                    -Message "velocix-verify: Gate/Acceptance PASS is supported by relaxed quiet thresholds (QuietThresholdMB=$pQuietThrRaw / QuietRelativePercent=$pQuietRelRaw vs fixed $($script:VelocixM1QuietThresholdMB) MB / $($script:VelocixM1QuietRelativePercent)%) — a relaxed quiet-NIC threshold must not support PASS (runbook §4.4)"))
        }
    }

    # 補助警告
    $paramMode = if ($null -ne $parameters) { [string](Get-ArtifactJsonField -Object $parameters -Name 'Mode') } else { $null }
    $paramReverse = if ($null -ne $parameters) { [bool](Get-ArtifactJsonField -Object $parameters -Name 'Reverse') } else { $false }
    if ($paramMode -eq 'MultiConn' -and $paramReverse) {
        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'MODE_NOTE' `
                -Message 'velocix-verify: Mode=MultiConn with Reverse=true — MultiConn is upload-only; verify-bandwidth.ps1 warns and ignores -Reverse'))
    }
    if ($paramMode -eq 'Both' -and $results.Count -gt 0) {
        $singleRows2 = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Single' })
        $aggRows2 = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Aggregate' })
        if ($singleRows2.Count -eq 0 -or $aggRows2.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'MODE_INCOMPLETE' `
                    -Message "velocix-verify: Parameters.Mode=Both but results contain Single=$($singleRows2.Count) / Aggregate=$($aggRows2.Count) — run may be incomplete (gate not evaluated)"))
        }
    }
    if ($null -ne $paramDirection -and $paramDirection -like 'Download*' -and $results.Count -gt 0) {
        $recvValues = @($results | ForEach-Object { Get-ArtifactJsonField -Object $_ -Name 'RecvGbps' } |
                Where-Object { $null -ne $_ })
        $anyPositive = @($recvValues | Where-Object { [double]$_ -gt 0 }).Count -gt 0
        if (-not $anyPositive) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'NO_TRANSFER_DATA' `
                    -Message 'velocix-verify: Direction is download but no positive RecvGbps recorded — measurement produced no data (cannot support a PASS)'))
        }
    }

    # 判定根拠（Extract）— 完了条件: 測定方向・NIC・判定根拠を区別して報告する
    $sendCountsOut = Get-ArtifactJsonField -Object $gate -Name 'SendCheckCounts'
    $basis = if ($null -ne $gate) {
        "Gate.Verdict=$verdict; Evaluated=$(Get-ArtifactJsonField -Object $gate -Name 'Evaluated'); " +
        # 注: @() で包むと「配列の配列」の Count（常に 1）になる — 直接数える。
        #     .Count は $() の内側に置く（外だとリテラル ".Count" が出力される —
        #     VELO-93 レビュー修正）。
        "Checks=$((Get-ArtifactJsonArray -Object $gate -Name 'Checks').Count); " +
        "RunsComplete=$(Get-ArtifactJsonField -Object $gate -Name 'RunsComplete'); " +
        "CandidateNicCount=$(Get-ArtifactJsonField -Object $gate -Name 'CandidateNicCount'); " +
        $(if ($null -ne $sendCountsOut) { "SendCheckCounts PASS=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'PASS')/FAIL=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'FAIL')/NOT_OBSERVABLE=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'NOT_OBSERVABLE')" } else { 'SendCheckCounts=<missing>' })
    }
    else { 'Gate=<missing>' }
    # VELO-93: Acceptance（T2b / T7 / 反復充足）の判定根拠も併記する
    $basis += $(if ($null -ne $acceptance) {
            "; Acceptance=$accVerdictOut; T2b=$t2bVerdictOut; T7=$t7VerdictOut; IterationsSufficient=$iterSufficientOut"
        }
        else { '; Acceptance=<missing (pre-VELO-93)>' })

    $extract = [PSCustomObject]@{
        Verdict   = $verdict
        Direction = $paramDirection
        Mode      = $paramMode
        NicCount  = $candidates.Count
        ResultRows = $results.Count
        # VELO-93: M1 受入構成チェック（Get-M1AcceptanceComposition）の入力項目
        AcceptanceVerdict    = $accVerdictOut
        T2bVerdict           = $t2bVerdictOut
        T7Verdict            = $t7VerdictOut
        IterationsSufficient = $iterSufficientOut
        # VELO-93 レビュー修正: CoV 充足（固定 0.10・Count>=2 の群のみ）も
        # 構成チェックの入力にする（CoV 超過の成果物で中核 OK にならないように）
        IterationsCovOk      = $iterCovOkOut
        Basis     = $basis
    }
    return [PSCustomObject]@{ Kind = 'velocix-verify'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# VELO-93: M1 受入の構成チェック（複数成果物またぐ項目別証跡有無 — 情報的）
# ---------------------------------------------------------------------------

function Get-M1AcceptanceComposition {
    <#
    .SYNOPSIS
        velocix-verify 成果物から M1 受入 4 項目（中核 upload / 中核 download /
        T2b / T7）の証跡の有無を項目別に報告する（純粋関数・VELO-93）。
    .DESCRIPTION
        正本: docs/VALIDATION_PLAN.md §3.3（9 条件）・runbook §4.4 / 付録F.2。
        M1 の完全受入は単一実行では成立しない（MultiConn は upload のみ、
        T7 は物理スリープ操作）ため、upload / download / MultiConn / T7 の
        成果物一式で構成される。本関数は Test-VelocixVerifyArtifact の Extract
        出力（Entry = @{ File; Findings?; Extract }）を受け取り、項目ごとに
        次の状態を返す:
          - OK      : 機械判定できる証跡が充足（中核 = Gate PASS + 反復充足 +
                      CoV 充足（固定 0.10）+ Acceptance verdict が FAIL でない、
                      T2b / T7 = 対応 verdict が PASS）。ERROR finding を持つ
                      成果物はどの項目の OK にも使わない（VELO-93 レビュー修正）
          - GAP     : 証跡が欠落または未充足（判定可能な成果物はあるが基準未達）
          - UNKNOWN : 判定可能な材料がない（VELO-93 以前の旧スキーマのみ —
                      Acceptance ブロックなし → 機械判定不能）
        Complete = 全 4 項目 OK。
        注意: これは「証跡の存在」の検査であり、ゲート判定の PASS ではない
        （正式なゲート PASS は独立レビュー — runbook §7.5）。ファイル単位の
        verdict は変更しない。
    .PARAMETER Entries
        [PSCustomObject]@{ File; Extract } の配列（Extract は
        Test-VelocixVerifyArtifact の出力）。velocix-verify 以外の種別は
        呼び出し側で除外すること。
    #>
    param(
        [AllowEmptyCollection()][object[]]$Entries = @()
    )

    $items = [System.Collections.Generic.List[object]]::new()

    # VELO-93 レビュー修正: ERROR finding を持つ成果物は OK の証跡に使わない
    # （静的検査 ERROR = その成果物はゲート証跡として信頼できない — 旧実装は
    # ERROR ある成果物の T2b/T7 verdict=PASS を数えて OK にしていた）。
    # Findings プロパティのない Entry（旧い呼び出し形状）は ERROR なしとして扱う。
    $usable = @($Entries | Where-Object {
            $p = $_.PSObject.Properties['Findings']
            (-not $p) -or (-not $p.Value) -or
                (@($p.Value | Where-Object { [string]$_.Level -eq 'ERROR' }).Count -eq 0)
        })

    # 状態の意味（一貫性）:
    #   - judgeable 材料があり充足         → OK
    #   - judgeable 材料があるが未充足     → GAP（判定可能だが基準未達）
    #   - 旧スキーマの材料のみ（中核項目） → UNKNOWN（機械判定不能）
    #   - 中核項目で該当成果物ゼロ         → GAP（証跡欠落 — 実行が必要）
    #   - T2b/T7 で Acceptance 付き成果物
    #     ゼロ                            → UNKNOWN（旧スキーマか未実施のいずれか）
    # --- 中核ゲート（upload / download 別）: Gate PASS + 反復充足 -----------
    foreach ($dirName in @('Upload', 'Download')) {
        $isDownload = ($dirName -eq 'Download')
        $matching = @($Entries | Where-Object {
                $d = [string]$_.Extract.Direction
                if ($isDownload) { $d -like 'Download*' } else { ($d -ne '' -and $d -notlike 'Download*') }
            })
        $judgeable = @($matching | Where-Object { $null -ne $_.Extract.IterationsSufficient })
        # VELO-93 レビュー修正: 中核 OK の条件に (a) ERROR finding なし（$usable）、
        # (b) CoV 充足（固定 0.10 — IterationsCovOk）、(c) 成果物自身の
        # Acceptance verdict が FAIL でないことを追加する（NIC ごと CoV 0.4 /
        # Acceptance FAIL の成果物で core OK にならないように — 条件 6）。
        # 注: $matching（方向 scoping）と $usable（ERROR なし）の積で数える —
        #     片方だけだと他方向の成果物 / ERROR ありの成果物が混入する。
        $okFiles = @($matching | Where-Object {
                $usable -contains $_ -and
                    [string]$_.Extract.Verdict -eq 'PASS' -and
                    $true -eq $_.Extract.IterationsSufficient -and
                    $true -eq $_.Extract.IterationsCovOk -and
                    [string]$_.Extract.AcceptanceVerdict -ne 'FAIL'
            })
        if ($okFiles.Count -gt 0) {
            $status = 'OK'
            $detail = "Gate PASS + 反復充足（5 回 / 30 秒）: $(($okFiles | ForEach-Object { [System.IO.Path]::GetFileName($_.File) }) -join ', ')"
        }
        elseif ($judgeable.Count -gt 0) {
            $status = 'GAP'
            $detail = "Gate PASS + 反復充足（5 回 / 30 秒）の成果物がない（判定可能: $(($judgeable | ForEach-Object { [System.IO.Path]::GetFileName($_.File) }) -join ', ')）"
        }
        elseif ($matching.Count -gt 0) {
            $status = 'UNKNOWN'
            $detail = '旧スキーマの成果物のみ（Acceptance なし）— 反復充足を機械判定できない'
        }
        else {
            $status = 'GAP'
            $detail = "$dirName 向きの velocix-verify 成果物がない"
        }
        $items.Add([PSCustomObject]@{ Item = "core-$($dirName.ToLowerInvariant())"; Status = $status; Detail = $detail })
    }

    # --- T2b / T7: 項目別 verdict -------------------------------------------
    # 判定可能材料 = Acceptance ブロックを持つ成果物（AcceptanceVerdict 非 null）。
    foreach ($spec in @(
            @{ Key = 't2b'; Label = 'T2b（MultiConn: 同一宛先への接続単位分散）' },
            @{ Key = 't7'; Label = 'T7（スリープ復帰後の再検出・再送出）' }
        )) {
        $prop = if ($spec.Key -eq 't2b') { 'T2bVerdict' } else { 'T7Verdict' }
        # VELO-93 レビュー修正: OK は ERROR finding なしの成果物だけで構成する
        $passFiles = @($usable | Where-Object { [string]$_.Extract.$prop -eq 'PASS' })
        $judgeableFiles = @($Entries | Where-Object { $null -ne $_.Extract.AcceptanceVerdict })
        if ($passFiles.Count -gt 0) {
            $status = 'OK'
            $detail = "verdict=PASS: $(($passFiles | ForEach-Object { [System.IO.Path]::GetFileName($_.File) }) -join ', ')"
        }
        elseif ($judgeableFiles.Count -gt 0) {
            $verdicts = @($judgeableFiles | ForEach-Object { [string]$_.Extract.$prop }) | Select-Object -Unique
            $status = 'GAP'
            $detail = "$($spec.Label) の証跡はあるが PASS なし（判定: $($verdicts -join '/')）"
        }
        else {
            $status = 'UNKNOWN'
            $detail = "$($spec.Label) のブロックを持つ成果物がない（VELO-93 以前か未実施）— 機械判定不能"
        }
        $items.Add([PSCustomObject]@{ Item = $spec.Key; Status = $status; Detail = $detail })
    }

    $complete = (@($items | Where-Object { $_.Status -ne 'OK' }).Count -eq 0)
    return [PSCustomObject]@{
        Items    = @($items)
        Complete = $complete
        Note     = '構成チェックは「証跡の存在」のみを検査する — ゲート判定の PASS ではない（正式なゲート PASS は独立レビュー・runbook §7.5）。'
    }
}

# ---------------------------------------------------------------------------
# velocix-verify_pernic_<stamp>.csv（verify-bandwidth.ps1 — NIC 別カウンタ検証）
# ---------------------------------------------------------------------------

function Test-VelocixPernicCsvArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $columns = @(Get-ArtifactCsvColumns -Text $Text)
    if ($columns.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message 'velocix-verify-pernic: file is empty'))
        return [PSCustomObject]@{ Kind = 'velocix-verify-pernic'; Findings = @($findings); Extract = $null }
    }

    $required = @('Mode', 'Direction', 'Run', 'Nic', 'ifIndex', 'ServerPort', 'AppMB', 'Gbps',
        'CounterSource', 'BytesSentDelta', 'BytesReceivedDelta', 'Ratio', 'SendCheck', 'Reason')
    Add-MissingCsvColumnFindings -Actual $columns -Required $required -Context 'velocix-verify-pernic' -Findings $findings

    $parsed = ConvertFrom-ArtifactCsvText -Text $Text
    if ($null -ne $parsed.Error) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message "velocix-verify-pernic: CSV parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'velocix-verify-pernic'; Findings = @($findings); Extract = $null }
    }

    $rows = @($parsed.Rows)
    if ($rows.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'EMPTY_ARTIFACT' `
                -Message 'velocix-verify-pernic: no data rows (header only)'))
    }

    $modeValues = @('Single', 'Aggregate')
    $triValues = @('PASS', 'FAIL', 'NOT_OBSERVABLE')
    $rowIndex = 0
    $directions = @{}
    foreach ($row in $rows) {
        $rowIndex++
        $mode = [string]$row.Mode
        if ($mode -and $modeValues -notcontains $mode) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                    -Message "velocix-verify-pernic row $rowIndex : Mode '$mode' is not one of $($modeValues -join '/')"))
        }
        $sendCheck = [string]$row.SendCheck
        if ($sendCheck -and $triValues -notcontains $sendCheck) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                    -Message "velocix-verify-pernic row $rowIndex : SendCheck '$sendCheck' is not one of $($triValues -join '/')"))
        }
        if ($row.Direction) { $directions[[string]$row.Direction] = $true }
    }

    $modesPresent = @($rows | ForEach-Object { [string]$_.Mode } | Where-Object { $_ } | Sort-Object -Unique)
    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = ($directions.Keys | Sort-Object) -join ','
        Mode      = ($modesPresent -join ',')
        NicCount  = @($rows | ForEach-Object { [string]$_.Nic } | Sort-Object -Unique).Count
        ResultRows = $rows.Count
        Basis     = "CSV rows=$($rows.Count); columns=$($columns.Count)"
    }
    return [PSCustomObject]@{ Kind = 'velocix-verify-pernic'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# longrun_summary_<stamp>.json（observe-longrun.ps1 — B1〜B8 観測ハーネス）
# ---------------------------------------------------------------------------

function Test-LongRunSummaryArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "longrun-summary: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'longrun-summary'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'longrun-summary' `
        -Fields @('GeneratedAt', 'Verdict', 'Checks', 'Notes', 'Mode', 'Parameters', 'Summary', 'Artifacts') -Findings $findings

    $verdict = [string](Get-ArtifactJsonField -Object $json -Name 'Verdict')
    if ($verdict -and @('PASS', 'FAIL') -notcontains $verdict) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_VERDICT' `
                -Message "longrun-summary: Verdict '$verdict' is not one of PASS/FAIL (harness verdict is binary)"))
    }

    $mode = [string](Get-ArtifactJsonField -Object $json -Name 'Mode')
    if ($mode -and @('managed', 'attach') -notcontains $mode) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                -Message "longrun-summary: Mode '$mode' is not one of managed/attach"))
    }

    $checks = Get-ArtifactJsonArray -Object $json -Name 'Checks'
    $notes = Get-ArtifactJsonArray -Object $json -Name 'Notes'
    $summary = Get-ArtifactJsonField -Object $json -Name 'Summary'
    $parameters = Get-ArtifactJsonField -Object $json -Name 'Parameters'
    $durationSec = if ($null -ne $parameters) { Get-ArtifactJsonField -Object $parameters -Name 'DurationSec' } else { $null }

    # PASS 整合性: 失敗チェック/FAIL note と PASS の同居は矛盾（不完全な証跡を PASS 扱いしない）
    if ($verdict -eq 'PASS') {
        if ($checks.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message 'longrun-summary: Verdict=PASS but Checks is empty'))
        }
        $failedChecks = @($checks | Where-Object { -not [bool](Get-ArtifactJsonField -Object $_ -Name 'Pass') })
        if ($failedChecks.Count -gt 0) {
            $items = ($failedChecks | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Item') }) -join ' | '
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "longrun-summary: Verdict=PASS but $($failedChecks.Count) check(s) have Pass=false: $items"))
        }
        $failNotes = @($notes | Where-Object { [string]$_ -like 'FAIL:*' })
        if ($failNotes.Count -gt 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "longrun-summary: Verdict=PASS but Notes contain $($failNotes.Count) 'FAIL:' line(s)"))
        }

        # VELO-97: PASS 整合性 — 記録された Summary/Parameters との突き合わせ。
        # 生成元 Get-LongRunVerdict 自体はこれらを FAIL にするが、検査器は
        # harness のバージョンによらず成果物単独で偽 PASS を弾く（編集・
        # 改ざん・旧 harness 由来の summary でも成立する）。
        #
        # VELO-97 レビュー修正（Claude-mac 独立レビュー + 再レビュー）:
        # - 突き合わせに使うフィールドは生成元（observe-longrun.ps1 /
        #   Get-LongRunSummary）が必ず記録するため、Verdict=PASS では
        #   「欠落」も「null」も証跡不完全 → MISSING_FIELD ERROR
        #   （旧実装はスキップして通していた — 穴を実機レビューで確認済み）。
        # - 再レビューで判明した追加の穴: OkSampleCount の null（フラグ反転
        #   で報告条件が常に偽だった）/ Summary・Parameters 自体の null /
        #   Parameters.ExpectRestart の欠落・null（再起動チェック黙り）/
        #   EarlyServiceExit の欠落・null も同様に MISSING_FIELD ERROR。
        # - EarlyServiceExit=true（観測完走前の打ち切り）と PASS の同居は
        #   INCONSISTENT_PASS（打ち切り観測を完全な観測として PASS にしない）。
        #
        # 例外（Null のみ報告）: Summary / Parameters / OkSampleCount は
        # 中核必須フィールドなので「欠落」は末尾の Add-MissingFieldFindings
        # が既に MISSING_FIELD ERROR として報告する — ここでは重複を避け
        # 「存在するが Null」だけを追加（Null は下の突き合わせを黙って
        # スキップさせるため）。それ以外は「欠落」も「Null」もここで報告。
        $passRequiredFields = [System.Collections.Generic.List[object]]::new()
        if ((Test-ArtifactJsonHasField -Object $json -Name 'Summary') -and ($null -eq $summary)) {
            $passRequiredFields.Add(@($json, 'Summary'))
        }
        if ((Test-ArtifactJsonHasField -Object $json -Name 'Parameters') -and ($null -eq $parameters)) {
            $passRequiredFields.Add(@($json, 'Parameters'))
        }
        if ($null -ne $summary) {
            $passRequiredFields.Add(@($summary, 'ObservedDurationSec'))
            # VELO-142: SampleCount も OkSampleCount と同じく「存在するが null」だけを追加。
            if ((Test-ArtifactJsonHasField -Object $summary -Name 'SampleCount') -and
                $null -eq (Get-ArtifactJsonField -Object $summary -Name 'SampleCount')) {
                $passRequiredFields.Add(@($summary, 'SampleCount'))
            }
            if ((Test-ArtifactJsonHasField -Object $summary -Name 'OkSampleCount') -and
                $null -eq (Get-ArtifactJsonField -Object $summary -Name 'OkSampleCount')) {
                $passRequiredFields.Add(@($summary, 'OkSampleCount'))
            }
        }
        if ($null -ne $parameters) {
            $passRequiredFields.Add(@($parameters, 'DurationSec'))
            $passRequiredFields.Add(@($parameters, 'SampleIntervalSec'))
            $passRequiredFields.Add(@($parameters, 'ExpectRestart'))
            $passRequiredFields.Add(@($parameters, 'MinAvailabilityPercent'))
            $expectRestartParam = Get-ArtifactJsonField -Object $parameters -Name 'ExpectRestart'
            if ($null -ne $expectRestartParam -and [bool]$expectRestartParam -and $null -ne $summary) {
                $passRequiredFields.Add(@($summary, 'RestartCount'))
            }
        }
        # EarlyServiceExit（summary 最上位・harness が常に記録）: 欠落/Null も
        # 証跡不完全として MISSING_FIELD（true との同居は下の INCONSISTENT_PASS）。
        if ((-not (Test-ArtifactJsonHasField -Object $json -Name 'EarlyServiceExit')) -or
            ($null -eq (Get-ArtifactJsonField -Object $json -Name 'EarlyServiceExit'))) {
            $passRequiredFields.Add(@($json, 'EarlyServiceExit'))
        }
        foreach ($rf in $passRequiredFields) {
            $isMissing = -not (Test-ArtifactJsonHasField -Object $rf[0] -Name $rf[1])
            $isNull = (Test-ArtifactJsonHasField -Object $rf[0] -Name $rf[1]) -and
                $null -eq (Get-ArtifactJsonField -Object $rf[0] -Name $rf[1])
            if ($isMissing -or $isNull) {
                $state = if ($isMissing) { 'missing' } else { 'null' }
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                        -Message "longrun-summary: field '$($rf[1])' is $state but Verdict=PASS requires it for consistency cross-checks (incomplete evidence must not PASS)"))
            }
        }

        # EarlyServiceExit=true（打ち切り観測）と PASS の同居は矛盾。
        $earlyServiceExit = Get-ArtifactJsonField -Object $json -Name 'EarlyServiceExit'
        if ($null -ne $earlyServiceExit -and [bool]$earlyServiceExit) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message 'longrun-summary: Verdict=PASS but EarlyServiceExit=true — observation was cut short before the requested duration (must FAIL)'))
        }

        if ($null -ne $summary) {
            $okSampleCount = Get-ArtifactJsonField -Object $summary -Name 'OkSampleCount'
            if ($null -ne $okSampleCount -and [double]$okSampleCount -eq 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message 'longrun-summary: Verdict=PASS but Summary.OkSampleCount=0 — no successful IPC sample (observation never established; must FAIL)'))
            }
            # VELO-142: 可用性は丸めた AvailabilityPercent ではなく件数で突き合わせる
            # （OkSampleCount=0 と、件数・下限の欠落 / null は別途報告済み）。
            $sampleCount = Get-ArtifactJsonField -Object $summary -Name 'SampleCount'
            $minAvailability = if ($null -ne $parameters) { Get-ArtifactJsonField -Object $parameters -Name 'MinAvailabilityPercent' } else { $null }
            if ($null -ne $sampleCount -and $null -ne $okSampleCount -and [double]$okSampleCount -ne 0 -and
                $null -ne $minAvailability -and
                -not (Test-LongRunAvailability -OkCount $okSampleCount -SampleCount $sampleCount -MinPercent $minAvailability)) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message "longrun-summary: Verdict=PASS but $okSampleCount of $sampleCount samples succeeded, below Parameters.MinAvailabilityPercent=$minAvailability (compared without rounding)"))
            }
            $restartCount = Get-ArtifactJsonField -Object $summary -Name 'RestartCount'
            $expectRestart = if ($null -ne $parameters) { Get-ArtifactJsonField -Object $parameters -Name 'ExpectRestart' } else { $null }
            if ($null -ne $expectRestart -and [bool]$expectRestart -and
                $null -ne $restartCount -and [double]$restartCount -eq 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                        -Message 'longrun-summary: Verdict=PASS with Parameters.ExpectRestart=true but Summary.RestartCount=0 — restart scenario never observed (B3 false PASS)'))
            }
            $observedSec = Get-ArtifactJsonField -Object $summary -Name 'ObservedDurationSec'
            $sampleIntervalSec = if ($null -ne $parameters) { Get-ArtifactJsonField -Object $parameters -Name 'SampleIntervalSec' } else { $null }
            if ($null -ne $durationSec -and $null -ne $observedSec -and $null -ne $sampleIntervalSec) {
                # 下限式は observe-longrun.ps1 と同じ関数を使う。
                $minObservedSec = Get-LongRunMinObservedSec -DurationSec $durationSec -SampleIntervalSec $sampleIntervalSec
                # VELO-142: 丸め前の観測時間で比べる。復元できなければ証拠不足とし、
                # 丸めた ObservedDurationSec では代用しない。
                $observedTicks = Get-LongRunObservedTicks -Summary $summary
                if ($null -eq $observedTicks) {
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                            -Message 'longrun-summary: Verdict=PASS but the unrounded observed duration cannot be determined (ObservedDurationTicks, or both FirstObservedUtc and LastObservedUtc, required)'))
                }
                elseif (-not (Test-LongRunObservedDuration -Ticks $observedTicks -MinSec $minObservedSec)) {
                    $observedSec = [decimal]$observedTicks / [TimeSpan]::TicksPerSecond
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                            -Message "longrun-summary: Verdict=PASS but the observed duration $observedSec s is below the required minimum $minObservedSec s (DurationSec=$durationSec, SampleIntervalSec=$sampleIntervalSec) — observation ended short"))
                }
            }
        }
    }

    if ($null -ne $summary) {
        Add-MissingFieldFindings -Object $summary -Context 'longrun-summary Summary' `
            -Fields @('SampleCount', 'OkSampleCount', 'AvailabilityPercent') -Findings $findings
    }
    $artifacts = Get-ArtifactJsonField -Object $json -Name 'Artifacts'
    if ($null -ne $artifacts) {
        Add-MissingFieldFindings -Object $artifacts -Context 'longrun-summary Artifacts' `
            -Fields @('Samples', 'Events', 'Intervals', 'Summary') -Findings $findings
    }

    $extract = [PSCustomObject]@{
        Verdict   = $verdict
        Direction = $null
        Mode      = $mode
        NicCount  = $null
        ResultRows = $(if ($null -ne $summary) { [string](Get-ArtifactJsonField -Object $summary -Name 'SampleCount') } else { $null })
        Basis     = "Verdict=$verdict; Checks=$($checks.Count); Samples=$(if ($null -ne $summary) { Get-ArtifactJsonField -Object $summary -Name 'SampleCount' } else { '<missing>' }); DurationSec=$durationSec"
    }
    return [PSCustomObject]@{ Kind = 'longrun-summary'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# longrun_events_<stamp>.csv / longrun_intervals_<stamp>.csv（observe-longrun.ps1）
# ---------------------------------------------------------------------------

function Test-LongRunEventsCsvArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $columns = @(Get-ArtifactCsvColumns -Text $Text)
    if ($columns.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message 'longrun-events: file is empty (header-only file is expected — see observe-longrun.ps1)'))
        return [PSCustomObject]@{ Kind = 'longrun-events'; Findings = @($findings); Extract = $null }
    }

    $required = @('Index', 'TimestampUtc', 'Type', 'Severity', 'Detail', 'From', 'To', 'Nic', 'DurationSec', 'Count', 'Explained')
    Add-MissingCsvColumnFindings -Actual $columns -Required $required -Context 'longrun-events' -Findings $findings

    $parsed = ConvertFrom-ArtifactCsvText -Text $Text
    if ($null -ne $parsed.Error) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message "longrun-events: CSV parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'longrun-events'; Findings = @($findings); Extract = $null }
    }

    $rows = @($parsed.Rows)
    $indexes = @($rows | ForEach-Object { [string]$_.Index } | Where-Object { $_ })
    $dupes = @($indexes | Group-Object | Where-Object { $_.Count -gt 1 })
    if ($dupes.Count -gt 0) {
        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'DUPLICATE_INDEX' `
                -Message "longrun-events: duplicated Index value(s): $(($dupes | ForEach-Object { $_.Name }) -join ', ')"))
    }

    $types = @($rows | ForEach-Object { [string]$_.Type } | Where-Object { $_ } | Sort-Object -Unique)
    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $null
        Mode      = $null
        NicCount  = @($rows | ForEach-Object { [string]$_.Nic } | Where-Object { $_ } | Sort-Object -Unique).Count
        ResultRows = $rows.Count
        Basis     = "events=$($rows.Count); types=$($types -join ',')"
    }
    return [PSCustomObject]@{ Kind = 'longrun-events'; Findings = @($findings); Extract = $extract }
}

function Test-LongRunIntervalsCsvArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $columns = @(Get-ArtifactCsvColumns -Text $Text)
    if ($columns.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message 'longrun-intervals: file is empty'))
        return [PSCustomObject]@{ Kind = 'longrun-intervals'; Findings = @($findings); Extract = $null }
    }

    $required = @('FromUtc', 'ToUtc', 'Seconds', 'BytesDelta', 'Gbps', 'Valid', 'Note')
    Add-MissingCsvColumnFindings -Actual $columns -Required $required -Context 'longrun-intervals' -Findings $findings

    $parsed = ConvertFrom-ArtifactCsvText -Text $Text
    if ($null -ne $parsed.Error) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_CSV' `
                -Message "longrun-intervals: CSV parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'longrun-intervals'; Findings = @($findings); Extract = $null }
    }

    $rows = @($parsed.Rows)
    $rowIndex = 0
    foreach ($row in $rows) {
        $rowIndex++
        $valid = [string]$row.Valid
        if ($valid -and @('True', 'False') -notcontains $valid) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                    -Message "longrun-intervals row $rowIndex : Valid '$valid' is not one of True/False"))
        }
    }

    $validCount = @($rows | Where-Object { [string]$_.Valid -eq 'True' }).Count
    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $null
        Mode      = $null
        NicCount  = $null
        ResultRows = $rows.Count
        Basis     = "intervals=$($rows.Count) (valid=$validCount)"
    }
    return [PSCustomObject]@{ Kind = 'longrun-intervals'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# longrun_samples_<stamp>.jsonl（observe-longrun.ps1 — サンプル原件）
# ---------------------------------------------------------------------------

function Test-LongRunSamplesJsonlArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    if ([string]::IsNullOrWhiteSpace($Text)) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSONL' `
                -Message 'longrun-samples: file is empty'))
        return [PSCustomObject]@{ Kind = 'longrun-samples'; Findings = @($findings); Extract = $null }
    }

    $lines = @($Text -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($lines.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSONL' `
                -Message 'longrun-samples: file has no non-empty lines'))
        return [PSCustomObject]@{ Kind = 'longrun-samples'; Findings = @($findings); Extract = $null }
    }

    $lineNo = 0
    $okCount = 0
    $failCount = 0
    $missingIpcError = 0
    foreach ($line in $lines) {
        $lineNo++
        $parsed = ConvertFrom-ArtifactJsonText -Text $line
        if ($null -eq $parsed.Json) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSONL' `
                    -Message "longrun-samples line $lineNo : JSON parse failed: $($parsed.Error)"))
            continue
        }
        $obj = $parsed.Json
        $missing = @()
        foreach ($f in @('seq', 'timestampUtc', 'ipcOk')) {
            if (-not (Test-ArtifactJsonHasField -Object $obj -Name $f)) { $missing += $f }
        }
        if ($missing.Count -gt 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                    -Message "longrun-samples line $lineNo : missing field(s) $($missing -join ', ')"))
            continue
        }
        if ([bool](Get-ArtifactJsonField -Object $obj -Name 'ipcOk')) { $okCount++ }
        else {
            $failCount++
            $ipcError = Get-ArtifactJsonField -Object $obj -Name 'ipcError'
            if ([string]::IsNullOrWhiteSpace([string]$ipcError)) { $missingIpcError++ }
        }
    }
    if ($missingIpcError -gt 0) {
        $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'MISSING_IPC_ERROR' `
                -Message "longrun-samples: $missingIpcError failed sample(s) without ipcError reason recorded"))
    }

    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $null
        Mode      = $null
        NicCount  = $null
        ResultRows = $lines.Count
        Basis     = "samples=$($lines.Count) (ipcOk=$okCount / ipcFail=$failCount)"
    }
    return [PSCustomObject]@{ Kind = 'longrun-samples'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# verify-browser-proxy.json（verify-browser-proxy.ps1 — ブラウザプロキシ §5.2）
# ---------------------------------------------------------------------------

function Test-BrowserProxyArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "verify-browser-proxy: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'verify-browser-proxy'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'verify-browser-proxy' `
        -Fields @('Url', 'Connections', 'Repeat', 'Results', 'Summary', 'SettingsUnchanged') -Findings $findings

    # Windows 設定が変更されていた場合は runbook §1.1 の安全境界違反 → ERROR
    $unchanged = Get-ArtifactJsonField -Object $json -Name 'SettingsUnchanged'
    if ($null -ne $unchanged -and -not [bool]$unchanged) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'SETTINGS_CHANGED' `
                -Message 'verify-browser-proxy: SettingsUnchanged=false — Windows proxy/route/DNS settings changed during the run (runbook §1.1 safety boundary violated)'))
    }

    $results = Get-ArtifactJsonArray -Object $json -Name 'Results'
    if ($results.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'NO_RESULTS' `
                -Message 'verify-browser-proxy: Results is empty — no measurement recorded'))
    }

    $validModes = @('direct', 'proxy', 'proxy-1nic')
    $resultModes = @{}
    $rowIndex = 0
    foreach ($row in $results) {
        $rowIndex++
        $m = [string](Get-ArtifactJsonField -Object $row -Name 'Mode')
        if ($m -and $validModes -notcontains $m) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                    -Message "verify-browser-proxy Results[$rowIndex]: Mode '$m' is not one of $($validModes -join '/')"))
        }
        if ($m) { $resultModes[$m] = $true }
        Add-MissingFieldFindings -Object $row -Context "verify-browser-proxy Results[$rowIndex]" `
            -Fields @('Connections', 'Seconds', 'AppBytes', 'Mbps', 'PerNic') -Findings $findings
    }

    $summaryRows = Get-ArtifactJsonArray -Object $json -Name 'Summary'
    foreach ($s in $summaryRows) {
        $m = [string](Get-ArtifactJsonField -Object $s -Name 'Mode')
        if ($m -and $resultModes.Count -gt 0 -and -not $resultModes.ContainsKey($m)) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'SUMMARY_MODE_MISMATCH' `
                    -Message "verify-browser-proxy: Summary lists mode '$m' with no matching Results row"))
        }
    }
    foreach ($m in $resultModes.Keys) {
        $inSummary = @($summaryRows | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq $m }).Count -gt 0
        if (-not $inSummary) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'SUMMARY_MODE_MISMATCH' `
                    -Message "verify-browser-proxy: Results contain mode '$m' missing from Summary"))
        }
    }

    # VELO-148: 有効反復数の照合。Valid / FailedRuns のどちらも無い成果物は
    # VELO-147 以前の旧形式なので照合しない（有効性の記録自体が無い）。
    $runCounts = ''
    $hasValidity = @($results | Where-Object { Test-ArtifactJsonHasField -Object $_ -Name 'Valid' }).Count -gt 0 -or
        @($summaryRows | Where-Object { Test-ArtifactJsonHasField -Object $_ -Name 'FailedRuns' }).Count -gt 0
    if ($hasValidity) {
        $tally = @{}
        foreach ($s in $summaryRows) {
            $m = [string](Get-ArtifactJsonField -Object $s -Name 'Mode')
            if (-not $m) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                        -Message "verify-browser-proxy Summary: required field 'Mode' missing"))
                continue
            }
            if (-not $tally.ContainsKey($m)) { $tally[$m] = @{ Valid = 0; Failed = @(); Unknown = 0; Summary = @() } }
            $tally[$m].Summary += $s
        }
        $rowIndex = 0
        foreach ($row in $results) {
            $rowIndex++
            $m = [string](Get-ArtifactJsonField -Object $row -Name 'Mode')
            if (-not $m) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MISSING_FIELD' `
                        -Message "verify-browser-proxy Results[$rowIndex]: required field 'Mode' missing"))
                continue
            }
            if (-not $tally.ContainsKey($m)) { $tally[$m] = @{ Valid = 0; Failed = @(); Unknown = 0; Summary = @() } }
            # Get-ArtifactJsonField は 1 要素の配列をスカラーに展開し [true] を true と
            # 区別できないため、型を検査するフィールドはプロパティから直接読む。
            $valid = $row.PSObject.Properties['Valid'].Value
            if ($valid -isnot [bool]) {
                # [bool]"false" は true になるため、真偽値以外は有効とも失敗とも数えない。
                $tally[$m].Unknown++
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_VALID_FLAG' `
                        -Message "verify-browser-proxy Results[$rowIndex]: Valid is missing or not true/false (mode '$m')"))
            }
            elseif ($valid) { $tally[$m].Valid++ }
            else {
                $repeat = Get-ArtifactJsonField -Object $row -Name 'Repeat'
                $tally[$m].Failed += $(if ($null -ne $repeat) { "Results[$rowIndex] (repeat $repeat)" } else { "Results[$rowIndex]" })
            }
        }

        $countBits = @()
        foreach ($m in @($tally.Keys | Sort-Object)) {
            $t = $tally[$m]
            $failedCount = $t.Failed.Count
            $countBits += "$m valid=$($t.Valid)/failed=$failedCount"

            if ($t.Valid -eq 0) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'NO_VALID_RUNS' `
                        -Message "verify-browser-proxy: mode '$m' has no valid repeat (failed=$failedCount) — not comparable, not evidence of a successful measurement"))
            }
            elseif ($failedCount -gt 0) {
                $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'FAILED_RUNS' `
                        -Message "verify-browser-proxy: mode '$m' has $failedCount failed repeat(s): $($t.Failed -join ', '); the $($t.Valid) valid repeat(s) remain usable"))
            }

            # Valid を読めない行があるモードは件数が確定しない（上で ERROR 済み）。
            if ($t.Unknown -gt 0) { continue }
            if ($t.Summary.Count -ne 1) {
                $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RUN_COUNT_MISMATCH' `
                        -Message "verify-browser-proxy: mode '$m' has $($t.Summary.Count) Summary rows (expected 1) — run counts cannot be confirmed"))
                continue
            }
            foreach ($check in @(@('Runs', $t.Valid), @('FailedRuns', $failedCount))) {
                $recorded = $t.Summary[0].PSObject.Properties[$check[0]].Value
                if (-not (($recorded -is [int] -or $recorded -is [long]) -and $recorded -eq $check[1])) {
                    $shown = if ($null -eq $recorded) { 'missing/null' } else { ConvertTo-Json -InputObject $recorded -Compress }
                    $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'RUN_COUNT_MISMATCH' `
                            -Message "verify-browser-proxy: mode '$m' Summary.$($check[0])=$shown but Results contain $($check[1])"))
                }
            }
        }
        $runCounts = "; runs: $($countBits -join ', ')"
    }

    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = 'Download'
        Mode      = ($resultModes.Keys | Sort-Object) -join ','
        NicCount  = $null
        ResultRows = $results.Count
        Basis     = "SettingsUnchanged=$unchanged; modes=$($resultModes.Keys -join ','); results=$($results.Count)$runCounts"
    }
    return [PSCustomObject]@{ Kind = 'verify-browser-proxy'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# nic-inventory_<stamp>.json（nic-inventory.ps1）
# ---------------------------------------------------------------------------

# Read properties directly so empty and singleton arrays retain their JSON type.
function Test-PhysicalNicAcceptanceArtifact {
    param([AllowNull()][string]$Text)
    $kind = 'physical-nic-acceptance'
    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    $doc = $parsed.Json
    $extract = $null
    function Add-PhysicalError($path, $message) {
        $findings.Add((New-ArtifactFinding -Level ERROR -Code INVALID_ACCEPTANCE -Message "$path $message"))
    }
    function Test-PhysicalNumber($value) {
        return ($value -is [int] -or $value -is [long] -or $value -is [double] -or $value -is [decimal])
    }
    if ($parsed.Error -or $doc -isnot [pscustomobject] -or $Text.TrimStart()[0] -ne '{') {
        Add-PhysicalError 'acceptance' 'expected a JSON object'
    }
    else {
        foreach ($field in 'Parameters','Cli','StatisticsSource','CrossCheck','Statistics','SendVerification','Restore') {
            if ($doc.$field -isnot [pscustomobject]) { Add-PhysicalError $field 'expected object' }
        }
        foreach ($field in 'Candidates','Checks','Runs','VerdictNotes','Caveats') {
            if ($doc.$field -isnot [array]) { Add-PhysicalError $field 'expected array' }
        }
        if (-not $doc.GeneratedAt -or ($doc.GeneratedAt -isnot [string] -and $doc.GeneratedAt -isnot [datetime])) {
            Add-PhysicalError 'GeneratedAt' 'expected timestamp'
        }
        if ($doc.Verdict -isnot [string] -or $doc.Verdict -cnotin 'PASS','PARTIAL','FAIL') {
            Add-PhysicalError 'Verdict' 'invalid value'
        }
        foreach ($note in $doc.VerdictNotes) {
            if ($note -isnot [string] -or !$note.Trim()) { Add-PhysicalError 'VerdictNotes' 'expected nonempty strings' }
        }
        if (($doc.Verdict -eq 'PASS') -ne ($doc.VerdictNotes.Count -eq 0)) {
            Add-PhysicalError 'VerdictNotes' 'inconsistent with Verdict'
        }
        $restore = $doc.Restore
        foreach ($field in 'Pass','TcpReconnectOk','DnsProbed') {
            if ($restore.$field -isnot [bool]) { Add-PhysicalError "Restore.$field" 'expected boolean' }
        }
        if (!(Test-ArtifactJsonHasField $restore DnsOk) -or
            ($restore.DnsProbed -and $restore.DnsOk -isnot [bool]) -or
            (!$restore.DnsProbed -and $null -ne $restore.DnsOk) -or
            ($restore.Pass -ne ($restore.TcpReconnectOk -and (!$restore.DnsProbed -or $restore.DnsOk)))) {
            Add-PhysicalError 'Restore' 'inconsistent TCP/DNS result'
        }
        $ts = $doc.Parameters.CheckTailscale
        if ($ts -isnot [bool] -or !(Test-ArtifactJsonHasField $doc Tailscale) -or
            ($ts -and ($doc.Tailscale.Pass -isnot [bool] -or $doc.Tailscale.Enabled -isnot [bool] -or !$doc.Tailscale.Enabled)) -or
            (!$ts -and $null -ne $doc.Tailscale)) { Add-PhysicalError 'Tailscale' 'inconsistent with CheckTailscale' }

        foreach ($nic in $doc.Candidates) {
            if ($nic.Name -isnot [string] -or !$nic.Name -or $nic.FilterAmbiguous -isnot [bool]) {
                Add-PhysicalError 'Candidates' 'invalid name or ambiguity flag'
            }
        }
        foreach ($row in $doc.Runs) {
            foreach ($field in 'ElapsedSeconds','AppMB','TotalGbps') {
                $value = $row.$field
                if (!(Test-PhysicalNumber $value) -or [double]::IsNaN($value) -or
                    [double]::IsInfinity($value) -or $value -lt 0) {
                    Add-PhysicalError "Runs.$field" 'expected a finite nonnegative number'
                }
            }
            foreach ($field in 'Connections','Established') {
                $value = $row.$field
                if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0) {
                    Add-PhysicalError "Runs.$field" 'expected a nonnegative integer'
                }
            }
            if ($row.Mode -isnot [string] -or $row.Mode -cnotin 'Single','Aggregate' -or
                ($row.Run -isnot [int] -and $row.Run -isnot [long]) -or $row.Run -lt 0 -or
                $row.SendCheck -isnot [string] -or $row.SendCheck -cnotin '','PASS','FAIL','NOT_OBSERVABLE' -or
                $row.Verified -isnot [bool] -or $row.RealFailure -isnot [bool]) {
                Add-PhysicalError 'Runs' 'invalid run or status fields'
                continue
            }
            if (($row.Failed -isnot [int] -and $row.Failed -isnot [long]) -or $row.Failed -lt 0 -or
                ($row.Failed -gt 0 -and !$row.RealFailure)) {
                Add-PhysicalError 'Runs.Failed' 'expected nonnegative failure count consistent with RealFailure'
            }
            if (($row.Run -eq 0 -and ($row.Mode -ne 'Single' -or $row.SendCheck -or $row.RealFailure)) -or
                ($row.Run -gt 0 -and !$row.RealFailure -and $row.SendCheck -in '','FAIL') -or
                ($row.Verified -ne (!$row.RealFailure -and $row.SendCheck -eq 'PASS'))) {
                Add-PhysicalError 'Runs' 'contradictory verification flags'
            }
        }
        foreach ($mode in 'Single','Aggregate') {
            $map = $doc.SendVerification.$mode
            if ($map -isnot [pscustomobject]) {
                Add-PhysicalError "SendVerification.$mode" 'expected a NIC map'
                continue
            }
            # Only successfully parsed CLI output produces per-NIC rows. An
            # aggregate records one row per candidate, with the worst status
            # retained on the run. Duplicate display names share a map entry.
            $observed = @($doc.Runs | Where-Object { $_.Mode -eq $mode -and $_.Run -gt 0 -and $_.SendCheck })
            $failRuns = @($observed | Where-Object SendCheck -eq 'FAIL').Count
            $unknownRuns = @($observed | Where-Object SendCheck -eq 'NOT_OBSERVABLE').Count
            $totalFail = [decimal]0
            $totalUnknown = [decimal]0
            foreach ($group in @($doc.Candidates | Group-Object Name)) {
                $rows = if ($mode -eq 'Single') { $observed | Where-Object Scope -eq $group.Name } else { $observed }
                $rows = @($rows | Where-Object { $null -ne $_ })
                $expectedRuns = $rows.Count
                if ($mode -eq 'Aggregate') { $expectedRuns *= $group.Count }
                if ([string]::IsNullOrEmpty($group.Name)) { continue } # invalid candidate already reported
                $property = $map.PSObject.Properties[$group.Name]
                if ($expectedRuns -eq 0) {
                    if ($property) { Add-PhysicalError "SendVerification.$mode" "unexpected entry for $($group.Name)" }
                    continue
                }
                $v = $property.Value
                if ($null -eq $v -or $v.Runs -ne $expectedRuns) {
                    Add-PhysicalError "SendVerification.$mode" "missing or incorrect run count for $($group.Name)"
                    continue
                }
                if ($mode -eq 'Single') {
                    if ($v.Pass -ne @($rows | Where-Object SendCheck -eq 'PASS').Count -or
                        $v.Fail -ne @($rows | Where-Object SendCheck -eq 'FAIL').Count -or
                        $v.NotObservable -ne @($rows | Where-Object SendCheck -eq 'NOT_OBSERVABLE').Count) {
                        Add-PhysicalError 'SendVerification.Single' "status counts differ from $($group.Name) runs"
                    }
                } elseif (($v.Fail -is [int] -or $v.Fail -is [long]) -and
                    ($v.NotObservable -is [int] -or $v.NotObservable -is [long])) {
                    $totalFail += $v.Fail
                    $totalUnknown += $v.NotObservable
                    if ($v.Fail -gt $group.Count * $failRuns -or
                        $v.Fail + $v.NotObservable -gt $group.Count * ($failRuns + $unknownRuns)) {
                        Add-PhysicalError 'SendVerification.Aggregate' "statuses exceed non-PASS runs for $($group.Name)"
                    }
                }
            }
            if ($mode -eq 'Aggregate' -and ($totalFail -lt $failRuns -or $totalUnknown -lt $unknownRuns)) {
                Add-PhysicalError 'SendVerification.Aggregate' 'missing per-NIC evidence for recorded run status'
            }
            foreach ($entry in $map.PSObject.Properties) {
                if ($entry.Name -notin @($doc.Candidates | ForEach-Object { $_.Name })) {
                    Add-PhysicalError "SendVerification.$mode" "unknown NIC $($entry.Name)"
                }
                $counts = $entry.Value
                $total = [decimal]0
                foreach ($field in 'Pass','Fail','NotObservable','Runs') {
                    $n = $counts.$field
                    if (($n -isnot [int] -and $n -isnot [long]) -or $n -lt 0) {
                        Add-PhysicalError "SendVerification.$mode.$($entry.Name).$field" 'expected nonnegative integer'
                    } elseif ($field -ne 'Runs') { $total += $n }
                }
                if (($counts.Runs -is [int] -or $counts.Runs -is [long]) -and $total -ne $counts.Runs) { Add-PhysicalError "SendVerification.$mode" 'status counts differ from Runs' }
            }
        }
        if ($doc.Statistics.SinglePerNic -isnot [pscustomobject] -or
            !(Test-ArtifactJsonHasField $doc.Statistics Aggregate) -or
            ($null -ne $doc.Statistics.Aggregate -and $doc.Statistics.Aggregate -isnot [pscustomobject]) -or
            !(Test-ArtifactJsonHasField $doc.Statistics.Comparison AggregationRatioVsBest)) {
            Add-PhysicalError 'Statistics' 'missing or invalid summary'
        }
        $count = $doc.Parameters.Runs
        if (($count -isnot [int] -and $count -isnot [long]) -or $count -lt 1) {
            Add-PhysicalError 'Parameters.Runs' 'expected positive integer'
        }
        $singles = @($doc.Runs | Where-Object { $_.Mode -eq 'Single' -and $_.Run -gt 0 })
        $aggregate = @($doc.Runs | Where-Object Mode -eq 'Aggregate')
        $blocked = @($doc.Candidates | Where-Object FilterAmbiguous)
        $multi = $doc.Candidates.Count -ge 2
        if ($count -is [int] -or $count -is [long]) {
            if ($aggregate.Count -ne $(if ($multi) { $count } else { 0 }) -or
                $singles.Count -ne (($doc.Candidates.Count - $blocked.Count) * $count) -or
                $doc.Runs.Count -ne ($aggregate.Count + $singles.Count + $blocked.Count)) {
                Add-PhysicalError 'Runs' 'row counts differ from candidates and repetitions'
            }
        }
        # Match rows to each named candidate. Duplicate exact names can produce
        # multiple blocked rows, so compare those as a group.
        foreach ($group in @($doc.Candidates | Group-Object Name)) {
            $named = @($singles | Where-Object Scope -eq $group.Name)
            $zeros = @($doc.Runs | Where-Object { $_.Mode -eq 'Single' -and $_.Scope -eq $group.Name -and $_.Run -eq 0 })
            $ambiguous = @($group.Group | Where-Object FilterAmbiguous).Count
            if ($zeros.Count -ne $ambiguous -or
                (($count -is [int] -or $count -is [long]) -and $named.Count -ne ($group.Count - $ambiguous) * $count)) {
                Add-PhysicalError 'Runs.Scope' "incomplete baseline for $($group.Name)"
            }
        }
        foreach ($group in @($doc.Runs | Where-Object { $_.Run -gt 0 } | Group-Object Mode,Scope,Run)) {
            if ($group.Count -ne 1) { Add-PhysicalError 'Runs.Run' 'duplicate repetition' }
        }
        foreach ($row in $doc.Runs) {
            if ($row.Scope -isnot [string] -or !$row.Scope -or
                ($row.Mode -eq 'Single' -and $row.Scope -notin @($doc.Candidates | ForEach-Object { $_.Name })) -or
                ($row.Mode -eq 'Aggregate' -and $row.Scope -ne 'ALL') -or
                (($count -is [int] -or $count -is [long]) -and (Test-PhysicalNumber $row.Run) -and $row.Run -gt $count)) {
                Add-PhysicalError 'Runs' 'invalid scope or repetition'
            }
        }
        $singleOk = $singles.Count -gt 0 -and !@($singles | Where-Object RealFailure).Count
        $aggOk = $aggregate.Count -gt 0 -and !@($aggregate | Where-Object RealFailure).Count
        $expectedChecks = @($multi, $singleOk)
        if ($multi) { $expectedChecks += $aggOk }
        $comparison = $doc.Statistics.Comparison
        foreach ($field in 'BestSingleMeanGbps','AggregateMeanGbps') {
            $value = $comparison.$field
            if (!(Test-ArtifactJsonHasField $comparison $field) -or
                ($null -ne $value -and (!(Test-PhysicalNumber $value) -or [double]::IsNaN($value) -or
                    [double]::IsInfinity($value) -or $value -lt 0))) {
                Add-PhysicalError "Statistics.Comparison.$field" 'expected a nonnegative finite mean or null'
            }
        }
        # The producer selects a fastest NIC only when there is also an
        # aggregate summary. Any NIC tied for the maximum can be selected.
        $singleStats = $doc.Statistics.SinglePerNic
        $aggStats = $doc.Statistics.Aggregate
        $fastest = $null
        foreach ($entry in $singleStats.PSObject.Properties) {
            $mean = $entry.Value.Mean
            if (!(Test-PhysicalNumber $mean) -or [double]::IsNaN($mean) -or
                [double]::IsInfinity($mean) -or $mean -lt 0) {
                Add-PhysicalError "Statistics.SinglePerNic.$($entry.Name).Mean" 'expected a finite nonnegative mean'
            } elseif ($null -eq $fastest -or $mean -gt $fastest) {
                $fastest = $mean
            }
        }
        $expectedBest = $null
        if ($null -ne $aggStats) {
            if (!(Test-PhysicalNumber $aggStats.Mean) -or [double]::IsNaN($aggStats.Mean) -or
                [double]::IsInfinity($aggStats.Mean) -or $aggStats.Mean -lt 0) {
                Add-PhysicalError 'Statistics.Aggregate.Mean' 'expected a finite nonnegative mean'
            }
            if ($null -ne $fastest) {
                $expectedBest = [math]::Round([double]$fastest, 3)
                if ($comparison.BestNic -isnot [string] -or !$comparison.BestNic -or
                    $singleStats.PSObject.Properties[$comparison.BestNic].Value.Mean -ne $fastest) {
                    Add-PhysicalError 'Statistics.Comparison.BestNic' 'expected a NIC with the highest single mean'
                }
            }
        }
        if (!(Test-ArtifactJsonHasField $comparison BestNic) -or
            ($null -eq $expectedBest -and $null -ne $comparison.BestNic)) {
            Add-PhysicalError 'Statistics.Comparison.BestNic' 'expected null without a comparison'
        }
        if ($expectedBest -ne $comparison.BestSingleMeanGbps) {
            Add-PhysicalError 'Statistics.Comparison.BestSingleMeanGbps' 'does not match single NIC statistics'
        }
        if ($aggStats.Mean -ne $comparison.AggregateMeanGbps) {
            Add-PhysicalError 'Statistics.Comparison.AggregateMeanGbps' 'does not match aggregate statistics'
        }
        $ratio = $comparison.AggregationRatioVsBest
        $bestMean = $comparison.BestSingleMeanGbps
        $aggMean = $comparison.AggregateMeanGbps
        if ((Test-PhysicalNumber $bestMean) -and $bestMean -gt 0 -and (Test-PhysicalNumber $aggMean)) {
            $expectedRatio = [math]::Round([double]$aggMean / [double]$bestMean, 3)
            if (!(Test-PhysicalNumber $ratio) -or $ratio -ne $expectedRatio) {
                Add-PhysicalError 'Statistics.Comparison.AggregationRatioVsBest' "expected $expectedRatio from recorded means"
            }
        } elseif ($null -ne $ratio) {
            Add-PhysicalError 'Statistics.Comparison.AggregationRatioVsBest' 'expected null without both means and a positive baseline'
        }
        $cov = $doc.Statistics.Aggregate.CoV
        $quantOk = $true
        foreach ($metric in 'ratio','cov') {
            if ($metric -eq 'ratio') {
                $value = $ratio
                $limit = $doc.Parameters.MinAggregationRatio
            } else {
                $value = $cov
                $limit = $doc.Parameters.MaxCoV
            }
            if (!(Test-PhysicalNumber $limit) -or ($null -ne $value -and !(Test-PhysicalNumber $value))) {
                Add-PhysicalError $metric 'invalid numeric value or limit'
            } elseif ($null -ne $value) {
                $ok = if ($metric -eq 'ratio') { $value -ge $limit } else { $value -le $limit }
                if ($multi) { $expectedChecks += $ok }
                if (!$ok) { $quantOk = $false }
            }
        }
        if ($ts) { $expectedChecks += $doc.Tailscale.Pass }
        $expectedChecks += $restore.Pass
        if ($doc.Checks.Count -ne $expectedChecks.Count) { Add-PhysicalError 'Checks' 'unexpected check count' }
        $i = 0
        foreach ($check in $doc.Checks) {
            if ($check.Item -isnot [string] -or !$check.Item -or $check.Detail -isnot [string] -or
                $check.Pass -isnot [bool] -or $check.Pass -ne $expectedChecks[$i]) {
                Add-PhysicalError "Checks[$i]" 'invalid or inconsistent check'
            }
            $i++
        }
        $expected = if (!$restore.Pass -or ($ts -and !$doc.Tailscale.Pass)) { 'FAIL' }
            elseif (!$singles.Count) { 'PARTIAL' }
            elseif (!$singleOk -or ($multi -and !$aggOk) -or !$quantOk) { 'FAIL' }
            elseif (!$multi -or $blocked.Count -or @($doc.Runs | Where-Object SendCheck -eq 'NOT_OBSERVABLE').Count) { 'PARTIAL' }
            else { 'PASS' }
        if ($doc.Verdict -ne $expected) { Add-PhysicalError 'Verdict' "expected $expected from recorded evidence" }
        $extract = [pscustomobject]@{ NicCount = $doc.Candidates.Count; ResultRows = $doc.Runs.Count; Basis = "Verdict=$($doc.Verdict)" }
    }
    return [pscustomobject]@{ Kind = $kind; Findings = $findings.ToArray(); Extract = $extract }
}

function Test-NicInventoryArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "nic-inventory: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'nic-inventory'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'nic-inventory' `
        -Fields @('GeneratedAt', 'Summary', 'Adapters') -Findings $findings

    $summary = Get-ArtifactJsonField -Object $json -Name 'Summary'
    $adapters = Get-ArtifactJsonArray -Object $json -Name 'Adapters'
    $candidateRows = @($adapters | Where-Object {
            $c = Get-ArtifactJsonField -Object $_ -Name 'Candidate'
            [bool]$c
        })

    if ($null -ne $summary) {
        $declared = Get-ArtifactJsonField -Object $summary -Name 'CandidateCount'
        if ($null -ne $declared -and [int]$declared -ne $candidateRows.Count) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'COUNT_MISMATCH' `
                    -Message "nic-inventory: Summary.CandidateCount=$declared but $($candidateRows.Count) adapter row(s) have Candidate=true"))
        }
    }

    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $null
        Mode      = $null
        NicCount  = $candidateRows.Count
        ResultRows = $adapters.Count
        Basis     = "adapters=$($adapters.Count); candidates=$candidateRows.Count"
    }
    return [PSCustomObject]@{ Kind = 'nic-inventory'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# nic-statistics-diagnosis_<stamp>.json（diagnose-nic-statistics.ps1）
# ---------------------------------------------------------------------------

function Test-NicStatisticsDiagnosisArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "nic-statistics-diagnosis: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'nic-statistics-diagnosis'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'nic-statistics-diagnosis' `
        -Fields @('GeneratedAt', 'StatisticsPlan', 'PerfCounterClass', 'Adapters') -Findings $findings

    $adapters = Get-ArtifactJsonArray -Object $json -Name 'Adapters'
    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $null
        Mode      = $null
        NicCount  = $adapters.Count
        ResultRows = $adapters.Count
        Basis     = "adapters=$($adapters.Count)"
    }
    return [PSCustomObject]@{ Kind = 'nic-statistics-diagnosis'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# multilan benchmark --json ダンプ（M1 download CLI 経路の run 成果物）
# ---------------------------------------------------------------------------

function Test-MultilanBenchmarkArtifact {
    param(
        [AllowNull()][AllowEmptyString()][string]$Text,
        [AllowEmptyString()][string]$FileName = ''
    )

    $findings = [System.Collections.Generic.List[object]]::new()
    $parsed = ConvertFrom-ArtifactJsonText -Text $Text
    if ($null -eq $parsed.Json) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'UNPARSEABLE_JSON' `
                -Message "multilan-benchmark: JSON parse failed: $($parsed.Error)"))
        return [PSCustomObject]@{ Kind = 'multilan-benchmark'; Findings = @($findings); Extract = $null }
    }
    $json = $parsed.Json

    Add-MissingFieldFindings -Object $json -Context 'multilan-benchmark' `
        -Fields @('StartedAtUtc', 'DurationSeconds', 'Host', 'Port', 'Strategy', 'Direction', 'PerNic') -Findings $findings

    $direction = [string](Get-ArtifactJsonField -Object $json -Name 'Direction')
    if ($direction -and @('Upload', 'Download') -notcontains $direction) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INVALID_ENUM' `
                -Message "multilan-benchmark: Direction '$direction' is not one of Upload/Download"))
    }

    $perNic = Get-ArtifactJsonArray -Object $json -Name 'PerNic'
    if ($perNic.Count -eq 0) {
        $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'NO_PER_NIC_DATA' `
                -Message 'multilan-benchmark: PerNic is empty — run produced no per-NIC data (cannot support a PASS)'))
    }

    $rowIndex = 0
    foreach ($row in $perNic) {
        $rowIndex++
        Add-MissingFieldFindings -Object $row -Context "multilan-benchmark PerNic[$rowIndex]" `
            -Fields @('NicName', 'InterfaceIndex', 'BytesSent', 'BytesReceived', 'Direction') -Findings $findings
        $rowDirection = [string](Get-ArtifactJsonField -Object $row -Name 'Direction')
        if ($rowDirection -and $direction -and $rowDirection -ne $direction) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'DIRECTION_CONFLICT' `
                    -Message "multilan-benchmark PerNic[$rowIndex]: Direction '$rowDirection' conflicts with top-level '$direction'"))
        }
        $errors = Get-ArtifactJsonArray -Object $row -Name 'Errors'
        if ($errors.Count -gt 0) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'PER_NIC_ERRORS' `
                    -Message "multilan-benchmark PerNic[$rowIndex] ($([string](Get-ArtifactJsonField -Object $row -Name 'NicName'))): $($errors.Count) error(s) recorded — run partially failed"))
        }
    }

    # 測定方向とデータ有無（download で受信ゼロは「合算 PASS の証跡にならない」）
    $totals = Get-ArtifactJsonField -Object $json -Name 'Totals'
    if ($null -ne $totals -and $direction) {
        if ($direction -eq 'Download') {
            $recv = [int64](Get-ArtifactJsonField -Object $totals -Name 'TotalBytesReceived')
            if ($recv -eq 0) {
                $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'NO_TRANSFER_DATA' `
                        -Message 'multilan-benchmark: Direction=Download but TotalBytesReceived=0 — no data transferred (cannot support a PASS)'))
            }
        }
        elseif ($direction -eq 'Upload') {
            $sent = [int64](Get-ArtifactJsonField -Object $totals -Name 'TotalBytesSent')
            if ($sent -eq 0) {
                $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'NO_TRANSFER_DATA' `
                        -Message 'multilan-benchmark: Direction=Upload but TotalBytesSent=0 — no data transferred (cannot support a PASS)'))
            }
        }
    }

    # ファイル名の命名ヒント（runbook §3.2: down_single_<NIC>_run<N>.json / down_agg_run<N>.json）
    # — 単独測定と合算測定の混同の診断（完了条件: 測定方向・NIC・判定根拠の区別）。
    $normalizedName = [string]$FileName -replace '\\', '/'
    $name = [System.IO.Path]::GetFileName($normalizedName)
    if ($name -and $perNic.Count -gt 0) {
        if ($name -like '*single*' -and $perNic.Count -gt 1) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MODE_CONFLICT' `
                    -Message "multilan-benchmark: filename '$name' suggests a single-NIC run but PerNic has $($perNic.Count) NIC(s) — single/aggregate measurement confusion"))
        }
        if ($name -like '*agg*' -and $perNic.Count -lt 2) {
            $findings.Add((New-ArtifactFinding -Level 'WARN' -Code 'MODE_CONFLICT' `
                    -Message "multilan-benchmark: filename '$name' suggests an aggregate run but PerNic has only $($perNic.Count) NIC(s)"))
        }
    }

    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = $direction
        Mode      = $(if ($name -like '*single*') { 'Single' } elseif ($name -like '*agg*') { 'Aggregate' } else { $null })
        NicCount  = $perNic.Count
        ResultRows = $perNic.Count
        Basis     = "Direction=$direction; PerNic=$($perNic.Count); Host=$(Get-ArtifactJsonField -Object $json -Name 'Host')"
    }
    return [PSCustomObject]@{ Kind = 'multilan-benchmark'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# ディスパッチ
# ---------------------------------------------------------------------------

function Test-PreflightArtifact {
    param([string]$Text)
    $report = (ConvertFrom-ArtifactJsonText -Text $Text).Json
    $findings = [System.Collections.Generic.List[object]]::new()
    Add-MissingFieldFindings $report @('Scope','Mode','Reverse','GeneratedAt','Checks','Counts','ExitCode','Verdict') 'preflight' $findings
    if ($report.Scope -isnot [string] -or $report.Scope -notin @('All','M1','M1-download','M1-iperf3','G2','B')) {
        $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE 'Invalid preflight Scope'))
    }
    if ($report.Mode -isnot [string] -or $report.Mode -notin @('Single','Aggregate','MultiConn','Both') -or $report.Reverse -isnot [bool]) {
        $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE 'Invalid preflight Mode or Reverse'))
    }
    # ConvertFrom-Json can materialize an ISO timestamp as DateTime on newer hosts.
    $timestamp = [datetime]::MinValue
    if ($report.GeneratedAt -isnot [datetime] -and
        ($report.GeneratedAt -isnot [string] -or -not [datetime]::TryParseExact($report.GeneratedAt, 's', [cultureinfo]::InvariantCulture, 'None', [ref]$timestamp))) {
        $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE 'Invalid preflight GeneratedAt'))
    }

    $totals = @{ PASS = 0; FAIL = 0; BLOCKED = 0 }
    if ($report.Checks -isnot [array] -or $report.Checks.Count -eq 0) {
        $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE 'Checks must be a non-empty array'))
    }
    else {
        for ($i = 0; $i -lt $report.Checks.Count; $i++) {
            $row = $report.Checks[$i]
            if ($row -isnot [pscustomobject]) {
                $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE "Checks[$i] must be an object"))
                continue
            }
            foreach ($key in @('Gate','Item','Detail','Remediation')) {
                if ($row.$key -isnot [string] -or
                    ($key -in @('Gate','Item') -and [string]::IsNullOrWhiteSpace($row.$key))) {
                    $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE "Invalid Checks[$i].$key"))
                }
            }
            if ($row.Result -is [string] -and $row.Result -cin @('PASS','FAIL','BLOCKED')) {
                $totals[$row.Result]++
            }
            else {
                $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE "Invalid Checks[$i].Result"))
            }
        }
    }
    if ($report.Counts -isnot [pscustomobject]) {
        $findings.Add((New-ArtifactFinding ERROR INVALID_VALUE 'Counts must be an object'))
    }
    foreach ($key in $totals.Keys) {
        $value = $report.Counts.$key
        if (($value -isnot [int] -and $value -isnot [long]) -or $value -ne $totals[$key]) {
            $findings.Add((New-ArtifactFinding ERROR COUNT_MISMATCH "Counts.$key must equal $($totals[$key])"))
        }
    }
    $exitCode = if ($totals.FAIL) { 1 } elseif ($totals.BLOCKED) { 2 } else { 0 }
    $expected = @('READY','NOT_READY','PARTIALLY_EVALUATED')[$exitCode]
    if (($report.ExitCode -isnot [int] -and $report.ExitCode -isnot [long]) -or $report.ExitCode -ne $exitCode -or
        $report.Verdict -isnot [string] -or $report.Verdict -cne $expected) {
        $findings.Add((New-ArtifactFinding ERROR INCONSISTENT_VERDICT "Checks require Verdict=$expected and ExitCode=$exitCode"))
    }
    return [pscustomobject]@{
        Kind = 'preflight'
        Findings = $findings.ToArray()
        Extract = [pscustomobject]@{ Verdict = $report.Verdict; Basis = "Preflight readiness: $($report.Verdict)" }
    }
}

function Test-ArtifactText {
    <#
    .SYNOPSIS
        ファイル名とテキスト内容から成果物種別を解決し、対応する検査を実行する。
    .DESCRIPTION
        純粋関数（ファイル読み込みは呼び出し側の役割）。unknown 種別は
        WARN のみ（ERROR にしない — 未知のファイルで検査を失敗させない）。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$FileName,
        [AllowNull()][AllowEmptyString()][string]$Text
    )

    $kind = Resolve-ArtifactKind -FileName $FileName -Text $Text
    switch ($kind) {
        'preflight' { return Test-PreflightArtifact -Text $Text }
        'velocix-verify' { return Test-VelocixVerifyArtifact -Text $Text -FileName $FileName }
        'velocix-verify-pernic' { return Test-VelocixPernicCsvArtifact -Text $Text -FileName $FileName }
        'longrun-summary' { return Test-LongRunSummaryArtifact -Text $Text -FileName $FileName }
        'longrun-events' { return Test-LongRunEventsCsvArtifact -Text $Text -FileName $FileName }
        'longrun-intervals' { return Test-LongRunIntervalsCsvArtifact -Text $Text -FileName $FileName }
        'longrun-samples' { return Test-LongRunSamplesJsonlArtifact -Text $Text -FileName $FileName }
        'verify-browser-proxy' { return Test-BrowserProxyArtifact -Text $Text -FileName $FileName }
        'physical-nic-acceptance' { return Test-PhysicalNicAcceptanceArtifact -Text $Text }
        'nic-inventory' { return Test-NicInventoryArtifact -Text $Text -FileName $FileName }
        'nic-statistics-diagnosis' { return Test-NicStatisticsDiagnosisArtifact -Text $Text -FileName $FileName }
        'multilan-benchmark' { return Test-MultilanBenchmarkArtifact -Text $Text -FileName $FileName }
        default {
            $findings = @()
            if (-not [string]::IsNullOrWhiteSpace($Text)) {
                $findings = @(New-ArtifactFinding -Level 'WARN' -Code 'UNKNOWN_ARTIFACT' `
                        -Message "'$FileName' does not match a known artifact pattern — skipped (not treated as valid or invalid evidence)")
            }
            return [PSCustomObject]@{
                Kind     = 'unknown'
                Findings = $findings
                Extract  = $null
            }
        }
    }
}
