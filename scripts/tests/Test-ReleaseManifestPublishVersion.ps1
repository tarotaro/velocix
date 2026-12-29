<#
.SYNOPSIS
    VELOCIX — verify-release-manifest.ps1 -CheckPublishOutput の主 DLL バージョン検査テスト（VELO-144）

.DESCRIPTION
    verify-release-manifest.ps1 本体を最後まで実行し、コンポーネントごとの [OK] / [NG]・
    指摘・RESULT・終了コードが一致することを、各コンポーネントについて確認する。
      - 正常系 / 破損した主 DLL / 主 DLL なし / バージョン不一致 / runtime 不一致
      - requiredFiles に宣言されていない主 DLL の欠落
      - 相対パスの出力先（.NET のカレントディレクトリと異なる場合）

    dotnet はこのファイルの関数で置き換え、一時ディレクトリに合成ファイルを書く
    （ビルド・ネットワーク通信なし、OS 中立）。実際の publish 成果物の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-ReleaseManifestPublishVersion.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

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

$verifyScript = Join-Path $PSScriptRoot '../verify-release-manifest.ps1'
$realManifestPath = Join-Path $PSScriptRoot '../../installer/release-manifest.json'
$manifest = Get-Content -LiteralPath $realManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$ids = @($manifest.components | ForEach-Object { [string]$_.id })

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-publish-version-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null

# dotnet publish の置き換え（関数は外部コマンドより優先される）。
# $fake.Target の component.id だけ、主 DLL（$fake.Dll・空文字なら生成しない）と runtime を差し替える。
$fake = @{ Target = ''; Dll = $null; Runtime = $null }

function dotnet {
    if ($args[0] -ne 'publish') { throw "unexpected dotnet $args" }
    $projectFile = [System.IO.Path]::GetFileName($args[1])
    $component = @($manifest.components | Where-Object { [System.IO.Path]::GetFileName($_.project) -eq $projectFile })[0]
    if ($null -eq $component) { throw "unexpected project $projectFile" }
    $outDir = $args[[array]::IndexOf($args, '-o') + 1]
    $isTarget = $component.id -eq $fake.Target
    $dll = if ($isTarget -and $null -ne $fake.Dll) { $fake.Dll } else { $goodDll }
    $runtime = if ($isTarget -and $fake.Runtime) { $fake.Runtime } else { $component.runtime }

    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    foreach ($file in $component.requiredFiles) {
        $path = Join-Path $outDir $file
        if ($file -eq "$($component.assemblyName).dll") {
            if ($dll) { Copy-Item -LiteralPath $dll -Destination $path }
        }
        elseif ($file -like '*.runtimeconfig.json') {
            Set-Content -LiteralPath $path -Value ('{"runtimeOptions":{"framework":{"name":"' + $runtime + '","version":"10.0.0"}}}') -Encoding UTF8
        }
        else { Set-Content -LiteralPath $path -Value 'synthetic' -Encoding UTF8 }
    }
    $global:LASTEXITCODE = 0
}

# ErrorPattern が空なら全コンポーネント合格、そうでなければ Target だけが不合格になることを確認する。
function Assert-Verify {
    param(
        [string]$Name,
        [string]$Target,
        $Dll,
        [string]$Runtime,
        [string]$ErrorPattern,
        [string]$ManifestPath = $realManifestPath,
        [string]$OutputRoot = (Join-Path $root ([guid]::NewGuid().ToString('N')))
    )
    $fake.Target = $Target
    $fake.Dll = $Dll
    $fake.Runtime = $Runtime
    $global:LASTEXITCODE = -1
    $text = (& $verifyScript -CheckPublishOutput -ManifestPath $ManifestPath -PublishOutputRoot $OutputRoot 6>&1 |
            ForEach-Object { "$_" }) -join "`n"
    $exitCode = $global:LASTEXITCODE

    $expectedExit = if ($ErrorPattern) { 1 } else { 0 }
    $expectedResult = if ($ErrorPattern) { 'RESULT: FAIL（error 1 / warning 0）' } else { 'RESULT: PASS（error 0 / warning 0）' }
    Assert-True ($exitCode -eq $expectedExit) "${Name}: 終了コード $expectedExit (実際: $exitCode)"
    Assert-True ($text.Contains($expectedResult)) "${Name}: $expectedResult"
    foreach ($id in $ids) {
        $mark = if ($ErrorPattern -and $id -eq $Target) { 'NG' } else { 'OK' }
        $shown = @([regex]::Matches($text, "(?m)^  \[(OK|NG)\] $([regex]::Escape($id)) — ") | ForEach-Object { $_.Groups[1].Value })
        Assert-True (($shown -join ',') -eq $mark) "${Name}: $id の表示は [$mark] (実際: $($shown -join ','))"
    }
    if ($ErrorPattern) {
        Assert-True ($text -match "(?m)^  \[NG\] publish:$([regex]::Escape($Target)): .*$ErrorPattern") "${Name}: 原因を error として報告"
    }
}

Write-Host '=== verify-release-manifest.ps1 -CheckPublishOutput 主 DLL バージョン検査（合成 publish）===' -ForegroundColor Cyan

try {
    $goodDll = Join-Path $root 'good.dll'
    $otherDll = Join-Path $root 'other.dll'
    $corruptDll = Join-Path $root 'corrupt.dll'
    $core = ([string]$manifest.product.version -split '[-+]')[0]
    Add-Type -OutputAssembly $goodDll -TypeDefinition "[assembly: System.Reflection.AssemblyVersion(`"$core.0`")] public class VelocixVersionGood { }"
    Add-Type -OutputAssembly $otherDll -TypeDefinition '[assembly: System.Reflection.AssemblyVersion("99.0.0.0")] public class VelocixVersionOther { }'
    Set-Content -LiteralPath $corruptDll -Value 'not a PE file' -Encoding UTF8

    Assert-Verify '正常系'
    foreach ($id in $ids) {
        Assert-Verify "破損 DLL ($id)" -Target $id -Dll $corruptDll -ErrorPattern 'アセンブリバージョンを読めませんでした'
        Assert-Verify "主 DLL なし ($id)" -Target $id -Dll '' -ErrorPattern '必須ファイルが publish 成果物に存在しません'
        Assert-Verify "バージョン不一致 ($id)" -Target $id -Dll $otherDll -ErrorPattern 'アセンブリバージョン \(99\.0\.0\)'
        Assert-Verify "runtime 不一致 ($id)" -Target $id -Runtime 'Some.Other.Runtime' -ErrorPattern "宣言 runtime '"
    }

    # requiredFiles から主 DLL の宣言が漏れ、実物もない場合
    $id = $ids[0]
    $undeclared = Get-Content -LiteralPath $realManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $component = $undeclared.components[0]
    $component.requiredFiles = @($component.requiredFiles | Where-Object { $_ -ne "$($component.assemblyName).dll" })
    $undeclaredPath = Join-Path $root 'undeclared.json'
    $undeclared | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $undeclaredPath -Encoding UTF8
    Assert-Verify '宣言のない主 DLL の欠落' -Target $id -Dll '' -ManifestPath $undeclaredPath -ErrorPattern '主 DLL が publish 成果物に存在せず'

    # Push-Location は .NET のカレントディレクトリを変えない
    Push-Location -LiteralPath $root
    try { Assert-Verify '相対パスの出力先' -OutputRoot 'relative' }
    finally { Pop-Location }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host ("=== 結果: {0} PASS / {1} FAIL ===" -f $script:Pass, $script:Fail) -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
