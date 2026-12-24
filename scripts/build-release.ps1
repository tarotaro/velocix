<#
.SYNOPSIS
    VELOCIX — リリース成果物 共通入口（バージョン入力整合 → マージ publish → 前提検査
    → [任意] MSI ビルド + 静的検査・VELO-41）

.DESCRIPTION
    リリース用 publish 成果物（と Windows では MSI）を、同一のバージョン入力から
    再現可能に生成するための共通入口。既存スクリプトの契約（publish-components.ps1 /
    inspect-msi.ps1 / release-manifest.json）をそのまま利用し、CI（.github/workflows/
    windows-ci.yml の package-msi ジョブ）と同じ検査をローカルでも 1 本の入口から実行する。

    フェーズ（すべて通って初めて exit 0）:
      [1/4] バージョン入力整合 — installer/release-manifest.json ↔ Directory.Build.props
            （VelocixProductVersion）↔ installer/wix/*.wixproj（ProductVersion 等）の
            静的検証（Test-ReleaseManifest + Test-PackagingConsistency +
            Test-SigningPolicy（VELO-94 / ADR 0017 — G1 署名方針の静的整合）—
            verify-release-manifest.ps1 の静的モードと同じ検査）。バージョン入力が
            乖離していれば成果物を生成する前に失敗する（「同一のバージョン入力」の
            強制）。署名方針宣言の乖離も同様に失敗する（実署名はしない）。
      [2/4] マージ publish — scripts/publish-components.ps1（win-x64
            framework-dependent・*.pdb 除外・requiredFiles 確認）。
      [3/4] ランタイム前提 静的検査 — scripts/verify-release-prerequisites.ps1
            （runtimeconfig.json のランタイム宣言 / PE x64 / framework-dependent /
            アセンブリバージョン — 明示的な PASS/FAIL）。
      [4/4] （-BuildMsi 指定時のみ・Windows 専用）manifest packaging.wixProject の
            WiX MSI ビルド（VelocixPayloadDir = マージ publish 出力）+
            scripts/inspect-msi.ps1 静的検査。

    インストール・サービス登録・コード署名・ネットワーク変更・外部公開は一切行わない。
    成功 = 「再現可能な成果物生成 + 静的検査合格」であり、Windows 実機でのインストール
    成功・署名済みではない（ゲート G1 署名 / G2 実機検証 / G3 WFP —
    docs/RELEASE_AND_INSTALL.md セクション 8 は未通過のまま）。

.PARAMETER RepoRoot
    リポジトリ ルート。既定は本スクリプトの親ディレクトリ（scripts/..）。

.PARAMETER ManifestPath
    リリースマニフェスト。既定は <RepoRoot>/installer/release-manifest.json。

.PARAMETER Configuration
    ビルド構成。既定 Release。

.PARAMETER Runtime
    publish の RID。既定 win-x64（manifest target = Windows 11 x64）。

.PARAMETER OutputDir
    マージ publish の出力先。既定は <RepoRoot>/installer/wix/publish。

.PARAMETER BuildMsi
    フェーズ [4/4]（WiX MSI ビルド + inspect-msi.ps1）を追加実行する。Windows 専用
    （非 Windows では明示的に exit 2 = 検査不能）。

.EXAMPLE
    pwsh -File scripts/build-release.ps1
    publish 成果物 + 前提検査（macOS/Linux でも可 — win-x64 向け）。

.EXAMPLE
    pwsh -File scripts/build-release.ps1 -BuildMsi
    フルパイプライン（MSI ビルド + 静的検査含む。Windows のみ）。

.NOTES
    作成: Qwen4-mac (QA / CI / リリース補助) / 2026-12-19 (VELO-41)
    必要環境: .NET 10 SDK, PowerShell 7 推奨。-BuildMsi は Windows + WiX 5（NuGet 復元）。
    終了コード: 0 = 全フェーズ合格 / 1 = いずれかのフェーズ失敗 /
                2 = -BuildMsi を非 Windows で指定（MSI ビルドは Windows 専用・検査不能）。
    エンコーディング: UTF-8 (BOM なし) / LF。
#>

[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string]$ManifestPath,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir,
    [switch]$BuildMsi
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixReleaseManifest.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not (Test-Path -LiteralPath $RepoRoot -PathType Container)) { throw "RepoRoot が存在しません: $RepoRoot" }
if (-not $ManifestPath) { $ManifestPath = Join-Path $RepoRoot 'installer/release-manifest.json' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'installer/wix/publish' }

function Exit-PhaseFailure {
    param([string]$Phase, [string]$Reason)
    Write-Host ''
    Write-Host "RESULT: FAIL（$Phase — $Reason）" -ForegroundColor Red
    exit 1
}

Write-Host '=== VELOCIX リリース成果物 共通入口（VELO-41）===' -ForegroundColor Cyan
Write-Host "  RepoRoot     : $RepoRoot"
Write-Host "  Manifest     : $ManifestPath"
Write-Host "  Configuration: $Configuration"
Write-Host "  Runtime      : $Runtime (framework-dependent)"
Write-Host "  OutputDir    : $OutputDir"
Write-Host "  BuildMsi     : $BuildMsi"

# ---------------------------------------------------------------------------
# [1/4] バージョン入力整合（manifest ↔ Directory.Build.props ↔ .wixproj）
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '--- [1/4] バージョン入力整合（読み取り専用・静的検証）---' -ForegroundColor Cyan

$manifest = Read-ReleaseManifestJson -ManifestPath $ManifestPath
$versionFindings = @(Test-ReleaseManifest -Manifest $manifest -RepoRoot $RepoRoot)
$versionFindings += @(Test-PackagingConsistency -Manifest $manifest -RepoRoot $RepoRoot)
# G1 コード署名方針の静的整合（VELO-94 / ADR 0017）— 署名方針・CI 成果物境界の宣言が
# 壊れていないことを成果物生成前に失敗させる（実署名は行わない — G1-b は未着手）。
$versionFindings += @(Test-SigningPolicy -Manifest $manifest -RepoRoot $RepoRoot)

Write-Host "  manifest product.version : $($manifest.product.version)"
Write-Host "  Directory.Build.props    : $(Get-DirectoryBuildPropsVersion -RepoRoot $RepoRoot)"

foreach ($f in $versionFindings) {
    if ($f.Level -eq 'error') { Write-Host "  [NG] $($f.Check): $($f.Message)" -ForegroundColor Red }
    else { Write-Host "  [!!] $($f.Check): $($f.Message)" -ForegroundColor Yellow }
}
$versionErrors = @($versionFindings | Where-Object { $_.Level -eq 'error' })
if ($versionErrors.Count -gt 0) {
    Exit-PhaseFailure '1/4 バージョン入力整合' "error $($versionErrors.Count) 件 — バージョン入力の乖離を解消するまで成果物を生成しません"
}
Write-Host "  [OK] バージョン入力は一致（$($manifest.product.version) で成果物を生成します）" -ForegroundColor Green

$wixProjRel = [string]$manifest.packaging.wixProject
$wixProjPath = Join-Path $RepoRoot ($wixProjRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))

# ---------------------------------------------------------------------------
# [2/4] マージ publish（scripts/publish-components.ps1 — 既存契約）
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '--- [2/4] マージ publish（scripts/publish-components.ps1）---' -ForegroundColor Cyan
try {
    & (Join-Path $PSScriptRoot 'publish-components.ps1') `
        -RepoRoot $RepoRoot -ManifestPath $ManifestPath -OutputDir $OutputDir `
        -Configuration $Configuration -Runtime $Runtime
    if ($LASTEXITCODE -ne 0) { Exit-PhaseFailure '2/4 マージ publish' "publish-components.ps1 が exit $LASTEXITCODE" }
}
catch {
    Exit-PhaseFailure '2/4 マージ publish' $_.Exception.Message
}

# ---------------------------------------------------------------------------
# [3/4] ランタイム前提 静的検査（scripts/verify-release-prerequisites.ps1）
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '--- [3/4] ランタイム前提 静的検査（scripts/verify-release-prerequisites.ps1）---' -ForegroundColor Cyan
try {
    & (Join-Path $PSScriptRoot 'verify-release-prerequisites.ps1') `
        -RepoRoot $RepoRoot -ManifestPath $ManifestPath -OutputDir $OutputDir
    if ($LASTEXITCODE -eq 2) { Exit-PhaseFailure '3/4 前提検査' '検査不能（publish 出力の欠落 — 内部エラー）' }
    if ($LASTEXITCODE -ne 0) { Exit-PhaseFailure '3/4 前提検査' "verify-release-prerequisites.ps1 が exit $LASTEXITCODE（[NG] 行を参照）" }
}
catch {
    Exit-PhaseFailure '3/4 前提検査' $_.Exception.Message
}

# ---------------------------------------------------------------------------
# [4/4] （任意）MSI ビルド + 静的検査（Windows 専用）
# ---------------------------------------------------------------------------
if ($BuildMsi) {
    Write-Host ''
    Write-Host '--- [4/4] MSI ビルド + 静的検査（WiX・Windows 専用）---' -ForegroundColor Cyan

    # NOTE: $IsWindows は PowerShell の自動変数（読み取り専用）なので別名を使う
    # （inspect-msi.ps1 と同じ判定）。
    $runningOnWindows = ($env:OS -eq 'Windows_NT') -or ($PSVersionTable.Platform -eq 'Win32NT')
    if (-not $runningOnWindows) {
        Write-Host '  MSI ビルドは Windows 専用です（WiX の MSI 生成）。非 Windows では -BuildMsi なしで' -ForegroundColor Yellow
        Write-Host '  実行してください（フェーズ 1–3 = publish 成果物 + 前提検査は通過済み）。'
        Write-Host 'RESULT: FAIL（-BuildMsi をこの OS で実行できません — コンテンツの FAIL ではなく終了コード 2 を参照）' -ForegroundColor Red
        exit 2
    }
    if (-not (Test-Path -LiteralPath $wixProjPath -PathType Leaf)) {
        Exit-PhaseFailure '4/4 MSI ビルド' "WiX プロジェクトが存在しません: $wixProjRel"
    }

    $absOutputDir = $OutputDir
    if (-not [System.IO.Path]::IsPathRooted($absOutputDir)) {
        $absOutputDir = Join-Path (Get-Location).Path $absOutputDir
    }

    try {
        dotnet build $wixProjPath -c $Configuration "-p:VelocixPayloadDir=$absOutputDir" --nologo
        if ($LASTEXITCODE -ne 0) { Exit-PhaseFailure '4/4 MSI ビルド' "dotnet build が exit $LASTEXITCODE" }
    }
    catch {
        Exit-PhaseFailure '4/4 MSI ビルド' $_.Exception.Message
    }

    try {
        & (Join-Path $PSScriptRoot 'inspect-msi.ps1') -RepoRoot $RepoRoot -ManifestPath $ManifestPath
        if ($LASTEXITCODE -ne 0) { Exit-PhaseFailure '4/4 MSI 静的検査' "inspect-msi.ps1 が exit $LASTEXITCODE" }
    }
    catch {
        Exit-PhaseFailure '4/4 MSI 静的検査' $_.Exception.Message
    }
}

Write-Host ''
Write-Host 'RESULT: OK（リリース成果物の再現可能な生成 + 静的検査合格）' -ForegroundColor Green
Write-Host '  注意: これは Windows 実機でのインストール成功・サービス登録・署名ではありません。'
Write-Host '  ゲート G1（コード署名）/ G2（実機検証）/ G3（WFP ドライバー）は未通過のままです'
Write-Host '  （docs/RELEASE_AND_INSTALL.md セクション 8）。生成物未署名・未インストール。'
exit 0