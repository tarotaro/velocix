<#
.SYNOPSIS
    VELOCIX — 長時間観測・NIC 診断スクリプトの Windows PowerShell 5.1 読み込み互換性検査（VELO-123 / VELO-166）

.DESCRIPTION
    scripts/observe-longrun.ps1 は PowerShell 5.1 以上を掲げているが、日本語
    Windows の PowerShell 5.1 は BOM なしの .ps1 を ANSI コードページ（CP932）
    として読むため、UTF-8 (BOM なし) で保存された日本語コメント/文字列が
    化けて構文エラーになる（VELO-123 で実機再現: observe-longrun.ps1 21 件 /
    VelocixLongRun.ps1 63 件 / VelocixIpc.ps1 18 件）。pwsh 7 は BOM なしを
    UTF-8 として読むため pwsh だけの構文チェック（build.ps1）では検出できない。

    本テストは実行ホストのロケールに依存せず 5.1 の読み込み規則を再現する:
      1. 対象ファイルが UTF-8 BOM (EF BB BF) で始まること。
      2. 5.1 と同じ規則でデコードする — BOM あり → UTF-8、BOM なし →
         CP932 — したテキストを Parser.ParseInput で解析し、構文エラー 0 件。
    英語ロケールの CI ランナー（CP1252）や macOS / Linux の pwsh でも、
    日本語 Windows 5.1 と同じ判定になる。

    対象: observe-longrun.ps1 と、それが直接 dot-source するライブラリ
    （lib/VelocixLongRun.ps1・lib/VelocixLongRunOutput.ps1・lib/VelocixIpc.ps1）、およびその専用テスト。
    VELO-166 で nic-inventory.ps1（BOM なしでは CP932 で構文エラー 32 件）と、
    それが dot-source する lib/VelocixAcceptance.ps1 を追加。

    注意（誠実な報告）: これは「読み込み（構文解析）互換性」の静的検査であり、
    5.1 上での実行時挙動は Test-VelocixLongRun.ps1 / Test-VelocixIpc.ps1 を
    5.1 で実行して確認する（windows-ci の Windows PowerShell 5.1 ステップ）。
    実サービスに対する長時間観測は docs/BUILD_GUIDE.md セクション 11 の
    実機ゲートが正本。

.EXAMPLE
    pwsh -File scripts/tests/Test-LongRunPs51Compat.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-LongRunPs51Compat.ps1

.NOTES
    作成: Claude-win (Multica) / 2026-12-27 (VELO-123)
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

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

function Get-Ps51SourceEncoding {
    <# 日本語 Windows PowerShell 5.1 が BOM なしファイルの読み込みに使う CP932。
       pwsh 7（.NET Core / .NET 5+）は既定でコードページ エンコーディングを
       持たないため CodePagesEncodingProvider を登録する（.NET Framework では
       型が存在しないか不要 — 932 は標準で利用可能）。 #>
    $providerType = 'System.Text.CodePagesEncodingProvider' -as [type]
    if ($providerType) {
        [System.Text.Encoding]::RegisterProvider($providerType::Instance)
    }
    return [System.Text.Encoding]::GetEncoding(932)
}

$repoScripts = Split-Path -Parent $PSScriptRoot
$targets = @(
    'observe-longrun.ps1'
    'measure-restart-recovery.ps1'
    'lib/VelocixLongRun.ps1'
    'lib/VelocixIpc.ps1'
    'tests/Test-VelocixLongRun.ps1'
    'tests/Test-LongRunRawThreshold.ps1'
    'tests/Test-VelocixIpc.ps1'
    'tests/Test-LongRunPs51Compat.ps1'
    'lib/VelocixLongRunOutput.ps1'
    'tests/Test-LongRunOutputSet.ps1'
    'tests/Test-LongRunConcurrentThreshold.ps1'
    'nic-inventory.ps1'
    'lib/VelocixAcceptance.ps1'
    # VELO-160: 長時間観測ではないが、同じ読み込み規則で検査する
    'export-iperf3-rtt.ps1'
    'tests/Test-ExportIperf3Rtt.ps1'
    # VELO-279: 長時間観測ではないが、同じ読み込み規則で検査する（VELO-278 / PR #211 で
    #   受入ヘルパーと成果物検査のテストの 5.1 互換を修正済み。CI でも 5.1 で実行する）。
    #   lib/VelocixArtifactCheck.ps1 は Test-VelocixArtifactCheck.ps1 が dot-source する
    #   ライブラリ — VELO-166 の慣習どおり、スクリプトと dot-source ライブラリを対で
    #   検査する（lib/VelocixAcceptance.ps1 と lib/VelocixLongRun.ps1 は上記にある）。
    'tests/Test-VelocixAcceptance.ps1'
    'tests/Test-VelocixArtifactCheck.ps1'
    'lib/VelocixArtifactCheck.ps1'
    # VELO-318: B5 証拠比較（nic-inventory JSON 2 件の比較）。长时间観測ではないが、
    #   同じ読み込み規則で検査する（VELO-166 の慣習どおり、スクリプトと dot-source
    #   ライブラリを対で検査する）。
    'compare-nic-inventory.ps1'
    'lib/VelocixB5Evidence.ps1'
    'tests/Test-VelocixB5Evidence.ps1'
    # VELO-317: B6 の判定（runbook §6.2 が dot-source する）
    'lib/VelocixB6Verdict.ps1'
    'tests/Test-VelocixB6Verdict.ps1'
)

