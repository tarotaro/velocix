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
    存在しない・空・または前回このスクリプトが生成した内容のままのディレクトリだけを使う。
    前回の生成物は実行前に消去する（決定的なレイアウトにするため）。それ以外の内容が
    1 つでもあれば、何も消去せずに失敗する（VELO-152）。
    生成したファイルの一覧とハッシュは、出力先の隣の <OutputDir>.velocix-publish.json に
    記録する（MSI に同梱されないよう、出力先の中には置かない）。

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

# ---------------------------------------------------------------------------
# 出力先の保護（VELO-152）— 自分が生成したと確認できる内容だけを消去する
# ---------------------------------------------------------------------------
$recordSchema = 'velocix-publish-output/1'

function Stop-UnsafeOutput {
    param([string]$Reason)
    throw "出力先を安全に使用できないため中止しました（既存の内容は消去していません）: $Reason 別の -OutputDir を指定するか、内容を確認して手動で移動・削除してください。"
}

function Get-ExistingItem {
    # リンク先が無いリンクも検出する（Test-Path はリンク先の有無を返すため使わない）。
    # 「存在しない」以外のエラー（アクセス拒否など）は、存在しない扱いにせず失敗させる。
    param([string]$Path)
    try { Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { $null }
}

function Test-IsLink {
    param($Item)
    [bool]($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)
}

function Get-OutputInventory {
    # 出力先の全ファイルとディレクトリの相対パス（親が先）。リンクは辿らずに中止する。
    param([string]$Root)
    $files = New-Object System.Collections.Generic.List[string]
    $directories = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Queue[string]
    $pending.Enqueue('')
    while ($pending.Count -gt 0) {
        $parent = $pending.Dequeue()
        $parentPath = if ($parent) { Join-Path $Root $parent } else { $Root }
        foreach ($item in @(Get-ChildItem -LiteralPath $parentPath -Force)) {
            $relative = if ($parent) { "$parent/$($item.Name)" } else { $item.Name }
            if (Test-IsLink $item) { Stop-UnsafeOutput "リンクが含まれています: $($item.FullName)。" }
            if ($item.PSIsContainer) { $directories.Add($relative); $pending.Enqueue($relative) }
            else { $files.Add($relative) }
        }
    }
    [pscustomobject]@{ files = $files.ToArray(); directories = $directories.ToArray() }
}

function Get-OutputFileHash {
    param([string]$Root, [string]$RelativePath)
    (Get-FileHash -LiteralPath (Join-Path $Root $RelativePath) -Algorithm SHA256).Hash
}

function Write-OutputRecord {
    param([string]$Root, [string]$Path)
    $inventory = Get-OutputInventory $Root
    $json = [pscustomobject]@{
        schema      = $recordSchema
        files       = @($inventory.files | ForEach-Object { [pscustomobject]@{ path = $_; sha256 = Get-OutputFileHash $Root $_ } })
        directories = $inventory.directories
    } | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($Path, $json, (New-Object System.Text.UTF8Encoding($false)))
}

function Read-OutputRecord {
    # 記録が無ければ $null。同名の別ファイルは上書きせずに中止する。
    param([string]$Path)
    $item = Get-ExistingItem $Path
    if ($null -eq $item) { return $null }
    $record = $null
    if (-not $item.PSIsContainer -and -not (Test-IsLink $item)) {
        try { $record = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json } catch { $record = $null }
    }
    if ($null -eq $record -or $record.schema -cne $recordSchema) {
        Stop-UnsafeOutput "生成記録と同名の、このスクリプトのものではない項目があります: $Path。"
    }
    return $record
}

function Clear-OwnedOutput {
    param([string]$Root, $Record)

    if (@(Get-ChildItem -LiteralPath $Root -Force | Select-Object -First 1).Count -eq 0) { return }
    if ($null -eq $Record) { Stop-UnsafeOutput "このスクリプトの生成記録が無い内容があります: $Root。" }
    $current = Get-OutputInventory $Root

    $knownFiles = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::Ordinal)
    foreach ($file in @($Record.files)) { $knownFiles[[string]$file.path] = [string]$file.sha256 }

    $unknown = @(
        foreach ($file in $current.files) {
            if (-not $knownFiles.ContainsKey($file)) { "$file（追加）" }
            elseif ($knownFiles[$file] -ne (Get-OutputFileHash $Root $file)) { "$file（変更）" }
        }
        foreach ($directory in $current.directories) {
            if (@($Record.directories) -cnotcontains $directory) { "$directory/（追加）" }
        }
    )
    if ($unknown.Count -gt 0) {
        $shown = ($unknown | Select-Object -First 10) -join ', '
        Stop-UnsafeOutput "前回の生成後に追加・変更された内容が $($unknown.Count) 件あります: $shown（$Root）。"
    }

    # 確認した項目だけを個別に消す。確認後に追加されたファイルは残り、下のディレクトリ削除か
    # 空の確認で失敗する。
    foreach ($file in $current.files) { Remove-Item -LiteralPath (Join-Path $Root $file) -Force }
    for ($i = $current.directories.Count - 1; $i -ge 0; $i--) {
        [System.IO.Directory]::Delete((Join-Path $Root $current.directories[$i]), $false)
    }
    if (@(Get-ChildItem -LiteralPath $Root -Force).Count -gt 0) {
        throw "前回の生成物の消去中に、出力先へ別の内容が追加されました: $Root"
    }
}

# 以降は絶対パスで扱う（相対パスは PowerShell の現在位置を基準に解決する）。
$provider = $null
$drive = $null
$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') { Stop-UnsafeOutput "ファイルシステムのパスではありません: $OutputDir。" }
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
if ($OutputDir -eq [System.IO.Path]::GetPathRoot($OutputDir)) { Stop-UnsafeOutput "ドライブのルートは指定できません: $OutputDir。" }
$OutputDir = $OutputDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
$recordPath = "$OutputDir.velocix-publish.json"

$outputItem = Get-ExistingItem $OutputDir
if ($null -ne $outputItem) {
    if (Test-IsLink $outputItem) { Stop-UnsafeOutput "出力先がリンクです: $OutputDir。" }
    if (-not $outputItem.PSIsContainer) { Stop-UnsafeOutput "出力先がファイルです: $OutputDir。" }
}
$record = Read-OutputRecord $recordPath
if ($null -ne $outputItem) { Clear-OwnedOutput -Root $OutputDir -Record $record }
[void][System.IO.Directory]::CreateDirectory($OutputDir)

$failed = $false
try {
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
}
finally {
    # 失敗や中断でも記録し、次回の実行で途中の生成物を消去できるようにする。
    Write-OutputRecord -Root $OutputDir -Path $recordPath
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
