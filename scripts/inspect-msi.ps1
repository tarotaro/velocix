<#
.SYNOPSIS
    VELOCIX — ビルド済み MSI の静的レイアウト検査（Windows 専用・VELO-22 / ゲート G4）

.DESCRIPTION
    installer/wix が出力した MSI を Windows Installer データベースとして開き（読み取り専用）、
    テーブル内容を installer/release-manifest.json と突き合わせて検査する。
    インストールは一切行わない — MSI をデータベースとして静的に読むだけで、サービス登録・
    ファイル配置・ネットワーク変更・レジストリ変更・署名は発生しない。

    検査内容:
      - Property テーブル:
          * ProductName       = manifest.product.name
          * ProductVersion    = manifest.product.version（major.minor.patch）
          * Manufacturer      = manifest.packaging.manufacturer
          * UpgradeCode       = manifest.packaging.upgradeCode（ブレース/大小無視）
          * ProductCode       が存在し GUID であること
      - File テーブル:
          * manifest.components[].requiredFiles がすべて収録されていること
          * 禁止パターン（*.pdb / *Tests* / *.sys ドライバー / 受入スクリプト）が
            収録されていないこと（テスト成果物・ドライバー混入の検出）
      - ServiceInstall テーブル:
          * Name=manifest.service.serviceName、DisplayName=manifest.service.displayName、
            StartType=auto(2)、ServiceType=ownProcess(16)、StartName=NT AUTHORITY\LocalService
      - ServiceControl テーブル:
          * Name=manifest.service.serviceName の行が存在
      - LaunchCondition / RegLocator テーブル（インストール時 .NET ランタイム存在検出・VELO-48）:
          * RegLocator に baseKey\<versionKey> を Name=<versionValueName>（導入済みランタイムの
            完全バージョン）で読むエントリが存在（実インストーラーの登録形式 — sharedhost 等）
          * LaunchCondition に前方一致演算子 << "<major>." のメジャー系列一致条件が存在
            （最小バージョン契約。MSI 条件式に LIKE / % は無い — ICE03/WIX0204）
          * LaunchCondition に messageMustMention を全て含む検出メッセージ行が存在し、かつその
            Description が 255 文字以内（MSI 列制限 — ICE03/WIX1076）
            （未検出時にインストールを明確なエラーで停止する条件）

    これは「MSI ファイルレイアウトとサービス登録表の静的整合」であり、Windows 実機での
    インストール成功・サービスの実登録/開始/復旧・署名ではない（ゲート G1 署名 / G2 実機
    サービス登録 / docs/RELEASE_AND_INSTALL.md セクション 8）。CI はこの検査までを成功条件と
    する。

.PARAMETER MsiPath
    検査する MSI。省略時は installer/wix/bin/**/VELOCIX-*-x64.msi を探索する。

.PARAMETER RepoRoot
    リポジトリ ルート。既定は本スクリプトの親ディレクトリ（scripts/..）。

.PARAMETER ManifestPath
    リリースマニフェスト。既定は <RepoRoot>/installer/release-manifest.json。

.EXAMPLE
    pwsh -File scripts/inspect-msi.ps1
    既定の出力先から MSI を探索して検査（Windows 専用）。

.NOTES
    作成: Claude-mac (主任開発者 / 品質管理) / 2026-12-18 (VELO-22)
    必要環境: Windows + Windows Installer COM (WindowsInstaller.Installer)。
              Windows 以外では明確なメッセージで中断する（検査不能）。
    終了コード: 0 = 全チェック合格 / 1 = error 指摘あり / 2 = 検査不能（非 Windows / MSI 不在）。
    エンコーディング: UTF-8 (BOM なし) / LF。
#>

[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$RepoRoot,
    [string]$ManifestPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixReleaseManifest.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not $ManifestPath) { $ManifestPath = Join-Path $RepoRoot 'installer/release-manifest.json' }

# MSI の読み取りは Windows Installer COM に依存する（Windows 専用）。
# NOTE: $IsWindows は PowerShell の自動変数（読み取り専用）なので別名を使う。
$runningOnWindows = ($env:OS -eq 'Windows_NT') -or ($PSVersionTable.Platform -eq 'Win32NT')
if (-not $runningOnWindows) {
    Write-Host 'inspect-msi: Windows 以外では MSI データベースを開けません（検査不能）。' -ForegroundColor Yellow
    Write-Host '  この検査は Windows CI（windows-ci.yml）で実行される。'
    exit 2
}