$cp932 = Get-Ps51SourceEncoding
$utf8 = New-Object System.Text.UTF8Encoding($false)

foreach ($rel in $targets) {
    $path = Join-Path $repoScripts $rel
    Assert-True (Test-Path -LiteralPath $path) "$rel : ファイルが存在する"
    if (-not (Test-Path -LiteralPath $path)) { continue }

    $bytes = [System.IO.File]::ReadAllBytes($path)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    Assert-True $hasBom "$rel : UTF-8 BOM で始まる（5.1 が UTF-8 として読む条件）"

    # 5.1 の読み込み規則: BOM あり → UTF-8（BOM を除く）、BOM なし → ANSI (CP932)
    if ($hasBom) {
        $text = $utf8.GetString($bytes, 3, $bytes.Length - 3)
    }
    else {
        $text = $cp932.GetString($bytes)
    }
    $tokens = $null
    $parseErrors = $null
    [void][System.Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$parseErrors)
    $count = @($parseErrors).Count
    Assert-True ($count -eq 0) "$rel : 5.1 規則でデコードした内容の構文エラー 0 件（実際: $count 件）"
    if ($count -gt 0) {
        foreach ($e in @($parseErrors | Select-Object -First 3)) {
            Write-Host ("    行 {0}: {1}" -f $e.Extent.StartLineNumber, $e.Message)
        }
    }
}

# 自己検査: 検査が空振り（常に合格）していないことの確認。実ファイル
# （observe-longrun.ps1 / nic-inventory.ps1）の BOM を外したバイト列（= 修正前の main と同じ状態）を
# 5.1 規則（CP932）で読むと構文エラーになること — VELO-123 で日本語 Windows
# 5.1 実機に観測した失敗（observe-longrun.ps1）と同じ条件をメモリ上で再現する。
foreach ($probeRel in 'observe-longrun.ps1', 'nic-inventory.ps1') {
    $probePath = Join-Path $repoScripts $probeRel
    if (Test-Path -LiteralPath $probePath) {
        $probeBytes = [System.IO.File]::ReadAllBytes($probePath)
        $probeStart = 0
        if ($probeBytes.Length -ge 3 -and $probeBytes[0] -eq 0xEF -and $probeBytes[1] -eq 0xBB -and $probeBytes[2] -eq 0xBF) { $probeStart = 3 }
        $probeText = $cp932.GetString($probeBytes, $probeStart, $probeBytes.Length - $probeStart)
        $probeTokens = $null
        $probeErrors = $null
        [void][System.Management.Automation.Language.Parser]::ParseInput($probeText, [ref]$probeTokens, [ref]$probeErrors)
        $probeCount = @($probeErrors).Count
        Assert-True ($probeCount -gt 0) "自己検査: BOM なしの $probeRel を CP932 で読むと構文エラーになる（検出経路が有効・実際: $probeCount 件）"
    }
}

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) {
    Write-Host 'FAIL あり — BOM なしで保存された可能性。UTF-8 (BOM 付き) で保存し直すこと（VELO-123）。' -ForegroundColor Red
    exit 1
}
Write-Host '全項目合格（5.1 の読み込み規則による静的検査 — 5.1 上の実行時挙動は Test-VelocixLongRun.ps1 / Test-VelocixIpc.ps1 を 5.1 で実行して確認）。' -ForegroundColor Green
exit 0
