<#
.SYNOPSIS
    VELOCIX — リリース publish 成果物のランタイム前提 静的検査（任意 OS・VELO-41）

.DESCRIPTION
    scripts/publish-components.ps1（または scripts/build-release.ps1）が生成した
    マージ publish 成果物（既定 installer/wix/publish）が、installer/release-manifest.json
    の target（Windows 11 x64 / .NET 10 / framework-dependent）を「明示的に」
    宣言しているかを PASS/FAIL で検査する。検査内容は lib/VelocixReleaseManifest.ps1 の
    Test-ReleasePrerequisites（純粋関数・単体テスト済み）を参照:

      - 各コンポーネントの entryPoint が成果物に存在すること。
      - <assemblyName>.runtimeconfig.json が存在し、component.runtime
        （Microsoft.NETCore.App / Microsoft.WindowsDesktop.App）を target の
        メジャーバージョン（".NET 10" → 10）で宣言していること
        = 「.NET ランタイム前提」の成果物側宣言。
      - entryPoint（win-x64 RID の apphost）の PE マシン = AMD64、
        主アセンブリ dll は AMD64 / AnyCPU、ペイロード全体の *.exe / *.dll が
        x64/AnyCPU の外にないこと = 「Windows x64 前提」の成果物側宣言。
      - framework-dependent 宣言に反してランタイム本体（coreclr.dll / hostfxr.dll /
        System.Private.CoreLib.dll 等）を同梱していないこと。
      - 主アセンブリのバージョン core = manifest.product.version core
        （「同一のバージョン入力」の成果物側確認。不在・読取り不能も FAIL）。

    PE ヘッダーとアセンブリメタデータのみを読み、ファイル本体を実行・ロードしない。
    ソース・ネットワーク・サービス登録・レジストリには一切の変更を加えない。

    これは「成果物の前提宣言と manifest の静的整合」の検査であり、ターゲットマシンに
    .NET ランタイムがインストール済みであること・MSI のインストールが成功すること・
    署名済みであることの証明ではない（ゲート G1 署名 / G2 実機検証 —
    docs/RELEASE_AND_INSTALL.md セクション 8）。インストーラー UX での実ランタイム
    存在検出は G4 の残項目（本スクリプトは生成時/検査時の静的検査）。

.PARAMETER RepoRoot
    リポジトリ ルート。既定は本スクリプトの親ディレクトリ（scripts/..）。

.PARAMETER ManifestPath
    リリースマニフェスト。既定は <RepoRoot>/installer/release-manifest.json。

.PARAMETER OutputDir
    検査するマージ publish 成果物。既定は <RepoRoot>/installer/wix/publish。
    不在は「検査不能」（exit 2）であって前提 FAIL（exit 1）ではない。

.EXAMPLE
    pwsh -File scripts/verify-release-prerequisites.ps1
    既定の installer/wix/publish を検査（macOS/Linux/Windows どの OS でも可）。

.NOTES
    作成: Qwen4-mac (QA / CI / リリース補助) / 2026-12-19 (VELO-41)
    必要環境: PowerShell 5.1 以上（7 推奨）。dotnet 不要（純静的検査）。
    終了コード: 0 = 全チェック合格（PASS）/ 1 = error 指摘あり（FAIL）/
                2 = 検査不能（出力ディレクトリ不在 — 先に publish すること）。
    エンコーディング: UTF-8 (BOM なし) / LF。
#>

[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string]$ManifestPath,
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixReleaseManifest.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not $ManifestPath) { $ManifestPath = Join-Path $RepoRoot 'installer/release-manifest.json' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'installer/wix/publish' }

if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
    Write-Host "verify-release-prerequisites: publish 出力ディレクトリが存在しません（先に scripts/publish-components.ps1 / scripts/build-release.ps1 を実行してください）: $OutputDir" -ForegroundColor Yellow
    Write-Host '  これは「検査不能」であり前提 FAIL ではありません（終了コード 2）。'
    exit 2
}

Write-Host '=== VELOCIX リリース前提 静的検査（.NET ランタイム宣言 + x64 + framework-dependent）===' -ForegroundColor Cyan
Write-Host "  Manifest : $ManifestPath"
Write-Host "  OutputDir: $OutputDir"

$manifest = Read-ReleaseManifestJson -ManifestPath $ManifestPath
Write-Host "  Target   : $($manifest.target.os) / $($manifest.target.runtime) / $($manifest.target.deployment)（manifest 宣言）"

$findings = @(Test-ReleasePrerequisites -Manifest $manifest -OutputDir $OutputDir)

$errors = @($findings | Where-Object { $_.Level -eq 'error' })
$warnings = @($findings | Where-Object { $_.Level -eq 'warning' })

Write-Host ''
if ($findings.Count -eq 0) {
    Write-Host '  [OK] 指摘なし' -ForegroundColor Green
}
foreach ($f in $findings) {
    if ($f.Level -eq 'error') { Write-Host "  [NG] $($f.Check): $($f.Message)" -ForegroundColor Red }
    else { Write-Host "  [!!] $($f.Check): $($f.Message)" -ForegroundColor Yellow }
}

Write-Host ''
if ($errors.Count -eq 0) {
    Write-Host ("RESULT: PASS（error 0 / warning {0}）— publish 成果物は manifest のランタイム前提（.NET {1}）/ Windows x64 / framework-dependent を宣言しています。" -f $warnings.Count, ((Get-TargetRuntimeMajorVersion -TargetRuntime ([string]$manifest.target.runtime)))) -ForegroundColor Green
    Write-Host '  注意: これは「成果物の前提宣言と manifest の静的整合」であり、ターゲットマシンへのランタイムインストール済み・'
    Write-Host '  インストール/実行の成功・署名済みではない（ゲート G1 署名 / G2 実機検証 — docs/RELEASE_AND_INSTALL.md セクション 8）。'
    exit 0
}
else {
    Write-Host ("RESULT: FAIL（error {0} / warning {1}）— 原因は上記 [NG] 行（check 名とファイル名/バージョン値）を参照。" -f $errors.Count, $warnings.Count) -ForegroundColor Red
    exit 1
}