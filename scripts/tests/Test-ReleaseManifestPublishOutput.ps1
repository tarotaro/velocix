<#
.SYNOPSIS
    VELOCIX — verify-release-manifest.ps1 -CheckPublishOutput の出力分離テスト（VELO-138）

.DESCRIPTION
    verify-release-manifest.ps1 本体を実リポジトリのマニフェストで最後まで実行し、
    次を確認する。
      - 過去の出力にだけ必須ファイルがあるとき、PASS せず終了コード 1 になる
      - 過去の出力は変更も削除もされない
      - 同じ空の出力先で実行が重なっても、互いの出力を根拠に PASS しない
      - 空または未作成の出力先では、従来どおり <root>/<component.id> へ出力する
      - コンポーネントごとの [OK] / [NG] が、記録した error と一致する

    dotnet はこのファイルの関数で置き換え、一時ディレクトリに合成ファイルを書く
    （ビルド・ネットワーク通信なし、OS 中立）。実際の publish 成果物の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-ReleaseManifestPublishOutput.ps1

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

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    Assert-True ($Expected -eq $Actual) "$Name (期待: '$Expected' / 実際: '$Actual')"
}

$verifyScript = Join-Path $PSScriptRoot '../verify-release-manifest.ps1'
$manifestPath = Join-Path $PSScriptRoot '../../installer/release-manifest.json'
$realManifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$ids = @($realManifest.components | ForEach-Object { [string]$_.id })

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-publish-output-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null

# --- dotnet publish の置き換え（関数は外部コマンドより優先される）-----------
# Omit: 生成しないファイル / Runtime: 宣言 runtime の上書き / Dll: 本体 DLL の差し替え /
# ExitCode: publish の終了コード / Before: 最初の書き込み直前に一度だけ行う処理。いずれもキーは component.id。
# 検証スクリプトから呼ばれた関数内の $script: は検証スクリプト側を指すため、
# 変数へ代入せずハッシュテーブルの中身だけを書き換える。
$fake = @{ Omit = @{}; Runtime = @{}; Dll = @{}; ExitCode = @{}; Before = @{} }
$publishDirs = @{}
function Reset-Fake { foreach ($table in @($fake.Values) + $publishDirs) { $table.Clear() } }

function dotnet {
    if ($args[0] -ne 'publish') { throw "unexpected dotnet $args" }
    $projectFile = [System.IO.Path]::GetFileName($args[1])
    $component = @($realManifest.components | Where-Object { [System.IO.Path]::GetFileName($_.project) -eq $projectFile })[0]
    if ($null -eq $component) { throw "unexpected project $projectFile" }
    $id = [string]$component.id
    $outDir = $args[[array]::IndexOf($args, '-o') + 1]
    $publishDirs[$id] = $outDir
    if ($fake.Before[$id]) {
        $before = $fake.Before[$id]
        $fake.Before.Remove($id)
        & $before
    }
    if ($fake.ExitCode[$id]) { $global:LASTEXITCODE = $fake.ExitCode[$id]; return }

    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    foreach ($file in $component.requiredFiles) {
        if (@($fake.Omit[$id]) -contains $file) { continue }
        $path = Join-Path $outDir $file
        if ($file -eq "$($component.assemblyName).dll") {
            $dll = if ($fake.Dll[$id]) { $fake.Dll[$id] } else { $goodDll }
            Copy-Item -LiteralPath $dll -Destination $path -Force
        }
        elseif ($file -like '*.runtimeconfig.json') {
            $runtime = if ($fake.Runtime[$id]) { $fake.Runtime[$id] } else { $component.runtime }
            Set-Content -LiteralPath $path -Value ('{"runtimeOptions":{"framework":{"name":"' + $runtime + '","version":"10.0.0"}}}') -Encoding UTF8
        }
        else { Set-Content -LiteralPath $path -Value 'new' -Encoding UTF8 }
    }
    $global:LASTEXITCODE = 0
}

function Invoke-Verify {
    param([string]$OutputRoot)
    $params = @{ CheckPublishOutput = $true }
    if ($OutputRoot) { $params.PublishOutputRoot = $OutputRoot }
    $global:LASTEXITCODE = -1
    $text = (& $verifyScript @params 6>&1 | ForEach-Object { "$_" }) -join "`n"
    [PSCustomObject]@{ ExitCode = $global:LASTEXITCODE; Text = $text }
}

