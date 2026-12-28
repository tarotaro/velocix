<#
.SYNOPSIS
    VELOCIX — 同じ秒に始まった長時間観測の成果物が混在・上書きされないことの検証（VELO-156）

.DESCRIPTION
    observe-longrun.ps1 と lib/VelocixLongRunOutput.ps1 を、固定時刻・一時ディレクトリ・
    合成データで検証する。
      - 観測スクリプト全体: 複数の実行空間で時刻取得を待ち合わせ、同じ <stamp> で並行開始する。
        attach は存在しないパイプに、managed は IPC に応答しない合成サービスに対して実行する
        （どちらも必ず FAIL / exit 1 になる）。
      - New-LongRunOutputSet: 名前・既存ファイルの保護・取り消し・並行確保。
    実サービスの起動、ネットワークの変更、管理者権限は不要。
    成果物の区別を検証するもので、長時間安定性や実機の挙動を検証するものではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-LongRunOutputSet.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-LongRunOutputSet.ps1

.NOTES
    作成: Claude-mac (Multica) / 2026-12-27 (VELO-156)
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF。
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
    Assert-True ($Expected -ceq $Actual) "$Name (期待: '$Expected' / 実際: '$Actual')"
}

function New-TestDir {
    param([string]$Name)
    $path = Join-Path $root $Name
    New-Item -ItemType Directory -Path $path | Out-Null
    return $path
}

function Get-FileText {
    param([string]$Path)
    return [System.IO.File]::ReadAllText($Path)
}

function Invoke-Parallel {
    <# 各要素を別の実行空間で実行し、出力を開始順に返す。$Barrier は全員の待ち合わせ用。 #>
    param([scriptblock]$Script, [object[]]$Items)
    $barrier = New-Object System.Threading.Barrier($Items.Count)
    $pool = [runspacefactory]::CreateRunspacePool($Items.Count, $Items.Count)
    $jobs = @()
    try {
        $pool.Open()
        $jobs = @($Items | ForEach-Object {
                $ps = [powershell]::Create()
                $ps.RunspacePool = $pool
                [void]$ps.AddScript($Script.ToString()).AddArgument($_).AddArgument($barrier)
                @{ Ps = $ps; Async = $ps.BeginInvoke() }
            })
        foreach ($job in $jobs) {
            try { $job.Ps.EndInvoke($job.Async) }
            catch { [PSCustomObject]@{ Error = $_.Exception.GetBaseException().Message } }
        }
    }
    finally {
        foreach ($job in $jobs) { $job.Ps.Dispose() }
        $pool.Dispose()
        $barrier.Dispose()
    }
}

$stamp = '20261227-120000'
$observeScript = Join-Path $PSScriptRoot '../observe-longrun.ps1'
$outputLib = Join-Path $PSScriptRoot '../lib/VelocixLongRunOutput.ps1'
$observationPrefixes = @('longrun_samples_', 'longrun_events_', 'longrun_intervals_', 'longrun_summary_')
$allNames = @(
    "longrun_samples_$stamp.jsonl", "longrun_events_$stamp.csv", "longrun_intervals_$stamp.csv",
    "longrun_summary_$stamp.json", "service_log_$stamp.log", "service_log_err_$stamp.log")

