<#
.SYNOPSIS
    VELOCIX — 配布コンポーネントのマージ publish（MSI ペイロード生成・VELO-22 / ゲート G4）

.DESCRIPTION
    installer/release-manifest.json の components[] を、単一の出力ディレクトリへ
    win-x64 framework-dependent で publish し、WiX MSI（installer/wix）のペイロードに
    なるマージレイアウトを作る。

    設計（docs/RELEASE_AND_INSTALL.md セクション 1）:
      - 配布対象は 3 実行可能ファイル（multilan / MultiLAN.Service / MultiLAN.Desktop）
        + 共有ライブラリ（MultiLAN.Core / MultiLAN.Presentation）+ framework-dependent の
        依存 DLL + appsettings.json。共有 DLL は各 publish で同一内容になるためマージで
        重複しても安全（最後の publish が上書き、内容は同じ）。
      - テストアセンブリ・受入スクリプト（scripts/accept-*.ps1 等）・ドライバーは
        製品境界外。publish 成果物には構造上含まれない（ソリューションの参照関係のみ）。
      - デバッグシンボル（*.pdb）は配布しない（-p:DebugType=none）。

    このスクリプトは「読み取り専用」ではない（ビルド成果物を OutputDir へ書き込む）が、
    ソース・ネットワーク・サービス登録・レジストリには一切の変更を加えない。
    実 MSI のビルドは installer/wix（Windows 専用）が行い、CI は成果物を静的検査する
    （scripts/inspect-msi.ps1）。インストール・署名・サービス登録は行わない（ゲート G1/G2/G4）。

.PARAMETER RepoRoot
    リポジトリ ルート。既定は本スクリプトの親ディレクトリ（scripts/..）。

.PARAMETER OutputDir
    マージ publish の出力先。既定は <RepoRoot>/installer/wix/publish。
    既存の内容は実行前にクリアされる（決定的なレイアウトにするため）。

.PARAMETER Configuration
    ビルド構成。既定 Release。

.PARAMETER Runtime
    publish の RID。既定 win-x64（manifest target = Windows 11 x64）。

.PARAMETER ManifestPath
    リリースマニフェスト。既定は <RepoRoot>/installer/release-manifest.json。

.EXAMPLE
    pwsh -File scripts/publish-components.ps1
    既定の installer/wix/publish へマージ publish（macOS/Linux でも win-x64 向けに可）。

.EXAMPLE
    pwsh -File scripts/publish-components.ps1 -OutputDir C:\build\velocix-payload
    MSI ビルド用に任意の場所へ publish（wixproj の -p:VelocixPayloadDir で参照）。

.NOTES
    作成: Claude-mac (主任開発者 / 品質管理) / 2026-12-18 (VELO-22)
    必要環境: .NET 10 SDK, PowerShell 7 推奨。終了コード 0 = 成功 / 1 = 失敗。
    エンコーディング: UTF-8 (BOM なし) / LF。
#>

[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string]$OutputDir,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$ManifestPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixReleaseManifest.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not (Test-Path -LiteralPath $RepoRoot -PathType Container)) { throw "RepoRoot が存在しません: $RepoRoot" }
if (-not $ManifestPath) { $ManifestPath = Join-Path $RepoRoot 'installer/release-manifest.json' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'installer/wix/publish' }

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet CLI が見つかりません。.NET 10 SDK をインストールしてください（docs/BUILD_GUIDE.md セクション 4）。'
}

Write-Host '=== VELOCIX コンポーネント マージ publish（MSI ペイロード）===' -ForegroundColor Cyan
Write-Host "  RepoRoot     : $RepoRoot"
Write-Host "  OutputDir    : $OutputDir"
Write-Host "  Configuration: $Configuration"
Write-Host "  Runtime      : $Runtime (framework-dependent)"

$manifest = Read-ReleaseManifestJson -ManifestPath $ManifestPath

# 決定的なレイアウトのため、出力先を作り直す。
if (Test-Path -LiteralPath $OutputDir) {
    Remove-Item -LiteralPath $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$failed = $false
foreach ($component in @($manifest.components)) {
    $componentId = [string]$component.id
    if ([string]::IsNullOrWhiteSpace($component.project)) {
        Write-Host "  [NG] $componentId — project 未宣言（manifest 検証を参照）" -ForegroundColor Red
        $failed = $true
        continue
    }
    $projectPath = Join-Path $RepoRoot ($component.project.Replace('/', [System.IO.Path]::DirectorySeparatorChar))

    Write-Host ''
    Write-Host "  [..] publish $componentId ($Runtime, framework-dependent) → $OutputDir" -ForegroundColor Cyan
    # 配布形状 = manifest target（Windows x64 / framework-dependent）。*.pdb は配布しない。
    dotnet publish $projectPath `
        -c $Configuration `
        -r $Runtime `
        --self-contained false `
        -o $OutputDir `
        --nologo `
        -p:DebugType=none `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  [NG] $componentId — publish 失敗 (exit $LASTEXITCODE)" -ForegroundColor Red
        $failed = $true
        continue
    }

    $missing = @(Get-MissingPublishFiles -RequiredFiles @($component.requiredFiles) -OutputDir $OutputDir)
    if ($missing.Count -gt 0) {
        Write-Host "  [NG] $componentId — 必須ファイル不足: $($missing -join ', ')" -ForegroundColor Red
        $failed = $true
    }
    else {
        Write-Host "  [OK] $componentId — requiredFiles $($component.requiredFiles.Count) ファイル確認" -ForegroundColor Green
    }
}

# pdb が紛れ込んでいないこと（-p:DebugType=none の二重確認）。
$pdbs = @(Get-ChildItem -LiteralPath $OutputDir -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue)
if ($pdbs.Count -gt 0) {
    Write-Host "  [!!] pdb が出力に含まれています（WiX 側で除外されます）: $($pdbs.Count) 件" -ForegroundColor Yellow
}

$fileCount = @(Get-ChildItem -LiteralPath $OutputDir -Recurse -File).Count
Write-Host ''
Write-Host "  マージ publish 完了: $fileCount ファイル" -ForegroundColor Cyan

if ($failed) {
    Write-Host 'RESULT: FAIL（publish または必須ファイル検査で指摘あり）' -ForegroundColor Red
    exit 1
}
Write-Host 'RESULT: OK（MSI ペイロード生成。これは publish 成果物であり、インストール成功ではない — ゲート G1/G2/G4）' -ForegroundColor Green
exit 0
