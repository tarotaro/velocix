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
      - 各ファイルの**測定方向・NIC・判定根拠**を Extract として報告する
        （完了条件「成果物検査が測定方向・NIC・判定根拠を区別する」）。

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
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
#>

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
        $evaluated = Get-ArtifactJsonField -Object $gate -Name 'Evaluated'
        if (-not [bool]$evaluated) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.Evaluated is not true"))
        }
        $singleRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Single' })
        $aggRows = @($results | Where-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Mode') -eq 'Aggregate' })
        if ($singleRows.Count -eq 0 -or $aggRows.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'MODE_CONFLICT' `
                    -Message "velocix-verify: Gate.Verdict=$verdict requires both Single and Aggregate results, but found Single=$($singleRows.Count) / Aggregate=$($aggRows.Count) (single/aggregate measurement confusion)"))
        }
        $checks = Get-ArtifactJsonArray -Object $gate -Name 'Checks'
        $failedChecks = @($checks | Where-Object { -not [bool](Get-ArtifactJsonField -Object $_ -Name 'Pass') })
        if ($checks.Count -eq 0) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.Checks is empty"))
        }
        elseif ($failedChecks.Count -gt 0) {
            $items = ($failedChecks | ForEach-Object { [string](Get-ArtifactJsonField -Object $_ -Name 'Item') }) -join ' | '
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but $($failedChecks.Count) check(s) have Pass=false: $items"))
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
                $isInteger = ($value -is [byte] -or $value -is [sbyte] -or $value -is [short] -or
                        $value -is [ushort] -or $value -is [int] -or $value -is [uint16] -or
                        $value -is [uint32] -or $value -is [long] -or $value -is [ulong])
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
        $runsComplete = Get-ArtifactJsonField -Object $gate -Name 'RunsComplete'
        if (-not [bool]$runsComplete) {
            $findings.Add((New-ArtifactFinding -Level 'ERROR' -Code 'INCONSISTENT_PASS' `
                    -Message "velocix-verify: Gate.Verdict=$verdict but Gate.RunsComplete is not true"))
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
        "Checks=$(@(Get-ArtifactJsonArray -Object $gate -Name 'Checks').Count); " +
        "RunsComplete=$(Get-ArtifactJsonField -Object $gate -Name 'RunsComplete'); " +
        "CandidateNicCount=$(Get-ArtifactJsonField -Object $gate -Name 'CandidateNicCount'); " +
        $(if ($null -ne $sendCountsOut) { "SendCheckCounts PASS=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'PASS')/FAIL=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'FAIL')/NOT_OBSERVABLE=$(Get-ArtifactJsonField -Object $sendCountsOut -Name 'NOT_OBSERVABLE')" } else { 'SendCheckCounts=<missing>' })
    }
    else { 'Gate=<missing>' }

    $extract = [PSCustomObject]@{
        Verdict   = $verdict
        Direction = $paramDirection
        Mode      = $paramMode
        NicCount  = $candidates.Count
        ResultRows = $results.Count
        Basis     = $basis
    }
    return [PSCustomObject]@{ Kind = 'velocix-verify'; Findings = @($findings); Extract = $extract }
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
    }

    $summary = Get-ArtifactJsonField -Object $json -Name 'Summary'
    if ($null -ne $summary) {
        Add-MissingFieldFindings -Object $summary -Context 'longrun-summary Summary' `
            -Fields @('SampleCount', 'OkSampleCount', 'AvailabilityPercent') -Findings $findings
    }
    $artifacts = Get-ArtifactJsonField -Object $json -Name 'Artifacts'
    if ($null -ne $artifacts) {
        Add-MissingFieldFindings -Object $artifacts -Context 'longrun-summary Artifacts' `
            -Fields @('Samples', 'Events', 'Intervals', 'Summary') -Findings $findings
    }

    $parameters = Get-ArtifactJsonField -Object $json -Name 'Parameters'
    $durationSec = if ($null -ne $parameters) { Get-ArtifactJsonField -Object $parameters -Name 'DurationSec' } else { $null }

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

    $extract = [PSCustomObject]@{
        Verdict   = $null
        Direction = 'Download'
        Mode      = ($resultModes.Keys | Sort-Object) -join ','
        NicCount  = $null
        ResultRows = $results.Count
        Basis     = "SettingsUnchanged=$unchanged; modes=$($resultModes.Keys -join ','); results=$($results.Count)"
    }
    return [PSCustomObject]@{ Kind = 'verify-browser-proxy'; Findings = @($findings); Extract = $extract }
}

# ---------------------------------------------------------------------------
# nic-inventory_<stamp>.json（nic-inventory.ps1）
# ---------------------------------------------------------------------------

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
        'velocix-verify' { return Test-VelocixVerifyArtifact -Text $Text -FileName $FileName }
        'velocix-verify-pernic' { return Test-VelocixPernicCsvArtifact -Text $Text -FileName $FileName }
        'longrun-summary' { return Test-LongRunSummaryArtifact -Text $Text -FileName $FileName }
        'longrun-events' { return Test-LongRunEventsCsvArtifact -Text $Text -FileName $FileName }
        'longrun-intervals' { return Test-LongRunIntervalsCsvArtifact -Text $Text -FileName $FileName }
        'longrun-samples' { return Test-LongRunSamplesJsonlArtifact -Text $Text -FileName $FileName }
        'verify-browser-proxy' { return Test-BrowserProxyArtifact -Text $Text -FileName $FileName }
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
