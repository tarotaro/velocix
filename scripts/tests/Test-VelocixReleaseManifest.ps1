<#
.SYNOPSIS
    VELOCIX — lib/VelocixReleaseManifest.ps1 のロジック検証（クロスプラットフォーム・VELO-9）

.DESCRIPTION
    scripts/lib/VelocixReleaseManifest.ps1 の純粋関数と
    Test-ReleaseManifest（マニフェスト <-> リポジトリ整合チェック）を、
    合成フィクスチャで検証するテストハーネス。Windows 固有情報を一切
    使わないため macOS / Linux の pwsh 7 でも実行でき、CI にも組み込める。

    検証対象:
      - Test-SemVer                 : SemVer 2.0.0 の受理/拒否
      - Get-ConstValue              : C# const 値抽出（string / int / 不在）
      - Get-CSharpProjectInfo       : .csproj プロパティ抽出（正常/欠落/破損）
      - Test-ReleasePathSafety      : %VAR% ルート配下・".." 禁止・絶対パス禁止
      - ConvertTo-FlatKeyValues /
        Compare-ConfigDefaults      : JSON ツリーの平坦化と深比較（正常/差分/欠落/過剰）
      - Get-MissingPublishFiles     : publish 成果物の必須ファイル照合（大文字小文字忽略）
      - Get-RuntimeConfigFrameworks : runtimeconfig.json パース（正常/欠落/破損）
      - Test-ReleaseManifest        : 合成フィクスチャ リポジトリに対する
                                      正常系 + 各チェックの異常系（35 変異）
                                      + 実リポジトリ マニフェストの統合スモーク
      VELO-41 追加:
      - Get-PeMachineId /
        Format-PeMachineName        : PE/COFF Machine ヘッダー読取り（合成 PE フィクスチャ・
                                      正常 3 + 不在/切取/非 PE）
      - Get-RuntimeConfigFrameworkEntries /
        Get-TargetRuntimeMajorVersion /
        Get-SelfContainedRuntimeMarkers: runtimeconfig の name+version エントリ /
                                      target メジャー抽出 / ランタイム同梱検出
      - Test-ReleasePrerequisites   : publish 成果物のリリース前提検査
                                      （正常系 + 変異 10 種 — 合成 publish 出力）
      VELO-94 追加（G1 コード署名方針 — docs/adr/0017）:
      - Get-CiUploadArtifactSteps   : CI ワークフロー YAML の upload-artifact
                                      ステップ解析（標準形 / 引用符 / 末尾コメント /
                                      キー順 / dash 同行 / 式・欠落 name → 解決不能 =
                                      呼び出し側 error / コメント化 → 0 ステップ）
      - Test-SigningPolicy          : G1 署名方針の静的整合（manifest signing ↔
                                      リポジトリ ↔ .github/workflows/ 全走査 —
                                      正常系 + 変異 + 独立レビュー M1/M3 迂回パターンの
                                      回帰 + 実リポジトリ統合スモーク）
      - Test-MSISignatureState      : MSI の Authenticode 署名状態判定
                                      （期待 unsigned/signed × NotSigned/Valid/
                                      HashMismatch/NotTrusted/空 — 純粋関数。
                                      inspect-msi.ps1 の判定ロジック）

    注意（誠実な報告）:
       このテストは「検証ロジック」を検証するもので、実 MSI のビルド・
       インストール・アンインストール・Windows サービス登録・署名・
       Windows 実機での配布物実行を検証するものではない。
       それらは docs/RELEASE_AND_INSTALL.md セクション 8 の将来ゲート
       （G1 署名 / G2 実機サービス登録 / G3 WFP / G4 MSI）が正本。
       期待値はすべて合成データ由来（実測値ではない）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixReleaseManifest.ps1
    pwsh -File scripts/tests/Test-VelocixReleaseManifest.ps1 -Verbose

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-9)
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixReleaseManifest.ps1')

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

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

function Assert-Throws {
    param([scriptblock]$Block, [string]$Name)
    try {
        & $Block | Out-Null
        $script:Fail++
        Write-Host "FAIL: $Name (例外が投げられませんでした)" -ForegroundColor Red
    }
    catch {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
}

function Assert-HasErrorFinding {
    param($Findings, [string]$Check, [string]$Name)
    $hit = @($Findings | Where-Object { $_.Level -eq 'error' -and $_.Check -eq $Check })
    Assert-True ($hit.Count -gt 0) $Name
}

function Assert-NoErrorFindings {
    param($Findings, [string]$Name)
    $errors = @($Findings | Where-Object { $_.Level -eq 'error' })
    if ($errors.Count -eq 0) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (error $($errors.Count) 件: $(($errors | ForEach-Object { "$($_.Check): $($_.Message)" }) -join ' / '))" -ForegroundColor Red
    }
}

# ---------------------------------------------------------------------------
# 合成フィクスチャ リポジトリの構築（一時的なディレクトリに作成）
# ---------------------------------------------------------------------------
$script:FixtureRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-manifest-test-' + $PID + '-' + (Get-Random))

function Write-FixtureFile {
    param([string]$RelativePath, [string]$Content)
    $full = Join-Path $script:FixtureRoot ($RelativePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    $dir = Split-Path -Parent $full
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    Set-Content -LiteralPath $full -Value $Content -Encoding UTF8 -NoNewline
}

function New-FixtureRepo {
    # 定数抽出は実ソースの既知の位置（src/MultiLAN.Service, src/MultiLAN.Core/Ipc）を
    # 読むため、フィクスチャもそこに配置する（csproj/appsettings は manifest 駆動で可変）。
    Write-FixtureFile 'src/MultiLAN.Service/MultiLANServiceOptions.cs' @'
namespace MultiLAN.Service;
public sealed class MultiLANServiceOptions
{
    public const string DefaultServiceName = "FixtureService";
}
'@
    Write-FixtureFile 'src/MultiLAN.Core/Ipc/IpcProtocol.cs' @'
namespace MultiLAN.Core.Ipc;
public static class IpcProtocol
{
    public const int Version = 2;
    public const string DefaultPipeName = "Fixture.Ipc.v2";
    public const int DefaultMaxRequestBytes = 32 * 1024;
    public const int DefaultMaxResponseBytes = 512 * 1024;
}
'@
    Write-FixtureFile 'src/Fixture.Service/appsettings.json' @'
{
  "FixtureService": {
    "MaxRequestBytes": 32768,
    "MaxResponseBytes": 524288,
    "MaxConcurrentConnections": 4,
    "NicRefreshInterval": "00:01:00"
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information"
    }
  }
}
'@
    Write-FixtureFile 'src/Fixture.Desktop/Fixture.Desktop.csproj' @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <AssemblyName>Fixture.Desktop</AssemblyName>
  </PropertyGroup>
</Project>
'@
    Write-FixtureFile 'src/Fixture.Service/Fixture.Service.csproj' @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>Fixture.Service</AssemblyName>
  </PropertyGroup>
</Project>
'@
    Write-FixtureFile 'src/Fixture.Cli/fixturecli.csproj' @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>fixturecli</AssemblyName>
  </PropertyGroup>
</Project>
'@
    # VELO-22: 製品バージョン単一ソース + WiX MSI プロジェクト（Test-PackagingConsistency 用）。
    Write-FixtureFile 'Directory.Build.props' @'
<Project>
  <PropertyGroup>
    <VelocixProductVersion>0.1.0</VelocixProductVersion>
    <Version>$(VelocixProductVersion)</Version>
  </PropertyGroup>
</Project>
'@
    Write-FixtureFile 'installer/wix/Fixture.Installer.wixproj' @'
<Project Sdk="WixToolset.Sdk/5.0.2">
  <PropertyGroup>
    <OutputType>Package</OutputType>
    <Platform>x64</Platform>
    <ProductName>Fixture Product</ProductName>
    <Manufacturer>FixtureCorp</Manufacturer>
    <ProductVersion>0.1.0</ProductVersion>
    <UpgradeCode>AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE</UpgradeCode>
    <ServiceName>FixtureService</ServiceName>
    <ServiceDisplayName>Fixture Service</ServiceDisplayName>
  </PropertyGroup>
</Project>
'@
    Write-FixtureFile 'installer/wix/Fixture.Package.wxs' @'
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
     xmlns:netfx="http://wixtoolset.org/schemas/v4/wxs/netfx">
  <Package Name="Fixture Product" Manufacturer="FixtureCorp" Version="0.1.0"
           UpgradeCode="AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE" Scope="perMachine" Compressed="yes">
    <netfx:DotNetCompatibilityCheck Id="FixtureDotNetCheckDesktop"
                                    Property="FixtureDesktopRuntimeCheck"
                                    RuntimeType="desktop"
                                    Platform="x64"
                                    Version="10.0.0"
                                    RollForward="Minor" />
    <netfx:DotNetCompatibilityCheck Id="FixtureDotNetCheckCore"
                                    Property="FixtureCoreRuntimeCheck"
                                    RuntimeType="core"
                                    Platform="x64"
                                    Version="10.0.0"
                                    RollForward="Minor" />
    <Launch
        Condition="Installed OR (FixtureDesktopRuntimeCheck = 0 AND FixtureCoreRuntimeCheck = 0)"
        Message="Fixture Product requires the .NET 10 Runtime (x64), which was not detected. Get the .NET 10 Desktop Runtime (x64) and run setup again. Setup will not download or install the runtime." />
  </Package>
</Wix>
'@
    Write-FixtureFile 'installer/release-manifest.json' $script:FixtureManifestJson
}

$script:FixtureManifestJson = @'
{
  "manifestVersion": 1,
  "product": {
    "name": "Fixture Product",
    "internalName": "Fixture",
    "version": "0.1.0",
    "versioningPolicy": "semver-2.0.0"
  },
  "target": {
    "os": "Windows 11 x64",
    "runtime": ".NET 10",
    "deployment": "framework-dependent"
  },
  "components": [
    {
      "id": "Fixture.Desktop",
      "kind": "gui",
      "project": "src/Fixture.Desktop/Fixture.Desktop.csproj",
      "targetFramework": "net10.0-windows",
      "assemblyName": "Fixture.Desktop",
      "entryPoint": "Fixture.Desktop.exe",
      "runtime": "Microsoft.WindowsDesktop.App",
      "requiredFiles": ["Fixture.Desktop.exe", "Fixture.Desktop.dll"]
    },
    {
      "id": "Fixture.Service",
      "kind": "service",
      "project": "src/Fixture.Service/Fixture.Service.csproj",
      "targetFramework": "net10.0",
      "assemblyName": "Fixture.Service",
      "entryPoint": "Fixture.Service.exe",
      "runtime": "Microsoft.NETCore.App",
      "requiredFiles": ["Fixture.Service.exe", "appsettings.json"]
    },
    {
      "id": "fixturecli",
      "kind": "cli",
      "project": "src/Fixture.Cli/fixturecli.csproj",
      "targetFramework": "net10.0",
      "assemblyName": "fixturecli",
      "entryPoint": "fixturecli.exe",
      "runtime": "Microsoft.NETCore.App",
      "requiredFiles": ["fixturecli.exe"]
    }
  ],
  "service": {
    "serviceName": "FixtureService",
    "displayName": "Fixture Service",
    "startMode": "automatic",
    "runUnder": "LocalService",
    "recoveryOnFailure": "restart",
    "verifiedOnRealMachine": false
  },
  "ipc": {
    "pipeName": "Fixture.Ipc.v2",
    "protocolVersion": 2,
    "maxRequestBytes": 32768,
    "maxResponseBytes": 524288
  },
  "configDefaults": {
    "source": "src/Fixture.Service/appsettings.json",
    "section": "FixtureService",
    "values": {
      "MaxRequestBytes": 32768,
      "MaxResponseBytes": 524288,
      "MaxConcurrentConnections": 4,
      "NicRefreshInterval": "00:01:00"
    }
  },
  "packaging": {
    "format": "wix-msi",
    "wixProject": "installer/wix/Fixture.Installer.wixproj",
    "manufacturer": "FixtureCorp",
    "installScope": "perMachine",
    "architecture": "x64",
    "upgradeCode": "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE",
    "runtimePrerequisite": {
      "mechanism": "wix-netfx-dotnetcompatibilitycheck-launchcondition",
      "autoInstallsRuntime": false,
      "wixFile": "installer/wix/Fixture.Package.wxs",
      "platform": "x64",
      "minimumVersion": "10.0.0",
      "rollForward": "Minor",
      "checks": [
        { "framework": "Microsoft.WindowsDesktop.App", "runtimeType": "desktop", "resultProperty": "FixtureDesktopRuntimeCheck", "requiredBy": ["Fixture.Desktop"] },
        { "framework": "Microsoft.NETCore.App", "runtimeType": "core", "resultProperty": "FixtureCoreRuntimeCheck", "requiredBy": ["Fixture.Service", "fixturecli"] }
      ],
      "messageMustMention": [".NET 10", "x64"],
      "verifiedOnRealMachine": false
    },
    "verifiedOnRealMachine": false
  },
  "paths": {
    "installRoot": "%ProgramFiles%\\Fixture",
    "programDataRoot": "%ProgramData%\\Fixture",
    "userLocalRoot": "%LOCALAPPDATA%\\Fixture",
    "startMenuRoot": "%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs"
  },
  "uninstall": {
    "remove": ["%ProgramFiles%\\Fixture"],
    "keep": ["%ProgramData%\\Fixture"],
    "keepPolicy": "fixture policy",
    "neverTouch": ["Windows network configuration"]
  },
  "safety": {
    "changesNetworkConfiguration": false,
    "disablesSecurityFeatures": false,
    "installsDrivers": false,
    "opensInboundPorts": false,
    "installRequiresElevation": true,
    "consoleModeRequiresElevation": false
  },
  "futureGates": [
    {
      "id": "G1",
      "name": "code-signing",
      "description": "fixture gate",
      "status": "not-started",
      "requiresApproval": true
    },
    {
      "id": "G4",
      "name": "msi-packaging",
      "description": "fixture gate",
      "status": "not-started",
      "requiresApproval": true
    }
  ]
}
'@

