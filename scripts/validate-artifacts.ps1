<#
.SYNOPSIS
    VELOCIX — 受入ゲート成果物の静的バリデーション（読み取り専用・VELO-78）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md §7 / §11.2 の成果物静的検査実行スクリプト。
    判定ロジックは lib/VelocixArtifactCheck.ps1（純粋関数・クロスプラットフォーム
    テスト済み scripts/tests/Test-VelocixArtifactCheck.ps1）。

    検査内容（issue VELO-78 の完了条件に対応する静的検査）:
      - 生成済み JSON/CSV/JSONL 成果物の欠落フィールド検出（MISSING_FIELD /
        MISSING_COLUMN）。
      - 不正な verdict / enum 値の検出（INVALID_VERDICT / INVALID_ENUM）。
      - 単独測定と合算測定の混同の診断（MODE_CONFLICT — Single のみの results に
        ゲート PASS、single 命名ファイルに複数 NIC 等）。
      - 不完全な証跡を PASS 扱いしない（INCONSISTENT_PASS — 記録された verdict が
        PASS 系でも根拠（Checks / SendCheckCounts / RunsComplete / Evaluated）が
        不完全なら ERROR）。
      - 各ファイルの測定方向・NIC・判定根拠を Extract として報告。

    終了コード:
      0 = 検査対象の全ファイルに ERROR なし（WARN はあってもよい）
      1 = ERROR が 1 件以上（成果物として信頼できない）

    注意（誠実な報告）:
      - **このスクリプトの PASS は「成果物の整合性」であり、ゲート判定の PASS
        ではない。** ゲート判定（M1 の PASS 等）は verify-bandwidth.ps1 等の正本
        出力であり、本スクリプトはそれが記録上の矛盾なく保存されているかだけを
        確認する。いかなるゲート status も書き換えない。
      - 検査は**読み取り専用**（ファイル reading のみ）。ネットワークアクセスなし、
        実測なし、設定変更なし。
      - 未知のファイル形式は WARN のみ（ERROR にしない — 未知のファイルを
        「不正な証跡」と誤判定しない）。
      - 数値の再計算・再実行は独立レビュー（runbook §7.5）の役割。

.EXAMPLE
    # artifacts ディレクトリ全体を検査（既定）:
    pwsh -File scripts/validate-artifacts.ps1

.EXAMPLE
    # 特定のファイル / 複数パスを検査:
    pwsh -File scripts/validate-artifacts.ps1 -Path artifacts\velocix-verify_20261222.json, artifacts\longrun

.EXAMPLE
    # JSON レポートを保存して issue に添付:
    pwsh -File scripts/validate-artifacts.ps1 -ReportPath artifacts\artifact-validation.json

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    必要環境: PowerShell 5.1 以上（7 推奨）。macOS / Linux の pwsh でも動作
      （OS 固有情報を使わない — クロスプラットフォームのロジックテスト済み）。
    成果物の配置規約とブロッカー解除条件は docs/ACCEPTANCE_RUNBOOK.md §7 / §11。
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
#>

[CmdletBinding()]
param(
    # 検査対象（ファイルとディレクトリの混在可）。省略時は <リポジトリルート>/artifacts。
    [AllowNull()][string[]]$Path,

    # リポジトリルート（既定: このスクリプトの親の親）。-Path 省略時の基準。
    [AllowNull()][string]$RepoRoot,

    # JSON レポートの保存先（省略時は保存しない — コンソール出力のみ）
    [AllowNull()][string]$ReportPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixArtifactCheck.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }

# --- 検査対象の解決（ディレクトリ = 既知パターン + 中身 sniff の候補を再帰収集） ---
$targets = @()
if ($null -eq $Path -or $Path.Count -eq 0) {
    $Path = @((Join-Path $RepoRoot 'artifacts'))
}
foreach ($p in $Path) {
    if (-not (Test-Path -LiteralPath $p)) {
        Write-Host "WARN: パスが存在しない（スキップ）: $p" -ForegroundColor Yellow
        continue
    }
    $item = Get-Item -LiteralPath $p
    if ($item.PSObject.Properties['PSIsContainer'] -and $item.PSIsContainer) {
        # ディレクトリ: 検査対象の拡張子だけを再帰収集。種別判定はファイル名 +
        # 中身 sniff（Resolve-ArtifactKind）に行わせるため、ここでは拡張で絞るだけ。
        $found = @(Get-ChildItem -LiteralPath $p -Recurse -File |
                Where-Object { $_.Extension -in @('.json', '.csv', '.jsonl') })
        if ($found.Count -eq 0) {
            Write-Host "INFO: ディレクトリに検査対象のファイルがない: $p"
        }
        $targets += $found
    }
    else {
        $targets += $item
    }
}

# 重複パスの排除（同じファイルを二重に指定された場合）
$targets = @($targets | Sort-Object -Property FullName -Unique)

Write-Host '=== VELOCIX 成果物静的バリデーション（読み取り専用・VELO-78） ===' -ForegroundColor Cyan
Write-Host "検査対象: $($targets.Count) ファイル"
Write-Host '注意: ここでの PASS は「成果物の整合性」であり、ゲート判定の PASS ではない。' -ForegroundColor Yellow

