<#
.SYNOPSIS
    VELOCIX — リリースマニフェストの静的検証（読み取り専用・VELO-9）

.DESCRIPTION
    installer/release-manifest.json（配布構成・設定の初期値・インストール/
    アンインストール範囲・安全フラグ・将来ゲートの機械可読 SSOT）を、
    リポジトリの実物と突き合わせて検証する。設計の正本は
    docs/RELEASE_AND_INSTALL.md。

    検証内容（デフォルト = 静的チェックのみ・リポジトリへ一切の変更なし）:
      - マニフェストの構造（manifestVersion / product / target / components /
        service / ipc / configDefaults / paths / uninstall / safety / futureGates）
      - 配布対象ファイル一覧（components[].requiredFiles が宣言されていること）
      - 設定の初期値（configDefaults ↔ src/MultiLAN.Service/appsettings.json の
        双方向深比較。appsettings を変えたらマニフェストの更新が必須になる）
      - サービス名 / IPC パイプ名・プロトコルバージョン・サイズ上限 ↔
        コード定数（MultiLANServiceOptions.DefaultServiceName /
        IpcProtocol.DefaultPipeName 等）の一致
      - アンインストール時の保持／削除範囲（削除は installRoot/startMenuRoot 配下のみ、
        保持は programDataRoot/userLocalRoot 配下のみ、neverTouch は必須、
        絶対パス・".." は禁止）
      - 安全フラグ（ネットワーク設定変更なし / セキュリティ機能無効化なし /
        ドライバー導入なし / インバウンドポート開放なし / インストールは昇格必須 /
        コンソールモードは管理者不要 false に固定）
      - 将来ゲート（署名 G1 / 実機サービス登録 G2 / WFP G3 / MSI G4）が
        requiresApproval=true で宣言されていること
      - G1 コード署名方針（signing セクション: 対象網羅 / *.sys 除外 pin /
        タイムスタンプ必須 / verifiedSignedArtifacts=false pin / CI 成果物名の
        'unsigned' 必須 + ワークフロー突合 fail-closed / G1 ゲート整合 —
        VELO-94 / docs/adr/0017-code-signing-policy-g1.md）。
        これは「方針宣言の静的整合」であり実署名の証明ではない（G1-b は未着手）。

    -CheckPublishOutput 指定時のみ追加で実行する（ビルド成果物を書き込むが、
    ソース・ネットワーク・サービス登録には一切の変更を加えない）:
      - 各コンポーネントを dotnet publish（-r win-x64 --self-contained false =
        manifest の target と同じ Windows x64 framework-dependent 形状）で
        一時ディレクトリへパブリッシュし、requiredFiles が実物に存在することと
        runtimeconfig.json の frameworks に宣言 runtime が含まれることを確認。

    以下は本スクリプトの成功条件に含めない（実機ゲート。docs/RELEASE_AND_INSTALL.md
    セクション 8 参照）:
      - 実 MSI のビルド・インストール・アンインストール（ゲート G4 — 未実装）。
      - Windows サービスの SCM 登録・開始/停止/復旧・Event Log・パイプ ACL 強制（G2）。
      - コード署名（G1）・WFP ドライバー（G3）。

.PARAMETER RepoRoot
    リポジトリ ルート ディレクトリ。既定は本スクリプトの親ディレクトリ（scripts/..）。

.PARAMETER ManifestPath
    リリースマニフェストのパス。既定は <RepoRoot>/installer/release-manifest.json。

.PARAMETER CheckPublishOutput
    各コンポーネントを publish して配布ファイル一覧を実物検証する（Windows CI で
    実行する「パッケージ構成検査」。一時ディレクトリへ成果物を書き込む）。

.PARAMETER PublishOutputRoot
    publish 成果物の出力ルート。既定はシステム一時目录下の一意ディレクトリ
    （実行後に削除）。明示した場合は <root>/<component.id> へ出力し、実行後も残す。
    いずれかの <component.id> に既存の内容があるとき、または別の実行が同じ <root> を
    使用中のときは、他の出力を検査対象に混ぜないよう、全コンポーネントを新しい <root>/run-<日時>-<乱数>/<component.id> へ
    出力する。既存のファイルは変更も削除もしない。
    使用中の印は <root>/.velocix-publish.lock（終了時に削除）。強制終了で残った場合も
    run-… へ出力するだけで、検査は続けられる。