# 毎回 fresh なパース済みマニフェストを返す（変異テストはコピーを変更する）
function New-FixtureManifest {
    return ($script:FixtureManifestJson | ConvertFrom-Json -Depth 32)
}

try {
    New-FixtureRepo | Out-Null

    Write-Host '=== lib/VelocixReleaseManifest.ps1 ロジック検証（合成データ）===' -ForegroundColor Cyan

    # -----------------------------------------------------------------------
    # Test-SemVer
    # -----------------------------------------------------------------------
    Assert-True (Test-SemVer '0.1.0') 'SemVer: 0.1.0 受理'
    Assert-True (Test-SemVer '1.2.3') 'SemVer: 1.2.3 受理'
    Assert-True (Test-SemVer '1.0.0-alpha') 'SemVer: プレリリース 受理'
    Assert-True (Test-SemVer '1.0.0-alpha.1') 'SemVer: プレリリース ドット区切り 受理'
    Assert-True (Test-SemVer '1.0.0-alpha.1.beta.2') 'SemVer: プレリリース 複数識別子 受理'
    Assert-True (Test-SemVer '1.0.0+build.5') 'SemVer: ビルドメタデータ 受理'
    Assert-True (Test-SemVer '1.0.0-rc.1+exp.sha.5114f85') 'SemVer: プレリリース+ビルド 受理'
    Assert-True (-not (Test-SemVer '1.0')) 'SemVer: 2成分 拒否'
    Assert-True (-not (Test-SemVer '1')) 'SemVer: 1成分 拒否'
    Assert-True (-not (Test-SemVer '01.0.0')) 'SemVer: 先頭ゼロ 拒否'
    Assert-True (-not (Test-SemVer '1.0.0.0')) 'SemVer: 4成分 拒否'
    Assert-True (-not (Test-SemVer 'v1.0.0')) 'SemVer: v プレフィックス 拒否'
    Assert-True (-not (Test-SemVer '1.0.0-01')) 'SemVer: プレリリース数値先頭ゼロ 拒否'
    Assert-True (-not (Test-SemVer '1.0.0-alpha..1')) 'SemVer: 空識別子 拒否'
    Assert-True (-not (Test-SemVer '1.0.0+')) 'SemVer: 空ビルド 拒否'
    Assert-True (-not (Test-SemVer '')) 'SemVer: 空文字 拒否'
    Assert-True (-not (Test-SemVer $null)) 'SemVer: null 拒否'

    # -----------------------------------------------------------------------
    # Get-ConstValue
    # -----------------------------------------------------------------------
    $svcOpts = Join-Path $script:FixtureRoot 'src/MultiLAN.Service/MultiLANServiceOptions.cs'
    $ipcProto = Join-Path $script:FixtureRoot 'src/MultiLAN.Core/Ipc/IpcProtocol.cs'
    Assert-Equal 'FixtureService' (Get-ConstValue -FilePath $svcOpts -ConstName 'DefaultServiceName') 'ConstValue: string 定数'
    Assert-Equal 2 (Get-ConstValue -FilePath $ipcProto -ConstName 'Version') 'ConstValue: int 定数'
    Assert-Equal 'Fixture.Ipc.v2' (Get-ConstValue -FilePath $ipcProto -ConstName 'DefaultPipeName') 'ConstValue: 値にドットを含む string'
    Assert-Equal $null (Get-ConstValue -FilePath $svcOpts -ConstName 'NotExist') 'ConstValue: 不在の定数名 → null'
    Assert-Equal $null (Get-ConstValue -FilePath (Join-Path $script:FixtureRoot 'no-such.cs') -ConstName 'DefaultServiceName') 'ConstValue: 不在ファイル → null'

    # -----------------------------------------------------------------------
    # Get-CSharpProjectInfo
    # -----------------------------------------------------------------------
    $desktopCsproj = Join-Path $script:FixtureRoot 'src/Fixture.Desktop/Fixture.Desktop.csproj'
    $info = Get-CSharpProjectInfo -ProjectPath $desktopCsproj
    Assert-Equal 'Fixture.Desktop' $info.AssemblyName 'CsprojInfo: AssemblyName'
    Assert-Equal 'net10.0-windows' $info.TargetFramework 'CsprojInfo: TargetFramework'
    Assert-Equal 'WinExe' $info.OutputType 'CsprojInfo: OutputType'
    Assert-Equal $null (Get-CSharpProjectInfo -ProjectPath (Join-Path $script:FixtureRoot 'no-such.csproj')) 'CsprojInfo: 不在ファイル → null'
    $brokenCsproj = Join-Path $script:FixtureRoot 'src/Fixture.Cli/broken.csproj'
    Write-FixtureFile 'src/Fixture.Cli/broken.csproj' '<Project><PropertyGroup><AssemblyName>x</AssemblyName>'
    Assert-Equal $null (Get-CSharpProjectInfo -ProjectPath $brokenCsproj) 'CsprojInfo: 破損 XML → null'
    Remove-Item -LiteralPath $brokenCsproj -Force

    # -----------------------------------------------------------------------
    # Test-ReleasePathSafety
    # -----------------------------------------------------------------------
    $root = '%ProgramFiles%\VELOCIX'
    Assert-True (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIX' -AllowedRoots @($root)) 'PathSafety: ルート自身'
    Assert-True (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIX\sub' -AllowedRoots @($root)) 'PathSafety: ルート配下'
    Assert-True (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIX\sub\deep' -AllowedRoots @($root)) 'PathSafety: 多階層配下'
    Assert-True (-not (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIXX' -AllowedRoots @($root))) 'PathSafety: 接頭辞だまされ（VELOCIXX）拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path '%ProgramData%\VELOCIX' -AllowedRoots @($root))) 'PathSafety: 他ルート 拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path '%ProgramFiles%\..\Windows' -AllowedRoots @($root))) 'PathSafety: .. 拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path 'C:\Program Files\VELOCIX' -AllowedRoots @($root))) 'PathSafety: Windows 絶対パス 拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path '/etc/velocix' -AllowedRoots @($root))) 'PathSafety: Unix 絶対パス 拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path '' -AllowedRoots @($root))) 'PathSafety: 空文字 拒否'
    Assert-True (-not (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIX' -AllowedRoots @())) 'PathSafety: 許可ルート空 拒否'
    Assert-True (Test-ReleasePathSafety -Path '%ProgramFiles%\VELOCIX\Sub' -AllowedRoots @('%programfiles%\velocix')) 'PathSafety: 大文字小文字を区別しない'
    Assert-True (Test-ReleasePathSafety -Path '%LocalAppData%\Fixture' -AllowedRoots @('%LOCALAPPDATA%\Fixture', '%ProgramData%\Fixture')) 'PathSafety: 複数ルートのいずれか'

    # -----------------------------------------------------------------------
    # ConvertTo-FlatKeyValues / Compare-ConfigDefaults
    # -----------------------------------------------------------------------
    $jsonA = '{"MaxRequestBytes": 65536, "Nested": {"X": 1, "Y": "s"}, "Arr": [10, 20]}'
    $a = $jsonA | ConvertFrom-Json -Depth 32
    $flat = ConvertTo-FlatKeyValues -Object $a
    Assert-Equal 65536 $flat['MaxRequestBytes'] 'Flat: スカラー'
    Assert-Equal 1 $flat['Nested.X'] 'Flat: ネスト'
    Assert-Equal 's' $flat['Nested.Y'] 'Flat: ネスト文字列'
    Assert-Equal 10 $flat['Arr[0]'] 'Flat: 配列 index'
    Assert-Equal 20 $flat['Arr[1]'] 'Flat: 配列 index 2'

    $b = $jsonA | ConvertFrom-Json -Depth 32  # 同一内容の別パース
    Assert-Equal 0 @(Compare-ConfigDefaults -Expected $a -Actual $b).Count 'Compare: 同一 → 差分 0'
    $c = '{"MaxRequestBytes": 65537, "Nested": {"X": 1, "Y": "s"}, "Arr": [10, 20]}' | ConvertFrom-Json -Depth 32
    $diffs = @(Compare-ConfigDefaults -Expected $a -Actual $c)
    Assert-Equal 1 $diffs.Count 'Compare: 値差分 → 1 件'
    Assert-True ($diffs[0] -match 'MaxRequestBytes') 'Compare: 差分メッセージはキー名を含む'
    $d = '{"MaxRequestBytes": 65536, "Nested": {"X": 1}, "Arr": [10, 20]}' | ConvertFrom-Json -Depth 32
    $diffs = @(Compare-ConfigDefaults -Expected $a -Actual $d)
    Assert-Equal 1 $diffs.Count 'Compare: キー欠落 → 1 件'
    Assert-True ($diffs[0] -match 'missing in actual') 'Compare: 欠落メッセージ'
    $e = '{"MaxRequestBytes": 65536, "Nested": {"X": 1, "Y": "s", "Z": 9}, "Arr": [10, 20]}' | ConvertFrom-Json -Depth 32
    $diffs = @(Compare-ConfigDefaults -Expected $a -Actual $e)
    Assert-Equal 1 $diffs.Count 'Compare: 過剰キー → 1 件'
    Assert-True ($diffs[0] -match 'unexpected in actual') 'Compare: 過剰メッセージ'
    $f = '{"MaxRequestBytes": "65536", "Nested": {"X": 1, "Y": "s"}, "Arr": [10, 20]}' | ConvertFrom-Json -Depth 32
    Assert-Equal 0 @(Compare-ConfigDefaults -Expected $a -Actual $f).Count 'Compare: 数値/文字列の text 一致は同一視'

    # -----------------------------------------------------------------------
    # Get-MissingPublishFiles
    # -----------------------------------------------------------------------
    $pubDir = Join-Path $script:FixtureRoot 'pub'
    New-Item -ItemType Directory -Path $pubDir -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $pubDir 'multilan.exe') -Value 'x' -NoNewline
    Set-Content -LiteralPath (Join-Path $pubDir 'MULTILAN.DLL') -Value 'x' -NoNewline
    $missing = @(Get-MissingPublishFiles -RequiredFiles @('multilan.exe', 'multilan.dll', 'appsettings.json') -OutputDir $pubDir)
    Assert-Equal 1 $missing.Count 'PublishFiles: 存在 2 / 不足 1'
    Assert-Equal 'appsettings.json' $missing[0] 'PublishFiles: 不足ファイル名'
    Assert-Equal 0 @(Get-MissingPublishFiles -RequiredFiles @('multilan.exe') -OutputDir $pubDir).Count 'PublishFiles: 大文字小文字を区別しない一致'
    Assert-Equal 2 @(Get-MissingPublishFiles -RequiredFiles @('a.exe', 'b.json') -OutputDir (Join-Path $script:FixtureRoot 'no-dir')).Count 'PublishFiles: 出力ディレクトリ不在 → 全不足'
    Assert-Equal 0 @(Get-MissingPublishFiles -RequiredFiles @() -OutputDir $pubDir).Count 'PublishFiles: 必須リスト空 → 不足 0'

    # -----------------------------------------------------------------------
    # Get-RuntimeConfigFrameworks
    # -----------------------------------------------------------------------
    $rcPath = Join-Path $pubDir 'x.runtimeconfig.json'
    # framework-dependent の実形状: runtimeOptions.framework（単一オブジェクト）
    Set-Content -LiteralPath $rcPath -Value '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' -NoNewline
    $fws = @(Get-RuntimeConfigFrameworks -RuntimeConfigPath $rcPath)
    Assert-Equal 1 $fws.Count 'RuntimeConfig: framework（単一）1 件'
    Assert-Equal 'Microsoft.NETCore.App' $fws[0] 'RuntimeConfig: 名前（framework-dependent 形状）'
    # self-contained / single-file の実形状: runtimeOptions.frameworks（配列）
    Set-Content -LiteralPath $rcPath -Value '{"runtimeOptions":{"tfm":"net10.0","frameworks":[{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}' -NoNewline
    $fws = @(Get-RuntimeConfigFrameworks -RuntimeConfigPath $rcPath)
    Assert-Equal 1 $fws.Count 'RuntimeConfig: frameworks（配列）1 件'
    Assert-Equal 'Microsoft.WindowsDesktop.App' $fws[0] 'RuntimeConfig: 名前（frameworks 形状）'
    Assert-Equal 0 @(Get-RuntimeConfigFrameworks -RuntimeConfigPath (Join-Path $pubDir 'no.json')).Count 'RuntimeConfig: 不在 → 空'
    Set-Content -LiteralPath $rcPath -Value '{broken' -NoNewline
    Assert-Equal 0 @(Get-RuntimeConfigFrameworks -RuntimeConfigPath $rcPath).Count 'RuntimeConfig: 破損 JSON → 空'
    Set-Content -LiteralPath $rcPath -Value '{"foo":1}' -NoNewline
    Assert-Equal 0 @(Get-RuntimeConfigFrameworks -RuntimeConfigPath $rcPath).Count 'RuntimeConfig: runtimeOptions 不在 → 空'

    # -----------------------------------------------------------------------
    # Read-ReleaseManifestJson
    # -----------------------------------------------------------------------
    $realManifestPath = Join-Path $script:FixtureRoot 'installer/release-manifest.json'
    $fm = Read-ReleaseManifestJson -ManifestPath $realManifestPath
    Assert-Equal 'Fixture Product' $fm.product.name 'ManifestJson: 読み込み'
    Assert-Throws { Read-ReleaseManifestJson -ManifestPath (Join-Path $script:FixtureRoot 'no.json') } 'ManifestJson: 不在 → 例外'
    Set-Content -LiteralPath $rcPath -Value '{broken' -NoNewline
    Assert-Throws { Read-ReleaseManifestJson -ManifestPath $rcPath } 'ManifestJson: 破損 JSON → 例外'

    # -----------------------------------------------------------------------
    # Test-ReleaseManifest — 正常系（合成フィクスチャ リポジトリ）
    # -----------------------------------------------------------------------
    Write-Host '--- Test-ReleaseManifest: 正常系 + 変異 35 種 ---' -ForegroundColor Cyan
    $findings = @(Test-ReleaseManifest -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-NoErrorFindings $findings '正常系: error 0（warning も 0 のこと）'
    Assert-Equal 0 $findings.Count '正常系: 指摘ゼロ'

    # 変異 → 各チェックが error を返すことを確認
    function Invoke-Mutation {
        param([scriptblock]$Mutate, [string]$ExpectedCheck, [string]$Name)
        $m = New-FixtureManifest
        & $Mutate $m
        $f = @(Test-ReleaseManifest -Manifest $m -RepoRoot $script:FixtureRoot)
        Assert-HasErrorFinding $f $ExpectedCheck $Name
    }

    Invoke-Mutation { param($m) $m.manifestVersion = 2 } 'manifest-version' '変異: manifestVersion サポート外'
    Invoke-Mutation { param($m) $m.product.version = '1.0' } 'product-version' '変異: version 非 SemVer'
    Invoke-Mutation { param($m) $m.product.version = '01.0.0' } 'product-version' '変異: version 先頭ゼロ'
    Invoke-Mutation { param($m) $m.product.name = '' } 'product-name' '変異: product.name 空'
    Invoke-Mutation { param($m) $m.target.deployment = '' } 'target-declared' '変異: target 宣言欠落'
    Invoke-Mutation { param($m) $m.components[0].project = 'src/nope/nope.csproj' } 'component:Fixture.Desktop' '変異: プロジェクト不在'
    Invoke-Mutation { param($m) $m.components[0].assemblyName = 'Wrong.Name' } 'component:Fixture.Desktop' '変異: AssemblyName 不一致'
    Invoke-Mutation { param($m) $m.components[1].targetFramework = 'net8.0' } 'component:Fixture.Service' '変異: TargetFramework 不一致'
    Invoke-Mutation { param($m) $m.components[2].entryPoint = 'wrong.exe' } 'component:fixturecli' '変異: entryPoint 不一致'
    Invoke-Mutation { param($m) $m.components[0].requiredFiles = @() } 'component:Fixture.Desktop' '変異: requiredFiles 空'
    Invoke-Mutation { param($m) $m.components[0].runtime = '' } 'component:Fixture.Desktop' '変異: runtime 空'
    Invoke-Mutation { param($m) $m.components[0].kind = 'daemon' } 'component:Fixture.Desktop' '変異: 不正な kind'
    Invoke-Mutation { param($m) $m.components[0].id = 'Fixture.Service' } 'component-ids' '変異: component.id 重複'
    Invoke-Mutation { param($m) $m.components = @($m.components[1], $m.components[2]) } 'component-kinds' '変異: gui コンポーネント不在'
    Invoke-Mutation { param($m) $m.service.serviceName = 'WrongService' } 'service-name' '変異: serviceName コード定数と不一致'
    Invoke-Mutation { param($m) $m.service.verifiedOnRealMachine = $true } 'service-verified-flag' '変異: 実機検証済みフラグを偽る'
    Invoke-Mutation { param($m) $m.ipc.pipeName = 'Fixture.Ipc.v3' } 'ipc-constants' '変異: pipeName 不一致'
    Invoke-Mutation { param($m) $m.ipc.protocolVersion = 3 } 'ipc-constants' '変異: protocolVersion 不一致'
    Invoke-Mutation { param($m) $m.ipc.maxRequestBytes = 999 } 'ipc-constants' '変異: maxRequestBytes 不一致'
    Invoke-Mutation { param($m) $m.ipc.maxRequestBytes = 999 } 'ipc-config-consistency' '変異: ipc と configDefaults の不整合'
    Invoke-Mutation { param($m) $m.configDefaults.values.MaxConcurrentConnections = 5 } 'config-defaults' '変異: configDefaults 値不一致'
    Invoke-Mutation { param($m) $m.configDefaults.values.NicRefreshInterval = $null } 'config-defaults' '変異: configDefaults キー欠落'
    Invoke-Mutation { param($m) $m.configDefaults.source = 'src/nope.json' } 'config-defaults' '変異: configDefaults source 不在'
    Invoke-Mutation { param($m) $m.configDefaults.section = 'NoSuchSection' } 'config-defaults' '変異: configDefaults section 不在'
    Invoke-Mutation { param($m) $m.paths.installRoot = 'C:\Program Files\Fixture' } 'path-templates' '変異: paths 絶対パス'
    Invoke-Mutation { param($m) $m.paths.installRoot = '%ProgramFiles%\..\Windows' } 'path-templates' '変異: paths に ..'
    Invoke-Mutation { param($m) $m.uninstall.remove = @('%ProgramData%\Fixture') } 'uninstall-remove' '変異: 削除範囲がルート外'
    Invoke-Mutation { param($m) $m.uninstall.keep = @('%ProgramFiles%\Fixture') } 'uninstall-keep' '変異: 保持範囲がルート外'
    Invoke-Mutation { param($m) $m.uninstall.neverTouch = @() } 'uninstall-never-touch' '変異: neverTouch 空'
    Invoke-Mutation { param($m) $m.safety.changesNetworkConfiguration = $true } 'safety' '変異: ネットワーク設定変更フラグ'
    Invoke-Mutation { param($m) $m.safety.installsDrivers = $true } 'safety' '変異: ドライバー導入フラグ'
    Invoke-Mutation { param($m) $m.safety.installRequiresElevation = $false } 'safety' '変異: インストール権限境界の偽装'
    Invoke-Mutation { param($m) $m.safety.consoleModeRequiresElevation = $true } 'safety' '変異: consoleModeRequiresElevation true（設計既定 false への pin — 低権限パスの誤宣言）'
    Invoke-Mutation { param($m) $m.futureGates = @() } 'future-gates' '変異: ゲート宣言なし'
    Invoke-Mutation { param($m) $m.futureGates[0].requiresApproval = $false } 'future-gates' '変異: ゲート承認必須でなし'

    # ファイル実物の変更による変異（appsettings.json の既定値変更 → 検出）
    $appSettingsFixture = Join-Path $script:FixtureRoot 'src/Fixture.Service/appsettings.json'
    $originalAppSettings = Get-Content -LiteralPath $appSettingsFixture -Raw
    try {
        Set-Content -LiteralPath $appSettingsFixture -Value ('{ "FixtureService": { "MaxConcurrentConnections": 99, "NicRefreshInterval": "00:01:00" }, "Logging": {} }') -Encoding UTF8 -NoNewline
        $f = @(Test-ReleaseManifest -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
        Assert-HasErrorFinding $f 'config-defaults' '変異: appsettings 既定値変更 → config-defaults 検出'
    }
    finally {
        Set-Content -LiteralPath $appSettingsFixture -Value $originalAppSettings -Encoding UTF8 -NoNewline
    }
    # 復元確認（正常系に戻る）
    Assert-NoErrorFindings @(Test-ReleaseManifest -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot) '復元後: 正常系に戻る'

    # -----------------------------------------------------------------------
    # VELO-22: Get-MSBuildProperty / Get-DirectoryBuildPropsVersion
    # -----------------------------------------------------------------------
    Write-Host '--- VELO-22: バージョン同期 + WiX MSI 同一性 ---' -ForegroundColor Cyan
    $fixtureWixProj = Join-Path $script:FixtureRoot 'installer/wix/Fixture.Installer.wixproj'
    Assert-Equal 'Fixture Product' (Get-MSBuildProperty -ProjectPath $fixtureWixProj -Name 'ProductName') 'MSBuildProperty: ProductName'
    Assert-Equal 'AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE' (Get-MSBuildProperty -ProjectPath $fixtureWixProj -Name 'UpgradeCode') 'MSBuildProperty: UpgradeCode'
    Assert-Equal $null (Get-MSBuildProperty -ProjectPath $fixtureWixProj -Name 'NoSuchProp') 'MSBuildProperty: 未定義プロパティ → null'
    Assert-Equal $null (Get-MSBuildProperty -ProjectPath (Join-Path $script:FixtureRoot 'no.wixproj') -Name 'ProductName') 'MSBuildProperty: 不在ファイル → null'
    Write-FixtureFile 'installer/wix/broken.wixproj' '<Project><PropertyGroup><ProductName>x</ProductName>'
    Assert-Equal $null (Get-MSBuildProperty -ProjectPath (Join-Path $script:FixtureRoot 'installer/wix/broken.wixproj') -Name 'ProductName') 'MSBuildProperty: 破損 XML → null'
    Remove-Item -LiteralPath (Join-Path $script:FixtureRoot 'installer/wix/broken.wixproj') -Force

    Assert-Equal '0.1.0' (Get-DirectoryBuildPropsVersion -RepoRoot $script:FixtureRoot) 'DirectoryBuildProps: VelocixProductVersion'
    Assert-Equal $null (Get-DirectoryBuildPropsVersion -RepoRoot (Join-Path $script:FixtureRoot 'no-such-root')) 'DirectoryBuildProps: 不在 → null'

    # -----------------------------------------------------------------------
    # VELO-22: Test-PackagingConsistency — 正常系 + 変異
    # -----------------------------------------------------------------------
    $pkgFindings = @(Test-PackagingConsistency -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-NoErrorFindings $pkgFindings 'Packaging 正常系: error 0'

    function Invoke-PkgMutation {
        param([scriptblock]$Mutate, [string]$ExpectedCheck, [string]$Name)
        $m = New-FixtureManifest
        & $Mutate $m
        $f = @(Test-PackagingConsistency -Manifest $m -RepoRoot $script:FixtureRoot)
        Assert-HasErrorFinding $f $ExpectedCheck $Name
    }

    Invoke-PkgMutation { param($m) $m.product.version = '9.9.9' } 'product-version-sync' '変異: product.version が Directory.Build.props と不一致'
    Invoke-PkgMutation { param($m) $m.PSObject.Properties.Remove('packaging') } 'packaging' '変異: packaging セクション欠落'
    Invoke-PkgMutation { param($m) $m.packaging.manufacturer = '' } 'packaging' '変異: packaging.manufacturer 空'
    Invoke-PkgMutation { param($m) $m.packaging.verifiedOnRealMachine = $true } 'packaging' '変異: packaging 実機検証済みを偽る'
    Invoke-PkgMutation { param($m) $m.packaging.wixProject = 'installer/wix/nope.wixproj' } 'packaging-wixproj' '変異: wixProject 不在'
    Invoke-PkgMutation { param($m) $m.packaging.upgradeCode = '00000000-0000-0000-0000-000000000000' } 'wix-identity' '変異: UpgradeCode が wixproj と不一致'
    Invoke-PkgMutation { param($m) $m.service.displayName = 'Wrong Display' } 'wix-identity' '変異: ServiceDisplayName が wixproj と不一致'
    Invoke-PkgMutation { param($m) $m.product.name = 'Wrong Name' } 'wix-identity' '変異: ProductName が wixproj と不一致'
    Invoke-PkgMutation { param($m) $m.packaging.architecture = 'x86' } 'wix-identity' '変異: architecture が wixproj <Platform> と不一致'
    Invoke-PkgMutation { param($m) $m.packaging.installScope = 'perUser' } 'wix-identity' '変異: installScope が Package Scope と不一致'

    # -----------------------------------------------------------------------
    # VELO-48 / VELO-68: Test-InstallerRuntimeCheck — 正常系 + 変異
    #   manifest.packaging.runtimePrerequisite ↔ WiX .wxs
    #   （netfx:DotNetCompatibilityCheck + Launch 条件）の静的整合。
    #   VELO-68 改修: フレームワーク単位検出（レビュー P1）+ private 結果
    #   プロパティによる外部偽装遮断（レビュー P2）の回帰ロックを含む。
    # -----------------------------------------------------------------------
    Write-Host '--- VELO-48/68: インストール時 .NET ランタイム存在検出の静的検査 ---' -ForegroundColor Cyan
    $rcFindings = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-NoErrorFindings $rcFindings 'RuntimeCheck 正常系: error 0'

    function Invoke-RcMutation {
        param([scriptblock]$Mutate, [string]$ExpectedCheck, [string]$Name)
        $m = New-FixtureManifest
        & $Mutate $m
        $f = @(Test-InstallerRuntimeCheck -Manifest $m -RepoRoot $script:FixtureRoot)
        Assert-HasErrorFinding $f $ExpectedCheck $Name
    }

    # manifest 側の変異
    Invoke-RcMutation { param($m) $m.packaging.PSObject.Properties.Remove('runtimePrerequisite') } 'runtime-check:manifest' '変異: runtimePrerequisite 欠落'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.autoInstallsRuntime = $true } 'runtime-check:no-autoinstall' '変異: autoInstallsRuntime=true（自動導入を偽る）'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.verifiedOnRealMachine = $true } 'runtime-check:verified-flag' '変異: verifiedOnRealMachine=true（実機検証を偽る）'
    # P1 回帰ロック: 旧 RegistrySearch ゲートへの mechanism 巻き戻しを拒否する。
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.mechanism = 'wix-registrysearch-launchcondition' } 'runtime-check:manifest' '変異: mechanism が旧 RegistrySearch ゲートに巻き戻る（P1 回帰ロック）'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.platform = 'x86' } 'runtime-check:manifest' '変異: platform が x64 以外'
    # rollForward Major はメジャーを越えてロールフォワードしうる（11.x を誤受理）—
    # 最小バージョン契約（10.x 受理・他メジャー拒否）を表現できるのは Minor のみ。
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.rollForward = 'Major' } 'runtime-check:manifest' '変異: rollForward が Minor 以外（11.x を誤受理しうる）'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.minimumVersion = '9.0.0' } 'runtime-check:version' '変異: minimumVersion メジャーが target(.NET 10) と不一致'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.PSObject.Properties.Remove('checks') } 'runtime-check:manifest' '変異: checks 欠落（フレームワーク単位検査の宣言なし — P1）'
    # P2 回帰ロック: 大文字のみの結果プロパティは msiexec コマンドラインから設定可能。
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.checks[0].resultProperty = 'FIXTUREDESKTOPCHECK' } 'runtime-check:property' '変異: resultProperty が大文字のみ — msiexec コマンドラインから偽装可能（P2）'
    # P1 回帰ロック: 一部のフレームワークしか検査しない（core 欠落）→ 網羅性失敗。
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.checks = @($m.packaging.runtimePrerequisite.checks[0]) } 'runtime-check:manifest' '変異: Desktop 検査のみ — core フレームワークが未カバー（P1）'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.checks[0].runtimeType = 'core' } 'runtime-check:manifest' '変異: runtimeType が Netfx 拡張の写像と不一致'
    Invoke-RcMutation { param($m) $m.packaging.runtimePrerequisite.messageMustMention = @('.NET 10', 'x64', 'ARM64') } 'runtime-check:message' '変異: Launch メッセージに必須文言不足'

    # .wxs 側の変異（検査要素欠落 / Launch 欠落 / 一部プロパティのみのゲート /
    # レジストリマーカー条件の再導入 / 大文字のみゲートプロパティ / Version / RollForward /
    # Platform 不一致 / Installed ガード欠落 / メッセージ長超過）。検査後は New-FixtureRepo で復元。
    function New-FixtureChecksXml {
        param(
            [string]$Version = '10.0.0',
            [string]$RollForward = 'Minor',
            [string]$Platform = 'x64',
            [string]$DesktopProperty = 'FixtureDesktopRuntimeCheck',
            [string]$CoreProperty = 'FixtureCoreRuntimeCheck',
            [bool]$WithoutDesktop = $false
        )
        $desktop = '    <netfx:DotNetCompatibilityCheck Id="FixtureDotNetCheckDesktop" Property="' + $DesktopProperty + '" RuntimeType="desktop" Platform="' + $Platform + '" Version="' + $Version + '" RollForward="' + $RollForward + '" />'
        $core = '    <netfx:DotNetCompatibilityCheck Id="FixtureDotNetCheckCore" Property="' + $CoreProperty + '" RuntimeType="core" Platform="' + $Platform + '" Version="' + $Version + '" RollForward="' + $RollForward + '" />'
        if ($WithoutDesktop) { return $core }
        return ($desktop + "`n" + $core)
    }
    $script:FixtureRuntimeChecksXml = New-FixtureChecksXml

    function Write-FixtureWxsWithLaunches {
        param([string]$LaunchXml, [string]$ChecksXml)
        if (-not $ChecksXml) { $ChecksXml = $script:FixtureRuntimeChecksXml }
        $body = @'
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
     xmlns:netfx="http://wixtoolset.org/schemas/v4/wxs/netfx">
  <Package Name="Fixture Product" Manufacturer="FixtureCorp" Version="0.1.0"
           UpgradeCode="AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE" Scope="perMachine" Compressed="yes">
__CHECKS__
__LAUNCHES__
  </Package>
</Wix>
'@
        $body = $body.Replace('__CHECKS__', $ChecksXml).Replace('__LAUNCHES__', $LaunchXml)
        Write-FixtureFile 'installer/wix/Fixture.Package.wxs' $body
    }

    $goodMessage = 'Fixture Product requires the .NET 10 Runtime (x64). Setup will not download or install it.'
    $goodCondition = 'Installed OR (FixtureDesktopRuntimeCheck = 0 AND FixtureCoreRuntimeCheck = 0)'

    # 検出結果プロパティを参照する Launch 自体が無い → 未検出時にインストールを停止できない。
    Write-FixtureWxsWithLaunches '    <Launch Condition="VersionNT64" Message="Fixture Product requires 64-bit Windows." />'
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:launch' '変異: ランタイム検出結果プロパティを参照する Launch 条件欠落'
    New-FixtureRepo | Out-Null

    # P1 回帰 (a): Desktop 検査要素欠落（「ホストマーカーはあるがフレームワーク欠落」と
    # 等価の状態 — MSI がそのフレームワークを検査できない）。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $goodMessage + '" />') (New-FixtureChecksXml -WithoutDesktop $true)
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:check' '変異: Desktop 検査要素欠落 — Desktop フレームワークが未検査（P1 回帰）'
    New-FixtureRepo | Out-Null

    # P1/P2 回帰 (b): stale レジストリマーカー条件のゲートへの再導入
    # （... OR DOTNETHOSTVERSION64）→ stale マーカーや msiexec コマンドラインの外部
    # プロパティでゲートを通過できうる。検査はこれを拒否しなければならない。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + ' OR DOTNETHOSTVERSION64" Message="' + $goodMessage + '" />')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:launch' '変異: ゲートが結果プロパティ以外のレジストリマーカープロパティを参照 — msiexec バイパス可能（P1/P2 回帰）'
    New-FixtureRepo | Out-Null

    # P1 回帰: ゲートが一部の検査結果プロパティしか要求しない（core 欠落）→
    # フレームワーク不足を検出できない。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="Installed OR FixtureDesktopRuntimeCheck = 0" Message="' + $goodMessage + '" />')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:launch' '変異: ゲートが結果プロパティ 1 つしか = 0 を要求しない（P1）'
    New-FixtureRepo | Out-Null

    # P2 回帰: .wxs 側のゲートプロパティが大文字のみ（PUBLIC）→ msiexec コマンドラインから偽装可能。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $goodMessage + '" />') (New-FixtureChecksXml -DesktopProperty 'FIXTUREDESKTOPCHECK' -CoreProperty 'FIXTURECORERUNTIMECHECK')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:property' '変異: .wxs ゲートプロパティが大文字のみ — PUBLIC プロパティ（P2 回帰）'
    New-FixtureRepo | Out-Null

    # Version / RollForward / Platform が manifest と不一致 → 検査要素が最小バージョン
    # 契約 / 検出プラットフォームを満たさない。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $goodMessage + '" />') (New-FixtureChecksXml -Version '9.0.0')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:check' '変異: 検査要素の Version が manifest minimumVersion と不一致'
    New-FixtureRepo | Out-Null

    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $goodMessage + '" />') (New-FixtureChecksXml -RollForward 'Major')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:check' '変異: 検査要素の RollForward が manifest と不一致（Minor）'
    New-FixtureRepo | Out-Null

    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $goodMessage + '" />') (New-FixtureChecksXml -Platform 'x86')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:check' '変異: 検査要素の Platform が manifest と不一致（x64）'
    New-FixtureRepo | Out-Null

    # Installed ガード欠落 → アンインストール/メンテナンスまでブロックしうる。
    Write-FixtureWxsWithLaunches ('    <Launch Condition="(FixtureDesktopRuntimeCheck = 0 AND FixtureCoreRuntimeCheck = 0)" Message="' + $goodMessage + '" />')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:guard' '変異: Launch 条件に Installed ガードなし'
    New-FixtureRepo | Out-Null

    # メッセージが 255 文字超過 → MSI LaunchCondition.Description 列制限（ICE03/WIX1076）で切り詰まる。
    $longMessage = ('Fixture Product requires the .NET 10 Runtime (x64). Setup will not download or install the runtime for you. ' * 4).Trim()
    Write-FixtureWxsWithLaunches ('    <Launch Condition="' + $goodCondition + '" Message="' + $longMessage + '" />')
    $f = @(Test-InstallerRuntimeCheck -Manifest (New-FixtureManifest) -RepoRoot $script:FixtureRoot)
    Assert-HasErrorFinding $f 'runtime-check:message-length' '変異: Launch メッセージが 255 文字超過'
    New-FixtureRepo | Out-Null

    # -----------------------------------------------------------------------
    # VELO-41: Get-PeMachineId / Format-PeMachineName（合成 PE フィクスチャ）
    # -----------------------------------------------------------------------
    Write-Host '--- VELO-41: PE ヘッダー読取り + リリース前提検査 ---' -ForegroundColor Cyan

    function New-SyntheticPeFile {
        # 最小の PE/COFF ヘッダーを持つ合成ファイル（MZ + e_lfanew=0x80 + PE 署名 + Machine）。
        # 実アセンブリではない（メタデータなし）— PE マシン読取りの検査にのみ使う。
        param([string]$Path, [int]$MachineId)
        $bytes = New-Object byte[] 256
        $bytes[0] = 0x4D; $bytes[1] = 0x5A                                              # 'MZ'
        [System.BitConverter]::GetBytes([uint32]0x80).CopyTo($bytes, 0x3C)              # e_lfanew
        $bytes[0x80] = 0x50; $bytes[0x81] = 0x45; $bytes[0x82] = 0; $bytes[0x83] = 0    # 'PE\0\0'
        [System.BitConverter]::GetBytes([uint16]$MachineId).CopyTo($bytes, 0x84)        # Machine
        $dir = Split-Path -Parent $Path
        if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        [System.IO.File]::WriteAllBytes($Path, $bytes)
    }

    $peDir = Join-Path $script:FixtureRoot 'pe'
    New-SyntheticPeFile (Join-Path $peDir 'amd64.exe') 0x8664
    New-SyntheticPeFile (Join-Path $peDir 'i386.dll') 0x014C
    New-SyntheticPeFile (Join-Path $peDir 'arm64.dll') 0xAA64
    Assert-Equal 0x8664 (Get-PeMachineId -FilePath (Join-Path $peDir 'amd64.exe')) 'PeMachine: AMD64 (0x8664)'
    Assert-Equal 0x014C (Get-PeMachineId -FilePath (Join-Path $peDir 'i386.dll')) 'PeMachine: I386 (0x014C)'
    Assert-Equal 0xAA64 (Get-PeMachineId -FilePath (Join-Path $peDir 'arm64.dll')) 'PeMachine: ARM64 (0xAA64)'
    Assert-Equal $null (Get-PeMachineId -FilePath (Join-Path $peDir 'no-such.exe')) 'PeMachine: 不在 → null'
    # e_lfanew がファイル終端を超える（切り捨てファイル）
    $truncPath = Join-Path $peDir 'trunc.exe'
    $truncBytes = New-Object byte[] 100
    $truncBytes[0] = 0x4D; $truncBytes[1] = 0x5A
    [System.BitConverter]::GetBytes([uint32]0x80).CopyTo($truncBytes, 0x3C)
    [System.IO.File]::WriteAllBytes($truncPath, $truncBytes)
    Assert-Equal $null (Get-PeMachineId -FilePath $truncPath) 'PeMachine: e_lfanew 範囲外 → null'
    # 非 PE ファイル
    $textPath = Join-Path $peDir 'text.dll'
    Set-Content -LiteralPath $textPath -Value 'not a PE file at all' -NoNewline
    Assert-Equal $null (Get-PeMachineId -FilePath $textPath) 'PeMachine: 非 PE → null'
    Assert-Equal 'AMD64 (x64)' (Format-PeMachineName 0x8664) 'PeMachineName: AMD64'
    Assert-Equal 'I386 (x86 / AnyCPU)' (Format-PeMachineName 0x014C) 'PeMachineName: I386'
    Assert-Equal 'ARM64' (Format-PeMachineName 0xAA64) 'PeMachineName: ARM64'
    Assert-Equal '読取り不可' (Format-PeMachineName $null) 'PeMachineName: null → 読取り不可'

    # -----------------------------------------------------------------------
    # VELO-41: Get-RuntimeConfigFrameworkEntries / Get-TargetRuntimeMajorVersion
    # -----------------------------------------------------------------------
    $rcEntriesPath = Join-Path $pubDir 'entries.runtimeconfig.json'
    Set-Content -LiteralPath $rcEntriesPath -Value '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' -NoNewline
    $ents = @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath $rcEntriesPath)
    Assert-Equal 1 $ents.Count 'RcEntries: framework（単一）1 件'
    Assert-Equal 'Microsoft.NETCore.App' $ents[0].Name 'RcEntries: Name（framework-dependent 形状）'
    Assert-Equal '10.0.0' $ents[0].Version 'RcEntries: Version'
    Set-Content -LiteralPath $rcEntriesPath -Value '{"runtimeOptions":{"frameworks":[{"name":"Microsoft.WindowsDesktop.App","version":"10.0.1"},{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}' -NoNewline
    $ents = @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath $rcEntriesPath)
    Assert-Equal 2 $ents.Count 'RcEntries: frameworks（配列）2 件'
    Assert-Equal 'Microsoft.WindowsDesktop.App' $ents[0].Name 'RcEntries: 配列 [0].Name'
    Assert-Equal '10.0.0' $ents[1].Version 'RcEntries: 配列 [1].Version'
    Assert-Equal 0 @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath (Join-Path $pubDir 'no.json')).Count 'RcEntries: 不在 → 空'
    Set-Content -LiteralPath $rcEntriesPath -Value '{broken' -NoNewline
    Assert-Equal 0 @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath $rcEntriesPath).Count 'RcEntries: 破損 JSON → 空'
    Set-Content -LiteralPath $rcEntriesPath -Value '{"foo":1}' -NoNewline
    Assert-Equal 0 @(Get-RuntimeConfigFrameworkEntries -RuntimeConfigPath $rcEntriesPath).Count 'RcEntries: runtimeOptions 不在 → 空'

    Assert-Equal 10 (Get-TargetRuntimeMajorVersion -TargetRuntime '.NET 10') 'TargetMajor: .NET 10 → 10'
    Assert-Equal 10 (Get-TargetRuntimeMajorVersion -TargetRuntime '.NET 10.0') 'TargetMajor: .NET 10.0 → 10'
    Assert-Equal 8 (Get-TargetRuntimeMajorVersion -TargetRuntime '.NET 8') 'TargetMajor: .NET 8 → 8'
    Assert-Equal $null (Get-TargetRuntimeMajorVersion -TargetRuntime '') 'TargetMajor: 空 → null'
    Assert-Equal $null (Get-TargetRuntimeMajorVersion -TargetRuntime 'CoreCLR') 'TargetMajor: 数字なし → null'

    # -----------------------------------------------------------------------
    # VELO-41: Get-SelfContainedRuntimeMarkers
    # -----------------------------------------------------------------------
    Set-Content -LiteralPath (Join-Path $pubDir 'coreclr.dll') -Value 'x' -NoNewline
    $marks = @(Get-SelfContainedRuntimeMarkers -OutputDir $pubDir)
    Assert-Equal 1 $marks.Count 'SelfContainedMarkers: coreclr.dll 検出'
    Assert-Equal 'coreclr.dll' $marks[0] 'SelfContainedMarkers: 検出名'
    Remove-Item -LiteralPath (Join-Path $pubDir 'coreclr.dll') -Force
    Assert-Equal 0 @(Get-SelfContainedRuntimeMarkers -OutputDir $pubDir).Count 'SelfContainedMarkers: クリーンディレクトリ → 0'
    Assert-Equal 0 @(Get-SelfContainedRuntimeMarkers -OutputDir (Join-Path $script:FixtureRoot 'no-dir')).Count 'SelfContainedMarkers: 不在ディレクトリ → 0'

    # -----------------------------------------------------------------------
    # VELO-41: Test-ReleasePrerequisites — 正常系 + 変異（合成 publish 出力）
    # -----------------------------------------------------------------------
    $mergePub = Join-Path $script:FixtureRoot 'mergepub'
    New-Item -ItemType Directory -Path $mergePub -Force | Out-Null
    # 主 DLL はバージョンを読める実アセンブリにする（検査対象の外に生成してコピー）。
    $goodDll = Join-Path $peDir 'good-assembly.dll'
    $otherDll = Join-Path $peDir 'other-assembly.dll'
    Add-Type -OutputAssembly $goodDll -TypeDefinition '[assembly: System.Reflection.AssemblyVersion("0.1.0.0")] public class VelocixPrereqGood { }'
    Add-Type -OutputAssembly $otherDll -TypeDefinition '[assembly: System.Reflection.AssemblyVersion("99.0.0.0")] public class VelocixPrereqOther { }'
    New-SyntheticPeFile (Join-Path $mergePub 'Fixture.Desktop.exe') 0x8664
    Copy-Item -LiteralPath $goodDll -Destination (Join-Path $mergePub 'Fixture.Desktop.dll')
    Set-Content -LiteralPath (Join-Path $mergePub 'Fixture.Desktop.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net10.0-windows","framework":{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}}}' -NoNewline
    New-SyntheticPeFile (Join-Path $mergePub 'Fixture.Service.exe') 0x8664
    Copy-Item -LiteralPath $goodDll -Destination (Join-Path $mergePub 'Fixture.Service.dll')
    Set-Content -LiteralPath (Join-Path $mergePub 'Fixture.Service.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' -NoNewline
    Set-Content -LiteralPath (Join-Path $mergePub 'appsettings.json') -Value '{}' -NoNewline
    New-SyntheticPeFile (Join-Path $mergePub 'fixturecli.exe') 0x8664
    Copy-Item -LiteralPath $goodDll -Destination (Join-Path $mergePub 'fixturecli.dll')
    Set-Content -LiteralPath (Join-Path $mergePub 'fixturecli.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' -NoNewline

    # 正常系: 指摘なし
    $preFindings = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
    Assert-Equal 0 $preFindings.Count 'Prereq 正常系: 指摘 0'

    # entryPoint 欠落
    $desktopExe = Join-Path $mergePub 'Fixture.Desktop.exe'
    Remove-Item -LiteralPath $desktopExe -Force
    try {
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:entrypoint:Fixture.Desktop' 'Prereq 変異: entryPoint 欠落'
    }
    finally {
        New-SyntheticPeFile $desktopExe 0x8664
    }

    # runtimeconfig のバージョンメジャー不一致（9.0.0 vs target .NET 10）
    $rcDesktop = Join-Path $mergePub 'Fixture.Desktop.runtimeconfig.json'
    $origRcDesktop = Get-Content -LiteralPath $rcDesktop -Raw
    try {
        Set-Content -LiteralPath $rcDesktop -Value '{"runtimeOptions":{"tfm":"net9.0","framework":{"name":"Microsoft.WindowsDesktop.App","version":"9.0.0"}}}' -NoNewline
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:runtime:Fixture.Desktop' 'Prereq 変異: ランタイムバージョンのメジャー不一致'
    }
    finally { Set-Content -LiteralPath $rcDesktop -Value $origRcDesktop -NoNewline }

    # 宣言ランタイム名の不一致（Desktop が必要とするのは WindowsDesktop.App）
    try {
        Set-Content -LiteralPath $rcDesktop -Value '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' -NoNewline
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:runtime:Fixture.Desktop' 'Prereq 変異: ランタイム名不一致（WindowsDesktop.App 必須）'
    }
    finally { Set-Content -LiteralPath $rcDesktop -Value $origRcDesktop -NoNewline }

    # runtimeconfig 破損
    try {
        Set-Content -LiteralPath $rcDesktop -Value '{broken' -NoNewline
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:runtimeconfig:Fixture.Desktop' 'Prereq 変異: runtimeconfig 破損'
    }
    finally { Set-Content -LiteralPath $rcDesktop -Value $origRcDesktop -NoNewline }

    # entryPoint が ARM64（win-x64 前提に反する）
    try {
        New-SyntheticPeFile $desktopExe 0xAA64
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:x64:Fixture.Desktop' 'Prereq 変異: entryPoint ARM64'
    }
    finally { New-SyntheticPeFile $desktopExe 0x8664 }

    # 自己完結ランタイムの混入（framework-dependent 宣言と矛盾）
    Set-Content -LiteralPath (Join-Path $mergePub 'coreclr.dll') -Value 'x' -NoNewline
    try {
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:framework-dependent' 'Prereq 変異: 自己完結ランタイム混入'
    }
    finally { Remove-Item -LiteralPath (Join-Path $mergePub 'coreclr.dll') -Force }

    # manifest 側 target が .NET 9（成果物の 10.0 宣言と不一致 → 検出）
    $m9 = New-FixtureManifest
    $m9.target.runtime = '.NET 9'
    $f = @(Test-ReleasePrerequisites -Manifest $m9 -OutputDir $mergePub)
    Assert-HasErrorFinding $f 'prereq:runtime:Fixture.Service' 'Prereq 変異: manifest target .NET 9 vs 成果物 10.0'

    # deployment = self-contained → warning（マーカー検査スキップ・error にしない）
    $msc = New-FixtureManifest
    $msc.target.deployment = 'self-contained'
    $f = @(Test-ReleasePrerequisites -Manifest $msc -OutputDir $mergePub)
    Assert-True (@($f | Where-Object { $_.Level -eq 'warning' -and $_.Check -eq 'prereq:deployment' }).Count -gt 0) 'Prereq 変異: deployment self-contained → warning'
    Assert-NoErrorFindings $f 'Prereq 変異: deployment self-contained → error なし（マーカー検査スキップ）'

    # 意図しない他アーキテクチャのライブラリ混入（ARM64 dll）
    $strayDll = Join-Path $mergePub 'Stray.Lib.dll'
    New-SyntheticPeFile $strayDll 0xAA64
    try {
        $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir $mergePub)
        Assert-HasErrorFinding $f 'prereq:architecture' 'Prereq 変異: ARM64 ライブラリ混入'
    }
    finally { Remove-Item -LiteralPath $strayDll -Force }

    # 出力ディレクトリ不在 → error（検査対象なし）
    $f = @(Test-ReleasePrerequisites -Manifest (New-FixtureManifest) -OutputDir (Join-Path $script:FixtureRoot 'no-pub'))
    Assert-HasErrorFinding $f 'prereq:output' 'Prereq 変異: 出力ディレクトリ不在'

    # -----------------------------------------------------------------------
    # VELO-145: 主 DLL のバージョン未確認を合格にしない
    # （verify-release-prerequisites.ps1 本体を実行し、表示と終了コードを確認）
    # -----------------------------------------------------------------------
    $prereqScript = Join-Path $PSScriptRoot '../verify-release-prerequisites.ps1'
    $prereqManifest = Join-Path $peDir 'prereq-manifest.json'
    New-FixtureManifest | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $prereqManifest -Encoding UTF8

    # ErrorPattern が空なら指摘なしの合格、そうでなければ該当する [NG] 1 行だけの不合格を期待する。
    function Assert-PrereqScript {
        param([string]$Name, [string]$ErrorPattern, [string]$OutputDir = $mergePub)
        $global:LASTEXITCODE = -1
        $text = (& $prereqScript -ManifestPath $prereqManifest -OutputDir $OutputDir 6>&1 | ForEach-Object { "$_" }) -join "`n"
        $exitCode = $global:LASTEXITCODE
        $ngLines = @($text -split "`n" | Where-Object { $_ -match '^  \[NG\] ' })
        if ($ErrorPattern) {
            Assert-Equal 1 $exitCode "${Name}: 終了コード 1"
            Assert-True ($text.Contains('RESULT: FAIL（error 1 / warning 0）')) "${Name}: RESULT は error 1 / warning 0"
            Assert-True ($ngLines.Count -eq 1 -and $ngLines[0] -match $ErrorPattern) "${Name}: 対象と原因を [NG] で表示（実際: $($ngLines -join ' | ')）"
        }
        else {
            Assert-Equal 0 $exitCode "${Name}: 終了コード 0"
            Assert-True ($text.Contains('RESULT: PASS（error 0 / warning 0）')) "${Name}: RESULT は PASS（実際: $($ngLines -join ' | ')）"
        }
    }

    Assert-PrereqScript 'Prereq 本体 正常系'
    foreach ($component in (New-FixtureManifest).components) {
        $id = [string]$component.id
        $dllName = [string]$component.assemblyName + '.dll'
        $mainDll = Join-Path $mergePub $dllName
        $check = '^  \[NG\] ' + [regex]::Escape("prereq:assembly-version:${id}: ")
        try {
            # PE ヘッダー・アーキテクチャは正常で、アセンブリ情報だけがない
            New-SyntheticPeFile $mainDll 0x8664
            Assert-PrereqScript "Prereq 本体 読取り不能 ($id)" ($check + 'アセンブリバージョンを読めませんでした: ' + [regex]::Escape($dllName))
            Remove-Item -LiteralPath $mainDll -Force
            Assert-PrereqScript "Prereq 本体 主 DLL なし ($id)" ($check + '主アセンブリが publish 成果物に存在せず.*' + [regex]::Escape($dllName))
            Copy-Item -LiteralPath $otherDll -Destination $mainDll
            Assert-PrereqScript "Prereq 本体 バージョン不一致 ($id)" ($check + 'アセンブリバージョン \(99\.0\.0\)')
        }
        finally { Copy-Item -LiteralPath $goodDll -Destination $mainDll -Force }
    }

    # 主 DLL 以外はアセンブリ情報を読めなくても合格（ネイティブ DLL など）
    $nativeDll = Join-Path $mergePub 'Native.Lib.dll'
    New-SyntheticPeFile $nativeDll 0x8664
    try { Assert-PrereqScript 'Prereq 本体 アセンブリ情報のない任意 DLL' }
    finally { Remove-Item -LiteralPath $nativeDll -Force }

    # Push-Location は .NET のカレントディレクトリを変えない
    Push-Location -LiteralPath $script:FixtureRoot
    try { Assert-PrereqScript 'Prereq 本体 相対パスの出力先' -OutputDir 'mergepub' }
    finally { Pop-Location }

    # -----------------------------------------------------------------------
    # VELO-94: G1 コード署名方針の検査（Get-CiUploadArtifactSteps /
    # Test-SigningPolicy / Test-MSISignatureState — docs/adr/0017）。
    # 合成フィクスチャ（最小の manifest + 方針文書 + ワークフロー YAML）。
    # 期待値はすべて合成データ由来。M1 / M3 の回帰ケースは独立レビューで
    # 実測された迂回パターン由来（いずれも error になること — fail-closed）。
    # -----------------------------------------------------------------------
    Write-Host ''
    Write-Host '--- VELO-94: G1 コード署名方針検査（Test-SigningPolicy）---' -ForegroundColor Cyan

    # --- Get-CiUploadArtifactSteps（純粋関数 — YAML テキストのみ）--------------
    $wfSample = @'
name: Windows CI
jobs:
  package-msi:
    steps:
      - name: Upload unsigned MSI artifact
        uses: actions/upload-artifact@v4
        with:
          name: velocix-msi-unsigned
          path: installer/wix/bin/**/*.msi
      - name: Upload payload
        uses: actions/upload-artifact@v4
        with:
          name: velocix-publish-payload
          path: installer/wix/publish
'@
    $steps = @(Get-CiUploadArtifactSteps -WorkflowText $wfSample)
    Assert-Equal 2 $steps.Count 'CiSteps: upload-artifact ステップ 2 件を抽出'
    Assert-Equal 'velocix-msi-unsigned' $steps[0].Name 'CiSteps: MSI 成果物名（標準形）'
    Assert-Equal 'velocix-publish-payload' $steps[1].Name 'CiSteps: ペイロード成果物名（標準形）'
    Assert-True ($steps[0].Path -like '*.msi') 'CiSteps: MSI ステップの path が収集される（.msi）'
    Assert-Equal 0 @(@(Get-CiUploadArtifactSteps -WorkflowText '')).Count 'CiSteps: 空テキスト → 0 ステップ'
    Assert-Equal 0 @(@(Get-CiUploadArtifactSteps -WorkflowText "name: CI`njobs:`n  x:`n    steps: []`n")).Count 'CiSteps: artifact なし → 0 ステップ'

    # 解析変異（独立レビュー M1 回帰 — レビュアー実測の迂回パターン）。
    # 解決できない name は Name = $null になり、呼び出し側（Test-SigningPolicy）が
    # 全て error として扱う。解決できるものは manifest 突合の対象になる。
    $wfHead = "name: Mutant`njobs:`n  x:`n    steps:`n"

    # M1: path: が name: より先（キー順は不問 — 旧実装では error 0 だった）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          path: out`n          name: velocix-signed`n"))
    Assert-Equal 1 $s.Count 'CiSteps: path→name 順 → 1 ステップ'
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: path→name 順 → name 抽出（キー順は不問）'

    # M1: 引用符付き name（外側引用符を除去して解決）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: `"velocix-signed`"`n          path: out`n"))
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: 二重引用符 name → 解決'
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: 'velocix-signed'`n          path: out`n"))
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: 単一引用符 name → 解決'

    # M1: name 値の末尾コメント（除去して解決）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-signed # artifact`n          path: out`n"))
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: name 末尾コメント → 解決'

    # M1: uses 行の末尾コメント（ステップは認識される — 旧実装では error 0 だった）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4 # v4`n        with:`n          name: velocix-signed`n          path: out`n"))
    Assert-Equal 1 $s.Count 'CiSteps: uses 行末尾コメント → ステップ認識'
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: uses 行末尾コメント → name 抽出'

    # M1: uses: と with: の間に if:（ステップは認識される — 旧実装では error 0 だった）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        if: always()`n        with:`n          name: velocix-signed`n          path: out`n"))
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: uses/with 間に if: → name 抽出'

    # M1: '- uses:' dash 同行（よくある形式 — ステップとして認識される）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - uses: actions/upload-artifact@v4`n        with:`n          name: velocix-signed`n          path: out`n"))
    Assert-Equal 1 $s.Count 'CiSteps: - uses: dash 同行 → 1 ステップ'
    Assert-Equal 'velocix-signed' $s[0].Name 'CiSteps: - uses: dash 同行 → name 抽出'

    # M1: 式 name → 静的解決不能（Name = $null → 呼び出し側が error）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: `${{ github.run_id }}-signed`n          path: out`n"))
    Assert-True ($null -eq $s[0].Name) 'CiSteps: 式 name → 解決不能（$null → 呼び出し側 error）'

    # M1: name: 欠落（ステップレベルの name: は成果物名ではない — 混同しない）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: Upload artifact`n        uses: actions/upload-artifact@v4`n        with:`n          path: out`n"))
    Assert-Equal 1 $s.Count 'CiSteps: name: 欠落 → ステップは数える（fail-closed 対象）'
    Assert-True ($null -eq $s[0].Name) 'CiSteps: name: 欠落 → 解決不能（$null）'

    # M1: コメント化された upload ステップ → 0 ステップ（コメントは数えない）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      # - name: A`n      #   uses: actions/upload-artifact@v4`n      #   with:`n      #     name: velocix-signed`n      #     path: out`n"))
    Assert-Equal 0 $s.Count 'CiSteps: コメント化 upload → 0 ステップ（コメントはステップではない）'

    # M1: path ブロックスカラ（後続行も収集 — .msi 検出に必要）
    $s = @(Get-CiUploadArtifactSteps -WorkflowText ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-publish-payload`n          path: |`n            installer/wix/bin/**/*.msi`n"))
    Assert-True ($s[0].Path -like '*.msi') 'CiSteps: path ブロックスカラ → .msi 行が収集される'

    # --- 合成フィクスチャ（Test-SigningPolicy 用・最小構成）--------------------
    # Test-SigningPolicy は $RepoRoot/.github/workflows/ 以下の全 *.yml / *.yaml を
    # 走査する（独立レビュー M1 — 旧実装は宣言ファイル 1 件のみで、別ファイル・
    # フォーマット変異による迂回が error 0 だったため）。フィクスチャのワークフローは
    # フィクスチャルート直下に置き、ミュータントファイルは同じディレクトリに
    # 1 件ずつ書いて検証後に削除する（ベースライン windows-ci.yml は常に error 0）。
    Write-FixtureFile 'signing-fixture/docs/adr/0017-fixture.md' "# ADR 0017 (fixture)`n"
    Write-FixtureFile '.github/workflows/windows-ci.yml' $wfSample

    $script:SigningFixtureManifestJson = @'
{
  "manifestVersion": 1,
  "product": { "name": "Fixture Product", "internalName": "Fixture", "version": "0.1.0" },
  "components": [
    {
      "id": "Fixture.App",
      "kind": "gui",
      "project": "src/Fixture.App/Fixture.App.csproj",
      "assemblyName": "Fixture.App",
      "entryPoint": "Fixture.App.exe",
      "runtime": "Microsoft.WindowsDesktop.App",
      "requiredFiles": ["Fixture.App.exe", "Fixture.App.dll", "Fixture.App.deps.json"]
    }
  ],
  "packaging": { "format": "wix-msi" },
  "signing": {
    "status": "policy-defined",
    "policyDocument": "signing-fixture/docs/adr/0017-fixture.md",
    "scope": { "include": ["*.exe", "*.dll", "*.msi"], "exclude": ["*.sys"] },
    "timestampRequired": true,
    "verifiedSignedArtifacts": false,
    "ciArtifacts": {
      "workflow": ".github/workflows/windows-ci.yml",
      "msi": "velocix-msi-unsigned",
      "payload": "velocix-publish-payload",
      "paths": {
        "velocix-msi-unsigned": "installer/wix/bin/**/*.msi",
        "velocix-publish-payload": "installer/wix/publish"
      }
    }
  },
  "futureGates": [
    { "id": "G1", "name": "code-signing", "description": "fixture gate", "status": "not-started", "requiresApproval": true }
  ]
}
'@
    $signRoot = $script:FixtureRoot
    function New-SigningFixtureManifest {
        return ($script:SigningFixtureManifestJson | ConvertFrom-Json -Depth 32)
    }

    # 正常系: error 0（宣言がすべて整合している）
    $sigFindings = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-NoErrorFindings $sigFindings 'SigningPolicy 正常系: error 0'
    Assert-True ($sigFindings.Count -eq 0) 'SigningPolicy 正常系: 指摘 0 件'

    # 変異: signing セクション丸ごと欠落
    $m = New-SigningFixtureManifest
    $m.PSObject.Properties.Remove('signing')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-section' 'SigningPolicy 変異: signing セクション欠落'

    # 変異: policyDocument 空 / 実在しない
    $m = New-SigningFixtureManifest
    $m.signing.policyDocument = ''
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-policy-doc' 'SigningPolicy 変異: policyDocument 空'
    $m = New-SigningFixtureManifest
    $m.signing.policyDocument = 'signing-fixture/docs/adr/nope.md'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-policy-doc' 'SigningPolicy 変異: policyDocument の実体不在'

    # 変異: status が許可値外 / 'verified' は pin と矛盾
    $m = New-SigningFixtureManifest
    $m.signing.status = 'signed'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-status' 'SigningPolicy 変異: status 許可値外（signed）'
    $m = New-SigningFixtureManifest
    $m.signing.status = 'verified'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-status' 'SigningPolicy 変異: status=verified は verifiedSignedArtifacts pin と矛盾'
    # M3 回帰: 大文字違いの許可値（'Verified'）は拒否（旧実装は通った）
    $m = New-SigningFixtureManifest
    $m.signing.status = 'Verified'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-status' 'SigningPolicy M3: status=Verified（大文字違い）→ error（旧: error 0）'

    # 変異: verifiedSignedArtifacts = true（pin 違反 — 未検証を主張しない）
    $m = New-SigningFixtureManifest
    $m.signing.verifiedSignedArtifacts = $true
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-verified-pin' 'SigningPolicy 変異: verifiedSignedArtifacts=true（pin 違反）'

    # 変異: timestampRequired = false（タイムスタンプなし署名の禁止）
    $m = New-SigningFixtureManifest
    $m.signing.timestampRequired = $false
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-timestamp' 'SigningPolicy 変異: timestampRequired=false'

    # 変異: scope — MSI / DLL の未カバー・*.sys 除外 pin 欠落・include への *.sys 混入
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 変異: include に *.msi なし（MSI 未カバー）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.msi')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 変異: include に *.dll なし（配布 DLL 未カバー）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @()
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 変異: exclude に *.sys pin なし（ドライバーは G3 経路）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll', '*.msi', '*.sys')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 変異: include に *.sys 混入（G1 対象外）'

    # M3 回帰: include のワイルドカード（* / *.* — .sys に一致しうる・旧実装は通った）
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll', '*.msi', '*')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: include に *（.sys 一致しうる）→ error（旧: error 0）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll', '*.msi', '*.*')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: include に *.*（.sys 一致しうる）→ error（旧: error 0）'

    # M3 回帰: exclude による「例外なしの均一ルール」無効化（いずれも旧実装は error 0）
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.sys', '*.exe')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude に *.exe（PE 一括除外）→ error（旧: error 0）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.sys', '*.dll')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude に *.dll（PE 一括除外）→ error（旧: error 0）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.sys', '*.msi')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude に *.msi（MSI 除外）→ error（旧: error 0）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*', '*.sys')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude に *（全除外）→ error（旧: error 0）'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.*', '*.sys')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude に *.*（全除外）→ error（旧: error 0）'
    # M3 回帰: *.sys pin は完全一致必须（foo.sys 等は pin と認めない・旧実装は通った）
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('foo.sys')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude が foo.sys のみ（*.sys 完全一致でない）→ error（旧: error 0）'
    # M3 回帰: exclude パターンが manifest の配布 PE に一致するもの（個別指定除外）
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.sys', 'Fixture.App.exe')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy M3: exclude が配布 PE（Fixture.App.exe）に一致 → error（旧: error 0）'

    # 変異: ciArtifacts — msi 空 / 'unsigned' 含まず / workflow 空・不在
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.msi = ''
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-ci-artifacts' 'SigningPolicy 変異: ciArtifacts.msi 空'
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.msi = 'velocix-msi'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-ci-artifacts' 'SigningPolicy 変異: MSI 成果物名に unsigned なし'
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.workflow = ''
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-ci-artifacts' 'SigningPolicy 変異: ciArtifacts.workflow 空'
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.workflow = '.github/workflows/missing.yml'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-ci-artifacts' 'SigningPolicy 変異: ワークフロー実体不在'

    # --- M1 回帰（エンドツーエンド）: 独立レビュー実測の迂回パターンは全て error ---
    # 各ミュータントは .github/workflows/ に書き、検証後に削除する
    # （ディレクトリ全体走査のため、残すと後続ケースを汚染する）。
    function Remove-SigningMutantWorkflow {
        param([string]$Name)
        Remove-Item -LiteralPath (Join-Path (Join-Path $script:FixtureRoot '.github') (Join-Path 'workflows' $Name)) -Force -ErrorAction SilentlyContinue
    }

    # M1: 別ファイル（release.yml）での標準形 upload — 旧実装は宣言ファイルのみ
    # 突合のため error 0 だった（未宣言の velocix-signed → 検出必须）。
    Write-FixtureFile '.github/workflows/release.yml' ($wfHead + "      - name: Upload signed`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-signed`n          path: installer/wix/publish`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: 別ファイル release.yml の標準形 upload（velocix-signed 未宣言）→ error'
    Remove-SigningMutantWorkflow 'release.yml'

    # M1: path: が name: より先のミュータント → 解決して未宣言として error
    # （旧実装は抽出できず黙って無視 → error 0 だった）。
    Write-FixtureFile '.github/workflows/m1-path-first.yml' ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          path: installer/wix/publish`n          name: velocix-signed`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: path→name 順の未宣言 upload → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-path-first.yml'

    # M1: 引用符付き name のミュータント → 解決して未宣言として error（旧: error 0）
    Write-FixtureFile '.github/workflows/m1-quoted.yml' ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: `"velocix-signed`"`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: 引用符付き name の未宣言 upload → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-quoted.yml'

    # M1: 式 name のミュータント → 解決不能として error（旧: error 0）
    Write-FixtureFile '.github/workflows/m1-expr.yml' ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        with:`n          name: `${{ github.run_id }}-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: 式 name の upload → error（解決不能・旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-expr.yml'

    # M1: name: 欠落のミュータント → 解決不能として error（旧: error 0）
    Write-FixtureFile '.github/workflows/m1-noname.yml' ($wfHead + "      - name: Upload artifact`n        uses: actions/upload-artifact@v4`n        with:`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: name: 欠落の upload → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-noname.yml'

    # M1: uses: と with: の間に if: があるミュータント → 認識して error（旧: error 0）
    Write-FixtureFile '.github/workflows/m1-if.yml' ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4`n        if: always()`n        with:`n          name: velocix-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: uses/with 間に if: の未宣言 upload → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-if.yml'

    # M1: uses 行の末尾コメントがあるミュータント → 認識して error（旧: error 0）
    Write-FixtureFile '.github/workflows/m1-comment.yml' ($wfHead + "      - name: A`n        uses: actions/upload-artifact@v4 # v4`n        with:`n          name: velocix-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: uses 行末尾コメントの未宣言 upload → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-comment.yml'

    # M1: 宣言済み payload 成果物の path を MSI 出力先に変更（MSI を他成果物へ
    # 持ち込む迂回 — 旧実装は path を見ないため error 0 だった）。
    Write-FixtureFile '.github/workflows/m1-smuggle.yml' ($wfHead + "      - name: Upload unsigned MSI artifact`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-msi-unsigned`n          path: installer/wix/bin/**/*.msi`n      - name: Upload payload`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-publish-payload`n          path: installer/wix/bin/**/*.msi`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy M1: 宣言済み成果物の path が .msi（MSI 持ち込み）→ error（旧: error 0）'
    Remove-SigningMutantWorkflow 'm1-smuggle.yml'

    # M1 負対照: upload ステップが全てコメントのファイル → error 0
    # （コメント化は「削除」として正しく扱われ、誤検出しない）。
    Write-FixtureFile '.github/workflows/m1-commented-only.yml' ($wfHead + "      # - name: A`n      #   uses: actions/upload-artifact@v4`n      #   with:`n      #     name: velocix-signed`n      #     path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-NoErrorFindings $f 'SigningPolicy M1 負対照: コメント化 upload のみ → error 0（誤検出なし）'
    Remove-SigningMutantWorkflow 'm1-commented-only.yml'

    # --- R1 回帰（再レビュー）: MSI 出力ディレクトリ等への path 持ち込み ----------
    # 旧検査は path に '.msi' 文字列がある場合のみ検出しており、MSI の出力
    # ディレクトリそのもの（installer/wix/bin 等）への持ち込みが error 0 だった。
    # 現在は ciArtifacts.paths の宣言との完全一致必須（ディレクトリ・Glob 拡張・
    # 親ディレクトリ・式・欠落は全て不一致 = error）。
    # 各変異は「MSI ステップ（宣言 path 一致）+ payload ステップ（変異 path）」の
    # 2 ステップ構成 — payload の宣言済み path 不一致のみが error になること。
    function New-R1PayloadMutant {
        param([string]$PathLine)
        return ($wfHead + "      - name: Upload unsigned MSI artifact`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-msi-unsigned`n          path: installer/wix/bin/**/*.msi`n      - name: Upload payload`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-publish-payload`n" + $PathLine + "`n")
    }
    # R1 表行 2: path = MSI 出力ディレクトリ（前回の表の最終行ケース — 旧: error 0）
    Write-FixtureFile '.github/workflows/r1-bin-dir.yml' (New-R1PayloadMutant '          path: installer/wix/bin')
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: payload path = MSI 出力ディレクトリ（installer/wix/bin）→ error（旧: error 0）'
    Remove-SigningMutantWorkflow 'r1-bin-dir.yml'
    # R1 表行 3: path = Glob 拡張（installer/wix/bin/** — 旧: error 0）
    Write-FixtureFile '.github/workflows/r1-bin-glob.yml' (New-R1PayloadMutant '          path: installer/wix/bin/**')
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: payload path = installer/wix/bin/** → error（旧: error 0）'
    Remove-SigningMutantWorkflow 'r1-bin-glob.yml'
    # R1 表行 4: path = 親ディレクトリ（installer/wix — 旧: error 0）
    Write-FixtureFile '.github/workflows/r1-wix-dir.yml' (New-R1PayloadMutant '          path: installer/wix')
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: payload path = 親ディレクトリ（installer/wix）→ error（旧: error 0）'
    Remove-SigningMutantWorkflow 'r1-wix-dir.yml'
    # R1 追加: 式 path（宣言と完全一致しない — upload-artifact の式展開も遮断）
    Write-FixtureFile '.github/workflows/r1-expr-path.yml' (New-R1PayloadMutant '          path: ${{ env.PAYLOAD_OUT }}')
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: payload path = 式 → error（完全一致必須）'
    Remove-SigningMutantWorkflow 'r1-expr-path.yml'
    # R1 追加: path 欠落（upload-artifact のデフォルト = ワークスペース全体 =
    # MSI 出力ディレクトリを含む — 最大の持ち込み経路を遮断）
    Write-FixtureFile '.github/workflows/r1-no-path.yml' ($wfHead + "      - name: Upload unsigned MSI artifact`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-msi-unsigned`n          path: installer/wix/bin/**/*.msi`n      - name: Upload payload`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-publish-payload`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: payload path 欠落（デフォルト = ワークスペース全体）→ error'
    Remove-SigningMutantWorkflow 'r1-no-path.yml'
    # R1 追加: 宣言済み成果物に paths 宣言がない（fail-closed — 未宣言 path を
    # 黙って許可しない）
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.PSObject.Properties.Remove('paths')
    $f = @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: 宣言済み成果物の paths 宣言欠落 → error（fail-closed）'
    # R1 追加: paths に未宣言の成果物のエントリがある（stale 宣言の防止）
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.paths | Add-Member -NotePropertyName 'velocix-old' -NotePropertyValue 'out'
    $f = @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R1: paths に未宣言の成果物エントリ → error'

    # --- R2 回帰（再レビュー）: 解析できない uses: の書き方は件数照合で error ----
    # 以下の書き方はすべて有効な YAML だが、ステップ解析の正規表現に一致しない。
    # 件数照合（コメント行を除く actions/upload-artifact 出現行数 = 解析済み
    # ステップ数）により、個別の書き方に対応しなくても fail-closed になる。
    # R2 表行 1: 二重引用符付き uses（旧: error 0）
    Write-FixtureFile '.github/workflows/r2-dquote.yml' ($wfHead + "      - name: A`n        uses: `"actions/upload-artifact@v4`"`n        with:`n          name: velocix-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R2: uses: "actions/upload-artifact@v4"（二重引用符）→ error（件数照合・旧: error 0）'
    Remove-SigningMutantWorkflow 'r2-dquote.yml'
    # R2 表行 2: 単一引用符付き uses（旧: error 0）
    Write-FixtureFile '.github/workflows/r2-squote.yml' ($wfHead + "      - name: A`n        uses: 'actions/upload-artifact@v4'`n        with:`n          name: velocix-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' "SigningPolicy R2: uses: 'actions/upload-artifact@v4'（単一引用符）→ error（件数照合・旧: error 0）"
    Remove-SigningMutantWorkflow 'r2-squote.yml'
    # R2 表行 3: "uses": キー（引用符付きキー — 旧: error 0）
    Write-FixtureFile '.github/workflows/r2-quoted-key.yml' ($wfHead + "      - name: A`n        `"uses`": actions/upload-artifact@v4`n        with:`n          name: velocix-signed`n          path: out`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R2: "uses": キー → error（件数照合・旧: error 0）'
    Remove-SigningMutantWorkflow 'r2-quoted-key.yml'
    # R2 表行 4: フロー記法 - { uses: ..., with: { ... } }（旧: error 0）
    Write-FixtureFile '.github/workflows/r2-flow.yml' ($wfHead + "      - { uses: actions/upload-artifact@v4, with: { name: velocix-signed, path: out } }`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy R2: フロー記法 - { uses: ... } → error（件数照合・旧: error 0）'
    Remove-SigningMutantWorkflow 'r2-flow.yml'
    # R2 負対照: ベースライン（2 uses 行 = 2 ステップ）は件数照合を満たす
    # （正常系テストで担保 — ここではコメント行に参照があっても数えないことを確認）。
    Write-FixtureFile '.github/workflows/r2-comment-ref.yml' ($wfHead + "      # 参照コメント: actions/upload-artifact@v4`n      - name: Upload unsigned MSI artifact`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-msi-unsigned`n          path: installer/wix/bin/**/*.msi`n      - name: Upload payload`n        uses: actions/upload-artifact@v4`n        with:`n          name: velocix-publish-payload`n          path: installer/wix/publish`n")
    $f = @(Test-SigningPolicy -Manifest (New-SigningFixtureManifest) -RepoRoot $signRoot)
    Assert-NoErrorFindings $f 'SigningPolicy R2 負対照: コメント行の参照は数えない → error 0'
    Remove-SigningMutantWorkflow 'r2-comment-ref.yml'

    # --- 任意指摘（採用）: scope パターンの集合 pin -------------------------------
    # 列挙変異（*.ms? / *.s?s 等）も集合完全一致で拒否する。
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll', '*.ms?')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 集合 pin: include に *.ms?（列挙変異）→ error'
    $m = New-SigningFixtureManifest
    $m.signing.scope.include = @('*.exe', '*.dll', '*.msi', '*.s?s')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 集合 pin: include に *.s?s（列挙変異）→ error'
    $m = New-SigningFixtureManifest
    $m.signing.scope.exclude = @('*.sys', '*.ms?')
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-scope' 'SigningPolicy 集合 pin: exclude に *.ms?（列挙変異）→ error'

    # 変異: 宣言済み MSI 成果物が全ワークフローに実在しない
    # （fail-closed — 名称変更・削除・解決不能は全て失敗し、manifest の同時更新を強制）
    $m = New-SigningFixtureManifest
    $m.signing.ciArtifacts.msi = 'velocix-msi-unsigned-renamed'
    $f = @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot)
    Assert-HasErrorFinding $f 'signing-ci-artifacts' 'SigningPolicy 変異: 宣言 MSI 成果物が全ワークフローに不在（fail-closed）'

    # 変異: futureGates に G1 なし / G1 完了宣言（pin false のまま）/ requiresApproval=false
    $m = New-SigningFixtureManifest
    $m.futureGates = @($m.futureGates | Where-Object { $_.id -cne 'G1' })
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-gate-g1' 'SigningPolicy 変異: futureGates に G1 なし'
    $m = New-SigningFixtureManifest
    $m.futureGates[0].status = 'done'
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-gate-g1' 'SigningPolicy 変異: G1 完了宣言だが verifiedSignedArtifacts=false（未実施を PASS にしない）'
    # M3 回帰: pin が false の間は許可値方式 — 禁止語方式では通った完了・完了示唆値
    # （signed / approved / closed / released 等）を全て拒否する（旧実装は error 0）。
    foreach ($badStatus in @('signed', 'approved', 'closed', 'released', 'complete', 'passed')) {
        $m = New-SigningFixtureManifest
        $m.futureGates[0].status = $badStatus
        Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-gate-g1' "SigningPolicy M3: G1 status='$badStatus'（許可値外）→ error（旧: error 0）"
    }
    # M3 回帰（負対照）: 完了を宣言しない許可値は error 0
    foreach ($okStatus in @('not-started', 'in-progress', 'blocked', 'blocked-by-owner-decision')) {
        $m = New-SigningFixtureManifest
        $m.futureGates[0].status = $okStatus
        Assert-NoErrorFindings @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) "SigningPolicy M3: G1 status='$okStatus'（許可値）→ error 0"
    }
    $m = New-SigningFixtureManifest
    $m.futureGates[0].requiresApproval = $false
    Assert-HasErrorFinding @(Test-SigningPolicy -Manifest $m -RepoRoot $signRoot) 'signing-gate-g1' 'SigningPolicy 変異: G1 requiresApproval=false'

    # --- Test-MSISignatureState（純粋関数 — inspect-msi.ps1 の判定ロジック）----
    Assert-True ($null -eq (Test-MSISignatureState -SignatureStatus 'NotSigned' -ExpectedState 'unsigned')) 'SigState: unsigned 期待 + NotSigned → 一致（$null）'
    Assert-True ($null -ne (Test-MSISignatureState -SignatureStatus 'Valid' -ExpectedState 'unsigned')) 'SigState: unsigned 期待 + Valid → error（署名済み混入の遮断）'
    Assert-True ($null -ne (Test-MSISignatureState -SignatureStatus 'HashMismatch' -ExpectedState 'unsigned')) 'SigState: unsigned 期待 + HashMismatch → error（改変混入の遮断）'
    Assert-True ($null -ne (Test-MSISignatureState -SignatureStatus '' -ExpectedState 'unsigned')) 'SigState: 状態不明（空）→ error（判定不能を PASS にしない）'
    Assert-True ($null -eq (Test-MSISignatureState -SignatureStatus 'Valid' -ExpectedState 'signed')) 'SigState: signed 期待 + Valid → 一致（$null）'
    Assert-True ($null -ne (Test-MSISignatureState -SignatureStatus 'NotSigned' -ExpectedState 'signed')) 'SigState: signed 期待 + NotSigned → error（未署名を署名済みと偽る経路の遮断）'
    Assert-True ($null -ne (Test-MSISignatureState -SignatureStatus 'NotTrusted' -ExpectedState 'signed')) 'SigState: signed 期待 + NotTrusted → error（検証不能な署名）'

    # -----------------------------------------------------------------------
    # 実リポジトリのマニフェスト against 実リポジトリ（統合スモーク）
    # -----------------------------------------------------------------------
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
    $realManifest = Read-ReleaseManifestJson -ManifestPath (Join-Path $repoRoot 'installer/release-manifest.json')
    $realFindings = @(Test-ReleaseManifest -Manifest $realManifest -RepoRoot $repoRoot)
    Assert-NoErrorFindings $realFindings '実リポジトリ: installer/release-manifest.json が整合（error 0）'
    $realPkgFindings = @(Test-PackagingConsistency -Manifest $realManifest -RepoRoot $repoRoot)
    Assert-NoErrorFindings $realPkgFindings '実リポジトリ: packaging/version 同期が整合（error 0）'
    $realRcFindings = @(Test-InstallerRuntimeCheck -Manifest $realManifest -RepoRoot $repoRoot)
    Assert-NoErrorFindings $realRcFindings '実リポジトリ: インストール時ランタイム検出の認可が整合（error 0）'
    $realSigFindings = @(Test-SigningPolicy -Manifest $realManifest -RepoRoot $repoRoot)
    Assert-NoErrorFindings $realSigFindings '実リポジトリ: G1 署名方針（signing セクション + CI 成果物境界）が整合（error 0）'

    # -----------------------------------------------------------------------
    # VELO-110: ProgramData ディレクトリ（作成 / ACL / データ保持）
    # -----------------------------------------------------------------------
    # 実ファイル（Service.wxs / Package.wxs）から MSI 相当の行を組み立てる。WiX 自体は実行しない。
    [xml]$wixService = Get-Content -LiteralPath (Join-Path $repoRoot 'installer/wix/Service.wxs') -Raw -Encoding UTF8
    [xml]$wixPackage = Get-Content -LiteralPath (Join-Path $repoRoot 'installer/wix/Package.wxs') -Raw -Encoding UTF8
    function New-DirectoryTables {
        $folders = @($wixService.SelectNodes("//*[local-name()='CreateFolder']"))
        return @{
            Service          = $realManifest.service | ConvertTo-Json -Depth 5 | ConvertFrom-Json
            DirectoryRows    = @(@($wixPackage.SelectNodes("//*[local-name()='StandardDirectory' or local-name()='Directory']")) |
                    ForEach-Object { , @($_.GetAttribute('Id'), $_.ParentNode.GetAttribute('Id'), $_.GetAttribute('Name')) })
            CreateFolderRows = @($folders | ForEach-Object { , @($_.ParentNode.GetAttribute('Directory')) })
            AclRows          = @($folders | ForEach-Object { , @($_.ParentNode.GetAttribute('Directory'), 'CreateFolder', $_.FirstChild.GetAttribute('Sddl')) })
            FileRows         = @(, @('app.exe', 'INSTALLFOLDER'))
            RemoveFileRows   = @(, @('RemoveStartMenu', 'VelocixStartMenuFolder'))
        }
    }
    $tables = New-DirectoryTables
    Assert-NoErrorFindings @(Test-MsiDataDirectories @tables) 'DataDir: WiX 定義と manifest が一致（error 0）'

    foreach ($case in @(
            @('VelocixLogsFolder', 'msi-log-directory'),
            @('VelocixConfigFolder', 'msi-config-directory'),
            @('VelocixDataFolder', 'msi-data-directory'))) {
        $tables = New-DirectoryTables
        $tables.CreateFolderRows = @($tables.CreateFolderRows | Where-Object { $_[0] -cne $case[0] })
        Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) $case[1] "DataDir 変異: $($case[0]) を作成しない"
        $tables = New-DirectoryTables
        $tables.AclRows = @($tables.AclRows | Where-Object { $_[0] -cne $case[0] })
        Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) $case[1] "DataDir 変異: $($case[0]) の ACL なし"
        $tables = New-DirectoryTables
        foreach ($row in $tables.AclRows) { if ($row[0] -ceq $case[0]) { $row[2] += '(A;OICI;FA;;;BU)' } }
        Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) $case[1] "DataDir 変異: $($case[0]) に Users の権限を追加"
    }
    $tables = New-DirectoryTables
    $tables.Service.configDirectory = $null
    Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) 'msi-config-directory' 'DataDir 変異: manifest の宣言なし'
    $tables = New-DirectoryTables
    $tables.FileRows += , @('app-rules.json', 'VelocixConfigFolder')
    Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) 'msi-user-data' 'DataDir 変異: 設定ファイルを配布（上書きの恐れ）'
    foreach ($folder in @('VelocixConfigFolder', 'VelocixDataFolder')) {
        $tables = New-DirectoryTables
        $tables.RemoveFileRows += , @('Purge', $folder)
        Assert-HasErrorFinding @(Test-MsiDataDirectories @tables) 'msi-user-data' "DataDir 変異: $folder のファイルを削除"
    }

    # 最小権限: 許可する ACE を固定する（manifest と WiX を同時に緩めた場合も検出する）。
    $service = $realManifest.service
    Assert-Equal 'D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;LS)(A;OICI;RC;;;OW)' $service.configDirectory.sddl 'DataDir: config の DACL'
    Assert-Equal 'D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200a9;;;LS)(A;OICI;RC;;;OW)' $service.dataDirectory.sddl 'DataDir: VELOCIX の DACL'

    # Windows のみ: 宣言した DACL を一時ディレクトリに 2 回適用し、OS の解釈・継承・ファイル保持を確認する。
    # MSI の動作（適用・修復・再インストール）の確認ではない — それは G2。
    if ($IsWindows) {
        function Set-TestDirectoryAcl([string]$Path, [string]$Sddl) {
            $security = [System.Security.AccessControl.DirectorySecurity]::new()
            $security.SetSecurityDescriptorSddlForm($Sddl, [System.Security.AccessControl.AccessControlSections]::Access)
            [System.IO.FileSystemAclExtensions]::SetAccessControl([System.IO.DirectoryInfo]::new($Path), $security)
        }
        # 宣言どおりの DACL は、所有者でも昇格していなければ変更できない（親に適用した時点で config にも
        # 継承される）。非昇格でも適用・再適用・後始末ができるよう、ここだけ実行ユーザーの ACE を足す。
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $userSid = $identity.User.Value
        $userAce = "(A;OICI;FA;;;$userSid)"
        $expectedAcl = @('S-1-3-4=20000', 'S-1-5-18=1f01ff', 'S-1-5-19=1301bf', 'S-1-5-32-544=1f01ff', "$userSid=1f01ff" |
                Sort-Object -Unique) -join ' '
        $aclRoot = Join-Path $script:FixtureRoot 'acl'
        $aclConfig = Join-Path $aclRoot 'config'
        $rulesFile = Join-Path $aclConfig 'app-rules.json'
        [void](New-Item -ItemType Directory -Path $aclConfig -Force)
        Set-Content -LiteralPath $rulesFile -Value 'keep me' -NoNewline
        # ループ変数を $pass にしない: PowerShell は大小文字を区別せず、$script:Pass（PASS 件数）を上書きする。
        foreach ($round in 1, 2) {
            foreach ($target in @(@($aclRoot, $service.dataDirectory.sddl), @($aclConfig, $service.configDirectory.sddl))) {
                Set-TestDirectoryAcl $target[0] ($target[1] + $userAce)
            }
            $newFile = Join-Path $aclConfig "new-$round.json"
            Set-Content -LiteralPath $newFile -Value '{}' -NoNewline
            foreach ($path in @($aclConfig, $rulesFile, $newFile)) {
                $rules = (Get-Acl -LiteralPath $path).GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])
                $actual = @($rules | ForEach-Object { '{0}={1:x}' -f $_.IdentityReference.Value, [int]$_.FileSystemRights } | Sort-Object -Unique) -join ' '
                Assert-Equal $expectedAcl $actual "DataDir Windows: 適用 $round 回目の $(Split-Path -Leaf $path) の ACL"
            }
            Assert-True (Get-Acl -LiteralPath $aclConfig).AreAccessRulesProtected "DataDir Windows: 適用 $round 回目の config は継承なし"
            Assert-Equal 'keep me' (Get-Content -LiteralPath $rulesFile -Raw) "DataDir Windows: 適用 $round 回目で既存ファイルを保持"
        }

        # OWNER RIGHTS の効果: 宣言どおりの DACL を付けた後、非昇格の所有者は ACL を書き換えられない。
        if ([System.Security.Principal.WindowsPrincipal]::new($identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
            Write-Host 'SKIP: DataDir の所有者による ACL 変更の拒否（昇格中は Administrators として許可されるため）'
        }
        else {
            foreach ($name in 'dataDirectory', 'configDirectory') {
                # 空のまま FixtureRoot の直下に置く。削除（RemoveDirectory は DELETE|SYNCHRONIZE で開く）のため、
                # 実行ユーザーに DELETE|SYNCHRONIZE だけを足す。WRITE_DAC は与えないので拒否の確認は変わらない。
                # 足さないと OW により所有者は RC しか持たず、削除できない（FixtureRoot ごと %TEMP% に残る）。
                $locked = Join-Path $script:FixtureRoot "locked-$name"
                [void](New-Item -ItemType Directory -Path $locked)
                Set-TestDirectoryAcl $locked ($service.$name.sddl + "(A;;0x110000;;;$userSid)")
                $denied = $false
                try { Set-TestDirectoryAcl $locked "D:PAI$userAce" }
                catch {
                    # PowerShell が例外を包むため、連鎖をたどって判定する。
                    for ($e = $_.Exception; $null -ne $e; $e = $e.InnerException) {
                        if ($e -is [System.UnauthorizedAccessException]) { $denied = $true }
                    }
                }
                Assert-True $denied "DataDir Windows: $name の所有者（非昇格）は ACL を変更できない"
                [System.IO.Directory]::Delete($locked)
            }
        }
    }
    else {
        Write-Host 'SKIP: DataDir の実 ACL 確認（Windows のみ）'
    }
}
finally {
    if (Test-Path -LiteralPath $script:FixtureRoot) {
        Remove-Item -LiteralPath $script:FixtureRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host ("=== 結果: {0} PASS / {1} FAIL ===" -f $script:Pass, $script:Fail) -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