# 観測スクリプトを固定時刻で実行する。ファイル名用の時刻取得で全員を待ち合わせる。
$observeAtFixedStamp = {
    param($Item, $Barrier)
    $ErrorActionPreference = 'Stop'
    function Get-Date {
        param([string]$Format)
        if (-not $Format) { return [DateTime]::Now }
        if (-not $Barrier.SignalAndWait(60000)) { throw '並行開始の待ち合わせが時間切れ' }
        return '20261227-120000'
    }
    $parameters = $Item.Parameters
    if ($Item.Location) { Set-Location -LiteralPath $Item.Location }
    & $Item.Script @parameters 3>$null 6>$null | Out-Null
    [PSCustomObject]@{ Error = $null; ExitCode = $LASTEXITCODE }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-longrun-output-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
$observed = @()
try {
    # 起動すると自分の PID を標準出力・標準エラーに書いて待つだけの合成サービス
    $fake = Join-Path (New-TestDir 'service') 'fake-service.exe'
    if ($env:OS -eq 'Windows_NT') {
        # .exe を作れるのは Windows PowerShell 5.1 の Add-Type だけなので、常に powershell.exe に任せる。
        $source = 'public static class P { public static void Main() { int id = System.Diagnostics.Process.GetCurrentProcess().Id; System.Console.WriteLine("out " + id); System.Console.Error.WriteLine("err " + id); System.Threading.Thread.Sleep(120000); } }'
        $sourcePath = Join-Path $root 'fake-service.cs'
        [System.IO.File]::WriteAllText($sourcePath, $source)
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -Path '$sourcePath' -OutputAssembly '$fake' -OutputType ConsoleApplication"
    }
    else {
        [System.IO.File]::WriteAllText($fake, "#!/bin/sh`necho `"out `$`$`"`necho `"err `$`$`" >&2`nexec sleep 120`n")
        & chmod +x $fake
    }
    Assert-True (Test-Path -LiteralPath $fake) '準備: 合成サービスを用意できる'

    # -----------------------------------------------------------------------
    # 観測スクリプト全体（attach）: 同名の既存ファイルがある所へ 3 回が並行開始
    # -----------------------------------------------------------------------
    $dir = New-TestDir 'attach'
    foreach ($name in $allNames) { [System.IO.File]::WriteAllText((Join-Path $dir $name), "existing $name") }
    # 回ごとに別のプロセスを追跡させ、原件の process.pid でどの回のサンプルかを見分ける。
    $observed = @(1..3 | ForEach-Object {
            Start-Process -FilePath $fake -PassThru -RedirectStandardOutput (Join-Path $root "observed$_.out") -RedirectStandardError (Join-Path $root "observed$_.err") })
    $runs = @(Invoke-Parallel -Script $observeAtFixedStamp -Items @($observed | ForEach-Object {
                @{ Script = $observeScript; Parameters = @{
                        Attach = $true; ServicePid = $_.Id; PipeName = "velocix-test-$PID-attach"; DurationSec = 10; SampleIntervalSec = 2
                        ConnectTimeoutMs = 500; OutputDir = $dir } }
            }))
    Assert-Equal '1,1,1' (@($runs | ForEach-Object { $_.ExitCode }) -join ',') "attach: 3 回とも FAIL 判定まで完走する $(@($runs | ForEach-Object { $_.Error }) -join ' ')"
    foreach ($name in $allNames) {
        Assert-Equal "existing $name" (Get-FileText (Join-Path $dir $name)) "attach: 既存の $name は変わらない"
    }
    foreach ($prefix in $observationPrefixes) {
        Assert-Equal 4 @(Get-ChildItem -Path (Join-Path $dir "$prefix*")).Count "attach: $prefix は既存 1 + 新規 3 件"
    }
    Assert-Equal 18 @(Get-ChildItem -LiteralPath $dir -Force).Count 'attach: 余分なファイルを作らない（既存 6 + 4 x 3）'

    $summaries = @(Get-ChildItem -Path (Join-Path $dir 'longrun_summary_*.json') | Where-Object { $_.Name -ne "longrun_summary_$stamp.json" } |
            ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json })
    Assert-Equal ((@($observed | ForEach-Object { $_.Id }) | Sort-Object) -join ',') `
        ((@($summaries | ForEach-Object { $_.Parameters.ServicePid }) | Sort-Object) -join ',') 'attach: 3 回の要約がそれぞれ残る'
    foreach ($summary in $summaries) {
        $observedPid = $summary.Parameters.ServicePid
        $samples = @(Get-Content -LiteralPath $summary.Artifacts.Samples -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json })
        Assert-True ($samples.Count -gt 0) "attach ${observedPid}: 原件にサンプルがある"
        Assert-Equal $samples.Count ([int]$summary.Summary.SampleCount) "attach ${observedPid}: 要約の件数は自分の原件と一致する"
        Assert-Equal ((1..$samples.Count) -join ',') (@($samples | ForEach-Object { $_.seq }) -join ',') "attach ${observedPid}: 原件は 1 回分の連番"
        Assert-Equal $samples.Count @($samples | Where-Object { $_.process.pid -eq $observedPid }).Count "attach ${observedPid}: 原件はすべて自分が追跡したプロセスの記録"
        $ids = @($summary.Artifacts.Samples, $summary.Artifacts.Events, $summary.Artifacts.Intervals, $summary.Artifacts.Summary |
                ForEach-Object { [System.IO.Path]::GetFileNameWithoutExtension($_) -replace '^longrun_[a-z]+_', '' } | Sort-Object -Unique)
        Assert-Equal 1 $ids.Count "attach ${observedPid}: 一式の <stamp> は共通"
        Assert-True ($null -eq $summary.Artifacts.ServiceLog) "attach ${observedPid}: サービスログは持たない"
    }

    # -----------------------------------------------------------------------
    # 観測スクリプト全体（managed）: 合成サービスのログも回ごとに分かれる
    # -----------------------------------------------------------------------
    $dir = New-TestDir 'managed'
    $runs = @(Invoke-Parallel -Script $observeAtFixedStamp -Items @(1..2 | ForEach-Object {
                @{ Script = $observeScript; Parameters = @{
                        ServicePath = $fake; PipeName = "velocix-test-$PID-managed$_"; DurationSec = 10
                        StartupTimeoutSec = 5; OutputDir = $dir } }
            }))
    Assert-Equal '1,1' (@($runs | ForEach-Object { $_.ExitCode }) -join ',') "managed: 2 回とも FAIL 判定まで完走する $(@($runs | ForEach-Object { $_.Error }) -join ' ')"
    Assert-Equal 12 @(Get-ChildItem -LiteralPath $dir -Force).Count 'managed: 6 ファイル x 2 回'
    $summaries = @(Get-ChildItem -Path (Join-Path $dir 'longrun_summary_*.json') |
            ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json })
    Assert-Equal 2 @($summaries | ForEach-Object { $_.Parameters.ServicePid } | Sort-Object -Unique).Count 'managed: 2 回の要約がそれぞれ残る'
    foreach ($summary in $summaries) {
        $servicePid = $summary.Parameters.ServicePid
        Assert-Equal "out $servicePid" (Get-FileText $summary.Artifacts.ServiceLog).Trim() "managed ${servicePid}: 標準出力は自分のサービスのもの"
        Assert-Equal "err $servicePid" (Get-FileText $summary.Artifacts.ServiceLogErr).Trim() "managed ${servicePid}: 標準エラーは自分のサービスのもの"
    }

    # -----------------------------------------------------------------------
    # 角括弧を含む場所: パターンとして解釈すると一致する隣の run1 を読み書きしない
    # （現在位置を run[1] にし、-OutputDir は相対指定。attach と managed を同時に実行する）
    # -----------------------------------------------------------------------
    $workDir = Join-Path $root 'run[1]'
    $dir = Join-Path $workDir 'out'
    $neighbor = Join-Path (New-TestDir 'run1') 'out'
    foreach ($path in $workDir, $neighbor) { [void][System.IO.Directory]::CreateDirectory($path) }
    # 同時に実行した 2 回は <stamp> と <stamp>_2 を使うので、隣には両方の名前を置く。
    $neighborNames = @($allNames | ForEach-Object { $_; $_.Replace($stamp, "${stamp}_2") })
    foreach ($name in $neighborNames) { [System.IO.File]::WriteAllText((Join-Path $neighbor $name), "neighbor $name") }
    $runs = @(Invoke-Parallel -Script $observeAtFixedStamp -Items @(
            @{ Script = $observeScript; Location = $workDir; Parameters = @{
                    Attach = $true; ServicePid = $observed[0].Id; PipeName = "velocix-test-$PID-bracket1"; DurationSec = 10
                    SampleIntervalSec = 2; ConnectTimeoutMs = 500; OutputDir = './out' } },
            @{ Script = $observeScript; Location = $workDir; Parameters = @{
                    ServicePath = $fake; PipeName = "velocix-test-$PID-bracket2"; DurationSec = 10
                    StartupTimeoutSec = 5; OutputDir = './out' } }))
    Assert-Equal '1,1' (@($runs | ForEach-Object { $_.ExitCode }) -join ',') "角括弧: 2 回とも FAIL 判定まで完走する $(@($runs | ForEach-Object { $_.Error }) -join ' ')"
    foreach ($name in $neighborNames) {
        Assert-Equal "neighbor $name" (Get-FileText (Join-Path $neighbor $name)) "角括弧: 隣の $name は変わらない"
    }
    Assert-Equal 12 @(Get-ChildItem -LiteralPath $neighbor -Force).Count '角括弧: 隣にファイルを増やさない'
    Assert-Equal 10 @(Get-ChildItem -LiteralPath $dir -Force).Count '角括弧: 指定先に attach 4 + managed 6 ファイル'
    $summaries = @(Get-ChildItem -LiteralPath $dir | Where-Object { $_.Name -like 'longrun_summary_*' -and $_.Length -gt 0 } |
            ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json })
    Assert-Equal 'attach,managed' ((@($summaries | ForEach-Object { $_.Mode }) | Sort-Object) -join ',') '角括弧: 指定先に 2 回の要約がある'
    foreach ($summary in $summaries) {
        $mode = $summary.Mode
        $sampleCount = @(Get-Content -LiteralPath $summary.Artifacts.Samples -Encoding UTF8).Count
        Assert-Equal $sampleCount ([int]$summary.Summary.SampleCount) "角括弧 ${mode}: 要約は指定先の原件を読んだ結果"
        Assert-True ((Get-FileText $summary.Artifacts.Events) -match '^"?Index"?,') "角括弧 ${mode}: 指定先にイベント CSV がある"
        Assert-True ((Get-FileText $summary.Artifacts.Intervals) -match '^"?FromUtc"?,') "角括弧 ${mode}: 指定先にインターバル CSV がある"
        if ($mode -eq 'attach') {
            Assert-True ($sampleCount -gt 0) '角括弧 attach: 原件にサンプルがある'
            Assert-True ((Get-FileText $summary.Artifacts.Events) -like '*ipc-gap*') '角括弧 attach: 自分のイベントを記録する'
        }
        else {
            Assert-Equal "out $($summary.Parameters.ServicePid)" (Get-FileText $summary.Artifacts.ServiceLog).Trim() '角括弧 managed: 指定先に自分のログがある'
            Assert-Equal 1 ([int]$summary.LogEvidence.TotalLines) '角括弧 managed: 要約は指定先の標準出力を読んだ結果'
            Assert-Equal 1 ([int]$summary.ServiceStderr.LineCount) '角括弧 managed: 要約は指定先の標準エラーを読んだ結果'
        }
    }

    # サービスを解決できない（ビルド失敗と同じ経路）ときは、何も残さない
    $dir = New-TestDir 'unresolved'
    $runs = @(Invoke-Parallel -Script $observeAtFixedStamp -Items @(
            @{ Script = $observeScript; Parameters = @{ ServicePath = (Join-Path $root 'missing.exe'); OutputDir = $dir } }))
    Assert-True ([bool]$runs[0].Error) 'managed: サービスがなければ例外'
    Assert-Equal 0 @(Get-ChildItem -LiteralPath $dir -Force).Count 'managed: 起動前の失敗では空ファイルを残さない'

    # -----------------------------------------------------------------------
    # New-LongRunOutputSet
    # -----------------------------------------------------------------------
    if (Test-Path -LiteralPath $outputLib) {
        . $outputLib

        foreach ($managed in $false, $true) {
            $mode = if ($managed) { 'managed' } else { 'attach' }
            $expected = if ($managed) { $allNames } else { @($allNames | Select-Object -First 4) }
            $dir = New-TestDir "names-$mode"
            [void](New-LongRunOutputSet -OutputDir $dir -Stamp $stamp -IncludeServiceLog:$managed)
            Assert-Equal ((@($expected) | Sort-Object) -join ',') ((@(Get-ChildItem -LiteralPath $dir | ForEach-Object { $_.Name }) | Sort-Object) -join ',') "確保 ${mode}: 衝突がなければ従来の名前"

            # 6 種類のどれか 1 つだけが残っていても、一式すべてを別名にする
            foreach ($name in $allNames) {
                $dir = New-TestDir "one-$mode-$name"
                $existing = Join-Path $dir $name
                [System.IO.File]::WriteAllText($existing, 'keep')
                $set = New-LongRunOutputSet -OutputDir $dir -Stamp $stamp -IncludeServiceLog:$managed
                $paths = @($set.PSObject.Properties | ForEach-Object { $_.Value } | Where-Object { $_ })
                Assert-Equal $expected.Count @($paths | Where-Object { [System.IO.Path]::GetFileNameWithoutExtension($_).EndsWith("_${stamp}_2") }).Count "確保 ${mode}: $name があれば一式を _2 にする"
                Assert-Equal 'keep' (Get-FileText $existing) "確保 ${mode}: 既存の $name は変わらない"
                Assert-Equal ($expected.Count + 1) @(Get-ChildItem -LiteralPath $dir).Count "確保 ${mode}: $name の衝突で余分なファイルを残さない"
            }
        }

        # 存在確認の後に別のプログラムが作った場合: 自分の空ファイルだけを取り除き、次の名前へ進む
        $dir = New-TestDir 'late'
        $existing = Join-Path $dir "longrun_summary_$stamp.json"
        [System.IO.File]::WriteAllText($existing, 'keep')
        $set = & {
            function Test-Path { return $false }
            New-LongRunOutputSet -OutputDir $dir -Stamp $stamp
        }
        Assert-Equal "longrun_samples_${stamp}_2.jsonl" ([System.IO.Path]::GetFileName($set.Samples)) '確保: 作成時の衝突でも次の名前へ進む'
        Assert-Equal 'keep' (Get-FileText $existing) '確保: 作成時の衝突でも既存ファイルは変わらない'
        Assert-Equal 5 @(Get-ChildItem -LiteralPath $dir).Count '確保: 途中まで作った空ファイルを残さない'

        # 衝突以外の失敗は、別名を探し続けずに例外にする
        $threw = $false
        try { [void](New-LongRunOutputSet -OutputDir (Join-Path $root 'missing') -Stamp $stamp) } catch { $threw = $true }
        Assert-True $threw '確保: 出力先がなければ例外'

        # 相対パスはプロセスではなく PowerShell の現在位置から解決する
        $dir = New-TestDir 'relative'
        Push-Location $root
        try { $set = New-LongRunOutputSet -OutputDir '.\relative' -Stamp $stamp }
        finally { Pop-Location }
        Assert-True ([System.IO.Path]::IsPathRooted($set.Samples)) '確保: 絶対パスを返す'
        Assert-Equal 4 @(Get-ChildItem -LiteralPath $dir).Count '確保: 相対パスは PowerShell の現在位置が基準'

        # 12 の実行空間から一斉に確保する（attach と managed を混ぜる）
        $dir = New-TestDir 'parallel'
        $sets = @(Invoke-Parallel -Items @(1..12 | ForEach-Object { @{ Lib = $outputLib; Dir = $dir; Stamp = $stamp; Managed = ($_ % 2 -eq 0) } }) -Script {
                param($Item, $Barrier)
                $ErrorActionPreference = 'Stop'
                . $Item.Lib
                if (-not $Barrier.SignalAndWait(60000)) { throw '待ち合わせが時間切れ' }
                New-LongRunOutputSet -OutputDir $Item.Dir -Stamp $Item.Stamp -IncludeServiceLog:$Item.Managed
            })
        $paths = @($sets | ForEach-Object { $_.PSObject.Properties | ForEach-Object { $_.Value } } | Where-Object { $_ })
        Assert-Equal 60 @($paths | Sort-Object -Unique).Count '並行確保: 全員のパスが重複しない（4 x 6 + 6 x 6）'
        Assert-Equal 60 @(Get-ChildItem -LiteralPath $dir -Force).Count '並行確保: 確保したファイルだけがある'
    }
    else { Assert-True $false '確保: lib/VelocixLongRunOutput.ps1 がない' }
}
finally {
    foreach ($process in $observed) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        [void]$process.WaitForExit(10000)
    }
    Remove-Item -LiteralPath $root -Recurse -Force
}

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