.EXAMPLE
    .\scripts\verify-release-manifest.ps1
    静的チェックのみ（macOS/Linux/Windows どの OS でも可・読み取り専用）。

.EXAMPLE
    .\scripts\verify-release-manifest.ps1 -CheckPublishOutput
    静的チェック + publish 成果物のファイル一覧検証（CI: windows-ci.yml）。

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-9)
    必要環境: PowerShell 5.1 以上（7 推奨）。-CheckPublishOutput には .NET 10 SDK。
    終了コード: 0 = 全チェック合格 / 1 = error 指摘あり。
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
#>

[CmdletBinding()]
param(
    [string]$RepoRoot,

    [string]$ManifestPath,

    [switch]$CheckPublishOutput,

    [string]$PublishOutputRoot
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixReleaseManifest.ps1')

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
if (-not (Test-Path -LiteralPath $RepoRoot -PathType Container)) {
    throw "RepoRoot が存在しません: $RepoRoot"
}
if (-not $ManifestPath) {
    $ManifestPath = Join-Path $RepoRoot 'installer/release-manifest.json'
}

Write-Host '=== VELOCIX リリースマニフェスト検証（読み取り専用）===' -ForegroundColor Cyan
Write-Host "  RepoRoot: $RepoRoot"
Write-Host "  Manifest: $ManifestPath"

# ---------------------------------------------------------------------------
# [1/2] 静的チェック（マニフェスト <-> リポジトリ実物）
# ---------------------------------------------------------------------------
$manifest = Read-ReleaseManifestJson -ManifestPath $ManifestPath
$findings = @(Test-ReleaseManifest -Manifest $manifest -RepoRoot $RepoRoot)

# 製品バージョン同期（manifest ↔ Directory.Build.props）+ WiX MSI 同一性
# （manifest ↔ installer/wix/*.wixproj）の静的検証（VELO-22 / ゲート G4）。
$findings += @(Test-PackagingConsistency -Manifest $manifest -RepoRoot $RepoRoot)

# インストール時 .NET ランタイム存在検出の認可 ↔ manifest（packaging.runtimePrerequisite）の
# 静的整合（VELO-48 / ゲート G4 残項目）。実機での検出動作は G2（本検査は認可の静的整合のみ）。
$findings += @(Test-InstallerRuntimeCheck -Manifest $manifest -RepoRoot $RepoRoot)

# G1 コード署名方針（manifest signing セクション ↔ リポジトリ実物 ↔ CI ワークフロー）の
# 静的整合（VELO-94 / docs/adr/0017-code-signing-policy-g1.md）。これは「方針宣言の静的整合」
# であり実署名の証明ではない（実署名 + 実機検証は G1-b — 未着手・BLOCKED）。ビルド済み MSI の
# 実際の Authenticode 状態検査は scripts/inspect-msi.ps1（Windows 専用）が別途行う。
$findings += @(Test-SigningPolicy -Manifest $manifest -RepoRoot $RepoRoot)

# ---------------------------------------------------------------------------
# [2/2] （任意）publish 成果物のパッケージ構成検査
# ---------------------------------------------------------------------------
$publishFindings = @()
$publishRootCreated = $false
$publishRootLock = $null
if ($CheckPublishOutput) {
    # 使用権の取得から検査終了までのどこで例外が起きても、finally で解放する。
    try {
        if (-not $PublishOutputRoot) {
            $PublishOutputRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-pkgcheck-' + [guid]::NewGuid().ToString('N'))
            $publishRootCreated = $true
        }
        else {
            # requiredFiles は今回の publish が生成したファイルだけで判定する（VELO-138）。
            # 既存の出力に重ねると、過去にしか生成されなかったファイルが欠落を隠す。
            # .NET API はカレントディレクトリが PowerShell と異なるため、絶対パスにする。
            $PublishOutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishOutputRoot)
            New-Item -ItemType Directory -Path $PublishOutputRoot -Force | Out-Null

            # 空き判定の前に <root> の使用権を取り、検査終了まで保持する。CreateNew は
            # 「存在しなければ作成」が不可分なので、同時に取得できるのは 1 実行だけ。
            # 取得できない理由が何であっても、共有しない専用ディレクトリへ切り替える。
            $lockPath = Join-Path $PublishOutputRoot '.velocix-publish.lock'
            try {
                $publishRootLock = New-Object System.IO.FileStream($lockPath, [System.IO.FileMode]::CreateNew,
                    [System.IO.FileAccess]::Write, [System.IO.FileShare]::None, 1, [System.IO.FileOptions]::DeleteOnClose)
            }
            catch {
                Write-Verbose "出力先の使用権を取得できません: $($_.Exception.Message)"
            }

            # 使用権がない場合は必ず切り替えるため、既存の出力は調べない。
            $occupied = @()
            if ($null -ne $publishRootLock) {
                $occupied = @(@($manifest.components) | ForEach-Object { [string]$_.id } |
                    Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
                    Where-Object {
                        $existing = Join-Path $PublishOutputRoot $_
                        (Test-Path -LiteralPath $existing) -and
                            (-not (Test-Path -LiteralPath $existing -PathType Container) -or
                                @(Get-ChildItem -LiteralPath $existing -Force).Count -gt 0)
                    })
            }
            if ($null -eq $publishRootLock -or $occupied.Count -gt 0) {
                $reason = if ($null -eq $publishRootLock) { "出力先を使用中の実行があるか、$lockPath が残っています" }
                else { "既存の出力があります（$($occupied -join ', ')）" }
                $runName = 'run-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [guid]::NewGuid().ToString('N').Substring(0, 8)
                $PublishOutputRoot = Join-Path $PublishOutputRoot $runName
                Write-Host ''
                Write-Host "  [!!] $reason。既存ファイルは変更せず、新しいディレクトリへ出力します: $PublishOutputRoot" -ForegroundColor Yellow
            }
        }

        Write-Host ''
        Write-Host '--- publish パッケージ構成検査（dotnet publish → requiredFiles 照合）---' -ForegroundColor Cyan

        foreach ($component in @($manifest.components)) {
            $componentId = [string]$component.id
            if ([string]::IsNullOrWhiteSpace($component.project)) {
                # project 不在は静的チェック（Test-ReleaseManifest）が error として報告する。
                continue
            }
            $projectPath = Join-Path $RepoRoot ($component.project.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
            $outDir = Join-Path $PublishOutputRoot $componentId

            Write-Host "  [..] publish $componentId (win-x64, framework-dependent) → $outDir"
            # 配布対象は Windows 11 x64 + framework-dependent（manifest の target）。
            # RID 指定 publish にすることで .exe エントリポイントを含む Windows 形状の
            # 成果物を検証する（macOS/Linux 上でも win-x64 向けに publish できる）。
            dotnet publish $projectPath -c Release -r win-x64 --self-contained false -o $outDir --nologo
            if ($LASTEXITCODE -ne 0) {
                $publishFindings += [pscustomobject]@{
                    Level = 'error'; Check = "publish:$componentId"
                    Message = "dotnet publish が失敗しました (exit $LASTEXITCODE): $($component.project)"
                }
                Write-Host "  [NG] $componentId — publish 失敗" -ForegroundColor Red
                continue
            }

            $missing = @(Get-MissingPublishFiles -RequiredFiles @($component.requiredFiles) -OutputDir $outDir)
            foreach ($m in $missing) {
                $publishFindings += [pscustomobject]@{
                    Level = 'error'; Check = "publish:$componentId"
                    Message = "必須ファイルが publish 成果物に存在しません: $m"
                }
            }

            $runtimeConfigPath = Join-Path $outDir ([string]$component.assemblyName + '.runtimeconfig.json')
            $frameworks = @(Get-RuntimeConfigFrameworks -RuntimeConfigPath $runtimeConfigPath)
            if ($frameworks.Count -eq 0) {
                $publishFindings += [pscustomobject]@{
                    Level = 'error'; Check = "publish:$componentId"
                    Message = "runtimeconfig.json を検出/パースできません: $runtimeConfigPath"
                }
            }
            elseif (-not ($frameworks | Where-Object { $_ -ieq [string]$component.runtime })) {
                $publishFindings += [pscustomobject]@{
                    Level = 'error'; Check = "publish:$componentId"
                    Message = "runtimeconfig.json の frameworks ($($frameworks -join ', ')) に宣言 runtime '$($component.runtime)' がありません"
                }
            }

            # publish 成果物のアセンブリバージョン ↔ manifest.product.version（VELO-22 / G4）。
            # <assemblyName>.dll のメタデータをリフレクションで読む（ロード/実行はしない）。
            $mainDll = Join-Path $outDir ([string]$component.assemblyName + '.dll')
            if (Test-Path -LiteralPath $mainDll -PathType Leaf) {
                try {
                    $asmVer = [System.Reflection.AssemblyName]::GetAssemblyName((Resolve-Path -LiteralPath $mainDll).ProviderPath).Version
                    $asmCore = ('{0}.{1}.{2}' -f $asmVer.Major, $asmVer.Minor, $asmVer.Build)
                    $expCore = (([string]$manifest.product.version) -split '[-+]')[0]
                    if ($asmCore -cne $expCore) {
                        $publishFindings += [pscustomobject]@{
                            Level = 'error'; Check = "publish:$componentId"
                            Message = "アセンブリバージョン ($asmCore) が manifest.product.version ($expCore) と不一致 — Directory.Build.props の同期を確認"
                        }
                    }
                }
                catch {
                    $publishFindings += [pscustomobject]@{
                        Level = 'error'; Check = "publish:$componentId"
                        Message = "アセンブリバージョンを読めませんでした: $mainDll ($($_.Exception.Message))"
                    }
                }
            }
            elseif ($missing -notcontains ([string]$component.assemblyName + '.dll')) {
                # requiredFiles に主 DLL の宣言がなくても、バージョン未確認のまま合格にしない。
                $publishFindings += [pscustomobject]@{
                    Level = 'error'; Check = "publish:$componentId"
                    Message = "主 DLL が publish 成果物に存在せず、アセンブリバージョンを確認できません: $mainDll"
                }
            }

            # 表示は、このコンポーネントに記録した error の有無と必ず一致させる。
            $componentErrors = @($publishFindings | Where-Object { $_.Level -eq 'error' -and $_.Check -eq "publish:$componentId" })
            if ($componentErrors.Count -eq 0) {
                Write-Host "  [OK] $componentId — requiredFiles $($component.requiredFiles.Count) ファイル + runtime '$($component.runtime)' + version $($manifest.product.version)" -ForegroundColor Green
            }
            else {
                Write-Host "  [NG] $componentId — error $($componentErrors.Count) 件（末尾の指摘一覧を参照）" -ForegroundColor Red
            }
        }
    }
    finally {
        if ($null -ne $publishRootLock) { $publishRootLock.Dispose() }
        if ($publishRootCreated -and (Test-Path -LiteralPath $PublishOutputRoot)) {
            Remove-Item -LiteralPath $PublishOutputRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

# ---------------------------------------------------------------------------
# 結果表示
# ---------------------------------------------------------------------------
$allFindings = @($findings) + @($publishFindings)
$errors = @($allFindings | Where-Object { $_.Level -eq 'error' })
$warnings = @($allFindings | Where-Object { $_.Level -eq 'warning' })

Write-Host ''
if ($allFindings.Count -eq 0) {
    Write-Host '  [OK] 指摘なし' -ForegroundColor Green
}
foreach ($f in $allFindings) {
    if ($f.Level -eq 'error') {
        Write-Host "  [NG] $($f.Check): $($f.Message)" -ForegroundColor Red
    }
    else {
        Write-Host "  [!!] $($f.Check): $($f.Message)" -ForegroundColor Yellow
    }
}

Write-Host ''
if ($errors.Count -eq 0) {
    Write-Host ("RESULT: PASS（error 0 / warning {0}）— マニフェストはリポジトリ実物と整合。" -f $warnings.Count) -ForegroundColor Green
    Write-Host '  注意: これは「マニフェストとリポジトリの静的整合」の合格であり、'
    Write-Host '  Windows 実機でのインストール成功・サービス登録・署名とは無関係（ゲート G1–G4 参照）。'
    exit 0
}
else {
    Write-Host ("RESULT: FAIL（error {0} / warning {1}）" -f $errors.Count, $warnings.Count) -ForegroundColor Red
    exit 1
}
