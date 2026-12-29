<#
.SYNOPSIS
    VELOCIX — publish-components.ps1 の出力先保護の回帰テスト（VELO-152）

.DESCRIPTION
    publish-components.ps1 本体を、専用の一時ディレクトリと模擬の dotnet publish で実行する。
    所有を確認できない既存内容とリンク先が残ること、正常出力・再実行・失敗後の再実行で
    古い成果物が混ざらないことを確認する。実際のビルドと MSI 生成の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-PublishComponents.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM なし) / LF。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$script:Pass = 0
$script:Fail = 0

function Assert-True {
    param([bool]$Condition, [string]$Name)
    if ($Condition) { $script:Pass++; Write-Host "PASS: $Name" }
    else { $script:Fail++; Write-Host "FAIL: $Name" -ForegroundColor Red }
}

$target = Join-Path $PSScriptRoot '../publish-components.ps1'
$onWindows = $env:OS -eq 'Windows_NT'
$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-publish-$([guid]::NewGuid().ToString('N'))"
$repo = Join-Path $root 'repo'
$fake = @{ Calls = 0; Version = 'v1'; FailAt = 0; ThrowAt = 0; Extra = $null }

# 模擬 publish。関数は外部コマンドより優先され、呼び出し先のスクリプトからも見える。
function dotnet {
    $fake.Calls++
    $out = $args[[array]::IndexOf($args, '-o') + 1]
    $id = [System.IO.Path]::GetFileNameWithoutExtension($args[1])
    [System.IO.File]::WriteAllText((Join-Path $out "$id.dll"), "$id $($fake.Version)")
    [System.IO.File]::WriteAllText((Join-Path $out 'shared.dll'), "shared $($fake.Version)")
    [void][System.IO.Directory]::CreateDirectory((Join-Path $out 'runtimes/win'))
    [System.IO.File]::WriteAllText((Join-Path $out 'runtimes/win/native.dll'), 'native')
    if ($fake.Extra) { [System.IO.File]::WriteAllText((Join-Path $out $fake.Extra), 'extra') }
    if ($fake.Calls -eq $fake.ThrowAt) { throw 'simulated interruption' }
    $global:LASTEXITCODE = if ($fake.Calls -eq $fake.FailAt) { 1 } else { 0 }
}

function Invoke-Publish {
    param([string]$OutputDir, [string]$Version = 'v1', [int]$FailAt = 0, [int]$ThrowAt = 0, [string]$Extra)
    $fake.Calls = 0; $fake.Version = $Version; $fake.FailAt = $FailAt; $fake.ThrowAt = $ThrowAt; $fake.Extra = $Extra
    $arguments = @{ RepoRoot = $repo }
    if ($OutputDir) { $arguments.OutputDir = $OutputDir }
    $message = ''
    $global:LASTEXITCODE = 0
    try { & $target @arguments *> $null; $code = $LASTEXITCODE }
    catch { $code = 1; $message = $_.Exception.Message }
    [pscustomobject]@{ Code = $code; Message = $message; Calls = $fake.Calls }
}