$results = [System.Collections.Generic.List[object]]::new()
$errorCount = 0
$warnCount = 0

foreach ($file in $targets) {
    $text = $null
    $readError = $null
    try {
        # 成果物はすべてテキスト（UTF-8）。BOM 付きでも ConvertFrom-Json は動く。
        $text = [System.IO.File]::ReadAllText($file.FullName, [System.Text.Encoding]::UTF8)
    }
    catch {
        $readError = $_.Exception.Message
    }

    if ($readError) {
        $finding = New-ArtifactFinding -Level 'ERROR' -Code 'UNREADABLE' `
            -Message "$($file.Name): ファイル読み取り失敗: $readError"
        $result = [PSCustomObject]@{
            File     = $file.FullName
            Kind     = 'unknown'
            Verdict  = 'FAIL'
            Findings = @($finding)
            Extract  = $null
        }
    }
    else {
        $checked = Test-ArtifactText -FileName $file.Name -Text $text
        $result = [PSCustomObject]@{
            File     = $file.FullName
            Kind     = $checked.Kind
            Verdict  = (Get-ArtifactVerdict -Findings $checked.Findings)
            Findings = @($checked.Findings)
            Extract  = $checked.Extract
        }
    }

    $errors = @($result.Findings | Where-Object { $_.Level -eq 'ERROR' })
    $warns = @($result.Findings | Where-Object { $_.Level -eq 'WARN' })
    $errorCount += $errors.Count
    $warnCount += $warns.Count
    $results.Add($result)

    # --- コンソール表示（ファイルごと） ---
    $color = if ($result.Verdict -eq 'FAIL') { 'Red' } else { 'Green' }
    Write-Host ''
    Write-Host ("[{0}] {1}  (種別: {2})" -f $result.Verdict, $file.Name, $result.Kind) -ForegroundColor $color

    # 測定方向・NIC・判定根拠（完了条件: 区別して報告する）
    if ($null -ne $result.Extract) {
        $ex = $result.Extract
        $exBits = @()
        if ($ex.PSObject.Properties['Direction'] -and $ex.Direction) { $exBits += "方向=$($ex.Direction)" }
        if ($ex.PSObject.Properties['Mode'] -and $ex.Mode) { $exBits += "Mode=$($ex.Mode)" }
        if ($ex.PSObject.Properties['NicCount']) { $exBits += "NIC=$($ex.NicCount)" }
        if ($ex.PSObject.Properties['ResultRows']) { $exBits += "rows=$($ex.ResultRows)" }
        if ($exBits.Count -gt 0) { Write-Host "  測定: $($exBits -join ' / ')" }
        if ($ex.PSObject.Properties['Basis'] -and $ex.Basis) { Write-Host "  根拠: $($ex.Basis)" -ForegroundColor DarkGray }
    }

    foreach ($f in $result.Findings) {
        $fc = if ($f.Level -eq 'ERROR') { 'Red' } else { 'Yellow' }
        Write-Host ("  [{0}] {1}: {2}" -f $f.Level, $f.Code, $f.Message) -ForegroundColor $fc
    }
    if ($result.Findings.Count -eq 0) {
        Write-Host '  finding なし（整合）' -ForegroundColor DarkGray
    }
}

# --- サマリー ---
$failFiles = @($results | Where-Object { $_.Verdict -eq 'FAIL' }).Count
$passFiles = @($results | Where-Object { $_.Verdict -eq 'PASS' }).Count
Write-Host ''
Write-Host '=== サマリー ===' -ForegroundColor Cyan
Write-Host ("  ファイル: {0} 件（整合 {1} / 要修正 {2}）" -f $results.Count, $passFiles, $failFiles)
Write-Host ("  finding: ERROR {0} / WARN {1}" -f $errorCount, $warnCount)
if ($errorCount -gt 0) {
    Write-Host '=> ERROR あり: 該当する成果物はゲート証跡として信頼できない（再実行・修正が必要）。' -ForegroundColor Red
}
elseif ($warnCount -gt 0) {
    Write-Host '=> ERROR なし（WARN あり — 上を確認のうえ独立レビューに提示）。' -ForegroundColor Yellow
}
else {
    Write-Host '=> 全ファイル整合（証跡の完全性は独立レビュー §7.5 で確認）。' -ForegroundColor Green
}

# --- 任意の JSON レポート保存 ---
if ($ReportPath) {
    $reportDir = Split-Path -Parent $ReportPath
    if ($reportDir -and -not (Test-Path -LiteralPath $reportDir)) {
        New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    }
    $report = [PSCustomObject]@{
        GeneratedAt = (Get-Date).ToString('s')
        Targets     = @($results | ForEach-Object { $_.File })
        Summary     = [PSCustomObject]@{
            Files      = $results.Count
            PassFiles  = $passFiles
            FailFiles  = $failFiles
            Errors     = $errorCount
            Warns      = $warnCount
        }
        Results     = $results
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
    Write-Host ''
    Write-Host "JSON: $ReportPath"
}

if ($errorCount -gt 0) { exit 1 }
exit 0