function Get-Snapshot {
    param([string]$Path)
    @(Get-ChildItem -LiteralPath $Path -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
            '{0}|{1}|{2}' -f $_.FullName, $_.LastWriteTimeUtc.Ticks, (Get-FileHash -LiteralPath $_.FullName).Hash
        }) -join "`n"
}

function Assert-Display {
    param($Result, [string[]]$Ng, [string]$Name)
    foreach ($id in $ids) {
        $mark = if ($Ng -contains $id) { 'NG' } else { 'OK' }
        Assert-True ($Result.Text -match "(?m)^  \[$mark\] $([regex]::Escape($id)) — ") "${Name}: $id の表示は [$mark]"
        Assert-Equal ($Ng -contains $id) ($Result.Text -match "(?m)^  \[NG\] publish:$([regex]::Escape($id)): ") "${Name}: $id の error の有無が表示と一致"
    }
}

Write-Host '=== verify-release-manifest.ps1 -CheckPublishOutput 出力分離（合成 publish）===' -ForegroundColor Cyan

try {
    # バージョンが一致する DLL と一致しない DLL
    $goodDll = Join-Path $root 'good.dll'
    $badDll = Join-Path $root 'bad.dll'
    $core = ([string]$realManifest.product.version -split '[-+]')[0]
    Add-Type -OutputAssembly $goodDll -TypeDefinition "[assembly: System.Reflection.AssemblyVersion(`"$core.0`")] public class VelocixFixtureGood { }"
    Add-Type -OutputAssembly $badDll -TypeDefinition '[assembly: System.Reflection.AssemblyVersion("99.0.0.0")] public class VelocixFixtureBad { }'

    # 1. 未作成の出力先: 従来どおりの場所へ出力して残す
    Reset-Fake
    $out = Join-Path $root 'explicit'
    $r = Invoke-Verify $out
    Assert-Equal 0 $r.ExitCode '新規出力: 終了コード 0'
    Assert-Display $r @() '新規出力'
    foreach ($id in $ids) { Assert-Equal (Join-Path $out $id) $publishDirs[$id] "新規出力: $id は <root>/<id> へ出力" }

    # 2. 前回の出力がある: 新しい出力が完全なら成功し、前回の出力は不変
    $before = Get-Snapshot $out
    Reset-Fake
    $r = Invoke-Verify $out
    Assert-Equal 0 $r.ExitCode '再実行（完全）: 終了コード 0'
    Assert-Display $r @() '再実行（完全）'
    $runs = @(Get-ChildItem -LiteralPath $out -Directory -Filter 'run-*')
    Assert-Equal 1 $runs.Count '再実行（完全）: 新しい出力ディレクトリが 1 つ'
    foreach ($id in $ids) { Assert-True ($publishDirs[$id] -like (Join-Path (Join-Path $out 'run-*') $id)) "再実行（完全）: $id は新しいディレクトリへ出力" }
    foreach ($line in $before.Split("`n")) { Assert-True ((Get-Snapshot $out).Split("`n") -contains $line) "再実行（完全）: 前回のファイルが不変 $line" }

    # 3. 必須ファイルが前回の出力にだけある: 各コンポーネントで欠落を検出する
    foreach ($component in $realManifest.components) {
        $id = [string]$component.id
        $file = [string]$component.requiredFiles[0]
        $before = Get-Snapshot $out
        Reset-Fake
        $fake.Omit[$id] = @($file)
        $r = Invoke-Verify $out
        Assert-Equal 1 $r.ExitCode "旧出力にのみ $id/$file : 終了コード 1"
        Assert-True ($r.Text.Contains("publish:${id}: 必須ファイルが publish 成果物に存在しません: $file")) "旧出力にのみ $id/$file : 欠落を報告"
        Assert-Display $r @($id) "旧出力にのみ $id/$file"
        $after = (Get-Snapshot $out).Split("`n")
        Assert-Equal 0 @($before.Split("`n") | Where-Object { $after -notcontains $_ }).Count "旧出力にのみ $id/$file : 既存ファイルが不変"
    }

    # 4. 一部のコンポーネントだけに旧ファイル（ドットファイル）がある
    $out = Join-Path $root 'partial'
    New-Item -ItemType Directory -Path (Join-Path $out $ids[-1]) -Force | Out-Null
    Set-Content -LiteralPath (Join-Path (Join-Path $out $ids[-1]) '.stale') -Value 'old'
    Reset-Fake
    $r = Invoke-Verify $out
    Assert-Equal 0 $r.ExitCode '一部のみ既存: 終了コード 0'
    Assert-Equal 1 @($publishDirs.Values | ForEach-Object { Split-Path -Parent $_ } | Sort-Object -Unique).Count '一部のみ既存: 全コンポーネントを同じ新しいディレクトリへ出力'
    Assert-Equal 1 @(Get-ChildItem -LiteralPath (Join-Path $out $ids[-1]) -Force).Count '一部のみ既存: 旧ディレクトリに追加しない'

    # 5. 空の component ディレクトリと無関係なファイル: 従来の場所を使う
    $out = Join-Path $root 'empty'
    foreach ($id in $ids) { New-Item -ItemType Directory -Path (Join-Path $out $id) -Force | Out-Null }
    Set-Content -LiteralPath (Join-Path $out 'notes.txt') -Value 'keep'
    Reset-Fake
    $r = Invoke-Verify $out
    Assert-Equal 0 $r.ExitCode '空の既存ディレクトリ: 終了コード 0'
    foreach ($id in $ids) { Assert-Equal (Join-Path $out $id) $publishDirs[$id] "空の既存ディレクトリ: $id は <root>/<id> へ出力" }
    Assert-Equal 'keep' (Get-Content -LiteralPath (Join-Path $out 'notes.txt')) '空の既存ディレクトリ: 無関係なファイルを保持'

    # 6. 同じ空の出力先で実行が重なる: 先行実行が空き判定を終え、最初に書き込む直前に、
    #    もう一方の実行を最初から最後まで完了させる（順序を固定）
    $out = Join-Path $root 'concurrent'
    $file = [string]$realManifest.components[0].requiredFiles[0]
    $lock = Join-Path $out '.velocix-publish.lock'
    $other = @{}
    Reset-Fake
    $fake.Before[$ids[0]] = {
        $other.LockHeld = Test-Path -LiteralPath $lock
        $other.Result = Invoke-Verify $out
        $other.Dir = $publishDirs[$ids[0]]
        $other.LockKept = Test-Path -LiteralPath $lock
        $fake.Omit[$ids[0]] = @($file)
    }
    $r = Invoke-Verify $out
    Assert-Equal 0 $other.Result.ExitCode '実行の重なり: 割り込んだ完全な実行は終了コード 0'
    Assert-Display $other.Result @() '実行の重なり: 割り込んだ実行'
    Assert-True ($other.Dir -like (Join-Path (Join-Path $out 'run-*') $ids[0])) '実行の重なり: 割り込んだ実行は専用ディレクトリへ出力'
    Assert-True (Test-Path -LiteralPath (Join-Path $other.Dir $file)) '実行の重なり: 割り込んだ実行は必須ファイルを生成済み'
    Assert-Equal 1 $r.ExitCode '実行の重なり: 欠落のある先行実行は終了コード 1'
    Assert-True ($r.Text.Contains("publish:$($ids[0]): 必須ファイルが publish 成果物に存在しません: $file")) '実行の重なり: 先行実行の欠落を報告'
    Assert-Display $r @($ids[0]) '実行の重なり: 先行実行'
    Assert-True ($other.LockHeld -and $other.LockKept) '実行の重なり: 先行実行の使用権は割り込みの前後で保持'
    Assert-True (-not (Test-Path -LiteralPath $lock)) '実行の重なり: 検査終了後に使用権を解放'

    # 強制終了で残った印: 削除せず、専用ディレクトリで検査を続ける
    $out = Join-Path $root 'leftover'
    New-Item -ItemType Directory -Path $out | Out-Null
    Set-Content -LiteralPath (Join-Path $out '.velocix-publish.lock') -Value 'left'
    Reset-Fake
    $r = Invoke-Verify $out
    Assert-Equal 0 $r.ExitCode '残った印: 終了コード 0'
    Assert-True ($publishDirs[$ids[0]] -like (Join-Path (Join-Path $out 'run-*') $ids[0])) '残った印: 専用ディレクトリへ出力'
    Assert-Equal 'left' (Get-Content -LiteralPath (Join-Path $out '.velocix-publish.lock')) '残った印: 変更も削除もしない'

    # 既存出力の列挙が失敗する: OS の権限に依存しないよう、対象ディレクトリの列挙だけを例外にする
    $out = Join-Path $root 'unreadable'
    $blocked = Join-Path $out $ids[0]
    $lock = Join-Path $out '.velocix-publish.lock'
    New-Item -ItemType Directory -Path $blocked -Force | Out-Null
    $listing = @{ Count = 0; LockHeld = $false }
    function Invoke-VerifyWithListingError {
        function Get-ChildItem {
            if ($args -contains $blocked) {
                $listing.Count++
                $listing.LockHeld = Test-Path -LiteralPath $lock
                throw 'synthetic listing error'
            }
            Microsoft.PowerShell.Management\Get-ChildItem @args
        }
        Invoke-Verify $out
    }
    Reset-Fake
    $caught = $null
    $lockAtCatch = $null
    try { $null = Invoke-VerifyWithListingError }
    catch { $lockAtCatch = Test-Path -LiteralPath $lock; $caught = $_.Exception.Message }
    Assert-Equal 'synthetic listing error' $caught '列挙エラー: 呼び出し元が例外を受け取る'
    Assert-True $listing.LockHeld '列挙エラー: 発生時点では使用権を保持'
    Assert-Equal $false $lockAtCatch '列挙エラー: 例外を受け取った時点で使用権を解放済み'
    Assert-Equal 0 $publishDirs.Count '列挙エラー: publish を開始しない'

    # 使用権を取得できない実行は、既存出力を列挙せずに専用ディレクトリへ切り替える
    Set-Content -LiteralPath $lock -Value 'held'
    $listing.Count = 0
    Reset-Fake
    $r = $null
    try { $r = Invoke-VerifyWithListingError } catch { $caught = $_.Exception.Message }
    Assert-Equal 0 $listing.Count '使用権なし: 既存出力を列挙しない'
    Assert-Equal 0 $r.ExitCode '使用権なし: 終了コード 0'
    Assert-True ($publishDirs[$ids[0]] -like (Join-Path (Join-Path $out 'run-*') $ids[0])) '使用権なし: 専用ディレクトリへ出力'

    # 7. 出力先の指定なし: 一意の一時ディレクトリを使い、実行後に削除する
    Reset-Fake
    $r = Invoke-Verify
    Assert-Equal 0 $r.ExitCode '既定の出力先: 終了コード 0'
    $first = Split-Path -Parent $publishDirs[$ids[0]]
    Assert-True (-not (Test-Path -LiteralPath $first)) '既定の出力先: 実行後に削除'
    Reset-Fake
    $null = Invoke-Verify
    Assert-True ($first -ne (Split-Path -Parent $publishDirs[$ids[0]])) '既定の出力先: 実行ごとに一意'

    # 8. 表示と error の一致（runtime 不一致・バージョン不一致・publish 失敗）
    Reset-Fake
    $fake.Runtime[$ids[0]] = 'Some.Other.Runtime'
    $r = Invoke-Verify (Join-Path $root 'runtime')
    Assert-Equal 1 $r.ExitCode 'runtime 不一致: 終了コード 1'
    Assert-Display $r @($ids[0]) 'runtime 不一致'

    Reset-Fake
    $fake.Dll[$ids[1]] = $badDll
    $r = Invoke-Verify (Join-Path $root 'version')
    Assert-Equal 1 $r.ExitCode 'バージョン不一致: 終了コード 1'
    Assert-Display $r @($ids[1]) 'バージョン不一致'

    Reset-Fake
    $fake.ExitCode[$ids[2]] = 7
    $r = Invoke-Verify (Join-Path $root 'failed')
    Assert-Equal 1 $r.ExitCode 'publish 失敗: 終了コード 1'
    Assert-Display $r @($ids[2]) 'publish 失敗'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host ("=== 結果: {0} PASS / {1} FAIL ===" -f $script:Pass, $script:Fail) -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