if (-not $MsiPath) {
    $searchRoot = Join-Path $RepoRoot 'installer/wix/bin'
    if (Test-Path -LiteralPath $searchRoot) {
        # 命名規則（VELOCIX-*-x64.msi）を優先し、無ければ任意の *.msi にフォールバック。
        $found = @(Get-ChildItem -LiteralPath $searchRoot -Recurse -File -Filter 'VELOCIX-*-x64.msi' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending)
        if ($found.Count -eq 0) {
            $found = @(Get-ChildItem -LiteralPath $searchRoot -Recurse -File -Filter '*.msi' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending)
        }
        if ($found.Count -gt 0) { $MsiPath = $found[0].FullName }
    }
}
if (-not $MsiPath -or -not (Test-Path -LiteralPath $MsiPath -PathType Leaf)) {
    Write-Host "inspect-msi: MSI が見つかりません（先に installer/wix をビルドすること）: $MsiPath" -ForegroundColor Red
    exit 2
}

Write-Host '=== VELOCIX MSI 静的レイアウト検査（読み取り専用）===' -ForegroundColor Cyan
Write-Host "  MSI     : $MsiPath"
Write-Host "  Manifest: $ManifestPath"

$manifest = Read-ReleaseManifestJson -ManifestPath $ManifestPath

