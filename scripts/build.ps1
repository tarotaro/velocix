<#
.SYNOPSIS
    VELOCIX — ローカルと CI の共通ビルド/テスト入口 (VELO-4 で導入)

.DESCRIPTION
    GitHub Actions CI (.github/workflows/windows-ci.yml) とローカル環境で
    同じ入口を使うためのスクリプト。次の順で実行する:

      1. PowerShell 構文チェック: scripts/*.ps1 の静的パース (実行しない)。
      2. プロジェクト検出: .sln / .slnx を優先、無ければ .csproj / .fsproj にフォールバック。
         固定パスは仮定しない (壊れた固定パスを作らない検出方式の設計をそのまま維持 —
         VELO-4 の指示)。リポジトリには現在 MultiLAN.sln (ソース 5 + テスト 4 =
         9 プロジェクト・.NET 10) があり、自動検出されてビルド/テスト対象になる。
      3. dotnet CLI による restore / build / test (-SkipTests 省略時)。

    検出と実行のルール:
      - .sln / .slnx が見つかる   → ソリューションごとに restore / build / test。
      - ソリューション無し、プロジェクトのみ → プロジェクトごとに restore / build。
                                    テストはスキップ (ソリューション単位のテスト検出
                                    対象が無いため。各テストプロジェクトは個別に
                                    dotnet test を実行すること)。
      - 何も見つからない           → 明確なメッセージ付き no-op (exit 0)。失敗扱いはしない。
      - .vcxproj のみ              → 明示的に失敗。本スクリプトは dotnet CLI で
                                    ビルド可能なプロジェクトのみ扱う
                                    (Msbuild/Vsbuild への拡張が必要 — docs/BUILD_GUIDE.md 参照)。

    以下は本スクリプト / CI の成功条件に含めない (実機検証。docs/BUILD_GUIDE.md 参照):
      - scripts/verify-bandwidth.ps1 (実機帯域合算検証: 物理 NIC・LAN 内許可済み
        iperf3 サーバー・M1 ゲートの 10GbE サーバー構成が必要)。
      - ドライバー導入、ネットワーク設定変更、管理者権限を要する操作。

.PARAMETER Configuration
    ビルド構成 (Debug / Release)。既定は Release (CI と同じ)。

.PARAMETER SkipTests
    dotnet test をスキップする (ビルドのみ)。

.PARAMETER RepoRoot
    リポジトリ ルート ディレクトリ。既定は本スクリプトの親ディレクトリ
    (scripts/..)。テスト目的的な上書き用に指定可能。

.EXAMPLE
    .\scripts\build.ps1
    リポジトリ ルートに対して 構文チェック + 検出 + restore/build/test (Release)。

.EXAMPLE
    .\scripts\build.ps1 -Configuration Debug -SkipTests
    Debug ビルドのみ (テスト省略)。

.NOTES
    作成: opencode-win (QA / CI) / 2026-12-16 (VELO-4)
    必要環境: PowerShell 5.1 以上 (7 推奨 — CI は shell: pwsh)、
      dotnet SDK (ビルド対象プロジェクトが存在する場合のみ)。
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/verify-bandwidth.ps1 と同じ規約。
      Windows PowerShell 5.1 のコンソールではコード ページにより日本語出力が
      文字化けすることがある。その場合は pwsh 7 を使用すること。
#>

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SkipTests,

    [string]$RepoRoot
)

$ErrorActionPreference = 'Stop'

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
if (-not (Test-Path $RepoRoot)) {
    throw "RepoRoot が存在しません: $RepoRoot"
}

# 検出から除外するディレクトリ名 (ビルド成果物 / VCS / パッケージ キャッシュ)
$script:ExcludeDirNames = @(
    '.git', '.vs', '.vscode', 'bin', 'obj', 'artifacts',
    'node_modules', 'packages', 'TestResults'
)

# ---------------------------------------------------------------------------
# [1/3] PowerShell 構文チェック (静的パースのみ。スクリプトは実行しない)
# ---------------------------------------------------------------------------
function Invoke-ScriptSyntaxCheck {
    param([string]$Root)

    $scriptsDir = Join-Path $Root 'scripts'
    if (-not (Test-Path $scriptsDir)) {
        Write-Host '  scripts/ ディレクトリなし — スキップ。'
        return
    }

    $files = @(Get-ChildItem -Path $scriptsDir -Filter '*.ps1' -Recurse -File)
    if ($files.Count -eq 0) {
        Write-Host '  scripts/ 下に .ps1 なし — スキップ。'
        return
    }

    $failed = @()
    foreach ($f in $files) {
        $tokens = $null
        $parseErrors = $null
        [System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$tokens, [ref]$parseErrors) | Out-Null
        if ($parseErrors -and $parseErrors.Count -gt 0) {
            $failed += $f
            Write-Host "  [NG] $($f.Name)"
            foreach ($e in $parseErrors) {
                Write-Host ("       line {0}: {1}" -f $e.Extent.StartLineNumber, $e.Message)
            }
        }
        else {
            Write-Host "  [OK] $($f.Name)"
        }
    }

    if ($failed.Count -gt 0) {
        throw ("PowerShell 構文チェック失敗: " + (($failed | ForEach-Object { $_.Name }) -join ', '))
    }
}

# ---------------------------------------------------------------------------
# [2/3] プロジェクト検出 (固定パスなし。ビルド成果物 / VCS ディレクトリは除外)
# ---------------------------------------------------------------------------
function Find-RepoFiles {
    param(
        [string]$Root,
        [string[]]$IncludePatterns
    )

    $all = @(Get-ChildItem -Path $Root -Recurse -File -Include $IncludePatterns -ErrorAction SilentlyContinue)
    $sep = [System.IO.Path]::DirectorySeparatorChar
    return @($all | Where-Object {
            $full = $_.FullName.Replace($sep, '/')
            $excluded = $false
            foreach ($d in $script:ExcludeDirNames) {
                if ($full -like "*/$d/*") { $excluded = $true; break }
            }
            -not $excluded
        })
}

function Get-RelativePath {
    param([string]$Path, [string]$Root)

    $full = [System.IO.Path]::GetFullPath($Path)
    $rootFull = [System.IO.Path]::GetFullPath($Root)
    if (-not $rootFull.EndsWith([System.IO.Path]::DirectorySeparatorChar)) {
        $rootFull += [System.IO.Path]::DirectorySeparatorChar
    }
    if ($full.StartsWith($rootFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $full.Substring($rootFull.Length)
    }
    return $full
}

# ---------------------------------------------------------------------------
# [3/3] dotnet restore / build / test
# ---------------------------------------------------------------------------
function Assert-DotNet {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'dotnet CLI が見つかりません。.NET SDK をインストールしてください (SDK 方針は docs/BUILD_GUIDE.md セクション 4)。'
    }
}

function Invoke-DotNet {
    param(
        [string[]]$Arguments,
        [string]$What
    )

    Write-Host "  > dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $What が失敗しました (exit $LASTEXITCODE): dotnet $($Arguments -join ' ')"
    }
}

# ===========================================================================
# メイン
# ===========================================================================

Write-Host '=== VELOCIX build/test (scripts/build.ps1) ==='
Write-Host "RepoRoot     : $RepoRoot"
Write-Host "Configuration: $Configuration"
if ($SkipTests) { Write-Host 'Tests        : skipped (-SkipTests)' }

Write-Host ''
Write-Host '=== [1/3] PowerShell 構文チェック (scripts/*.ps1, 静的パース) ==='
Invoke-ScriptSyntaxCheck -Root $RepoRoot

Write-Host ''
Write-Host '=== [2/3] プロジェクト検出 ==='
$solutions = @(Find-RepoFiles -Root $RepoRoot -IncludePatterns @('*.sln', '*.slnx'))
$dotnetProjects = @(Find-RepoFiles -Root $RepoRoot -IncludePatterns @('*.csproj', '*.fsproj'))

if ($solutions.Count -gt 0) {
    Write-Host "ソリューション ($($solutions.Count)):"
    foreach ($s in $solutions) {
        Write-Host "  - $(Get-RelativePath $s.FullName $RepoRoot)"
    }

    Write-Host ''
    Write-Host '=== [3/3] restore / build / test ==='
    Assert-DotNet
    Write-Host "  SDK: $(dotnet --version)"

    foreach ($s in $solutions) {
        $rel = Get-RelativePath $s.FullName $RepoRoot
        Write-Host ''
        Write-Host "--- Solution: $rel ---"
        Invoke-DotNet -Arguments @('restore', $s.FullName) -What "restore ($rel)"
        Invoke-DotNet -Arguments @('build', $s.FullName, '-c', $Configuration, '--no-restore') -What "build ($rel)"
        if (-not $SkipTests) {
            Invoke-DotNet -Arguments @('test', $s.FullName, '-c', $Configuration, '--no-build') -What "test ($rel)"
        }
        else {
            Write-Host '  (tests skipped: -SkipTests)'
        }
    }
}
elseif ($dotnetProjects.Count -gt 0) {
    Write-Host ".sln / .slnx が見つかりません。dotnet プロジェクト ($($dotnetProjects.Count)) を個別にビルドします:"
    foreach ($p in $dotnetProjects) {
        Write-Host "  - $(Get-RelativePath $p.FullName $RepoRoot)"
    }
    Write-Host '  [!] ソリューション ファイルが無いためテスト検出はスキップします。'
    Write-Host '      各テスト プロジェクトは個別に dotnet test を実行してください。'

    Write-Host ''
    Write-Host '=== [3/3] restore / build ==='
    Assert-DotNet
    Write-Host "  SDK: $(dotnet --version)"

    foreach ($p in $dotnetProjects) {
        $rel = Get-RelativePath $p.FullName $RepoRoot
        Write-Host ''
        Write-Host "--- Project: $rel ---"
        Invoke-DotNet -Arguments @('restore', $p.FullName) -What "restore ($rel)"
        Invoke-DotNet -Arguments @('build', $p.FullName, '-c', $Configuration, '--no-restore') -What "build ($rel)"
    }
}
else {
    $vcxProjects = @(Find-RepoFiles -Root $RepoRoot -IncludePatterns @('*.vcxproj'))
    if ($vcxProjects.Count -gt 0) {
        throw (
            "C++ プロジェクト (.vcxproj) のみを検出し、dotnet プロジェクトがありません。`n" +
            "build.ps1 は dotnet CLI でビルド可能なプロジェクトのみ扱います。`n" +
            'Msbuild/Vsbuild への拡張が必要です (docs/BUILD_GUIDE.md セクション 4「既知の制限」)。'
        )
    }

    Write-Host '.sln / .slnx / .csproj / .fsproj / .vcxproj いずれも検出されませんでした — ビルド対象なし (no-op)。'
    Write-Host '注: リポジトリには現在 MultiLAN.sln (ソース 5 + テスト 4 プロジェクト) があります — 未検出の場合は実行ルート / リポジトリの状態を確認してください。'
    Write-Host '検出は動的方式 (固定パスなし) なので、ソリューションが追加されれば本スクリプトと CI は自動的にビルド/テストを開始します。'
    Write-Host ''
    Write-Host 'RESULT: NO_PROJECTS (成功扱い。実機帯域検証は対象外 — docs/BUILD_GUIDE.md セクション 3)'
    exit 0
}

Write-Host ''
Write-Host 'RESULT: OK'
exit 0