<#
.SYNOPSIS
    VELOCIX — リリースマニフェスト検証の共有ヘルパー（純粋関数のみ・VELO-9）

.DESCRIPTION
    verify-release-manifest.ps1 と tests/Test-VelocixReleaseManifest.ps1 が共有する
    OS 中立の純粋関数集。このファイルは「ドットソースして関数定義のみを使う」ことを
    前提としており、単独実行しても何も実行しない。

    ファイル読み取りを行う関数（Get-CSharpProjectInfo / Get-ConstValue /
    Get-RuntimeConfigFrameworks / Read-ReleaseManifestJson）も、内容の解釈は
    すべて純粋なロジックであり、合成フィクスチャで検証できる
    （tests/Test-VelocixReleaseManifest.ps1 参照）。

    含まれる関数:
      - Test-SemVer                : SemVer 2.0.0 文字列の検証
      - Get-CSharpProjectInfo      : .csproj から AssemblyName/TargetFramework/OutputType 抽出
      - Get-ConstValue             : C# ソースの const 値抽出（string / int・単純算術式）
      - Test-ReleasePathSafety     : %VAR% ルート配下か / 絶対パス・".." を含まないか
      - ConvertTo-FlatKeyValues    : JSON オブジェクトを "dot.a[0].b" 形式の平坦キー値へ
      - Compare-ConfigDefaults     : 平坦キー値の深比較（差分リストを返す）
      - Get-MissingPublishFiles    : publish 成果物に存在しない必須ファイル一覧
      - Get-RuntimeConfigFrameworks: runtimeconfig.json のランタイム宣言一覧
                                    （framework 単一 / frameworks 配列の両 shape）
      - Read-ReleaseManifestJson   : マニフェスト JSON の読み込み（構文エラーは例外）
      - Test-ReleaseManifest       : マニフェスト全体のリポジトリ整合チェック
                                    （指摘リスト = PSCustomObject{Level,Check,Message}）

    VELO-41 追加（リリース前提の静的検査 — verify-release-prerequisites.ps1 /
    build-release.ps1 が共有。PE ヘッダーは先頭数バイトのみを読む。アセンブリは
    マニフェスト検証と同じくメタデータ読み取りのみで実行しない）:
      - Get-PeMachineId                 : PE/COFF Machine フィールド読取り
                                          （0x8664=AMD64 / 0x014C=I386(AnyCPU) / 0xAA64=ARM64）
      - Format-PeMachineName            : PE マシン名の人間可読表現
      - Get-RuntimeConfigFrameworkEntries: runtimeconfig.json のランタイム名+バージョン エントリ
      - Get-TargetRuntimeMajorVersion   : target.runtime（".NET 10" 等）のメジャー整数抽出
      - Get-SelfContainedRuntimeMarkers : ペイロード内の自己完結ランタイムファイル検出
      - Test-ReleasePrerequisites       : publish 成果物のリリース前提フルチェック
                                          （指摘リスト = PSCustomObject{Level,Check,Message}）

    設計方針（docs/RELEASE_AND_INSTALL.md セクション 9）:
      - 検証は「読み取り専用」。リポジトリ・ネットワーク・サービス登録に一切の変更を加えない。
      - Windows 固有情報（SCM / Get-NetAdapter 等）は使わないため、どの OS でも
        同一のチェックが動く（Windows CI でも macOS 開発機でも）。

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-9)
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
    互換性: PowerShell 5.1 以上（7 推奨）。 Ternary / ?? などの新演算子は使わない。
#>

# ---------------------------------------------------------------------------
# Test-SemVer — SemVer 2.0.0（major.minor.patch[-prerelease][+build]）検証
# ---------------------------------------------------------------------------
function Test-SemVer {
    param([string]$Version)

    if ([string]::IsNullOrWhiteSpace($Version)) { return $false }
    # SemVer 2.0.0 正準正規表現（先頭ゼロの整数部は不可）
    $pattern = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)' +
        '(-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)' +
        '(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?' +
        '(\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$'
    return [bool]($Version -match $pattern)
}

# ---------------------------------------------------------------------------
# Get-CSharpProjectInfo — .csproj の基本プロパティ抽出
# ---------------------------------------------------------------------------
function Get-CSharpProjectInfo {
    param([Parameter(Mandatory)][string]$ProjectPath)

    if (-not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) { return $null }
    try {
        [xml]$xml = Get-Content -LiteralPath $ProjectPath -Raw -ErrorAction Stop
    }
    catch {
        return $null
    }

    $result = [pscustomobject]@{
        AssemblyName    = $null
        TargetFramework = $null
        OutputType      = $null
    }

    # PropertyGroup 直下の要素を見る（Condition 付きでも取得できる）。
    $nodes = $xml.SelectNodes('//PropertyGroup/*')
    if ($null -eq $nodes) { return $result }
    foreach ($node in $nodes) {
        $name = $node.Name
        if ($name -eq 'AssemblyName'     -and -not $result.AssemblyName)    { $result.AssemblyName    = $node.InnerText.Trim() }
        if ($name -eq 'TargetFramework' -and -not $result.TargetFramework)  { $result.TargetFramework = $node.InnerText.Trim() }
        if ($name -eq 'OutputType'      -and -not $result.OutputType)       { $result.OutputType      = $node.InnerText.Trim() }
    }
    return $result
}

# ---------------------------------------------------------------------------
# Get-ConstValue — C# ソースから const 値を抽出（string / int のみ）
# ---------------------------------------------------------------------------
function Get-ConstValue {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string]$ConstName
    )

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) { return $null }
    $text = Get-Content -LiteralPath $FilePath -Raw
    # 例: public const string DefaultPipeName = "MultiLAN.Ipc.v1";
    #     public const int Version = 1;
    #     public const int DefaultMaxRequestBytes = 64 * 1024;  ← 算術式も受理
    $pattern = 'const\s+(?<type>string|int|long)\s+' + [regex]::Escape($ConstName) +
        '\s*=\s*(?<value>"(?:[^"\\]|\\.)*"|[-+*/()\d\s]+?)\s*;'
    $m = [regex]::Match($text, $pattern)
    if (-not $m.Success) { return $null }

    $type = $m.Groups['type'].Value
    $raw = $m.Groups['value'].Value
    if ($type -eq 'string') {
        # JSON 文字列エスケープはIPC定数名・値の用途では実質存在しないが、\ と " を復元する。
        return $raw.Substring(1, $raw.Length - 2).Replace('\\"', '"').Replace('\\', '\')
    }

    # 数値定数: 単純算術式（数字と + - * / ( ) のみ）を DataTable.Compute で評価する。
    # 変数名を許容しないためコード実行は起こり得ない（許可文字以外なら null）。
    $expr = $raw.Trim()
    if ($expr -notmatch '^[\d\s+\-*/()]+$') { return $null }
    try {
        $table = New-Object System.Data.DataTable
        return [long]$table.Compute($expr, $null)
    }
    catch {
        return $null
    }
}