$findings = New-Object System.Collections.ArrayList
function Add-Finding {
    param([string]$Level, [string]$Check, [string]$Message)
    [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
}

# WindowsInstaller COM は PowerShell から直接呼ぶとパラメーター付きプロパティ
# （Record.StringData(i)）や一部メソッドが pwsh 7 で解決できないことがあるため、
# リフレクション（InvokeMember）で呼ぶ（5.1 / 7 の両方で確実）。
function Invoke-ComMethod {
    param($Object, [string]$Name, [object[]]$Arguments = @())
    return $Object.GetType().InvokeMember(
        $Name, [System.Reflection.BindingFlags]::InvokeMethod, $null, $Object, $Arguments)
}
function Get-ComProperty {
    param($Object, [string]$Name, [object[]]$Arguments = @())
    return $Object.GetType().InvokeMember(
        $Name, [System.Reflection.BindingFlags]::GetProperty, $null, $Object, $Arguments)
}

# --- MSI データベースを読み取り専用で開く --------------------------------------
$installer = $null
$db = $null
try {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    # msiOpenDatabaseModeReadOnly = 0
    $db = Invoke-ComMethod -Object $installer -Name 'OpenDatabase' -Arguments @($MsiPath, 0)
}
catch {
    Write-Host "inspect-msi: MSI を開けませんでした: $($_.Exception.Message)" -ForegroundColor Red
    exit 2
}

function Invoke-MsiQuery {
    param([Parameter(Mandatory)]$Database, [Parameter(Mandatory)][string]$Query, [int]$Columns)
    $rows = @()
    $view = Invoke-ComMethod -Object $Database -Name 'OpenView' -Arguments @($Query)
    [void](Invoke-ComMethod -Object $view -Name 'Execute' -Arguments @())
    while ($true) {
        $rec = Invoke-ComMethod -Object $view -Name 'Fetch' -Arguments @()
        if ($null -eq $rec) { break }
        $row = @()
        for ($i = 1; $i -le $Columns; $i++) {
            try { $row += [string](Get-ComProperty -Object $rec -Name 'StringData' -Arguments @([int]$i)) }
            catch { $row += '' }
        }
        $rows += , $row
    }
    # 単一行のアンラップ防止（呼び出し側は常に配列を前提）。
    return , $rows
}

function Test-MsiTableExists {
    param($Database, [string]$Table)
    $r = Invoke-MsiQuery -Database $Database -Query ("SELECT ``Name`` FROM ``_Tables`` WHERE ``Name``='{0}'" -f $Table) -Columns 1
    return ($r.Count -gt 0)
}

try {
    # --- Property テーブル -----------------------------------------------------
    $props = @{}
    foreach ($row in (Invoke-MsiQuery -Database $db -Query 'SELECT `Property`,`Value` FROM `Property`' -Columns 2)) {
        $props[$row[0]] = $row[1]
    }

    $expectedName = [string]$manifest.product.name
    $expectedVersion = [string]$manifest.product.version
    $expectedManufacturer = [string]$manifest.packaging.manufacturer
    $expectedUpgrade = [string]$manifest.packaging.upgradeCode

    if ([string]$props['ProductName'] -cne $expectedName) {
        Add-Finding 'error' 'msi-product-name' "ProductName が manifest と不一致: msi='$($props['ProductName'])' / manifest='$expectedName'"
    }

    # ProductVersion は major.minor.patch で比較（MSI は 4 桁まで持ちうる）。
    $msiVersion = [string]$props['ProductVersion']
    $msiVerCore = ($msiVersion -split '\.')[0..2] -join '.'
    $expVerCore = ($expectedVersion -split '[-+]')[0]
    if ($msiVerCore -cne $expVerCore) {
        Add-Finding 'error' 'msi-product-version' "ProductVersion が manifest と不一致: msi='$msiVersion' / manifest='$expectedVersion'"
    }

    if ($expectedManufacturer -and [string]$props['Manufacturer'] -cne $expectedManufacturer) {
        Add-Finding 'error' 'msi-manufacturer' "Manufacturer が manifest と不一致: msi='$($props['Manufacturer'])' / manifest='$expectedManufacturer'"
    }

    function Format-Guid { param([string]$G) return ($G -replace '[{}]', '').Trim().ToUpperInvariant() }
    if (-not $props.ContainsKey('UpgradeCode') -or [string]::IsNullOrWhiteSpace($props['UpgradeCode'])) {
        Add-Finding 'error' 'msi-upgrade-code' 'UpgradeCode が MSI に存在しません（メジャーアップグレードの同一性が担保できない）'
    }
    elseif ($expectedUpgrade -and (Format-Guid $props['UpgradeCode']) -ne (Format-Guid $expectedUpgrade)) {
        Add-Finding 'error' 'msi-upgrade-code' "UpgradeCode が manifest.packaging.upgradeCode と不一致: msi='$($props['UpgradeCode'])' / manifest='$expectedUpgrade'"
    }

    if (-not $props.ContainsKey('ProductCode') -or $props['ProductCode'] -notmatch '^\{?[0-9A-Fa-f-]{36}\}?$') {
        Add-Finding 'error' 'msi-product-code' "ProductCode が存在しない/GUID ではありません: '$($props['ProductCode'])'"
    }

    # --- File テーブル ---------------------------------------------------------
    # FileName は "short|long"（long が無ければ short のみ）。long を採用する。
    $fileNames = @()
    foreach ($row in (Invoke-MsiQuery -Database $db -Query 'SELECT `FileName` FROM `File`' -Columns 1)) {
        $fn = [string]$row[0]
        if ($fn -match '\|') { $fn = ($fn -split '\|')[-1] }
        if (-not [string]::IsNullOrWhiteSpace($fn)) { $fileNames += $fn }
    }
    Write-Host "  File テーブル: $($fileNames.Count) ファイル"

    $requiredAll = @()
    foreach ($c in @($manifest.components)) {
        foreach ($rf in @($c.requiredFiles)) {
            if (-not [string]::IsNullOrWhiteSpace($rf)) { $requiredAll += [string]$rf }
        }
    }
    $requiredAll = $requiredAll | Select-Object -Unique
    foreach ($req in $requiredAll) {
        $hit = @($fileNames | Where-Object { $_.Equals($req, [StringComparison]::OrdinalIgnoreCase) })
        if ($hit.Count -eq 0) {
            Add-Finding 'error' 'msi-file-required' "必須ファイルが MSI File テーブルにありません: $req"
        }
    }

    # 禁止パターン（テスト成果物・ドライバー・デバッグシンボル・受入スクリプトの混入検出）。
    $forbidden = @(
        @{ Pattern = '\.pdb$'; Label = 'デバッグシンボル (*.pdb)' },
        @{ Pattern = '\.sys$'; Label = 'カーネルドライバー (*.sys)' },
        @{ Pattern = 'Tests?\.dll$'; Label = 'テストアセンブリ (*Test(s).dll)' },
        @{ Pattern = '^accept-.*\.ps1$'; Label = '受入スクリプト (accept-*.ps1)' },
        @{ Pattern = 'xunit|nunit|testhost'; Label = 'テストランナー' }
    )
    foreach ($fn in $fileNames) {
        foreach ($f in $forbidden) {
            if ($fn -imatch $f.Pattern) {
                Add-Finding 'error' 'msi-file-forbidden' "禁止ファイルが MSI に収録されています: $fn（$($f.Label)）"
            }
        }
    }

    # --- ServiceInstall テーブル ----------------------------------------------
    $expectedService = [string]$manifest.service.serviceName
    $expectedDisplay = [string]$manifest.service.displayName
    if (-not (Test-MsiTableExists -Database $db -Table 'ServiceInstall')) {
        Add-Finding 'error' 'msi-service-install' 'ServiceInstall テーブルがありません（サービスが宣言されていない）'
    }
    else {
        # ServiceInstall テーブル列（Microsoft 仕様）: ServiceInstall(主キー), Name, DisplayName,
        #   ServiceType, StartType, ErrorControl, LoadOrderGroup, Dependencies, StartName, Password,
        #   Arguments, Component_, Description。以下は名前付き列で SELECT する（順序非依存）。
        $svcRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Name`,`DisplayName`,`ServiceType`,`StartType`,`StartName` FROM `ServiceInstall`' -Columns 5
        $svc = @($svcRows | Where-Object { $_[0] -eq $expectedService })
        if ($svc.Count -eq 0) {
            Add-Finding 'error' 'msi-service-install' "ServiceInstall に Name='$expectedService' の行がありません（実在: $(@($svcRows | ForEach-Object { $_[0] }) -join ', ')）"
        }
        else {
            $r = $svc[0]
            if ([string]$r[1] -cne $expectedDisplay) {
                Add-Finding 'error' 'msi-service-install' "service DisplayName が manifest と不一致: msi='$($r[1])' / manifest='$expectedDisplay'"
            }
            # ServiceType ownProcess = 16, StartType auto = 2
            if ([string]$r[2] -ne '16') {
                Add-Finding 'error' 'msi-service-install' "service ServiceType が ownProcess(16) ではありません: '$($r[2])'"
            }
            if ([string]$r[3] -ne '2') {
                Add-Finding 'error' 'msi-service-install' "service StartType が auto(2) ではありません: '$($r[3])'"
            }
            if ([string]$r[4] -notmatch 'LocalService') {
                Add-Finding 'error' 'msi-service-install' "service StartName が LocalService ではありません: '$($r[4])'"
            }
        }
    }

    # --- ServiceControl テーブル ----------------------------------------------
    if (-not (Test-MsiTableExists -Database $db -Table 'ServiceControl')) {
        Add-Finding 'error' 'msi-service-control' 'ServiceControl テーブルがありません（サービスの開始/停止/削除が宣言されていない）'
    }
    else {
        $ctrlRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Name` FROM `ServiceControl`' -Columns 1
        $ctrl = @($ctrlRows | Where-Object { $_[0] -eq $expectedService })
        if ($ctrl.Count -eq 0) {
            Add-Finding 'error' 'msi-service-control' "ServiceControl に Name='$expectedService' の行がありません"
        }
    }

    # --- LaunchCondition / RegLocator（インストール時 .NET ランタイム存在検出・VELO-48）-----
    # manifest.packaging.runtimePrerequisite の宣言が、ビルド済み MSI の RegLocator（RegistrySearch）
    # と LaunchCondition（未検出時の停止条件 + メッセージ）として実在するかを検査する。これは
    # 「認可が MSI テーブルに landed したか」の静的整合であり、Windows 実機での実際の検出/
    # ブロック/許可の動作ではない（ゲート G2 — docs/RELEASE_AND_INSTALL.md セクション 8）。
    $rp = $manifest.packaging.runtimePrerequisite
    if ($null -eq $rp) {
        Add-Finding 'error' 'msi-runtime-check' 'manifest.packaging.runtimePrerequisite が未宣言（インストール時ランタイム検出の SSOT が無い — VELO-48）'
    }
    else {
        $rpMentions = @($rp.messageMustMention | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        $rpBaseKey = ([string]$rp.registryBaseKey).TrimEnd('\')
        $rpVersionKey = ([string]$rp.versionKey).Trim()
        $rpVersionValue = ([string]$rp.versionValueName).Trim()
        $rpMinVer = ([string]$rp.minimumVersion).Trim()
        $rpMajor = [regex]::Match($rpMinVer, '^\s*(\d+)')

        # RegLocator: baseKey\<versionKey> を Name=<versionValueName>（導入済みランタイムの
        # 完全バージョン値 — 実インストーラーが書く sharedhost の "Version" 等）で読むエントリ。
        if (-not (Test-MsiTableExists -Database $db -Table 'RegLocator')) {
            Add-Finding 'error' 'msi-runtime-check' 'RegLocator テーブルがありません（ランタイム検出の RegistrySearch が MSI に収録されていない）'
        }
        else {
            $regRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Key`,`Name` FROM `RegLocator`' -Columns 2
            $expectedKey = $rpBaseKey + '\' + $rpVersionKey
            $hit = @($regRows | Where-Object {
                ([string]$_[0]).TrimEnd('\').Equals($expectedKey, [StringComparison]::OrdinalIgnoreCase) -and
                ([string]$_[1]).Equals($rpVersionValue, [StringComparison]::OrdinalIgnoreCase)
            })
            if ($hit.Count -eq 0) {
                Add-Finding 'error' 'msi-runtime-check' "RegLocator に '$expectedKey' を Name='$rpVersionValue'（導入済みランタイムバージョン）で読む検出エントリがありません"
            }
        }

        # LaunchCondition: messageMustMention を全て含む検出メッセージ行が存在し、かつ
        #   a) メッセージが 255 文字以内（MSI LaunchCondition.Description 列制限 — ICE03/WIX1076）
        #   b) 条件に前方一致演算子 << "<major>." のメジャー系列一致がある（最小バージョン契約）。
        if (-not (Test-MsiTableExists -Database $db -Table 'LaunchCondition')) {
            Add-Finding 'error' 'msi-runtime-check' 'LaunchCondition テーブルがありません（未検出時にインストールを停止する条件が無い）'
        }
        else {
            $lcRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Condition`,`Description` FROM `LaunchCondition`' -Columns 2
            $runtimeLc = @($lcRows | Where-Object {
                $desc = [string]$_[1]
                $all = $true
                foreach ($t in $rpMentions) { if ($desc -notmatch [regex]::Escape([string]$t)) { $all = $false; break } }
                $all -and ($rpMentions.Count -gt 0)
            })
            if ($runtimeLc.Count -eq 0) {
                Add-Finding 'error' 'msi-runtime-check' "LaunchCondition に messageMustMention（$($rpMentions -join ', ')）を全て含むランタイム検出メッセージ行がありません"
            }
            else {
                foreach ($row in $runtimeLc) {
                    $desc = [string]$row[1]
                    if ($desc.Length -gt 255) {
                        Add-Finding 'error' 'msi-runtime-check' "LaunchCondition のメッセージが 255 文字を超えています（$($desc.Length) 文字）— MSI Description 列制限（ICE03/WIX1076）で切り詰まり、利用者向けエラーが欠けうる"
                    }
                    if ($rpMajor.Success) {
                        # MSI 条件式の前方一致（substring）演算子 << "<major>."（LIKE / % は
                        # MSI 条件式に存在しない — 使えばビルド時 ICE03/WIX0204 失敗）。
                        $startsWithPattern = '<<\s*"' + $rpMajor.Groups[1].Value + '\."'
                        if (([string]$row[0]) -notmatch $startsWithPattern) {
                            Add-Finding 'error' 'msi-runtime-check' ("LaunchCondition に '$($rpMajor.Groups[1].Value).' の前方一致（MSI substring 演算子 <<）がありません（最小バージョン契約）: '$([string]$row[0])'")
                        }
                    }
                }
            }
        }
    }
}
finally {
    # COM オブジェクトの解放。
    if ($null -ne $db) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($db) }
    if ($null -ne $installer) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) }
}

# --- 結果 -------------------------------------------------------------------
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
    Write-Host ("RESULT: PASS（error 0 / warning {0}）— MSI レイアウトとサービス登録表は manifest と整合。" -f $warnings.Count) -ForegroundColor Green
    Write-Host '  注意: これは MSI の静的整合であり、Windows 実機でのインストール成功・サービス実登録・署名ではない（ゲート G1/G2）。'
    exit 0
}
else {
    Write-Host ("RESULT: FAIL（error {0} / warning {1}）" -f $errors.Count, $warnings.Count) -ForegroundColor Red
    exit 1
}
