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
      - Directory / CreateFolder / MsiLockPermissionsEx テーブル（VELO-98）:
          * manifest.service.logDirectory.path のディレクトリが作成され、その DACL が
            manifest.service.logDirectory.sddl と一致すること
      - Wix4NetFxDotNetCheck / CustomAction / Binary / シーケンス / LaunchCondition テーブル
        （インストール時 .NET ランタイム存在検出・VELO-48 / VELO-68 改修）:
          * Wix4NetFxDotNetCheck に manifest checks[] 各フレームワークの検査行が存在
            （RuntimeType=framework 名 / Platform / Version / RollForward / 結果プロパティ —
            hostfxr ベースの NetCoreCheck.exe を実行する Netfx 拡張 CA の入力）
          * CustomAction に Netfx 拡張の共有 CA（Wix4NetFxDotNetCompatibilityCheck_X64）が
            存在し、Binary に CA 本体（netfxca.dll）と NetCoreCheck.exe（Wix4NetCheck_x64）が
            収録されている
          * InstallExecuteSequence / InstallUISequence の両方で CA が LaunchConditions より前に
            scheduling されている（ゲート評価前に検査結果プロパティが設定される）
          * LaunchCondition に messageMustMention を全て含む検出メッセージ行が存在し、かつその
            Description が 255 文字以内（MSI 列制限 — ICE03/WIX1076）、条件が全結果プロパティの
            "= 0" を要求し、Installed と結果プロパティ以外のプロパティを参照しない
            （レビュー P1/P2 — stale レジストリマーカー / msiexec 外部プロパティの遮断）
      - Authenticode 署名状態（VELO-94 / ゲート G1 方針の静的強制 — ADR 0017）:
          * manifest signing.verifiedSignedArtifacts = false の間（現状は常に pin）、
            ビルド済み MSI の Get-AuthenticodeSignature の状態が NotSigned こと
            （Test-MSISignatureState — 純粋関数は任意 OS でユニットテスト済み）。
            未署名 MSI の「署名済み」振る舞いと、意図せず署名/改変された MSI の
            CI 成果物への混入の両方を遮断する。実署名 + 実機検証は G1-b（未着手）。

    これは「MSI ファイルレイアウトとサービス登録表の静的整合」であり、Windows 実機での
    インストール成功・サービスの実登録/開始/復旧・署名済みであることの証明ではない
    （ゲート G1 署名は G1-b で実施 / G2 実機サービス登録 /
    docs/RELEASE_AND_INSTALL.md セクション 8）。CI はこの検査までを成功条件とする。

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
    # NOTE: このイディオムのため、関数呼び出しを直接パイプ（Invoke-MsiQuery ... | Where-Object 等）
    # してはいけない — パイプには「全行の配列」が単一オブジェクトとして渡り、$_ に行ではなく
    # テーブル全体が入ってフィルタが壊れる（VELOCIX CI の "Package + inspect MSI" 失敗の
    # 原因 — VELO-68 / VELO-67 レビュー後の是正）。必ず変数を受けてからパイプすること
    # （本ファイルの他の全呼出側と同じ規律）。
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

    # --- ログディレクトリ（Directory / CreateFolder / MsiLockPermissionsEx）— VELO-98 ------
    $logDir = $manifest.service.logDirectory
    if ($null -eq $logDir -or [string]::IsNullOrWhiteSpace([string]$logDir.path) -or [string]::IsNullOrWhiteSpace([string]$logDir.sddl)) {
        Add-Finding 'error' 'msi-log-directory' 'manifest.service.logDirectory（path / sddl）が未宣言'
    }
    elseif (-not (Test-MsiTableExists -Database $db -Table 'CreateFolder') -or
        -not (Test-MsiTableExists -Database $db -Table 'MsiLockPermissionsEx')) {
        Add-Finding 'error' 'msi-log-directory' 'CreateFolder / MsiLockPermissionsEx テーブルがありません（ログディレクトリの作成または ACL が宣言されていない）'
    }
    else {
        # Directory 表を親へたどって %ProgramData%\... 形式のパスを組み立てる。
        $dirById = @{}
        $dirRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' -Columns 3
        foreach ($row in $dirRows) { $dirById[[string]$row[0]] = $row }
        $folderRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Directory_` FROM `CreateFolder`' -Columns 1
        $logDirId = $null
        foreach ($row in $folderRows) {
            $id = [string]$row[0]
            $path = ''
            while ($dirById.ContainsKey($id) -and $id -cne 'CommonAppDataFolder') {
                $path = '\' + (([string]$dirById[$id][2]) -split '\|')[-1] + $path
                $id = [string]$dirById[$id][1]
            }
            if ($id -ceq 'CommonAppDataFolder' -and ('%ProgramData%' + $path) -ieq [string]$logDir.path) { $logDirId = [string]$row[0] }
        }
        if ($null -eq $logDirId) {
            Add-Finding 'error' 'msi-log-directory' "CreateFolder に $($logDir.path) がありません（LocalService の書き込み先が作成されない）"
        }
        else {
            $aclTable = Invoke-MsiQuery -Database $db -Query 'SELECT `LockObject`,`Table`,`SDDLText` FROM `MsiLockPermissionsEx`' -Columns 3
            $aclRows = @($aclTable | Where-Object { $_[0] -ceq $logDirId -and $_[1] -ceq 'CreateFolder' })
            if ($aclRows.Count -ne 1 -or [string]$aclRows[0][2] -cne [string]$logDir.sddl) {
                Add-Finding 'error' 'msi-log-directory' "$($logDir.path) の ACL が manifest.service.logDirectory.sddl と一致しません（msi: '$(@($aclRows | ForEach-Object { $_[2] }) -join "', '")'）"
            }
        }
    }

    # --- Wix4NetFxDotNetCheck / CustomAction / Binary / シーケンス / LaunchCondition -----
    # （インストール時 .NET ランタイム存在検出・VELO-48 / VELO-68 改修 — レビュー指摘 P1/P2）
    # manifest.packaging.runtimePrerequisite の宣言が、ビルド済み MSI の
    #   Wix4NetFxDotNetCheck テーブル（フレームワーク単位の検査行）
    #   + CustomAction / Binary（Netfx 拡張の共有ネイティブ CA とバンドル済み NetCoreCheck.exe）
    #   + InstallExecuteSequence / InstallUISequence（CA が LaunchConditions の前に実行される）
    #   + LaunchCondition（フレームワーク不足時の停止条件 + メッセージ）
    # として実在するかを検査する。これは「認可が MSI テーブルに landed したか」の静的整合であり、
    # Windows 実機での実際の検出/ブロック/許可の動作ではない（ゲート G2 —
    # docs/RELEASE_AND_INSTALL.md セクション 8）。
    $rp = $manifest.packaging.runtimePrerequisite
    if ($null -eq $rp) {
        Add-Finding 'error' 'msi-runtime-check' 'manifest.packaging.runtimePrerequisite が未宣言（インストール時ランタイム検出の SSOT が無い — VELO-48）'
    }
    else {
        $rpMentions = @($rp.messageMustMention | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        $rpChecks = @($rp.checks | Where-Object { $null -ne $_ })
        $rpPlatform = ([string]$rp.platform).Trim()
        $rpMinVer = ([string]$rp.minimumVersion).Trim()
        $rpRollForward = ([string]$rp.rollForward).Trim()

        if ($rpChecks.Count -eq 0) {
            Add-Finding 'error' 'msi-runtime-check' 'manifest.packaging.runtimePrerequisite.checks が空（検査するフレームワークが宣言されていない — VELO-68）'
        }

        # 検査結果プロパティの収集 + private 性検証（レビュー P2 — 大文字のみの名前は
        # msiexec コマンドラインから設定可能な PUBLIC プロパティであり外部から偽装できる）。
        $rpResultProps = @()
        foreach ($c in $rpChecks) {
            $prop = ([string]$c.resultProperty).Trim()
            if ([string]::IsNullOrWhiteSpace($prop)) { continue }
            if ($prop -cnotmatch '[a-z]') {
                Add-Finding 'error' 'msi-runtime-check' "checks[].resultProperty '$prop' は大文字のみです — msiexec コマンドラインから設定可能な PUBLIC プロパティであり外部から偽装できます（レビュー P2）。private（mixed-case）プロパティ名でなければなりません。"
            }
            $rpResultProps += $prop
        }
        $rpResultProps = @($rpResultProps | Select-Object -Unique)

        # --- Wix4NetFxDotNetCheck テーブル（CA が 1 行ごとに NetCoreCheck.exe を実行）-------
        # 列定義は netfxca.cpp v5.0.2 のクエリを正とする: Platform（Compiler が小文字正規化）/
        # RuntimeType（Compiler が desktop→Microsoft.WindowsDesktop.App 等に写像した
        # フレームワーク名）/ Version / RollForward（タイトルケース正規化）/ Property。
        if (-not (Test-MsiTableExists -Database $db -Table 'Wix4NetFxDotNetCheck')) {
            Add-Finding 'error' 'msi-runtime-check' 'Wix4NetFxDotNetCheck テーブルがありません（netfx:DotNetCompatibilityCheck の検査行が MSI に収録されていない — MSI がフレームワークを検査できません — レビュー P1）'
        }
        else {
            $ndcRows = Invoke-MsiQuery -Database $db -Query 'SELECT `Platform`,`RuntimeType`,`Version`,`RollForward`,`Property` FROM `Wix4NetFxDotNetCheck`' -Columns 5
            foreach ($c in $rpChecks) {
                $fw = ([string]$c.framework).Trim()
                $prop = ([string]$c.resultProperty).Trim()
                $hit = @($ndcRows | Where-Object {
                    (([string]$_[1]).Equals($fw, [StringComparison]::OrdinalIgnoreCase)) -and
                    (([string]$_[0]).Equals($rpPlatform, [StringComparison]::OrdinalIgnoreCase)) -and
                    (([string]$_[2]) -ceq $rpMinVer) -and
                    (([string]$_[3]).Equals($rpRollForward, [StringComparison]::OrdinalIgnoreCase)) -and
                    (([string]$_[4]) -ceq $prop)
                })
                if ($hit.Count -eq 0) {
                    Add-Finding 'error' 'msi-runtime-check' "Wix4NetFxDotNetCheck に '$fw'（Platform='$rpPlatform', Version='$rpMinVer', RollForward='$rpRollForward', Property='$prop'）の検査行がありません — MSI がこのフレームワークを検査できません（レビュー P1）"
                }
            }
        }

        # --- CustomAction / Binary（共有ネイティブ CA + バンドル済み NetCoreCheck.exe）------
        # CA id は WiX v5 のプラットフォーム接尾辞規約（caDecor.wxi: Prefix=Wix4 /
        # Suffix=_X64・x64 ビルド）。CA は Binary "Wix4NetCheck_<platform>"（小文字）を
        # Platform 列から組み立てて展開するため、Binary 名も小文字 platform で照合する。
        $caId = 'Wix4NetFxDotNetCompatibilityCheck_X64'
        if (-not (Test-MsiTableExists -Database $db -Table 'CustomAction')) {
            Add-Finding 'error' 'msi-runtime-check' 'CustomAction テーブルがありません（Netfx 拡張の .NET 互換性検査 CA が収録されていない）'
        }
        else {
            # 変数を受けてからパイプする（Invoke-MsiQuery の直接パイプは行フィルタを壊す —
            # 関数定義の NOTE 参照 / VELO-68 CI 是正）。
            $caTable = Invoke-MsiQuery -Database $db -Query 'SELECT `Action`,`Target` FROM `CustomAction`' -Columns 2
            $caRows = @($caTable | Where-Object { $_[0] -ceq $caId })
            if ($caRows.Count -eq 0) {
                Add-Finding 'error' 'msi-runtime-check' "CustomAction に '$caId' がありません（Netfx 拡張の .NET 互換性検査 CA が収録されていない）"
            }
            elseif ([string]$caRows[0][1] -cne 'DotNetCompatibilityCheck') {
                Add-Finding 'error' 'msi-runtime-check' "CustomAction '$caId' のエントリポイント（Target）が 'DotNetCompatibilityCheck' ではありません: '$($caRows[0][1])'"
            }
        }
        if (-not (Test-MsiTableExists -Database $db -Table 'Binary')) {
            Add-Finding 'error' 'msi-runtime-check' 'Binary テーブルがありません（CA 本体 DLL / NetCoreCheck.exe が収録されていない）'
        }
        else {
            # 変数を受けてからパイプする（Invoke-MsiQuery の直接パイプは行フィルタを壊す —
            # 関数定義の NOTE 参照 / VELO-68 CI 是正）。
            $binTable = Invoke-MsiQuery -Database $db -Query 'SELECT `Name` FROM `Binary`' -Columns 1
            $binNames = @($binTable | ForEach-Object { [string]$_[0] })
            foreach ($reqBin in @('Wix4NetFxCA_X64', ('Wix4NetCheck_' + $rpPlatform.ToLowerInvariant()))) {
                $binHit = @($binNames | Where-Object { $_ -ceq $reqBin })
                if ($binHit.Count -eq 0) {
                    Add-Finding 'error' 'msi-runtime-check' "Binary に '$reqBin' がありません（CA 本体 = netfxca.dll / NetCoreCheck.exe の展開元 — 検査 CA が動作できません）"
                }
            }
        }

        # --- シーケンス（CA は LaunchConditions の前に実行されなければならない）-------------
        # NetFxExtension_Platform.wxi（v5.0.2）は両シーケンスに Before="LaunchConditions" で
        # scheduling する。Sequence 列（数値）で前後を比較する — CA が後だと検査結果
        # プロパティが未設定のままゲート評価されうる。
        foreach ($seqTable in @('InstallExecuteSequence', 'InstallUISequence')) {
            if (-not (Test-MsiTableExists -Database $db -Table $seqTable)) {
                Add-Finding 'error' 'msi-runtime-check' "$seqTable テーブルがありません"
                continue
            }
            $seqRows = Invoke-MsiQuery -Database $db -Query ('SELECT `Action`,`Sequence` FROM `' + $seqTable + '`') -Columns 2
            $caSeq = @($seqRows | Where-Object { $_[0] -ceq $caId })
            $lcSeq = @($seqRows | Where-Object { $_[0] -ceq 'LaunchConditions' })
            if ($caSeq.Count -eq 0) {
                Add-Finding 'error' 'msi-runtime-check' "$seqTable に '$caId' が scheduling されていません（LaunchConditions の前に実行される必要があります）"
            }
            elseif ($lcSeq.Count -eq 0) {
                Add-Finding 'error' 'msi-runtime-check' "$seqTable に LaunchConditions 標準アクションがありません（LaunchCondition テーブル行と矛盾 — 検査不能）"
            }
            else {
                $caNum = 0
                $lcNum = 0
                if (-not ([int]::TryParse([string]$caSeq[0][1], [ref]$caNum) -and [int]::TryParse([string]$lcSeq[0][1], [ref]$lcNum))) {
                    Add-Finding 'error' 'msi-runtime-check' "$seqTable の Sequence 列を数値として解釈できません: CA='$($caSeq[0][1])' / LaunchConditions='$($lcSeq[0][1])'"
                }
                elseif ($caNum -ge $lcNum) {
                    Add-Finding 'error' 'msi-runtime-check' "$seqTable で '$caId'（Sequence=$caNum）が LaunchConditions（Sequence=$lcNum）より後に scheduling されています — 検査結果プロパティが未設定のままゲート評価されうる"
                }
            }
        }

        # --- LaunchCondition（フレームワーク不足時の停止条件 + メッセージ）-----------------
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
                    $cond = [string]$row[0]
                    if ($desc.Length -gt 255) {
                        Add-Finding 'error' 'msi-runtime-check' "LaunchCondition のメッセージが 255 文字を超えています（$($desc.Length) 文字）— MSI Description 列制限（ICE03/WIX1076）で切り詰まり、利用者向けエラーが欠けうる"
                    }
                    # ゲートは全検査結果プロパティの終了コード 0 を要求しなければならない
                    # （レビュー P1 — 一部のみのゲートはフレームワーク不足を検出できない）。
                    foreach ($prop in $rpResultProps) {
                        if ($cond -cnotmatch ('\b' + [regex]::Escape($prop) + '\s*=\s*0\b')) {
                            Add-Finding 'error' 'msi-runtime-check' "LaunchCondition に '$prop = 0' がありません（ゲートは全検査結果の終了コード 0 を要求する必要があります — レビュー P1）: '$cond'"
                        }
                    }
                    # 条件は 'Installed' と検査結果プロパティ以外のプロパティを参照してはならない
                    # （stale レジストリマーカー条件の再導入・msiexec コマンドラインによる外部
                    # プロパティバイパスの遮断 — レビュー P1/P2）。MSI 条件演算子はプロパティではない。
                    $seenTokens = @{}
                    foreach ($m in [regex]::Matches($cond, '[A-Za-z_][A-Za-z0-9_]*')) {
                        $tok = $m.Value
                        if ($tok -ieq 'Installed' -or $tok -ieq 'and' -or $tok -ieq 'or' -or $tok -ieq 'not') { continue }
                        $known = $false
                        foreach ($prop in $rpResultProps) { if ($tok -ceq $prop) { $known = $true; break } }
                        if (-not $known -and -not $seenTokens.ContainsKey($tok)) {
                            $seenTokens[$tok] = $true
                            Add-Finding 'error' 'msi-runtime-check' "LaunchCondition が 'Installed' でも検査結果プロパティでもないプロパティ '$tok' を参照しています — ゲートは netfx:DotNetCompatibilityCheck の結果にのみ依存しなければなりません（レビュー P1/P2）: '$cond'"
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

# --- VELO-94: Authenticode 署名状態検査（G1 方針の静的強制 — 読み取り専用）-------
# manifest signing.verifiedSignedArtifacts = false の間（現状は常に pin）、CI がビルドした
# MSI は NotSigned でなければならない（Test-MSISignatureState — 純粋関数は任意 OS で
# ユニットテスト済み）。これにより (a) 未署名 MSI が「署名済み」として振る舞う経路と
# (b) 意図せず署名/改変された MSI の CI 成果物への混入を遮断する。実署名 + 実機検証は
# G1-b（未着手・BLOCKED — docs/adr/0017-code-signing-policy-g1.md 決定 5）。
if ($null -eq $manifest.signing) {
    Add-Finding 'error' 'msi-signature-state' 'manifest signing セクションがありません（期待署名状態を判定できません — Test-SigningPolicy が別途指摘します）'
}
else {
    $expectedSigState = if ([bool]$manifest.signing.verifiedSignedArtifacts) { 'signed' } else { 'unsigned' }
    try {
        $sig = Get-AuthenticodeSignature -FilePath $MsiPath
        $sigFinding = Test-MSISignatureState -SignatureStatus ([string]$sig.Status) -ExpectedState $expectedSigState
        if ($null -ne $sigFinding) {
            Add-Finding $sigFinding.Level 'msi-signature-state' $sigFinding.Message
        }
        else {
            Write-Host "  [OK] msi-signature-state — Authenticode status '$($sig.Status)' は期待状態 '$expectedSigState' と一致" -ForegroundColor Green
        }
    }
    catch {
        Add-Finding 'error' 'msi-signature-state' "Authenticode 署名状態を読取できません（判定不能 — 未検証を PASS にしない）: $($_.Exception.Message)"
    }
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