# ---------------------------------------------------------------------------
# Test-ReleasePathSafety — インストール/データパスの安全境界チェック
# ---------------------------------------------------------------------------
function Test-ReleasePathSafety {
    <#
        許可されたルール:
          - パスは %VAR% 環境変数ルートから始まるテンプレートでなければならない
            （ハードコードの絶対パス C:\... / /... は禁止）。
          - ".." パス成分を含めない（ルート脱出の防止）。
          - AllowedRoots のいずれかの配下（または同一）でなければならない。
        比較は Windows 想定で大文字小文字を区別しない（OrdinalIgnoreCase）。
    #>
    param(
        [AllowNull()][AllowEmptyString()][string]$Path,
        [AllowNull()][string[]]$AllowedRoots
    )

    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }

    $norm = $Path.Replace('\', '/').Trim()
    if ($norm.Length -eq 0) { return $false }

    # 絶対パス（Windows ドライブ文字 / Unix ルート）は禁止 — %VAR% テンプレートのみ許可。
    if ($norm -match '^[A-Za-z]:' -or $norm.StartsWith('/')) { return $false }

    foreach ($seg in $norm.Split('/')) {
        if ($seg -eq '..') { return $false }
    }

    if ($null -eq $AllowedRoots -or $AllowedRoots.Count -eq 0) { return $false }
    foreach ($root in $AllowedRoots) {
        if ([string]::IsNullOrWhiteSpace($root)) { continue }
        $rootNorm = $root.Replace('\', '/').Trim().TrimEnd('/')
        if ($rootNorm.Length -eq 0) { continue }
        if ($norm.Equals($rootNorm, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        if ($norm.StartsWith($rootNorm + '/', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

# ---------------------------------------------------------------------------
# ConvertTo-FlatKeyValues — JSON ツリーを "a.b[0].c" 形式の平坦キー値へ
# ---------------------------------------------------------------------------
function ConvertTo-FlatKeyValues {
    param(
        $Object,
        [string]$Prefix = ''
    )

    $result = New-Object System.Collections.Specialized.OrderedDictionary

    if ($null -eq $Object) {
        if ($Prefix.Length -gt 0) { $result[$Prefix] = $null }
        return $result
    }

    if ($Object -is [System.Management.Automation.PSCustomObject]) {
        foreach ($prop in $Object.PSObject.Properties) {
            $key = if ($Prefix.Length -gt 0) { "$Prefix.$($prop.Name)" } else { [string]$prop.Name }
            foreach ($kv in (ConvertTo-FlatKeyValues -Object $prop.Value -Prefix $key).GetEnumerator()) {
                $result[$kv.Key] = $kv.Value
            }
        }
        return $result
    }

    if ($Object -is [System.Collections.IDictionary]) {
        foreach ($key in $Object.Keys) {
            $flatKey = if ($Prefix.Length -gt 0) { "$Prefix.$key" } else { [string]$key }
            foreach ($kv in (ConvertTo-FlatKeyValues -Object $Object[$key] -Prefix $flatKey).GetEnumerator()) {
                $result[$kv.Key] = $kv.Value
            }
        }
        return $result
    }

    if ($Object -is [array]) {
        for ($i = 0; $i -lt $Object.Count; $i++) {
            $key = "$Prefix[$i]"
            foreach ($kv in (ConvertTo-FlatKeyValues -Object $Object[$i] -Prefix $key).GetEnumerator()) {
                $result[$kv.Key] = $kv.Value
            }
        }
        return $result
    }

    # スカラーリーフ
    $result[$Prefix] = $Object
    return $result
}

# ---------------------------------------------------------------------------
# Compare-ConfigDefaults — 期待値と実値の深比較（差分の人間可読リストを返す）
# ---------------------------------------------------------------------------
function Compare-ConfigDefaults {
    <#
        戻り値: 差分文字列の配列（空 = 完全一致）。
        スカラー比較は文字列化して行なう（JSON の数値/文字列はそのまま、
        "65536" と 65536 のような型違いは同一と扱う — 既定値ピン止め用途では
        値の"text"一致が重要。型まで厳密に比較すると PowerShell の
        ConvertFrom-Json 実装間差に依存してしまうため）。
    #>
    param(
        $Expected,
        $Actual
    )

    $diffs = @()
    $expFlat = ConvertTo-FlatKeyValues -Object $Expected
    $actFlat = ConvertTo-FlatKeyValues -Object $Actual

    foreach ($key in $expFlat.Keys) {
        if (-not $actFlat.Contains($key)) {
            $diffs += "missing in actual: $key"
            continue
        }
        $expVal = [string]$expFlat[$key]
        $actVal = [string]$actFlat[$key]
        if ($expVal -cne $actVal) {
            $diffs += "value differs: $key (expected '$expVal' / actual '$actVal')"
        }
    }
    foreach ($key in $actFlat.Keys) {
        if (-not $expFlat.Contains($key)) {
            $diffs += "unexpected in actual: $key"
        }
    }
    return $diffs
}

# ---------------------------------------------------------------------------
# Get-MissingPublishFiles — publish 成果物に存在しない必須ファイルを返す
# ---------------------------------------------------------------------------
function Get-MissingPublishFiles {
    param(
        [AllowEmptyCollection()][string[]]$RequiredFiles,
        [Parameter(Mandatory)][string]$OutputDir
    )

    $missing = @()
    if ($null -eq $RequiredFiles -or $RequiredFiles.Count -eq 0) { return $missing }
    if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
        return @($RequiredFiles)
    }

    # Windows 配布物を主対象为大文字小文字を区別しない比較にする。
    $existing = @{}
    foreach ($f in @(Get-ChildItem -LiteralPath $OutputDir -File -ErrorAction SilentlyContinue)) {
        $existing[$f.Name] = $true
    }
    foreach ($required in $RequiredFiles) {
        if ([string]::IsNullOrWhiteSpace($required)) { continue }
        $found = $false
        foreach ($key in $existing.Keys) {
            if ($key.Equals($required, [StringComparison]::OrdinalIgnoreCase)) { $found = $true; break }
        }
        if (-not $found) { $missing += $required }
    }
    return $missing
}

# ---------------------------------------------------------------------------
# Get-RuntimeConfigFrameworks — runtimeconfig.json のランタイム宣言一覧
# ---------------------------------------------------------------------------
function Get-RuntimeConfigFrameworks {
    <#
        runtimeconfig.json の shape は publish 方式で違う:
          - framework-dependent: runtimeOptions.framework（単一オブジェクト）
          - self-contained / single-file: runtimeOptions.frameworks（配列）
        両方を受け、name の一覧を返す。
    #>
    param([Parameter(Mandatory)][string]$RuntimeConfigPath)

    if (-not (Test-Path -LiteralPath $RuntimeConfigPath -PathType Leaf)) { return @() }
    try {
        $json = Get-Content -LiteralPath $RuntimeConfigPath -Raw | ConvertFrom-Json -Depth 32
    }
    catch {
        return @()
    }
    # framework / frameworks は runtimeOptions 配下にある（publish 方式でどちらか）。
    $opts = $json.runtimeOptions
    if ($null -eq $opts) { return @() }

    $names = @()
    if ($null -ne $opts.frameworks) {
        foreach ($fw in @($opts.frameworks)) {
            if ($null -ne $fw.name) { $names += [string]$fw.name }
        }
    }
    if ($null -ne $opts.framework) {
        if ($null -ne $opts.framework.name) { $names += [string]$opts.framework.name }
    }
    return $names
}

# ---------------------------------------------------------------------------
# Get-MSBuildProperty — MSBuild プロジェクト/props から PropertyGroup の値を抽出
# ---------------------------------------------------------------------------
function Get-MSBuildProperty {
    <#
        SDK スタイル（既定の xmlns なし）の .wixproj / Directory.Build.props などから、
        PropertyGroup 直下の指定プロパティの InnerText を返す（最初の非空値）。
        値が別プロパティ参照（$(...)）そのものの場合でもそのまま返す（展開はしない）。
        不在ファイル / 破損 XML / 未定義プロパティ → $null。
    #>
    param(
        [Parameter(Mandatory)][string]$ProjectPath,
        [Parameter(Mandatory)][string]$Name
    )

    if (-not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) { return $null }
    try {
        [xml]$xml = Get-Content -LiteralPath $ProjectPath -Raw -ErrorAction Stop
    }
    catch {
        return $null
    }
    $nodes = $xml.SelectNodes('//PropertyGroup/*')
    if ($null -eq $nodes) { return $null }
    foreach ($node in $nodes) {
        if ($node.Name -eq $Name) {
            $val = [string]$node.InnerText
            if (-not [string]::IsNullOrWhiteSpace($val)) { return $val.Trim() }
        }
    }
    return $null
}

# ---------------------------------------------------------------------------
# Test-MsiDataDirectories — ProgramData ディレクトリの作成 / ACL / データ保持（VELO-98 / VELO-110）
# ---------------------------------------------------------------------------
function Test-MsiDataDirectories {
    <#
    .SYNOPSIS
        MSI テーブルの行を manifest.service の logDirectory / configDirectory / dataDirectory と照合する。
    .DESCRIPTION
        純粋関数（COM・ファイルシステム不使用）。各行は列の配列:
          DirectoryRows    : Directory, Directory_Parent, DefaultDir
          CreateFolderRows : Directory_
          AclRows          : LockObject, Table, SDDLText（MsiLockPermissionsEx）
          FileRows         : File, Directory_（File を Component と結合したもの）
          RemoveFileRows   : FileKey, DirProperty
        MSI が ProgramData 配下のファイルを配布・削除しないことも確認する
        （既存設定の上書き・アンインストール時の削除の防止）。
    #>
    param(
        [Parameter(Mandatory)]$Service,
        [object[]]$DirectoryRows = @(),
        [object[]]$CreateFolderRows = @(),
        [object[]]$AclRows = @(),
        [object[]]$FileRows = @(),
        [object[]]$RemoveFileRows = @()
    )
    $findings = [System.Collections.ArrayList]::new()
    function Add-DFinding([string]$Check, [string]$Message) {
        [void]$findings.Add([pscustomobject]@{ Level = 'error'; Check = $Check; Message = $Message })
    }

    # Directory 表を親へたどって %ProgramData%\... 形式のパスを組み立てる。
    $parents = @{}
    foreach ($row in $DirectoryRows) { $parents[[string]$row[0]] = $row }
    $pathById = @{}
    foreach ($start in $parents.Keys) {
        $id = $start
        $path = ''
        while ($parents.ContainsKey($id) -and $id -cne 'CommonAppDataFolder') {
            $path = '\' + (([string]$parents[$id][2]) -split '\|')[-1] + $path
            $id = [string]$parents[$id][1]
        }
        if ($id -ceq 'CommonAppDataFolder') { $pathById[$start] = '%ProgramData%' + $path }
    }

    foreach ($spec in @(
            @('logDirectory', 'msi-log-directory'),
            @('configDirectory', 'msi-config-directory'),
            @('dataDirectory', 'msi-data-directory'))) {
        $name = $spec[0]
        $check = $spec[1]
        $expected = $Service.$name
        if ($null -eq $expected -or [string]::IsNullOrWhiteSpace([string]$expected.path) -or [string]::IsNullOrWhiteSpace([string]$expected.sddl)) {
            Add-DFinding $check "manifest.service.$name（path / sddl）が未宣言"
            continue
        }
        $created = @($CreateFolderRows | Where-Object { $pathById[[string]$_[0]] -ieq [string]$expected.path })
        if ($created.Count -eq 0) {
            Add-DFinding $check "CreateFolder に $($expected.path) がありません（ディレクトリが作成されない）"
            continue
        }
        $directoryId = [string]$created[0][0]
        $acl = @($AclRows | Where-Object { $_[0] -ceq $directoryId -and $_[1] -ceq 'CreateFolder' })
        if ($acl.Count -ne 1 -or [string]$acl[0][2] -cne [string]$expected.sddl) {
            Add-DFinding $check "$($expected.path) の ACL が manifest.service.$name.sddl と一致しません（msi: '$(@($acl | ForEach-Object { $_[2] }) -join "', '")'）"
        }
    }

    $root = [string]$Service.dataDirectory.path
    if (-not [string]::IsNullOrWhiteSpace($root)) {
        foreach ($entry in @(
                @{ Table = 'File'; Rows = $FileRows },
                @{ Table = 'RemoveFile'; Rows = $RemoveFileRows })) {
            foreach ($row in $entry.Rows) {
                $path = [string]$pathById[[string]$row[1]]
                if ($path -ieq $root -or $path.StartsWith($root + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                    Add-DFinding 'msi-user-data' "$($entry.Table) テーブルの '$($row[0])' が $path を対象にしています（ユーザーデータの上書き・削除は禁止）"
                }
            }
        }
    }
    return $findings.ToArray()
}

# ---------------------------------------------------------------------------
# Get-DirectoryBuildPropsVersion — 製品バージョンの単一ソースを読む
# ---------------------------------------------------------------------------
function Get-DirectoryBuildPropsVersion {
    <#
        <RepoRoot>/Directory.Build.props の VelocixProductVersion（単一ソース）を返す。
        未定義なら Version プロパティにフォールバック。不在 → $null。
    #>
    param([Parameter(Mandatory)][string]$RepoRoot)

    $propsPath = Join-Path $RepoRoot 'Directory.Build.props'
    $v = Get-MSBuildProperty -ProjectPath $propsPath -Name 'VelocixProductVersion'
    if ($null -eq $v) {
        $v = Get-MSBuildProperty -ProjectPath $propsPath -Name 'Version'
    }
    return $v
}

# ---------------------------------------------------------------------------
# Test-PackagingConsistency — 製品バージョン同期 + WiX MSI 同一性の静的検証
# ---------------------------------------------------------------------------
function Test-PackagingConsistency {
    <#
        戻り値: 指摘の配列（PSCustomObject @{ Level; Check; Message }）— Test-ReleaseManifest と
        同じ形。docs/RELEASE_AND_INSTALL.md セクション 2.6/2.7・9 の G4 実装要件を検証する:

          product-version-sync : manifest.product.version == Directory.Build.props
                                 (VelocixProductVersion) — 実アセンブリバージョンの単一ソース。
          packaging            : manifest.packaging セクションの必須フィールド。
          packaging-wixproj    : packaging.wixProject の実在。
          wix-identity         : .wixproj の MSI 同一性プロパティ（ProductName / Manufacturer /
                                 ProductVersion / UpgradeCode / ServiceName / ServiceDisplayName）が
                                 manifest（product / packaging / service）と一致すること。

        これは「静的整合」であり、実 MSI のビルド/インストール/署名ではない（ゲート G1/G2）。
        実 MSI のテーブル検査は scripts/inspect-msi.ps1（Windows 専用）が別途行う。
    #>
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$RepoRoot
    )

    $findings = New-Object System.Collections.ArrayList
    function Add-PFinding {
        param([string]$Level, [string]$Check, [string]$Message)
        [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
    }

    # --- 製品バージョン同期（manifest ↔ Directory.Build.props）------------------
    $manifestVersion = [string]$Manifest.product.version
    $propsVersion = Get-DirectoryBuildPropsVersion -RepoRoot $RepoRoot
    if ($null -eq $propsVersion) {
        Add-PFinding 'error' 'product-version-sync' 'Directory.Build.props に VelocixProductVersion / Version がありません（全アセンブリのバージョン単一ソースが必要 — docs/RELEASE_AND_INSTALL.md 2.7）'
    }
    elseif ($propsVersion -cne $manifestVersion) {
        Add-PFinding 'error' 'product-version-sync' "Directory.Build.props のバージョンが manifest.product.version と不一致: props='$propsVersion' / manifest='$manifestVersion'"
    }

    # --- packaging セクション ---------------------------------------------------
    $pkg = $Manifest.packaging
    if ($null -eq $pkg) {
        Add-PFinding 'error' 'packaging' 'manifest.packaging がありません（WiX MSI パッケージングの SSOT を宣言する必要あり）'
        return $findings
    }
    foreach ($field in @('wixProject', 'manufacturer', 'upgradeCode', 'installScope', 'architecture')) {
        if ([string]::IsNullOrWhiteSpace([string]$pkg.$field)) {
            Add-PFinding 'error' 'packaging' "manifest.packaging.$field は必須（空不可）"
        }
    }
    # 実機検証フラグは true にできない（未検証を主張しない — service と同じ契約）。
    if ([bool]$pkg.verifiedOnRealMachine) {
        Add-PFinding 'error' 'packaging' 'manifest.packaging.verifiedOnRealMachine は true にできない（実機インストール検証はゲート G2）'
    }

    # --- .wixproj の実在 --------------------------------------------------------
    $wixProjRel = [string]$pkg.wixProject
    if ([string]::IsNullOrWhiteSpace($wixProjRel)) {
        return $findings
    }
    $wixProjPath = Join-Path $RepoRoot ($wixProjRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    if (-not (Test-Path -LiteralPath $wixProjPath -PathType Leaf)) {
        Add-PFinding 'error' 'packaging-wixproj' "WiX プロジェクトが存在しません: $wixProjRel"
        return $findings
    }

    # --- .wixproj の MSI 同一性プロパティ ↔ manifest ---------------------------
    $pairs = @(
        @{ Prop = 'ProductName'; Expected = [string]$Manifest.product.name; Label = 'ProductName ↔ product.name' },
        @{ Prop = 'ProductVersion'; Expected = $manifestVersion; Label = 'ProductVersion ↔ product.version' },
        @{ Prop = 'Manufacturer'; Expected = [string]$pkg.manufacturer; Label = 'Manufacturer ↔ packaging.manufacturer' },
        @{ Prop = 'UpgradeCode'; Expected = [string]$pkg.upgradeCode; Label = 'UpgradeCode ↔ packaging.upgradeCode' },
        @{ Prop = 'ServiceName'; Expected = [string]$Manifest.service.serviceName; Label = 'ServiceName ↔ service.serviceName' },
        @{ Prop = 'ServiceDisplayName'; Expected = [string]$Manifest.service.displayName; Label = 'ServiceDisplayName ↔ service.displayName' }
    )
    foreach ($p in $pairs) {
        $actual = Get-MSBuildProperty -ProjectPath $wixProjPath -Name $p.Prop
        if ($null -eq $actual) {
            Add-PFinding 'error' 'wix-identity' "$wixProjRel に MSBuild プロパティ <$($p.Prop)> がありません（$($p.Label)）"
        }
        elseif ($actual -cne $p.Expected) {
            Add-PFinding 'error' 'wix-identity' "$($p.Label) 不一致: wixproj='$actual' / manifest='$($p.Expected)'"
        }
    }

    # architecture ↔ .wixproj の <Platform>（宣言されている場合のみ照合。CLI -p:Platform 上書きは
    # 対象外 — ドリフト検出が目的）。独立レビュー VELO-22 / MINOR-2。
    $wixPlatform = Get-MSBuildProperty -ProjectPath $wixProjPath -Name 'Platform'
    if ($null -ne $wixPlatform -and -not [string]::IsNullOrWhiteSpace([string]$pkg.architecture) -and
        $wixPlatform -cne [string]$pkg.architecture) {
        Add-PFinding 'error' 'wix-identity' "architecture 不一致: wixproj <Platform>='$wixPlatform' / manifest.packaging.architecture='$($pkg.architecture)'"
    }

    # installScope ↔ .wxs の <Package Scope="...">（wixproj と同じディレクトリの *.wxs を走査。
    # Scope が見つかった場合のみ照合）。独立レビュー VELO-22 / MINOR-2。
    $wixDir = Split-Path -Parent $wixProjPath
    $declaredScope = $null
    foreach ($wxs in @(Get-ChildItem -LiteralPath $wixDir -Filter '*.wxs' -File -ErrorAction SilentlyContinue)) {
        $wxsText = Get-Content -LiteralPath $wxs.FullName -Raw -ErrorAction SilentlyContinue
        if ($null -eq $wxsText) { continue }
        $m = [regex]::Match($wxsText, '<Package\b[^>]*?\bScope\s*=\s*"([^"]+)"')
        if ($m.Success) { $declaredScope = $m.Groups[1].Value; break }
    }
    if ($null -ne $declaredScope -and -not [string]::IsNullOrWhiteSpace([string]$pkg.installScope) -and
        $declaredScope -cne [string]$pkg.installScope) {
        Add-PFinding 'error' 'wix-identity' "installScope 不一致: Package Scope='$declaredScope' / manifest.packaging.installScope='$($pkg.installScope)'"
    }

    return $findings
}

# ---------------------------------------------------------------------------
# Test-InstallerRuntimeCheck — インストール時 .NET ランタイム存在検出の静的検証（VELO-48）
# ---------------------------------------------------------------------------
function Test-InstallerRuntimeCheck {
    <#
        戻り値: 指摘の配列（PSCustomObject @{ Level; Check; Message }）— 他の Test-* と同じ形。
        installer/release-manifest.json の packaging.runtimePrerequisite（SSOT）と、WiX の
        .wxs 認可（netfx:DotNetCompatibilityCheck + Launch 条件）の静的整合を検証する
        （VELO-48 / VELO-68 / ゲート G4 残項目）。docs/RELEASE_AND_INSTALL.md セクション 3.6。

        検出方式（VELO-68 改修 — レビュー指摘 P1/P2）: 公式 WiX Netfx 拡張の
        netfx:DotNetCompatibilityCheck がフレームワーク単位の検査を Wix4NetFxDotNetCheck
        テーブルに記録し、共有ネイティブ CA（netfxca.dll・immediate・両シーケンスで
        LaunchConditions の前）がバンドル済みネイティブ NetCoreCheck.exe（hostfxr ベース・
        対象マシンに .NET 不要）を実行して終了コードを PRIVATE（mixed-case）結果プロパティに
        無条件で書き込む。Launch 条件（Installed OR 全結果 = 0）がフレームワーク不足を明確な
        メッセージで停止する。フレームワーク別検出により「ホストマーカーはあるがフレームワーク
        欠落」「削除後の stale マーカー」の両方をカバー（レビュー P1）。private プロパティは
        msiexec コマンドラインから設定できない（レビュー P2）。

          runtime-check:manifest        : packaging.runtimePrerequisite の存在と必須フィールド。
                                          mechanism は
                                          'wix-netfx-dotnetcompatibilitycheck-launchcondition' に
                                          pin（本検査が支持する唯一の機構）、platform は 'x64'、
                                          rollForward は 'Minor'（最小バージョン契約）、checks[] が
                                          非空で framework ↔ runtimeType が Netfx 拡張の写像と
                                          一致すること、および全 component.runtime（製品が必要とする
                                          共有フレームワーク）が checks[].framework でカバーされること。
          runtime-check:no-autoinstall  : autoInstallsRuntime=false（ランタイム自動導入は禁止）。
          runtime-check:verified-flag   : verifiedOnRealMachine=true にできない（実機検出は G2）。
          runtime-check:version         : minimumVersion メジャー = target.runtime メジャー。
          runtime-check:property        : 各 resultProperty が PRIVATE プロパティ（小文字を含む）で
                                          なければならない — 大文字のみの名前は msiexec
                                          コマンドラインから設定可能な PUBLIC プロパティであり、
                                          外部から偽装できる（レビュー P2）。
          runtime-check:wix             : .wxs の所在。
          runtime-check:check           : checks[] 各エントリに一致する netfx:DotNetCompatibilityCheck
                                          要素（RuntimeType / Platform / Version(=minimumVersion) /
                                          RollForward / Property(=resultProperty)）が .wxs に存在する。
          runtime-check:launch          : 全 resultProperty を "= 0" 付きで参照する Launch 条件が
                                          存在し、かつ条件が 'Installed' と結果プロパティ以外の
                                          プロパティを参照しない（stale レジストリマーカー条件 /
                                          外部プロパティバイパスの遮断）。
          runtime-check:message         : その Launch メッセージが messageMustMention を全て含む
                                          （明確な利用者向けエラー — 沈黙フォールバックしない）。
          runtime-check:message-length  : メッセージが 255 文字以内（MSI
                                          LaunchCondition.Description 列制限 — ICE03/WIX1076）。
          runtime-check:guard           : その Launch 条件が 'Installed' ガードを持つ
                                          （新規インストールのみをブロックし、アンインストール/
                                          メンテナンスはブロックしない）。

        これは「manifest と WiX 認可の静的整合」であり、Windows 実機での実際の検出/ブロック/
        許可の動作ではない（ゲート G2 — docs/RELEASE_AND_INSTALL.md セクション 8）。ファイルは
        読み取りのみ。実 MSI のテーブル検査（Wix4NetFxDotNetCheck / CustomAction /
        シーケンス / LaunchCondition）は scripts/inspect-msi.ps1（Windows 専用）が別途行う。
    #>
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$RepoRoot
    )

    $findings = New-Object System.Collections.ArrayList
    function Add-RFinding {
        param([string]$Level, [string]$Check, [string]$Message)
        [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
    }

    $pkg = $Manifest.packaging
    $rp = if ($null -ne $pkg) { $pkg.runtimePrerequisite } else { $null }
    if ($null -eq $rp) {
        Add-RFinding 'error' 'runtime-check:manifest' 'manifest.packaging.runtimePrerequisite がありません（インストール時 .NET ランタイム存在検出の SSOT が必要 — VELO-48）'
        return $findings
    }

    # ランタイム自動導入は設計で禁止（framework-dependent 契約 — セクション 1.2）。
    if ([bool]$rp.autoInstallsRuntime) {
        Add-RFinding 'error' 'runtime-check:no-autoinstall' 'runtimePrerequisite.autoInstallsRuntime は false でなければなりません（インストーラーはランタイムを自動導入/ダウンロードしない）'
    }
    # 実機検出動作は未検証を主張しない（service/packaging と同じ契約）。
    if ([bool]$rp.verifiedOnRealMachine) {
        Add-RFinding 'error' 'runtime-check:verified-flag' 'runtimePrerequisite.verifiedOnRealMachine は true にできない（実機での検出/ブロック/許可の検証はゲート G2）'
    }

    # mechanism は本検査が支持する Netfx 拡張機構に pin する（VELO-68）。旧レジストリ探索
    # ゲート等の他の値は本検査の範囲外（再導入しようとしたらここで止まる）。
    $mechanism = ([string]$rp.mechanism).Trim()
    $expectedMechanism = 'wix-netfx-dotnetcompatibilitycheck-launchcondition'
    if ($mechanism -cne $expectedMechanism) {
        Add-RFinding 'error' 'runtime-check:manifest' "runtimePrerequisite.mechanism は '$expectedMechanism' でなければなりません（現在: '$mechanism'）— 本検査が支持するのは WiX Netfx 拡張の DotNetCompatibilityCheck 機構のみ"
        return $findings
    }

    # platform は x64 のみ（製品ペイロードは win-x64 framework-dependent）。
    $platform = ([string]$rp.platform).Trim()
    if ($platform -cne 'x64') {
        Add-RFinding 'error' 'runtime-check:manifest' "runtimePrerequisite.platform は 'x64' でなければなりません（現在: '$platform'）— 検出対象は製品ペイロードのプラットフォーム"
        return $findings
    }

    # rollForward は Minor のみ: Version 10.0.0 + Minor = 最小バージョン契約（10.x の
    # >= 10.0.0 を受理、9.x / 11.x は拒否）。Major / LatestMajor はメジャーを越えて
    # ロールフォワードし 11.x を誤受理しうる。Disable は正確パッチ一致要求。
    $rollForward = ([string]$rp.rollForward).Trim()
    if ($rollForward -cne 'Minor') {
        Add-RFinding 'error' 'runtime-check:manifest' "runtimePrerequisite.rollForward は 'Minor' でなければなりません（現在: '$rollForward'）— 最小バージョン契約（同一メジャー 10.x 受理・他メジャー拒否）を表現できるのは Minor のみ"
        return $findings
    }

    # minimumVersion メジャー = target.runtime メジャー。
    $minVer = ([string]$rp.minimumVersion).Trim()
    $minVerMajor = [regex]::Match($minVer, '^\s*(\d+)')
    if (-not $minVerMajor.Success) {
        Add-RFinding 'error' 'runtime-check:version' "minimumVersion からメジャーを解釈できません: '$minVer'"
        return $findings
    }
    $targetMajor = Get-TargetRuntimeMajorVersion -TargetRuntime ([string]$Manifest.target.runtime)
    if ($null -ne $targetMajor -and [int]$minVerMajor.Groups[1].Value -ne $targetMajor) {
        Add-RFinding 'error' 'runtime-check:version' "minimumVersion メジャー ($($minVerMajor.Groups[1].Value)) が target.runtime メジャー (.NET $targetMajor) と一致しません"
        return $findings
    }

    # checks: フレームワーク単位の検査宣言（framework ↔ runtimeType 写像 + 結果プロパティの
    # private 性 + 製品が必要とするフレームワークの網羅）。
    $checks = @($rp.checks)
    if ($checks.Count -eq 0) {
        Add-RFinding 'error' 'runtime-check:manifest' 'runtimePrerequisite.checks が空（製品が必要とする共有フレームワークの検査を宣言する必要あり）'
        return $findings
    }

    # Netfx 拡張コンパイラの RuntimeType 写像（WixToolset.Netfx NetFxCompiler.ParseRuntimeType）。
    $frameworkTypeMap = @{
        'Microsoft.WindowsDesktop.App' = 'desktop'
        'Microsoft.NETCore.App' = 'core'
        'Microsoft.AspNetCore.App' = 'aspnet'
    }

    $resultProps = @()
    foreach ($c in $checks) {
        $fw = ([string]$c.framework).Trim()
        $rt = ([string]$c.runtimeType).Trim()
        $prop = ([string]$c.resultProperty).Trim()

        if (-not $frameworkTypeMap.ContainsKey($fw)) {
            Add-RFinding 'error' 'runtime-check:manifest' "checks[].framework '$fw' は既知の共有フレームワークではありません（期待: $(@($frameworkTypeMap.Keys | Sort-Object) -join ', ')）"
            continue
        }
        if ($rt -ine $frameworkTypeMap[$fw]) {
            Add-RFinding 'error' 'runtime-check:manifest' "checks[].runtimeType '$rt' が '$fw' の Netfx 拡張写像と一致しません（期待: '$($frameworkTypeMap[$fw])'）"
        }
        if ([string]::IsNullOrWhiteSpace($prop)) {
            Add-RFinding 'error' 'runtime-check:manifest' "checks[].resultProperty が空です（フレームワーク '$fw'）— CA が検査結果を書くプロパティ名が必要"
            continue
        }
        # レビュー P2: 大文字のみの名前は msiexec コマンドラインから設定可能な PUBLIC
        # プロパティ（外部偽装可能）。小文字を 1文字でも含む private（mixed-case）名前のみ受理。
        if ($prop -cnotmatch '[a-z]') {
            Add-RFinding 'error' 'runtime-check:property' "checks[].resultProperty '$prop' は大文字のみです — msiexec コマンドラインから設定可能な PUBLIC プロパティであり外部から偽装できます（レビュー P2）。private（mixed-case）プロパティ名でなければなりません。"
        }
        $resultProps += $prop
    }
    $resultProps = @($resultProps | Select-Object -Unique)

    # 網羅性: 製品が必要とする共有フレームワーク（component.runtime）がすべて検査されること
    # （レビュー P1 — MSI は製品が必要とするフレームワークを実際に検査しなければならない）。
    $coveredFrameworks = @($checks | ForEach-Object { ([string]$_.framework).Trim() })
    $componentRuntimes = @($Manifest.components | ForEach-Object { ([string]$_.runtime).Trim() } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    foreach ($cr in $componentRuntimes) {
        if ($coveredFrameworks -cnotcontains $cr) {
            Add-RFinding 'error' 'runtime-check:manifest' "component.runtime '$cr' が runtimePrerequisite.checks でカバーされていません（MSI は製品が必要とする共有フレームワークを検査する必要があります — レビュー P1）"
        }
    }

    $mentionTokens = @($rp.messageMustMention | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })

    if ($resultProps.Count -eq 0) {
        return $findings
    }

    # --- .wxs の所在 ------------------------------------------------------------
    $wixProjRel = if ($null -ne $pkg) { [string]$pkg.wixProject } else { '' }
    if ([string]::IsNullOrWhiteSpace($wixProjRel)) {
        Add-RFinding 'error' 'runtime-check:wix' 'packaging.wixProject が未宣言で .wxs の所在を特定できません'
        return $findings
    }
    $wixProjPath = Join-Path $RepoRoot ($wixProjRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    $wixDir = Split-Path -Parent $wixProjPath
    if (-not (Test-Path -LiteralPath $wixDir -PathType Container)) {
        Add-RFinding 'error' 'runtime-check:wix' "WiX ディレクトリが存在しません: $wixDir"
        return $findings
    }
    $wxsFiles = @(Get-ChildItem -LiteralPath $wixDir -Filter '*.wxs' -File -ErrorAction SilentlyContinue)
    if ($wxsFiles.Count -eq 0) {
        Add-RFinding 'error' 'runtime-check:wix' "WiX ディレクトリに .wxs がありません: $wixDir"
        return $findings
    }
    $allText = (($wxsFiles | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) -join "`n")

    # --- netfx:DotNetCompatibilityCheck 要素の収集 ---------------------------------
    # （self-closing のみ — 本拡張の要素は空要素。属性は Compiler が属性名で読む）
    $checkElements = @()
    foreach ($m in [regex]::Matches($allText, '(?s)<netfx:DotNetCompatibilityCheck\b([^>]*)/?>')) {
        $attrs = $m.Groups[1].Value
        $el = [ordered]@{ Id = ''; Property = ''; RuntimeType = ''; Platform = ''; Version = ''; RollForward = '' }
        foreach ($attr in @('Id', 'Property', 'RuntimeType', 'Platform', 'Version', 'RollForward')) {
            $am = [regex]::Match($attrs, ('\b' + $attr + '\s*=\s*"([^"]*)"'))
            if ($am.Success) { $el[$attr] = $am.Groups[1].Value }
        }
        $checkElements += [pscustomobject]$el
    }

    # checks[] 各エントリに一致する要素が存在しなければならない（レビュー P1 —
    # フレームワーク単位の検査が .wxs に実在すること）。RuntimeType / Platform /
    # RollForward は Compiler が大文字小文字を正規化するため大文字小文字を区別せず、
    # Version は minimumVersion と完全一致、Property は MSI プロパティ名のため
    # 大文字小文字を区別して一致させる。
    foreach ($c in $checks) {
        $fw = ([string]$c.framework).Trim()
        $rt = ([string]$c.runtimeType).Trim()
        $prop = ([string]$c.resultProperty).Trim()
        if ([string]::IsNullOrWhiteSpace($prop) -or -not $frameworkTypeMap.ContainsKey($fw)) { continue }

        $hit = $null
        foreach ($el in $checkElements) {
            if (($el.RuntimeType -ieq $rt) -and
                ($el.Platform -ieq $platform) -and
                ($el.Version -ceq $minVer) -and
                ($el.RollForward -ieq $rollForward) -and
                ($el.Property -ceq $prop)) {
                $hit = $el
                break
            }
        }
        if ($null -eq $hit) {
            Add-RFinding 'error' 'runtime-check:check' "netfx:DotNetCompatibilityCheck 要素が .wxs にありません: '$fw'（RuntimeType='$rt', Platform='$platform', Version='$minVer', RollForward='$rollForward', Property='$prop'）— MSI がこのフレームワークを検査できません（レビュー P1）"
        }
    }

    # レビュー P2（.wxs 側）: 大文字のみの Property は msiexec コマンドラインから設定可能な
    # PUBLIC プロパティ（外部偽装可能）。private（mixed-case）名のみ受理。
    foreach ($el in $checkElements) {
        if ((-not [string]::IsNullOrWhiteSpace($el.Property)) -and ($el.Property -cnotmatch '[a-z]')) {
            Add-RFinding 'error' 'runtime-check:property' ".wxs の netfx:DotNetCompatibilityCheck Property='$($el.Property)' は大文字のみです — msiexec コマンドラインから設定可能な PUBLIC プロパティであり外部から偽装できます（レビュー P2）。private（mixed-case）名でなければなりません。"
        }
    }

    # --- Launch 条件（self-closing / open-tag の両形）---------------------------
    $launches = @()
    foreach ($m in [regex]::Matches($allText, '(?s)<Launch\b(.*?)/?>')) {
        $attrs = $m.Groups[1].Value
        $condM = [regex]::Match($attrs, 'Condition\s*=\s*"([^"]*)"')
        $msgM = [regex]::Match($attrs, 'Message\s*=\s*"([^"]*)"')
        if (-not $condM.Success) { continue }
        $launches += @{ Condition = $condM.Groups[1].Value; Message = $(if ($msgM.Success) { $msgM.Groups[1].Value } else { '' }) }
    }

    # 検出結果プロパティを参照する Launch 条件を特定。
    $launchHit = $null
    foreach ($lx in $launches) {
        foreach ($prop in $resultProps) {
            if ($lx.Condition -match ('\b' + [regex]::Escape($prop) + '\b')) { $launchHit = $lx; break }
        }
        if ($null -ne $launchHit) { break }
    }
    if ($null -eq $launchHit) {
        Add-RFinding 'error' 'runtime-check:launch' "検出結果プロパティ ($($resultProps -join ', ')) を参照する <Launch> 条件が .wxs にありません（未検出時にインストールを停止できない）"
        return $findings
    }

    # ゲートは全検査結果の終了コード 0 を要求しなければならない（レビュー P1 —
    # 一部のプロパティしかゲートしない条件はフレームワーク不足を検出できない）。
    # MSI プロパティ名は大文字小文字を区別するため大文字小文字を区別して照合する。
    foreach ($prop in $resultProps) {
        $zeroPattern = '\b' + [regex]::Escape($prop) + '\s*=\s*0\b'
        if ($launchHit.Condition -cnotmatch $zeroPattern) {
            Add-RFinding 'error' 'runtime-check:launch' "Launch 条件に '$prop = 0' がありません（ゲートは全検査結果の終了コード 0 を要求する必要があります — レビュー P1）: '$($launchHit.Condition)'"
        }
    }

    # 条件は 'Installed' と検出結果プロパティ以外のプロパティを参照してはならない
    # （stale レジストリマーカー条件の再導入・外部プロパティによるバイパスを遮断 —
    # レビュー P1/P2）。MSI 条件演算子（AND / OR / NOT）はプロパティではない。
    $seenUnknown = @{}
    foreach ($m in [regex]::Matches($launchHit.Condition, '[A-Za-z_][A-Za-z0-9_]*')) {
        $tok = $m.Value
        if ($tok -ieq 'Installed' -or $tok -ieq 'and' -or $tok -ieq 'or' -or $tok -ieq 'not') { continue }
        $known = $false
        foreach ($prop in $resultProps) { if ($tok -ceq $prop) { $known = $true; break } }
        if (-not $known -and -not $seenUnknown.ContainsKey($tok)) {
            $seenUnknown[$tok] = $true
            Add-RFinding 'error' 'runtime-check:launch' "Launch 条件が 'Installed' でも検出結果プロパティでもないプロパティ '$tok' を参照しています — ゲートは netfx:DotNetCompatibilityCheck の結果にのみ依存しなければなりません（stale レジストリマーカー条件 / 外部プロパティバイパスの遮断 — レビュー P1/P2）: '$($launchHit.Condition)'"
        }
    }

    # 明確な利用者向けメッセージ（messageMustMention を全て含む + 255 文字以内）。
    foreach ($token in $mentionTokens) {
        if ($launchHit.Message -notmatch [regex]::Escape([string]$token)) {
            Add-RFinding 'error' 'runtime-check:message' "Launch メッセージに必須文言 '$token' が含まれていません（messageMustMention）"
        }
    }
    if ([string]::IsNullOrWhiteSpace($launchHit.Message)) {
        Add-RFinding 'error' 'runtime-check:message' 'Launch メッセージが空です（未検出時の明確なエラー文言が必要）'
    }
    elseif ($launchHit.Message.Length -gt 255) {
        # MSI LaunchCondition.Description 列は 255 文字（ICE03/WIX1076 — 超過は MSI ビルド時
        # 警告 + 表示時切り詰め）。[ProductName] 展開後の余裕も含め検査する。
        Add-RFinding 'error' 'runtime-check:message-length' "Launch メッセージが 255 文字を超えています（$($launchHit.Message.Length) 文字）— MSI LaunchCondition.Description 列制限（ICE03/WIX1076）で切り詰まり、利用者向けエラーが欠けうる"
    }

    # 新規インストールのみをブロックするガード（アンインストール/メンテナンスは通す）。
    if ($launchHit.Condition -notmatch '\bInstalled\b') {
        Add-RFinding 'error' 'runtime-check:guard' "Launch 条件に 'Installed' ガードがありません（アンインストール/メンテナンスまでブロックしうる）"
    }

    return $findings
}

# ---------------------------------------------------------------------------
# Test-SigningPolicy — G1 コード署名方針の静的検証（VELO-94 / ADR 0017）
# ---------------------------------------------------------------------------
function Get-CiUploadArtifactSteps {
    <#
        GitHub Actions ワークフロー YAML テキストから actions/upload-artifact の
        ステップを全て解析する純粋関数（ファイル I/O なし — VELO-94 / 独立レビュー M1）。
        各 upload ステップ（コメント行を除く）について 1  object を返す:
          @{ Name; RawName; Path; Line }
            Name   : 静的に解決できる成果物名（末尾コメント・外側引用符を除去済み・
                     成果物名として有効な文字集合 [A-Za-z0-9._-]+ のみ）。
                     解決できない場合（name: 欠落 / ${{ }} 式 / 空 / 無効文字 /
                     非標準フォーマット）は $null — 呼び出し側（Test-SigningPolicy）は
                     解決不能なステップを全て error として扱う（fail-closed —
                     読めない upload を黙って通過させない・独立レビュー M1）。
            RawName: 解析前の name: 生値（診断用）。不在なら $null。
            Path   : with.path の連結テキスト（インライン値 + ブロックスカラ /
                     YAML リスト項目の後続行を含む。path: キー行より深い
                     インデントの行のみ — 兄弟キーの値（if-no-files-found: 等）
                     を混入させない）。不在なら空文字列。
                     ciArtifacts.paths の宣言との完全一致突合に使う
                     （宣言と不一致の path = error — MSI 出力ディレクトリへの
                     持ち込み・式 path・path 欠落の遮断・再レビュー R1）。
            Line   : uses: 行の行番号（1 始まり・診断用）。
        解析規則（fail-closed 方向）:
          - コメント行（先頭非空白文字が #）はどのマッチにも含めない
            （uses: 行のコメント化もステップとして数えない）。
          - uses: 行から次ステップ / インデント復帰までをステップ範囲とし、
            その中の with: ブロック内キーのみ name: / path: を採用する
            （ステップレベルの name: は成果物名ではない — 混同しない）。
            path: より先でも name: は採用対象（キー順は不問）。uses: と with: の
            間に他のキー（if: 等）があっても可。uses: 行・name: 値の末尾コメント
            （' #' 形式）も除去して扱う。
          - with: が uses: より前にある等、範囲内を走査では拾えない非標準形は
            Name = $null になる → 呼び出し側が error（標準形への修正か
            manifest の同時更新を強制する）。
    #>
    param([string]$WorkflowText)

    $steps = New-Object System.Collections.ArrayList
    if ([string]::IsNullOrWhiteSpace($WorkflowText)) { return $steps }

    $parsed = New-Object System.Collections.ArrayList
    foreach ($ln in ($WorkflowText -split "\r?\n")) {
        $trimmed = $ln.Trim()
        $indent = $ln.Length - $ln.TrimStart(' ').Length
        [void]$parsed.Add([pscustomobject]@{
            Trimmed   = $trimmed
            Indent    = $indent
            IsComment = $trimmed.StartsWith('#')
            IsBlank   = [string]::IsNullOrWhiteSpace($trimmed)
        })
    }

    for ($i = 0; $i -lt $parsed.Count; $i++) {
        $line = $parsed[$i]
        if ($line.IsComment -or $line.IsBlank) { continue }
        # '- uses: actions/upload-artifact@v4'（dash と同一行）と
        # 'uses: actions/upload-artifact@v4'（独立行）の両形式に対応する。
        if ($line.Trimmed -notmatch '^(-\s+)?uses:\s*actions/upload-artifact') { continue }

        # ステップのキーインデント: dash 接頭辞の分だけ右にずれる
        # （'- uses:' 形式では後続キー 'with:' は行インデント + 接頭辞長）。
        $dashOffset = 0
        if ($line.Trimmed -match '^-\s+') { $dashOffset = $Matches[0].Length }
        $stepIndent = $line.Indent + $dashOffset
        $rawName = $null
        $nameSet = $false
        $pathSet = $false
        $pathIndent = -1
        $pathLines = New-Object System.Collections.ArrayList
        $inWith = $false

        for ($j = $i + 1; $j -lt $parsed.Count; $j++) {
            $l2 = $parsed[$j]
            if ($l2.IsComment -or $l2.IsBlank) { continue }
            if ($l2.Indent -lt $stepIndent) { break }
            if ($l2.Indent -eq $stepIndent) {
                if ($l2.Trimmed.StartsWith('-')) { break }  # 次のステップ（リスト項目）
                if ($l2.Trimmed -match '^with:\s*(#.*)?$') { $inWith = $true; continue }
                $inWith = $false  # その他のステップレベルキー（if: / run: 等）→ with 終了
                continue
            }
            if (-not $inWith) { continue }
            if (-not $nameSet -and $l2.Trimmed -match '^name:\s*(.*)$') {
                $rawName = $Matches[1]
                $nameSet = $true
                continue
            }
            if (-not $pathSet -and $l2.Trimmed -match '^path:\s*(.*)$') {
                $pathSet = $true
                $pathIndent = $l2.Indent
                $v = $Matches[1]
                if ($v -notmatch '^[|>]' -and -not [string]::IsNullOrWhiteSpace($v)) {
                    [void]$pathLines.Add($v)  # インライン値（| / > は後続行を収集）
                }
                continue
            }
            if ($pathSet -and $l2.Indent -gt $pathIndent) {
                # path ブロックスカラ / YAML リスト項目の後続行
                # （path: キー行より深いインデントの行のみ — 同インデントの
                # 兄弟キー（実ワークフローの if-no-files-found: 等）は収集しない。
                # 兄弟キーが path 値に混入すると完全一致突合が壊れる）。
                [void]$pathLines.Add($l2.Trimmed)
            }
        }

        # name: 末尾コメント除去 → 外側引用符除去 → 静的解決可否の判定。
        $name = $null
        if ($nameSet) {
            $v = ([string]$rawName) -replace '\s+#.*$', ''
            $v = $v.Trim()
            if ($v.Length -ge 2 -and
                (($v.StartsWith('"') -and $v.EndsWith('"')) -or ($v.StartsWith("'") -and $v.EndsWith("'")))) {
                $v = $v.Substring(1, $v.Length - 2).Trim()
            }
            if (-not [string]::IsNullOrWhiteSpace($v) -and
                $v -notmatch '\$\{\{' -and $v -match '^[A-Za-z0-9._-]+$') {
                $name = $v
            }
        }

        [void]$steps.Add([pscustomobject]@{
            Name    = $name
            RawName = $rawName
            Path    = ($pathLines -join "`n")
            Line    = ($i + 1)
        })
    }
    return $steps
}

function Test-MSISignatureState {
    <#
        Authenticode 署名状態（Get-AuthenticodeSignature の .Status 文字列）を期待状態
        （'unsigned' / 'signed'）と突き合わせ、期待外なら指摘を返す純粋関数（VELO-94）。
        一致する場合は $null。
          - 期待 'unsigned'（verifiedSignedArtifacts=false 中の CI 成果物）:
            Status が 'NotSigned' こと。それ以外（Valid / NotTrusted / HashMismatch /
            UnknownError 等 = 署名または署名の試みが存在する）はすべて error —
            未署名 MSI が「署名済み」として振る舞う経路と、意図せず署名/改変された
            MSI の CI 成果物への混入の両方を遮断する。
          - 期待 'signed'（G1-b 移行後 — 現状 pin により到達不可）:
            Status が 'Valid' こと。NotSigned は error（未署名を署名済みと偽る経路）、
            その他の非 Valid は error（署名は存在するが検証不能）。
        判定は 'NotSigned' の大文字小文字厳密比較（未知の文字列は「署名あり側」=
        期待 'unsigned' では error となる fail-closed 方向）。
        空 / 空白（状態不明）は常に error（判定不能を PASS にしない）。
    #>
    param(
        [AllowNull()][string]$SignatureStatus,
        [Parameter(Mandatory)][ValidateSet('unsigned', 'signed')][string]$ExpectedState
    )

    if ([string]::IsNullOrWhiteSpace($SignatureStatus)) {
        return [pscustomobject]@{
            Level = 'error'; Check = 'msi-signature-state'
            Message = 'Authenticode 署名状態を読取できません（判定不能 — 未検証を PASS にしない）'
        }
    }

    $hasSignature = ($SignatureStatus -cne 'NotSigned')
    if ($ExpectedState -eq 'unsigned') {
        if ($hasSignature) {
            return [pscustomobject]@{
                Level = 'error'; Check = 'msi-signature-state'
                Message = "MSI に署名（または署名の試み）が存在します（Status=$SignatureStatus）— signing.verifiedSignedArtifacts=false の間、CI がビルドした MSI は NotSigned でなければなりません（未署名成果物との混同・改変混入の遮断 — ADR 0017 決定 3）"
            }
        }
        return $null
    }

    # ExpectedState = 'signed'
    if (-not $hasSignature) {
        return [pscustomobject]@{
            Level = 'error'; Check = 'msi-signature-state'
            Message = "MSI が未署名です（Status=NotSigned）— 期待状態 'signed'（未署名成果物を署名済みとして提示する経路の遮断）"
        }
    }
    if ($SignatureStatus -cne 'Valid') {
        return [pscustomobject]@{
            Level = 'error'; Check = 'msi-signature-state'
            Message = "MSI の署名状態が Valid ではありません（Status=$SignatureStatus）— 署名済み成果物には検証可能な署名と タイムスタンプが必要です（G1-b 検証項目 — ADR 0017 決定 5）"
        }
    }
    return $null
}

function Test-SigningPolicy {
    <#
        戻り値: 指摘の配列（PSCustomObject @{ Level; Check; Message }）— Test-ReleaseManifest と
        同じ形。G1 コード署名方針（VELO-94 / docs/adr/0017-code-signing-policy-g1.md）の
        静的整合を検証する — manifest 'signing' セクション ↔ リポジトリ実物 ↔ CI ワークフロー:

          signing-section      : manifest.signing の存在（G1 方針の機械可読 SSOT）。
          signing-policy-doc   : policyDocument の宣言と実在（方針 ADR）。
          signing-status       : status が許可値（policy-defined / implemented / verified —
                                 大文字小文字を区別する完全一致）。'verified' は
                                 verifiedSignedArtifacts=true を要求するが、そのフラグは
                                 false に pin されている（G1-b 移行はコード変更 +
                                 独立レビューを必須とする）。
          signing-verified-pin : verifiedSignedArtifacts は true にできない（実署名 + 署名検証 +
                                 実機検証の証跡と独立レビューが必要 — 未検証を主張しない。
                                 verifiedOnRealMachine pin と同じ契約）。
          signing-timestamp    : timestampRequired = true 必須（RFC 3161 タイムスタンプなしの
                                 署名は証明書有効期限切れと同時に検証不能になる）。
          signing-scope        : scope.include / scope.exclude が方針宣言値の集合と
                                 大文字小文字を区別する集合完全一致
                                 （include = *.exe / *.dll / *.msi、exclude = *.sys のみ —
                                 再レビューの任意指摘として採用: パターンの列挙変異
                                 （*.ms? / *.s?s 等）・追加・削除・重複・ワイルドカードは
                                 全て error。旧「個別パターン走査」方式は網羅不完全だった）。
                                 網羅検査（requiredFiles の PE / MSI が include で
                                 カバーされること）は pin 緩和時の防御として残す。
          signing-ci-artifacts : ciArtifacts.msi は 'unsigned' を含む名称が必須
                                 （verifiedSignedArtifacts=false の間 — 未署名 MSI を
                                 署名済みと誤認させる名称の防止）。ciArtifacts.workflow の実在。
                                 .github/workflows/ 以下の全 *.yml / *.yaml を走査し、
                                 全 upload-artifact について:
                                 (a) 静的に解決可能な名前を持つこと（name: 欠落 / 式 /
                                 非標準フォーマット = error — 独立レビュー M1:
                                 解決できない upload を黙って通過させない）、
                                 (b) ciArtifacts 宣言と一致すること（未宣言の追加 = 失敗）、
                                 (c) path が ciArtifacts.paths の宣言と完全一致すること
                                 （再レビュー R1: 成果物ごとの許可 path を manifest が
                                 SSOT として宣言する — '.msi' 文字列検索では MSI 出力
                                 ディレクトリ（installer/wix/bin 等）への持ち込みが
                                 素通りしたため。式 path・path 欠落（デフォルト =
                                 ワークスペース全体）も遮断。宣言済み成果物の path
                                 宣言欠落・未宣言エントリも error）、
                                 (d) 件数照合（再レビュー R2: コメント行を除く
                                 actions/upload-artifact 出現行数 = 解析済みステップ数 —
                                 引用符付き uses: / "uses": キー / フロー記法
                                 - { uses: ... } 等は解析できない書き方でも
                                 fail-closed）を検査する。
                                 MSI 成果物が全ワークフローのいずれかに実在すること
                                 （fail-closed — 名称変更・削除・解決不能は全て失敗し、
                                 manifest の同時更新を強制する）。
                                 対象外（明示・独立レビュー M1 / 再レビュー）:
                                 upload-artifact 以外の公開手段（gh release /
                                 action-gh-release 等の GitHub Release 公開・ローカル
                                 composite action 内の upload）とフォーク版 action
                                 （someone/upload-artifact 等）は検出しない —
                                 公開リリースゲートは G1-b の検査 3（ADR 0017 決定 3）
                                 で全署名対象の署名検証と一起に実装する。
          signing-gate-g1      : futureGates に G1 が存在し requiresApproval=true。
                                 verifiedSignedArtifacts=false の間、G1 の status は
                                 完了を宣言しない許可値のみ通す（not-started /
                                 in-progress / blocked* — 許可値方式。done / signed /
                                 approved / closed / released 等の完了・完了を示唆する
                                 値は全て拒否・独立レビュー M3 — 未実施を PASS にしない）。

        これは「方針宣言の静的整合」であり、実署名の証明ではない（G1-b）。
        ビルド済み MSI の実際の Authenticode 状態検査は scripts/inspect-msi.ps1
        （Windows 専用・Test-MSISignatureState を利用）が別途行う。
    #>
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$RepoRoot
    )

    $findings = New-Object System.Collections.ArrayList
    function Add-SFinding {
        param([string]$Level, [string]$Check, [string]$Message)
        [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
    }

    $signing = $Manifest.signing
    if ($null -eq $signing) {
        Add-SFinding 'error' 'signing-section' 'manifest.signing がありません（G1 コード署名方針の機械可読 SSOT 宣言が必要 — docs/adr/0017-code-signing-policy-g1.md）'
        return $findings
    }

    # --- policyDocument（方針 ADR の実在）--------------------------------------
    $policyDoc = [string]$signing.policyDocument
    if ([string]::IsNullOrWhiteSpace($policyDoc)) {
        Add-SFinding 'error' 'signing-policy-doc' 'signing.policyDocument は必須（方針 ADR へのパス）'
    }
    else {
        $policyDocPath = Join-Path $RepoRoot ($policyDoc.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $policyDocPath -PathType Leaf)) {
            Add-SFinding 'error' 'signing-policy-doc' "方針文書が存在しません: $policyDoc"
        }
    }

    # --- status（許可値 + 'verified' は pin と矛盾するため不可）------------------
    # 許可値照合は大文字小文字を区別する完全一致（'Verified' のような大文字違いは
    # 許可値外として拒否 — pin 矛盾照合（-ceq 'verified'）と照合方向を揃え、
    # 大文字違いが黙って通る経路を塞ぐ・独立レビュー M3）。
    $allowedSigningStatuses = @('policy-defined', 'implemented', 'verified')
    $signingStatus = [string]$signing.status
    if (@($allowedSigningStatuses | Where-Object { $_ -ceq $signingStatus }).Count -eq 0) {
        Add-SFinding 'error' 'signing-status' "signing.status がサポート範囲外: '$signingStatus'（サポート: $($allowedSigningStatuses -join ', ') — 大文字小文字を区別する完全一致）"
    }

    # --- verifiedSignedArtifacts pin（未検証を主張しない）------------------------
    $verifiedSigned = $signing.verifiedSignedArtifacts
    if ($verifiedSigned -isnot [bool] -or $verifiedSigned -ne $false) {
        Add-SFinding 'error' 'signing-verified-pin' 'signing.verifiedSignedArtifacts は true にできない（実署名 + 署名検証 + 実機検証の証跡と独立レビューが必要 — G1-b 移行。未検証を主張しない）'
    }
    if ($signingStatus -ceq 'verified' -and ($verifiedSigned -isnot [bool] -or $verifiedSigned -ne $true)) {
        Add-SFinding 'error' 'signing-status' "signing.status='verified' は verifiedSignedArtifacts=true を要求しますが、そのフラグは false に pin されています（G1-b 移行には証跡 + 独立レビュー + コード/pin の更新が必要 — ADR 0017 決定 5）"
    }

    # --- timestampRequired（タイムスタンプなし署名は証明書有効期限切れで無効）-----
    if ($signing.timestampRequired -isnot [bool] -or $signing.timestampRequired -ne $true) {
        Add-SFinding 'error' 'signing-timestamp' 'signing.timestampRequired は true でなければなりません（RFC 3161 タイムスタンプなしの署名は証明書有効期限切れと同時に検証不能になる）'
    }

    # --- scope（対象網羅 + *.sys 除外 pin）---------------------------------------
    $scope = $signing.scope
    $include = @(); if ($null -ne $scope) { $include = @($scope.include) | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } }
    $exclude = @(); if ($null -ne $scope) { $exclude = @($scope.exclude) | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } }
    if ($include.Count -eq 0) {
        Add-SFinding 'error' 'signing-scope' 'signing.scope.include が空（署名対象の宣言が必要 — ADR 0017 決定 1）'
    }

    # 配布 PE ファイル（requiredFiles の *.exe / *.dll）の網羅。
    foreach ($c in @($Manifest.components)) {
        foreach ($f in @($c.requiredFiles)) {
            $file = [string]$f
            if ($file -match '\.(exe|dll)$') {
                $covered = $false
                foreach ($p in $include) {
                    if ($file -like ([string]$p)) { $covered = $true; break }
                }
                if (-not $covered) {
                    Add-SFinding 'error' 'signing-scope' "配布 PE ファイルが signing.scope.include でカバーされていません: $($c.id)/$file（公開前に署名対象 — 均一ルールに例外なし）"
                }
            }
        }
    }

    # MSI の網羅（packaging.format が msi のとき *.msi パターン必須）。
    $pkgFormat = [string]$Manifest.packaging.format
    if ($pkgFormat -match 'msi') {
        $msiCovered = @($include | Where-Object { ([string]$_).EndsWith('.msi', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
        if (-not $msiCovered) {
            Add-SFinding 'error' 'signing-scope' 'packaging.format が MSI ですが signing.scope.include に *.msi パターンがありません（インストーラーは署名対象の trust anchor — ADR 0017 決定 1）'
        }
    }

    # パターン集合 pin（再レビューの任意指摘 — 採用）: include / exclude は現在の
    # 方針宣言値と**集合して完全一致**（大文字小文字を区別）しなければならない。
    # パターンの列挙変異（*.ms? / *.s?s 等）・追加・削除・重複・ワイルドカードは
    # 全て error — 方針変更にはコード + manifest の同時更新と独立レビューが必要。
    # これは旧「個別パターン走査」方式（*.sys 完全一致 pin + ワイルドカード /
    # PE 一致除外の検出）の置き換え: 列挙に基づく遮断は本質的に網羅不完全
    # （*.ms? 等の列挙変異が素通りした — 独立レビュー M3 + 再レビュー）。
    # 現行方針: include = 配布 PE（*.exe / *.dll）+ MSI（*.msi）、
    # exclude = *.sys のみ（ドライバーは G3 の attestation/WHQL 経路 —
    # ADR 0017 決定 1）。上の網羅検査は pin 緩和時の防御として残す。
    $allowedInclude = @('*.exe', '*.dll', '*.msi')
    $allowedExclude = @('*.sys')
    $includeStrs = @($include | ForEach-Object { [string]$_ })
    $excludeStrs = @($exclude | ForEach-Object { [string]$_ })
    if ($includeStrs.Count -ne $allowedInclude.Count -or
        @($includeStrs | Where-Object { $allowedInclude -cnotcontains $_ }).Count -gt 0) {
        Add-SFinding 'error' 'signing-scope' "signing.scope.include が方針宣言値の集合 ($($allowedInclude -join ', ') — 大文字小文字を区別する集合完全一致) から外れています（実際: [$($includeStrs -join ', ')]）— パターンの列挙変異（*.ms? 等）・追加・削除・重複・ワイルドカードは不可（方針変更にはコード + manifest の同時更新と独立レビューが必要 — ADR 0017 決定 1）"
    }
    if ($excludeStrs.Count -ne $allowedExclude.Count -or
        @($excludeStrs | Where-Object { $allowedExclude -cnotcontains $_ }).Count -gt 0) {
        Add-SFinding 'error' 'signing-scope' "signing.scope.exclude が方針宣言値の集合 ($($allowedExclude -join ', ') — 大文字小文字を区別する集合完全一致) から外れています（実際: [$($excludeStrs -join ', ')]）— 正当な除外は *.sys のみ（ドライバーは G3 の attestation/WHQL 経路 — 一括除外 / ワイルドカード / 特定パターン / 列挙変異は不可 — ADR 0017 決定 1）"
    }

    # --- ciArtifacts（未署名成果物の公開防止ゲート・静的部分）----------------------
    $ci = $signing.ciArtifacts
    $msiArtifact = if ($null -ne $ci) { [string]$ci.msi } else { '' }
    $workflowRel = if ($null -ne $ci) { [string]$ci.workflow } else { '' }

    if ([string]::IsNullOrWhiteSpace($msiArtifact)) {
        Add-SFinding 'error' 'signing-ci-artifacts' 'signing.ciArtifacts.msi は必須（ビルド済み MSI を収める CI 成果物名の宣言）'
    }
    elseif ($verifiedSigned -isnot [bool] -or $verifiedSigned -ne $true) {
        # verifiedSignedArtifacts=false の間（現状は常に）は 'unsigned' を含む名称が必須。
        if ($msiArtifact -notlike '*unsigned*') {
            Add-SFinding 'error' 'signing-ci-artifacts' "signing.ciArtifacts.msi ('$msiArtifact') は 'unsigned' を含まなければなりません（未署名 MSI を署名済みと誤認させる名称の防止 — ADR 0017 決定 3）"
        }
    }

    if ([string]::IsNullOrWhiteSpace($workflowRel)) {
        Add-SFinding 'error' 'signing-ci-artifacts' 'signing.ciArtifacts.workflow は必須（CI ワークフローへのパス — upload-artifact 名との突合対象）'
    }
    else {
        $workflowPath = Join-Path $RepoRoot ($workflowRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $workflowPath -PathType Leaf)) {
            Add-SFinding 'error' 'signing-ci-artifacts' "CI ワークフローが存在しません: $workflowRel"
        }
    }

    # .github/workflows/ 以下の全 *.yml / *.yaml を走査する（単一ファイルの突合では
    # 別ファイル / フォーマット変異による迂回を許すため — 独立レビュー M1）。
    # 全 upload-artifact について:
    #   (a) 静的に解決可能な名前があること（name: 欠落 / 式 / 非標準フォーマットは
    #       error — 解決できない upload を黙って通過させない。fail-closed）、
    #   (b) ciArtifacts 宣言と一致すること（未宣言の追加 = 公開防止ゲートの迂回）、
    #   (c) path が ciArtifacts.paths の宣言と**完全一致**すること
    #       （再レビュー R1 — '.msi' 文字列検索では MSI の出力ディレクトリ
    #       （installer/wix/bin 等）への持ち込みが素通りしたため、成果物ごとの
    #       許可 path を manifest に宣言し完全一致を必須にする。式 path・
    #       path 欠落（デフォルト = ワークスペース全体 = MSI 含む）も遮断）、
    #   (d) 件数照合（再レビュー R2 — 引用符付き uses: / "uses": キー /
    #       フロー記法 - { uses: ... } 等はステップとして解析できない。
    #       コメント行を除く actions/upload-artifact 出現行数と解析済み
    #       ステップ数が一致しなければ error — 個別の書き方に対応しなくても
    #       fail-closed）。
    $wfDir = Join-Path (Join-Path $RepoRoot '.github') 'workflows'
    if (-not (Test-Path -LiteralPath $wfDir -PathType Container)) {
        Add-SFinding 'error' 'signing-ci-artifacts' '.github/workflows/ ディレクトリがありません（upload-artifact を突合できません — fail-closed — 独立レビュー M1）'
    }
    else {
        $wfFiles = @(Get-ChildItem -LiteralPath $wfDir -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '\.(yml|yaml)$' })
        if ($wfFiles.Count -eq 0) {
            Add-SFinding 'error' 'signing-ci-artifacts' '.github/workflows/ に *.yml / *.yaml ファイルがありません（upload-artifact を突合できません — fail-closed — 独立レビュー M1）'
        }

        # 宣言済み成果物名（workflow / paths / $ で始まるメタデータ除外 — R1）。
        $declared = @()
        if ($null -ne $ci) {
            $declared = @($ci.PSObject.Properties |
                Where-Object {
                    $_.Name -cne 'workflow' -and $_.Name -cne 'paths' -and
                    -not $_.Name.StartsWith('$') -and
                    -not [string]::IsNullOrWhiteSpace([string]$_.Value)
                } |
                ForEach-Object { [string]$_.Value })
        }

        # R1: 宣言済み成果物それぞれに ciArtifacts.paths の完全一致 path 宣言が
        # 必須（欠落は fail-closed — 未宣言の path を黙って許可しない）。
        $pathsMap = if ($null -ne $ci) { $ci.paths } else { $null }
        function Get-SDeclaredArtifactPath {
            param([string]$ArtifactName)
            if ($null -eq $pathsMap) { return $null }
            $prop = @($pathsMap.PSObject.Properties | Where-Object { $_.Name -ceq $ArtifactName })
            if ($prop.Count -eq 0) { return $null }
            $v = [string]$prop[0].Value
            if ([string]::IsNullOrWhiteSpace($v)) { return $null }
            return $v
        }
        foreach ($d in $declared) {
            if ($null -eq (Get-SDeclaredArtifactPath -ArtifactName $d)) {
                Add-SFinding 'error' 'signing-ci-artifacts' "宣言済み成果物 '$d' に signing.ciArtifacts.paths の path 宣言がありません（成果物ごとの許可 path は必須 — 完全一致突合の前提。fail-closed — 再レビュー R1）"
            }
        }
        # R1: paths に未宣言の成果物のエントリがないこと（ stale 宣言の防止）。
        if ($null -ne $pathsMap) {
            foreach ($p in @($pathsMap.PSObject.Properties)) {
                if ($p.Name.StartsWith('$')) { continue }
                if ($declared -cnotcontains $p.Name) {
                    Add-SFinding 'error' 'signing-ci-artifacts' "signing.ciArtifacts.paths に未宣言の成果物 '$($p.Name)' のエントリがあります（ciArtifacts に成果物を宣言するか paths エントリを削除してください — fail-closed — 再レビュー R1）"
                }
            }
        }

        $allNames = New-Object System.Collections.ArrayList
        foreach ($wf in $wfFiles) {
            $wfText = Get-Content -LiteralPath $wf.FullName -Raw
            $wfSteps = @(Get-CiUploadArtifactSteps -WorkflowText $wfText)

            # R2: 件数照合 — コメント行を除き actions/upload-artifact を含む行は
            # 全て upload ステップでなければならない。解析できない書き方
            # （引用符 / "uses": キー / フロー記法等）は steps に現れないため
            # 不一致 = error（fail-closed — 個別の書き方への対応を不要にする）。
            $uaLineCount = @(($wfText -split "\r?\n") | Where-Object {
                    -not $_.TrimStart().StartsWith('#') -and $_ -imatch 'actions/upload-artifact'
                }).Count
            if ($uaLineCount -gt $wfSteps.Count) {
                Add-SFinding 'error' 'signing-ci-artifacts' "$($wf.Name): actions/upload-artifact の参照が $($uaLineCount) 行ありますがステップとして解析できたのは $($wfSteps.Count) 件です（引用符付き uses: / "uses": キー / フロー記法 - { uses: ... } 等 — 解析できない upload を黙って通過させない。fail-closed: 標準形（uses: actions/upload-artifact@vN → with: → name: / path:）に修正してください — ADR 0017 決定 3 / 再レビュー R2）"
            }

            foreach ($step in $wfSteps) {
                if ($null -eq $step.Name) {
                    Add-SFinding 'error' 'signing-ci-artifacts' "upload-artifact の成果物名を静的に解決できません（$($wf.Name) 行 $($step.Line) — name: 欠落 / 式 / 非標準フォーマット）— fail-closed: 標準形に修正するか manifest を同時更新してください（ADR 0017 決定 3 / 独立レビュー M1）"
                    continue
                }
                [void]$allNames.Add($step.Name)
                if ($declared -cnotcontains $step.Name) {
                    Add-SFinding 'error' 'signing-ci-artifacts' "CI upload-artifact '$($step.Name)'（$($wf.Name) 行 $($step.Line)）が manifest signing.ciArtifacts に宣言されていません（未署名成果物の名称は manifest で管理 — 同時更新が必要 — ADR 0017 決定 3）"
                    continue
                }
                # R1: path は ciArtifacts.paths の宣言と完全一致（順序・大文字小文字
                # 含む）でなければならない。不一致（ MSI 出力ディレクトリへの持ち込み・
                # 式・欠落 = デフォルトのワークスペース全体 upload・任意の値）は全て error。
                $declaredPath = Get-SDeclaredArtifactPath -ArtifactName $step.Name
                if ($null -ne $declaredPath -and $step.Path -cne $declaredPath) {
                    Add-SFinding 'error' 'signing-ci-artifacts' "upload-artifact '$($step.Name)'（$($wf.Name) 行 $($step.Line)）の path が signing.ciArtifacts.paths の宣言 ('$declaredPath') と完全一致しません（実際: '$($step.Path)'）— 成果物ごとの許可 path は manifest が SSOT（MSI の他成果物への持ち込み・式 path・path 欠落の遮断 — 再レビュー R1）"
                }
            }
        }

        # MSI 成果物が全ワークフローのいずれかに実在すること（fail-closed —
        # 名称変更・削除・解決不能は全て失敗し、manifest / ワークフローの
        # 同時更新を強制する）。
        if (-not [string]::IsNullOrWhiteSpace($msiArtifact) -and @($allNames) -cnotcontains $msiArtifact) {
            Add-SFinding 'error' 'signing-ci-artifacts' ".github/workflows/ に '$msiArtifact' という名前の upload-artifact がありません（名称変更・削除・解決不能 — fail-closed。実在確認と manifest の同時更新が必要 — ADR 0017 決定 3）"
        }
    }

    # --- futureGates の G1 整合（未実施を PASS にしない）--------------------------
    $g1Gates = @($Manifest.futureGates | Where-Object { [string]$_.id -ceq 'G1' })
    if ($g1Gates.Count -eq 0) {
        Add-SFinding 'error' 'signing-gate-g1' 'futureGates に G1（コード署名ゲート）がありません（宣言が必要 — docs/RELEASE_AND_INSTALL.md セクション 8）'
    }
    else {
        $g1 = $g1Gates[0]
        if ($g1.requiresApproval -isnot [bool] -or $g1.requiresApproval -ne $true) {
            Add-SFinding 'error' 'signing-gate-g1' 'G1 は requiresApproval=true でなければなりません（実署名には明示的な承認が必要）'
        }
        if ($verifiedSigned -isnot [bool] -or $verifiedSigned -ne $true) {
            # 許可値方式（独立レビュー M3）: pin が false の間は「完了を宣言しない」
            # 値のみ通す。禁止語方式（done 等の除外）では signed / approved /
            # closed / released 等の別の完了・完了示唆値が通ってしまうため不可。
            $g1StatusRaw = [string]$g1.status
            $g1StatusNorm = $g1StatusRaw.Trim().ToLowerInvariant()
            $allowedOpenStatuses = @('not-started', 'in-progress', 'blocked')
            if (@($allowedOpenStatuses | Where-Object { $_ -ceq $g1StatusNorm }).Count -eq 0 -and
                $g1StatusNorm -notlike 'blocked-*') {
                Add-SFinding 'error' 'signing-gate-g1' "G1 の status ('$g1StatusRaw') が許可される未完了値（not-started / in-progress / blocked*）の範囲外です — signing.verifiedSignedArtifacts は false に pin されています（完了を主張する経路の遮断 — 未実施を PASS にしない。G1-b の証跡 + 独立レビューが必要 — ADR 0017 決定 5）"
            }
        }
    }

    return $findings
}

# ---------------------------------------------------------------------------
# Get-PeMachineId — PE/COFF Machine フィールドの読取り（VELO-41）
# ---------------------------------------------------------------------------
function Get-PeMachineId {
    <#
        Windows PE/COFF ヘッダーの Machine フィールド（offset: PE署名+4、uint16 LE）を返す。
          0x8664 = AMD64 (x64) / 0x014C = I386 (x86・AnyCPU アセンブリの慣行値) /
          0xAA64 = ARM64 / 0x01C0 = ARM / 0x0200 = IA64
        ファイル本体は読まない（DOS ヘッダー + PE 署名 + Machine の先頭数バイトのみを
        FileStream で位置指定読み取り）。アセンブリの実行・ロードは起こりえない。
        不在 / 64 バイト未満 / 'MZ' でない / e_lfanew 範囲外 / PE 署名不正 / 読取りエラー
        → $null（呼び出し側は「読めない」を指摘として扱える）。
    #>
    param([Parameter(Mandatory)][string]$FilePath)

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) { return $null }
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($FilePath, [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        if ($fs.Length -lt 64) { return $null }
        $hdr = New-Object byte[] 64
        $read = $fs.Read($hdr, 0, 64)
        if ($read -lt 64) { return $null }
        if ($hdr[0] -ne 0x4D -or $hdr[1] -ne 0x5A) { return $null }   # 'MZ'
        $peOffset = [System.BitConverter]::ToUInt32($hdr, 0x3C)       # e_lfanew
        if ($peOffset -lt 64 -or ($peOffset + 6) -gt $fs.Length) { return $null }
        $fs.Position = $peOffset
        $sig = New-Object byte[] 6
        $read = $fs.Read($sig, 0, 6)
        if ($read -lt 6) { return $null }
        if ($sig[0] -ne 0x50 -or $sig[1] -ne 0x45 -or $sig[2] -ne 0 -or $sig[3] -ne 0) { return $null }  # PE\0\0
        return [System.BitConverter]::ToUInt16($sig, 4)
    }
    catch {
        return $null
    }
    finally {
        if ($null -ne $fs) { $fs.Dispose() }
    }
}

# ---------------------------------------------------------------------------
# Format-PeMachineName — PE マシン名の人間可読表現（VELO-41）
# ---------------------------------------------------------------------------
function Format-PeMachineName {
    param([AllowNull()][object]$MachineId)
    if ($null -eq $MachineId) { return '読取り不可' }
    switch ([int]$MachineId) {
        0x8664 { return 'AMD64 (x64)' }
        0x014C { return 'I386 (x86 / AnyCPU)' }
        0xAA64 { return 'ARM64' }
        0x01C0 { return 'ARM' }
        0x0200 { return 'IA64' }
        default { return ('不明 (0x{0:X4})' -f [int]$MachineId) }
    }
}

# ---------------------------------------------------------------------------
# Get-RuntimeConfigFrameworkEntries — runtimeconfig.json の name+version エントリ（VELO-41）
# ---------------------------------------------------------------------------
function Get-RuntimeConfigFrameworkEntries {
    <#
        Get-RuntimeConfigFrameworks の拡張版（バージョンも返す）。shape は publish 方式で違う:
          - framework-dependent: runtimeOptions.framework（単一オブジェクト）
          - self-contained / single-file: runtimeOptions.frameworks（配列）
        各エントリ = @{ Name; Version }（ハッシュテーブル）。不在 / 破損 JSON /
        runtimeOptions 不在 → 空配列。
    #>
    param([Parameter(Mandatory)][string]$RuntimeConfigPath)

    if (-not (Test-Path -LiteralPath $RuntimeConfigPath -PathType Leaf)) { return @() }
    try {
        $json = Get-Content -LiteralPath $RuntimeConfigPath -Raw | ConvertFrom-Json -Depth 32
    }
    catch {
        return @()
    }
    $opts = $json.runtimeOptions
    if ($null -eq $opts) { return @() }

    $entries = @()
    if ($null -ne $opts.frameworks) {
        foreach ($fw in @($opts.frameworks)) {
            if ($null -ne $fw.name) {
                $entries += @{ Name = [string]$fw.name; Version = [string]$fw.version }
            }
        }
    }
    if ($null -ne $opts.framework) {
        if ($null -ne $opts.framework.name) {
            $entries += @{ Name = [string]$opts.framework.name; Version = [string]$opts.framework.version }
        }
    }
    return $entries
}

# ---------------------------------------------------------------------------
# Get-TargetRuntimeMajorVersion — target.runtime のメジャー整数抽出（VELO-41）
# ---------------------------------------------------------------------------
function Get-TargetRuntimeMajorVersion {
    <#
        manifest target.runtime（例: ".NET 10" / ".NET 10.0"）からメジャーバージョンの
        整数を取り出す（最初の整数列）。数字を含まない / 空 → $null。
        注: 「最初の整数列」のみを解釈する単純な抽出（".NET Framework 4.8" のような
        別系列は対象外 — 本リポジトリの manifest は ".NET 10" 形式）。
    #>
    param([AllowNull()][string]$TargetRuntime)
    if ([string]::IsNullOrWhiteSpace($TargetRuntime)) { return $null }
    $m = [regex]::Match($TargetRuntime, '\d+')
    if (-not $m.Success) { return $null }
    return [int]$m.Value
}

# ---------------------------------------------------------------------------
# Get-SelfContainedRuntimeMarkers — 自己完結ランタイムファイルの検出（VELO-41）
# ---------------------------------------------------------------------------
function Get-SelfContainedRuntimeMarkers {
    <#
        framework-dependent ペイロードに「あってはならない」= .NET ランタイム本体の
        ファイル一覧を再帰検索する（大文字小文字を区別しない）。見つかったファイル名
        の配列を返す（空 = ランタイム同梱なし）。
        マーカーは Windows ランタイム同梱 publish に現れる固有ファイルに限定する
        （依存ライブラリと混同しないもののみ）。
    #>
    param(
        [Parameter(Mandatory)][string]$OutputDir,
        [string[]]$Markers = @(
            'coreclr.dll',
            'hostfxr.dll',
            'hostpolicy.dll',
            'System.Private.CoreLib.dll',
            'mscordaccore.dll',
            'mscordbi.dll',
            'clr.dll',
            'createdump.exe'
        )
    )

    $found = @()
    if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) { return $found }
    $files = @(Get-ChildItem -LiteralPath $OutputDir -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($marker in $Markers) {
        if ([string]::IsNullOrWhiteSpace($marker)) { continue }
        foreach ($f in $files) {
            if ($f.Name.Equals($marker, [StringComparison]::OrdinalIgnoreCase)) { $found += $f.Name }
        }
    }
    return $found
}

# ---------------------------------------------------------------------------
# Test-ReleasePrerequisites — publish 成果物のリリース前提チェック（VELO-41）
# ---------------------------------------------------------------------------
function Test-ReleasePrerequisites {
    <#
        戻り値: 指摘の配列（PSCustomObject @{ Level; Check; Message }）— Test-ReleaseManifest と
        同じ形。リリース publish 成果物（scripts/publish-components.ps1 のマージレイアウト）が
        manifest の配布前提を「明示的に」宣言しているかを静的検査する（VELO-41）:

          prereq:target              : target.runtime がメジャー整数として解釈可能。
          prereq:deployment          : deployment が framework-dependent 以外の shape は
                                       warning（本チェックのマーカー検査は framework-dependent
                                       の形状をカバー）。
          prereq:framework-dependent : framework-dependent 宣言なのにランタイム本体
                                       （coreclr.dll 等）を同梱していないこと。
          prereq:entrypoint:<id>     : entryPoint が成果物に存在。
          prereq:runtimeconfig:<id>  : <assemblyName>.runtimeconfig.json が存在しパース可能。
          prereq:runtime:<id>        : runtimeconfig が component.runtime を
                                       target のメジャーバージョンで宣言している。
          prereq:x64:<id>            : entryPoint の PE マシン = AMD64（win-x64 RID の
                                       apphost）。主アセンブリ dll（存在する場合）は
                                       AMD64 または AnyCPU(I386)（x64 上で動作）。
          prereq:assembly-version:<id>: 主アセンブリのバージョン core = manifest.product.version
                                       core（「同一のバージョン入力」の成果物側確認。
                                       主アセンブリの不在・読取り不能も error）。
          prereq:architecture        : ペイロード全 *.exe = AMD64、全 *.dll = AMD64 /
                                       AnyCPU(I386)（意図しない他アーキテクチャの混入検出）。

        これは「成果物の前提宣言と manifest の静的整合」であり、ターゲットマシンに
        ランタイムがインストール済みであること・インストール/実行が成功することの
        証明ではない（ゲート G2 — docs/RELEASE_AND_INSTALL.md セクション 8）。
        ファイル本体は実行せず、PE ヘッダーとアセンブリメタデータのみを読む。
    #>
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$OutputDir
    )

    $findings = New-Object System.Collections.ArrayList
    function Add-PrereqFinding {
        param([string]$Level, [string]$Check, [string]$Message)
        [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
    }

    if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
        Add-PrereqFinding 'error' 'prereq:output' "出力ディレクトリが存在しません: $OutputDir"
        return $findings
    }
    # .NET の API は PowerShell の現在位置を参照しないため、相対パスを絶対パスにしておく。
    $OutputDir = (Resolve-Path -LiteralPath $OutputDir).ProviderPath

    # --- target ランタイムのメジャーバージョン ---------------------------------
    $targetMajor = Get-TargetRuntimeMajorVersion -TargetRuntime ([string]$Manifest.target.runtime)
    if ($null -eq $targetMajor) {
        Add-PrereqFinding 'error' 'prereq:target' "target.runtime からメジャーバージョンを解釈できません: '$($Manifest.target.runtime)'（例: '.NET 10'）"
    }

    # --- deployment 形状（framework-dependent 契約） ----------------------------
    $deployment = ([string]$Manifest.target.deployment).Trim()
    if ($deployment -ine 'framework-dependent') {
        Add-PrereqFinding 'warning' 'prereq:deployment' "target.deployment='$deployment' — マーカー検査は framework-dependent 形状をカバーするためスキップ"
    }
    else {
        $markers = @(Get-SelfContainedRuntimeMarkers -OutputDir $OutputDir)
        if ($markers.Count -gt 0) {
            Add-PrereqFinding 'error' 'prereq:framework-dependent' "ペイロードに自己完結ランタイムのファイルが同梱されています（target.deployment=framework-dependent と矛盾）: $($markers -join ', ')"
        }
    }

    # --- コンポーネントごと ------------------------------------------------------
    foreach ($c in @($Manifest.components)) {
        $id = [string]$c.id
        $entryPoint = [string]$c.entryPoint
        $assemblyName = [string]$c.assemblyName

        # entryPoint の存在
        $entryPath = Join-Path $OutputDir $entryPoint
        $entryExists = Test-Path -LiteralPath $entryPath -PathType Leaf
        if (-not $entryExists) {
            Add-PrereqFinding 'error' "prereq:entrypoint:$id" "entryPoint が publish 成果物に存在しません: $entryPoint"
        }

        # runtimeconfig.json（存在 + パース + ランタイム宣言）
        $rcPath = Join-Path $OutputDir ($assemblyName + '.runtimeconfig.json')
        if (-not (Test-Path -LiteralPath $rcPath -PathType Leaf)) {
            Add-PrereqFinding 'error' "prereq:runtimeconfig:$id" "runtimeconfig.json が存在しません: $assemblyName.runtimeconfig.json"
        }
        else {
            $entries = @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath $rcPath)
            if ($entries.Count -eq 0) {
                Add-PrereqFinding 'error' "prereq:runtimeconfig:$id" "runtimeconfig.json を検出/パースできません: $rcPath"
            }
            else {
                $declared = @($entries | Where-Object { $_.Name -ieq [string]$c.runtime })
                if ($declared.Count -eq 0) {
                    $names = @($entries | ForEach-Object { "$($_.Name) $($_.Version)" }) -join ', '
                    Add-PrereqFinding 'error' "prereq:runtime:$id" "runtimeconfig が必須ランタイム '$($c.runtime)' を宣言していません（実物: $names）"
                }
                elseif ($null -ne $targetMajor) {
                    $versionOk = $false
                    foreach ($d in $declared) {
                        $vm = [regex]::Match([string]$d.Version, '^(\d+)')
                        if ($vm.Success -and [int]$vm.Groups[1].Value -eq $targetMajor) { $versionOk = $true; break }
                    }
                    if (-not $versionOk) {
                        $vers = @($declared | ForEach-Object { [string]$_.Version }) -join ', '
                        Add-PrereqFinding 'error' "prereq:runtime:$id" "宣言ランタイム '$($c.runtime)' のバージョン ($vers) が target のメジャー .NET $targetMajor と一致しません"
                    }
                }
            }
        }

        # x64（entryPoint = AMD64 必須 / 主 dll は AMD64 または AnyCPU）
        if ($entryExists) {
            $machine = Get-PeMachineId -FilePath $entryPath
            if ($null -eq $machine) {
                Add-PrereqFinding 'error' "prereq:x64:$id" "entryPoint の PE ヘッダーを読めません: $entryPoint"
            }
            elseif ([int]$machine -ne 0x8664) {
                Add-PrereqFinding 'error' "prereq:x64:$id" "entryPoint が x64 (AMD64) ではありません: $entryPoint（実際: $(Format-PeMachineName $machine)）"
            }
        }
        $mainDll = Join-Path $OutputDir ($assemblyName + '.dll')
        if (Test-Path -LiteralPath $mainDll -PathType Leaf) {
            $dllMachine = Get-PeMachineId -FilePath $mainDll
            if ($null -eq $dllMachine) {
                Add-PrereqFinding 'error' "prereq:x64:$id" "主アセンブリの PE ヘッダーを読めません: $assemblyName.dll"
            }
            elseif (([int]$dllMachine -ne 0x8664) -and ([int]$dllMachine -ne 0x014C)) {
                Add-PrereqFinding 'error' "prereq:x64:$id" "主アセンブリのアーキテクチャが x64/AnyCPU の外です: $assemblyName.dll（実際: $(Format-PeMachineName $dllMachine)）"
            }

            # アセンブリバージョン ↔ manifest.product.version（同一バージョン入力の確認）
            $expectedCore = (([string]$Manifest.product.version) -split '[-+]')[0]
            try {
                $asmVer = [System.Reflection.AssemblyName]::GetAssemblyName($mainDll).Version
                $asmCore = '{0}.{1}.{2}' -f $asmVer.Major, $asmVer.Minor, $asmVer.Build
                if ($asmCore -cne $expectedCore) {
                    Add-PrereqFinding 'error' "prereq:assembly-version:$id" "アセンブリバージョン ($asmCore) が manifest.product.version ($expectedCore) と不一致 — Directory.Build.props の同期を確認"
                }
            }
            catch {
                Add-PrereqFinding 'error' "prereq:assembly-version:$id" "アセンブリバージョンを読めませんでした: $assemblyName.dll ($($_.Exception.Message))"
            }
        }
        else {
            Add-PrereqFinding 'error' "prereq:assembly-version:$id" "主アセンブリが publish 成果物に存在せず、アセンブリバージョンを確認できません: $assemblyName.dll"
        }
    }

    # --- グローバルなアーキテクチャ全走査（意図しない他アーキテクチャの混入検出） ----
    foreach ($f in @(Get-ChildItem -LiteralPath $OutputDir -Recurse -File -ErrorAction SilentlyContinue)) {
        if ($f.Extension -inotmatch '^\.(exe|dll)$') { continue }
        $machine = Get-PeMachineId -FilePath $f.FullName
        if ($null -eq $machine) {
            Add-PrereqFinding 'error' 'prereq:architecture' "PE ヘッダーを読めません: $($f.Name)"
            continue
        }
        if ($f.Extension -ieq '.exe') {
            if ([int]$machine -ne 0x8664) {
                Add-PrereqFinding 'error' 'prereq:architecture' "実行可能ファイルが AMD64 ではありません: $($f.Name)（実際: $(Format-PeMachineName $machine)）"
            }
        }
        elseif (([int]$machine -ne 0x8664) -and ([int]$machine -ne 0x014C)) {
            Add-PrereqFinding 'error' 'prereq:architecture' "ライブラリのアーキテクチャが x64/AnyCPU の外です: $($f.Name)（実際: $(Format-PeMachineName $machine)）"
        }
    }

    return $findings
}

# ---------------------------------------------------------------------------
# Read-ReleaseManifestJson — マニフェストの読み込み
# ---------------------------------------------------------------------------
function Read-ReleaseManifestJson {
    param([Parameter(Mandatory)][string]$ManifestPath)

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Release manifest が見つかりません: $ManifestPath"
    }
    $text = Get-Content -LiteralPath $ManifestPath -Raw
    try {
        return ($text | ConvertFrom-Json -Depth 32)
    }
    catch {
        throw "Release manifest の JSON パースに失敗しました: $ManifestPath`n$($_.Exception.Message)"
    }
}

# ---------------------------------------------------------------------------
# Test-ReleaseManifest — マニフェスト全体のリポジトリ整合チェック
# ---------------------------------------------------------------------------
function Test-ReleaseManifest {
    <#
        戻り値: 指摘の配列。各要素 = PSCustomObject @{ Level; Check; Message }
          - Level: 'error'（Result を失敗にする）/ 'warning'（情報のみ）
        チェック一覧（docs/RELEASE_AND_INSTALL.md セクション 9）:
          manifest-version / product-name / product-version / target-declared /
          component-ids / component:<id>（プロジェクト存在・csproj 整合・
          entryPoint・requiredFiles・runtime）/ component-kinds /
          service-name（コード定数との一致）/ ipc-constants（コード定数との一致）/
          ipc-config-consistency（ipc と configDefaults の整合）/
          config-defaults（appsettings.json との双方向深比較）/
          path-templates（%VAR% ルート・".." 禁止）/
          uninstall-remove / uninstall-keep / uninstall-never-touch /
          safety（安全フラグ）/ future-gates（承認ゲートの宣言）
    #>
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$RepoRoot
    )

    $findings = New-Object System.Collections.ArrayList

    function Add-Finding {
        param([string]$Level, [string]$Check, [string]$Message)
        [void]$findings.Add([pscustomobject]@{ Level = $Level; Check = $Check; Message = $Message })
    }

    # --- manifestVersion ---------------------------------------------------
    $supportedManifestVersions = @(1)
    if ($null -eq $Manifest.manifestVersion -or
        $supportedManifestVersions -notcontains [int]$Manifest.manifestVersion) {
        Add-Finding 'error' 'manifest-version' "manifestVersion がサポート範囲外: '$($Manifest.manifestVersion)'（サポート: $($supportedManifestVersions -join ', ')）"
    }

    # --- product -----------------------------------------------------------
    if ([string]::IsNullOrWhiteSpace($Manifest.product.name) -or
        [string]::IsNullOrWhiteSpace($Manifest.product.internalName)) {
        Add-Finding 'error' 'product-name' 'product.name / product.internalName は必須（空不可）'
    }
    if (-not (Test-SemVer ([string]$Manifest.product.version))) {
        Add-Finding 'error' 'product-version' "product.version が SemVer 2.0.0 ではありません: '$($Manifest.product.version)'"
    }

    # --- target ------------------------------------------------------------
    if ([string]::IsNullOrWhiteSpace($Manifest.target.os) -or
        [string]::IsNullOrWhiteSpace($Manifest.target.runtime) -or
        [string]::IsNullOrWhiteSpace($Manifest.target.deployment)) {
        Add-Finding 'error' 'target-declared' 'target.os / target.runtime / target.deployment は必須（配布対象の宣言が不完全）'
    }

    # --- components ----------------------------------------------------------
    $components = @($Manifest.components)
    if ($components.Count -eq 0) {
        Add-Finding 'error' 'components' 'components が空（配布対象なし）'
    }

    $seenIds = @{}
    $kinds = @{}
    foreach ($c in $components) {
        $id = [string]$c.id
        if ([string]::IsNullOrWhiteSpace($id)) {
            Add-Finding 'error' 'component:<unknown>' 'component.id が空'
            continue
        }
        if ($seenIds.ContainsKey($id)) {
            Add-Finding 'error' 'component-ids' "component.id の重複: '$id'"
        }
        $seenIds[$id] = $true

        $kind = [string]$c.kind
        if (@('gui', 'service', 'cli') -notcontains $kind) {
            Add-Finding 'error' "component:$id" "kind が不正: '$kind'（gui / service / cli のいずれか）"
        }
        else {
            $kinds[$kind] = $true
        }

        if ([string]::IsNullOrWhiteSpace($c.project)) {
            Add-Finding 'error' "component:$id" 'project が空'
            continue
        }
        $projectPath = Join-Path $RepoRoot ($c.project.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
            Add-Finding 'error' "component:$id" "プロジェクトが存在しません: $($c.project)"
            continue
        }

        $projInfo = Get-CSharpProjectInfo -ProjectPath $projectPath
        if ($null -eq $projInfo) {
            Add-Finding 'error' "component:$id" ".csproj をパースできません: $($c.project)"
            continue
        }
        if ($projInfo.AssemblyName -cne [string]$c.assemblyName) {
            Add-Finding 'error' "component:$id" "AssemblyName が csproj と不一致: manifest='$($c.assemblyName)' / csproj='$($projInfo.AssemblyName)'"
        }
        if ($projInfo.TargetFramework -cne [string]$c.targetFramework) {
            Add-Finding 'error' "component:$id" "TargetFramework が csproj と不一致: manifest='$($c.targetFramework)' / csproj='$($projInfo.TargetFramework)'"
        }
        if ([string]::IsNullOrWhiteSpace($c.entryPoint) -or
            $c.entryPoint -cne ([string]$c.assemblyName + '.exe')) {
            Add-Finding 'error' "component:$id" "entryPoint が assemblyName + '.exe' と不一致: '$($c.entryPoint)'（期待: '$($c.assemblyName).exe'）"
        }
        if ($null -eq $c.requiredFiles -or @($c.requiredFiles).Count -eq 0) {
            Add-Finding 'error' "component:$id" 'requiredFiles が空（配布対象ファイル一覧の宣言が必要）'
        }
        if ([string]::IsNullOrWhiteSpace($c.runtime)) {
            Add-Finding 'error' "component:$id" 'runtime が空（必要なランタイムの宣言が必要）'
        }
    }

    if (-not $kinds.ContainsKey('gui')) {
        Add-Finding 'error' 'component-kinds' "kind='gui' のコンポーネントがありません（GUI は配布対象）"
    }
    if (-not $kinds.ContainsKey('service')) {
        Add-Finding 'error' 'component-kinds' "kind='service' のコンポーネントがありません（Service は配布対象）"
    }

    # --- service セクション vs コード定数 ------------------------------------
    $serviceOptionsPath = Join-Path $RepoRoot ('src/MultiLAN.Service/MultiLANServiceOptions.cs')
    $codeServiceName = Get-ConstValue -FilePath $serviceOptionsPath -ConstName 'DefaultServiceName'
    if ($null -eq $codeServiceName) {
        Add-Finding 'error' 'service-name' "コード定数の抽出に失敗: $serviceOptionsPath の DefaultServiceName"
    }
    elseif ([string]$Manifest.service.serviceName -cne [string]$codeServiceName) {
        Add-Finding 'error' 'service-name' "serviceName がコード定数と不一致: manifest='$($Manifest.service.serviceName)' / code='$codeServiceName'"
    }
    if ([bool]$Manifest.service.verifiedOnRealMachine) {
        Add-Finding 'error' 'service-verified-flag' 'service.verifiedOnRealMachine は true にできない（実機検証はゲート G2。未検証を主張しない）'
    }

    # --- IPC 定数 vs コード定数 ----------------------------------------------
    $ipcProtocolPath = Join-Path $RepoRoot ('src/MultiLAN.Core/Ipc/IpcProtocol.cs')
    $codePipeName = Get-ConstValue -FilePath $ipcProtocolPath -ConstName 'DefaultPipeName'
    $codeProtocolVersion = Get-ConstValue -FilePath $ipcProtocolPath -ConstName 'Version'
    $codeMaxRequest = Get-ConstValue -FilePath $ipcProtocolPath -ConstName 'DefaultMaxRequestBytes'
    $codeMaxResponse = Get-ConstValue -FilePath $ipcProtocolPath -ConstName 'DefaultMaxResponseBytes'

    if ($null -eq $codePipeName -or $null -eq $codeProtocolVersion -or
        $null -eq $codeMaxRequest -or $null -eq $codeMaxResponse) {
        Add-Finding 'error' 'ipc-constants' "コード定数の抽出に失敗: $ipcProtocolPath（DefaultPipeName / Version / DefaultMaxRequestBytes / DefaultMaxResponseBytes）"
    }
    else {
        if ([string]$Manifest.ipc.pipeName -cne [string]$codePipeName) {
            Add-Finding 'error' 'ipc-constants' "pipeName がコード定数と不一致: manifest='$($Manifest.ipc.pipeName)' / code='$codePipeName'"
        }
        if ([int]$Manifest.ipc.protocolVersion -ne [int]$codeProtocolVersion) {
            Add-Finding 'error' 'ipc-constants' "protocolVersion がコード定数と不一致: manifest=$($Manifest.ipc.protocolVersion) / code=$codeProtocolVersion"
        }
        if ([long]$Manifest.ipc.maxRequestBytes -ne [long]$codeMaxRequest) {
            Add-Finding 'error' 'ipc-constants' "maxRequestBytes がコード定数と不一致: manifest=$($Manifest.ipc.maxRequestBytes) / code=$codeMaxRequest"
        }
        if ([long]$Manifest.ipc.maxResponseBytes -ne [long]$codeMaxResponse) {
            Add-Finding 'error' 'ipc-constants' "maxResponseBytes がコード定数と不一致: manifest=$($Manifest.ipc.maxResponseBytes) / code=$codeMaxResponse"
        }
    }

    # --- configDefaults vs appsettings.json ----------------------------------
    if ([string]::IsNullOrWhiteSpace($Manifest.configDefaults.source) -or
        [string]::IsNullOrWhiteSpace($Manifest.configDefaults.section)) {
        Add-Finding 'error' 'config-defaults' 'configDefaults.source / configDefaults.section は必須'
    }
    else {
        $appSettingsPath = Join-Path $RepoRoot ($Manifest.configDefaults.source.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $appSettingsPath -PathType Leaf)) {
            Add-Finding 'error' 'config-defaults' "設定ファイルが存在しません: $($Manifest.configDefaults.source)"
        }
        else {
            $appSettings = Read-ReleaseManifestJson -ManifestPath $appSettingsPath
            $sectionName = [string]$Manifest.configDefaults.section
            $actualSection = $appSettings.$sectionName
            if ($null -eq $actualSection) {
                Add-Finding 'error' 'config-defaults' "appsettings.json にセクション '$sectionName' がありません"
            }
            else {
                $diffs = @(Compare-ConfigDefaults -Expected $Manifest.configDefaults.values -Actual $actualSection)
                foreach ($d in $diffs) {
                    Add-Finding 'error' 'config-defaults' "$($Manifest.configDefaults.source) の既定値が manifest と不一致 — $d"
                }
            }
        }

        # ipc と configDefaults の整合（MaxRequestBytes / MaxResponseBytes が両所で同じこと）
        if ($null -ne $Manifest.configDefaults.values) {
            $cfgMaxRequest = $Manifest.configDefaults.values.MaxRequestBytes
            $cfgMaxResponse = $Manifest.configDefaults.values.MaxResponseBytes
            if ($null -ne $cfgMaxRequest -and [long]$Manifest.ipc.maxRequestBytes -ne [long]$cfgMaxRequest) {
                Add-Finding 'error' 'ipc-config-consistency' "ipc.maxRequestBytes ($($Manifest.ipc.maxRequestBytes)) と configDefaults.values.MaxRequestBytes ($cfgMaxRequest) が不一致"
            }
            if ($null -ne $cfgMaxResponse -and [long]$Manifest.ipc.maxResponseBytes -ne [long]$cfgMaxResponse) {
                Add-Finding 'error' 'ipc-config-consistency' "ipc.maxResponseBytes ($($Manifest.ipc.maxResponseBytes)) と configDefaults.values.MaxResponseBytes ($cfgMaxResponse) が不一致"
            }
        }
    }

    # --- paths: %VAR% テンプレートのみ・".." 禁止 ------------------------------
    $paths = $Manifest.paths
    $requiredPathKeys = @('installRoot', 'programDataRoot', 'userLocalRoot', 'startMenuRoot')
    foreach ($key in $requiredPathKeys) {
        $value = [string]$paths.$key
        if ([string]::IsNullOrWhiteSpace($value)) {
            Add-Finding 'error' 'path-templates' "paths.$key は必須"
            continue
        }
        if (-not (Test-ReleasePathSafety -Path $value -AllowedRoots @($value))) {
            # 自身をルートとして許容しつつ、".." / 絶対パスのみを拒否するIntent。
            Add-Finding 'error' 'path-templates' "paths.$key が不正なテンプレート: '$value'（%VAR% ルート始まり・'..' 禁止・絶対パス禁止）"
        }
    }

    # --- uninstall: 削除範囲 / 保持範囲 / 絶対触らない範囲 ---------------------
    $installRoot = [string]$paths.installRoot
    $startMenuRoot = [string]$paths.startMenuRoot
    $removeAllowed = @($installRoot, $startMenuRoot) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    foreach ($p in @($Manifest.uninstall.remove)) {
        if (-not (Test-ReleasePathSafety -Path $p -AllowedRoots $removeAllowed)) {
            Add-Finding 'error' 'uninstall-remove' "削除範囲が installRoot / startMenuRoot 配下ではありません: '$p'"
        }
    }
    if ($null -eq $Manifest.uninstall.remove -or @($Manifest.uninstall.remove).Count -eq 0) {
        Add-Finding 'error' 'uninstall-remove' 'uninstall.remove が空（インストール物の削除範囲を宣言する必要あり）'
    }

    $keepAllowed = @([string]$paths.programDataRoot, [string]$paths.userLocalRoot) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    foreach ($p in @($Manifest.uninstall.keep)) {
        if (-not (Test-ReleasePathSafety -Path $p -AllowedRoots $keepAllowed)) {
            Add-Finding 'error' 'uninstall-keep' "保持範囲が programDataRoot / userLocalRoot 配下ではありません: '$p'"
        }
    }
    if ($null -eq $Manifest.uninstall.keep -or @($Manifest.uninstall.keep).Count -eq 0) {
        Add-Finding 'warning' 'uninstall-keep' 'uninstall.keep が空（保持範囲の宣言なし — 意図であれば warning として許容）'
    }

    if ($null -eq $Manifest.uninstall.neverTouch -or @($Manifest.uninstall.neverTouch).Count -eq 0) {
        Add-Finding 'error' 'uninstall-never-touch' 'uninstall.neverTouch が空（絶対に触らない範囲の宣言が必要 — ネットワーク設定/セキュリティ機能等）'
    }

    # --- safety: 安全フラグ ---------------------------------------------------
    $mustBeFalse = @('changesNetworkConfiguration', 'disablesSecurityFeatures', 'installsDrivers', 'opensInboundPorts')
    foreach ($flag in $mustBeFalse) {
        $value = $Manifest.safety.$flag
        if ($value -isnot [bool] -or $value -ne $false) {
            Add-Finding 'error' 'safety' "safety.$flag は false でなければなりません（現在: '$value'）— ネットワーク設定変更/セキュリティ機能無効化/ドライバー導入/インバウンドポート開放はこの設計の範囲外"
        }
    }
    if ($Manifest.safety.installRequiresElevation -isnot [bool] -or $Manifest.safety.installRequiresElevation -ne $true) {
        Add-Finding 'error' 'safety' 'safety.installRequiresElevation は true でなければなりません（Program Files へのインストールは管理者権限が必要 — 境界の偽装になる）'
    }
    # consoleModeRequiresElevation は型チェックではなく設計既定値 false に pin する
    # （コンソールモードは管理者不要 = 低権限パスが設計前提。true は権限境界の
    # 誤った宣言になるため拒否 — 独立レビュー #1 / Codex 指示 2026-12-16）。
    if ($Manifest.safety.consoleModeRequiresElevation -isnot [bool] -or $Manifest.safety.consoleModeRequiresElevation -ne $false) {
        Add-Finding 'error' 'safety' "safety.consoleModeRequiresElevation は false でなければなりません（コンソールモードは管理者不要が設計前提 — 現在: '$($Manifest.safety.consoleModeRequiresElevation)'）"
    }

    # --- futureGates: 承認ゲートの宣言 ----------------------------------------
    $gates = @($Manifest.futureGates)
    if ($gates.Count -eq 0) {
        Add-Finding 'error' 'future-gates' 'futureGates が空（WFP/署名/実機登録/MSI などの将来ゲートを宣言する必要あり）'
    }
    $seenGateIds = @{}
    foreach ($g in $gates) {
        $gid = [string]$g.id
        if ([string]::IsNullOrWhiteSpace($gid)) {
            Add-Finding 'error' 'future-gates' 'ゲートの id が空'
            continue
        }
        if ($seenGateIds.ContainsKey($gid)) {
            Add-Finding 'error' 'future-gates' "ゲート id の重複: '$gid'"
        }
        $seenGateIds[$gid] = $true
        if ([string]::IsNullOrWhiteSpace($g.name) -or [string]::IsNullOrWhiteSpace($g.status)) {
            Add-Finding 'error' 'future-gates' "ゲート '$gid' の name / status は必須"
        }
        if ($g.requiresApproval -isnot [bool] -or $g.requiresApproval -ne $true) {
            Add-Finding 'error' 'future-gates' "ゲート '$gid' は requiresApproval=true でなければなりません（将来ゲートは明示的な承認・検証を必須とする）"
        }
    }

    return $findings
}