function Get-Snapshot {
    # リンクは辿らず、パス・内容・ファイルの更新日時を比較する。
    # ディレクトリの更新日時は NTFS が遅延更新するため比較しない。
    param([string]$Path)
    @(Get-ChildItem -LiteralPath $Path -Recurse -Force | Sort-Object FullName | ForEach-Object {
        $hash = if ($_.PSIsContainer -or ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { '-' } else { (Get-FileHash -LiteralPath $_.FullName).Hash }
        $ticks = if ($_.PSIsContainer) { 0 } else { $_.LastWriteTimeUtc.Ticks }
        "$($_.FullName)|$ticks|$hash"
    }) -join "`n"
}

function Assert-Refused {
    # 停止し、publish を呼ばず、一時ディレクトリ全体に変更がないこと。
    param([string]$OutputDir, [string]$Name)
    $before = Get-Snapshot $root
    $result = Invoke-Publish $OutputDir -Version 'refused'
    Assert-True ($result.Code -eq 1 -and $result.Message -like '*既存の内容は消去していません*') "$Name — 理由を示して停止する"
    Assert-True ($result.Calls -eq 0) "$Name — publish を呼ばない"
    Assert-True ((Get-Snapshot $root) -ceq $before) "$Name — 既存の内容が変わらない"
}

function New-Directory { param([string]$Path) [void][System.IO.Directory]::CreateDirectory($Path); $Path }
function New-DirectoryLink {
    param([string]$Path, [string]$Destination)
    # ジャンクションは Windows で権限なしに作成できる
    [void](New-Item -ItemType $(if ($onWindows) { 'Junction' } else { 'SymbolicLink' }) -Path $Path -Value $Destination)
}

try {
    [void](New-Directory (Join-Path $repo 'installer/wix'))
    @{ components = @(
        @{ id = 'a'; project = 'src/a.csproj'; requiredFiles = @('a.dll', 'shared.dll') }
        @{ id = 'b'; project = 'src/b.csproj'; requiredFiles = @('b.dll', 'shared.dll') }
    ) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $repo 'installer/release-manifest.json')
    $user = New-Directory (Join-Path $root 'user')
    Set-Content -LiteralPath (Join-Path $user 'precious.txt') -Value 'user data'

    # --- 正常出力と再実行 ---
    $default = Join-Path $repo 'installer/wix/publish'
    $result = Invoke-Publish -Extra 'old-only.dll'
    Assert-True ($result.Code -eq 0 -and $result.Calls -eq 2) '既定の新規出力が成功する'
    Assert-True (Test-Path -LiteralPath (Join-Path $default 'b.dll')) '既定の出力先に生成する'
    Assert-True (@(Get-ChildItem -LiteralPath $default -Recurse -Force -Filter '*velocix-publish*').Count -eq 0) '生成記録をペイロードに含めない'
    $result = Invoke-Publish -Version 'v2'
    Assert-True ($result.Code -eq 0) '再実行が成功する'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $default 'old-only.dll'))) '再実行で古い成果物が残らない'
    Assert-True ((Get-Content -LiteralPath (Join-Path $default 'a.dll') -Raw) -ceq 'a v2') '再実行で新しい内容になる'

    Push-Location $repo
    try { $result = Invoke-Publish 'installer/wix/publish/' -Version 'v3' } finally { Pop-Location }
    Assert-True ($result.Code -eq 0 -and (Get-Content -LiteralPath (Join-Path $default 'a.dll') -Raw) -ceq 'a v3') 'CI と同じ相対パス（末尾の区切り付き）で再実行できる'

    $result = Invoke-Publish (New-Directory (Join-Path $root 'empty [1]'))
    Assert-True ($result.Code -eq 0) '空の既存ディレクトリ（角括弧を含む名前）に出力できる'
    $result = Invoke-Publish (Join-Path $root 'empty [1]')
    Assert-True ($result.Code -eq 0) '角括弧を含む出力先で再実行できる'

    # --- 失敗と中断 ---
    $partial = Join-Path $root 'partial'
    $result = Invoke-Publish $partial -FailAt 2 -Extra 'partial.dll'
    Assert-True ($result.Code -eq 1) 'publish の失敗は終了コード 1'
    $result = Invoke-Publish $partial -ThrowAt 1 -Extra 'partial2.dll'
    Assert-True ($result.Code -eq 1 -and $result.Message -ceq 'simulated interruption') '失敗後に再実行でき、中断の理由が残る'
    $result = Invoke-Publish $partial
    Assert-True ($result.Code -eq 0 -and @(Get-ChildItem -LiteralPath $partial -Filter 'partial*').Count -eq 0) '中断後の再実行に途中の生成物が混ざらない'

    # --- 所有を確認できない内容 ---
    Assert-Refused $user '利用者のファイルがあるディレクトリ'
    Assert-Refused (Join-Path $user 'precious.txt') '出力先がファイル'
    $hidden = New-Directory (Join-Path $root 'hidden')
    Set-Content -LiteralPath (Join-Path $hidden '.secret') -Value 'x'
    if ($onWindows) { (Get-Item -LiteralPath (Join-Path $hidden '.secret') -Force).Attributes = 'Hidden' }
    Assert-Refused $hidden '隠しファイルだけのディレクトリ'

    $owned = Join-Path $root 'owned'
    $note = Join-Path $owned 'runtimes/note.txt'
    [void](Invoke-Publish $owned)
    Set-Content -LiteralPath $note -Value 'note'
    Assert-Refused $owned '生成後に追加されたファイル'
    Remove-Item -LiteralPath $note
    Set-Content -LiteralPath (Join-Path $owned 'a.dll') -Value 'edited by user'
    Assert-Refused $owned '生成後に変更されたファイル'
    Remove-Item -LiteralPath (Join-Path $owned 'a.dll')
    [void](New-Directory (Join-Path $owned 'new-folder'))
    Assert-Refused $owned '生成後に追加された空のディレクトリ'
    Remove-Item -LiteralPath (Join-Path $owned 'new-folder')
    Assert-True ((Invoke-Publish $owned).Code -eq 0) '追加内容を取り除けば再実行できる'

    $foreign = Join-Path $root 'foreign'
    Set-Content -LiteralPath "$foreign.velocix-publish.json" -Value '{"mine":true}'
    Assert-Refused $foreign '生成記録と同名の利用者のファイル'

    # --- 危険な出力先とリンク ---
    Assert-Refused $repo 'リポジトリのルート'
    Assert-Refused $root 'リポジトリの親'
    # 実際のドライブのルートは、保護が壊れたときに実データを消し得るためここでは実行しない。
    Assert-Refused 'Env:' 'ファイルシステム以外のパス'

    $link = Join-Path $root 'link'
    New-DirectoryLink $link $user
    Assert-Refused $link '出力先がリンク'
    New-DirectoryLink (Join-Path $owned 'inner') $user
    Assert-Refused $owned '出力先の中のリンク'
    $gone = New-Directory (Join-Path $root 'gone')
    New-DirectoryLink (Join-Path $root 'dangling') $gone
    [System.IO.Directory]::Delete($gone)
    Assert-Refused (Join-Path $root 'dangling') 'リンク先が無いリンク'
    Assert-True ((Get-Content -LiteralPath (Join-Path $user 'precious.txt')) -ceq 'user data') 'リンク先のファイルが残る'
}
finally {
    # リンクを先に外し、リンク先を辿らずに一時ディレクトリを片付ける。
    foreach ($path in 'link', 'dangling', 'owned/inner') {
        $item = Get-Item -LiteralPath (Join-Path $root $path) -Force -ErrorAction SilentlyContinue
        if ($item) { $item.Delete() }
    }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host "合計: $($script:Pass) 合格 / $($script:Fail) 失敗"
if ($script:Fail -gt 0) { exit 1 }
exit 0
