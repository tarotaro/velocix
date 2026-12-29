<#
.SYNOPSIS
    VELOCIX — verify-browser-proxy.ps1 の失敗判定と速度統計の回帰テスト（VELO-147）

.DESCRIPTION
    verify-browser-proxy.ps1 本体を最後まで実行し、出力 JSON を検証する。失敗した接続を
    含む反復が理由付きで記録され、速度統計から除外されることを direct / proxy-1nic /
    proxy の全モードで確認する。

    curl.exe は、指定した出力と終了コードを返す子プロセス（cmd.exe または /bin/sh）に
    置き換える。終了コードの取得は実プロセスで確認するが、ネットワーク通信はしない。
    NIC と Windows 設定の取得も合成値に置き換えるため、実機の性能値の検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBrowserProxy.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — Windows PowerShell 5.1 でも実行するため。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    # $null は $null とだけ一致する（0 や '' と同一視しない）
    $eq = if ($null -eq $Expected -or $null -eq $Actual) { $null -eq $Expected -and $null -eq $Actual } else { $Expected -eq $Actual }
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# 成果物検査のライブラリは BOM なし UTF-8 で 5.1 では読み込めないため、その互換確認は pwsh だけで行う
$canCheckArtifact = $PSVersionTable.PSVersion.Major -ge 6
if ($canCheckArtifact) { . (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1') }

$fakeRoot = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-browser-proxy-$([guid]::NewGuid().ToString('N'))"
$fakeOnWindows = $env:OS -eq 'Windows_NT'
$fakeChild = Join-Path $fakeRoot $(if ($fakeOnWindows) { 'fake-curl.cmd' } else { 'fake-curl.sh' })
$fakeQueue = New-Object System.Collections.Queue
$fakeModes = New-Object System.Collections.ArrayList

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param([switch]$Physical)
    [PSCustomObject]@{ Name = 'nic-a'; InterfaceDescription = 'Synthetic A'; Status = 'Up' }
}
function Get-CimInstance {
    [CmdletBinding()] param($ClassName)
    [PSCustomObject]@{ Name = 'Synthetic A'; BytesReceivedPersec = 100; BytesSentPersec = 10 }
}
function Get-ItemProperty {
    [CmdletBinding()] param($Path)
    [PSCustomObject]@{ ProxyEnable = 0; ProxyServer = $null; AutoConfigURL = $null }
}
function Get-NetRoute { [CmdletBinding()] param($DestinationPrefix) }
function Get-DnsClientServerAddress { [CmdletBinding()] param() }
function Start-Process {
    param($FilePath, $ArgumentList, $RedirectStandardOutput, [switch]$PassThru, $WindowStyle)
    if ($FilePath -ne 'curl.exe') { throw "unexpected Start-Process $FilePath" }
    $proxyAt = [array]::IndexOf($ArgumentList, '-x')
    [void]$fakeModes.Add($(if ($proxyAt -lt 0) { 'direct' } else { $ArgumentList[$proxyAt + 1] }))
    $fake = $fakeQueue.Dequeue()
    # -w の書式を実際に展開し、本体が要求した項目だけを返す
    $text = if ($fake.ContainsKey('Raw')) { $fake.Raw } else {
        $ArgumentList[[array]::IndexOf($ArgumentList, '-w') + 1].Replace('%{http_code}', $fake.Http).Replace('%{size_download}', [string]$fake.Size)
    }
    [void]$fakeRedirects.Add($RedirectStandardOutput)
    # ThrowLaunch: 決定論的なメッセージでの起動失敗の模擬（VELO-151 の二重障害試験で使用）。
    if ($fake.ContainsKey('ThrowLaunch')) { throw $fake.ThrowLaunch }
    if ($fake.Deferred) {
        # The exit code and output become visible together when this child completes.
        [System.IO.File]::WriteAllText($RedirectStandardOutput, '')
        $child = [pscustomobject]@{ Path = $RedirectStandardOutput; Text = $text; ExitCode = $null }
        $child | Add-Member ScriptMethod WaitForExit {
            [System.IO.File]::WriteAllText($this.Path, $this.Text)
            $this.ExitCode = 0
        }
        return $child
    }
    $textFile = Join-Path $fakeRoot "output-$($fakeModes.Count).txt"
    [System.IO.File]::WriteAllText($textFile, $text)
    # DelaySec（秒）を指定すると子プロセスが出力の前に待機する（VELO-151: 起動中に生存している
    # 子プロセスを再現するため。Windows の ping は 1 回で即時なため +1 して渡す）。
    $delaySec = if ($fake.ContainsKey('DelaySec')) { [int]$fake.DelaySec } else { 0 }
    # Windows で待機が必要なときは単一プロセスにする（cmd + ping では孫プロセスの ping が標準出力の
    # ハンドルを握り続け、親だけを停止してもスクラッチの削除がブロックされる）。
    if ($fakeOnWindows -and $delaySec -gt 0) {
        $childHost = 'powershell.exe'
        $childArgs = "-NoProfile -NonInteractive -Command `"Start-Sleep -Seconds $delaySec; [Console]::Out.Write([System.IO.File]::ReadAllText('$textFile')); exit $($fake.Exit)`""
    }
    elseif ($fakeOnWindows) { $childHost = 'cmd.exe'; $childArgs = "/d /s /c `"`"$fakeChild`" $($fake.Exit) `"$textFile`" $($delaySec + 1)`"" }
    else { $childHost = '/bin/sh'; $childArgs = "`"$fakeChild`" $($fake.Exit) `"$textFile`" $delaySec" }
    $proc = Microsoft.PowerShell.Management\Start-Process -FilePath $childHost -ArgumentList $childArgs -RedirectStandardOutput $RedirectStandardOutput -PassThru -NoNewWindow
    [void]$fakeProcs.Add($proc)
    $proc
}

# 模擬 Start-Process が実際に起動した子プロセスと、本体が指定したリダイレクト先。
# VELO-151 の試験が「起動中の子プロセスの回収」と「リダイレクト先の probe 内検査」に使う。
$fakeProcs = New-Object System.Collections.ArrayList
$fakeRedirects = New-Object System.Collections.ArrayList

# スクラッチ削除失敗の模擬（VELO-151 の二重障害試験）: $failScratchDelete が true のあいだ
# だけ本体のスクラッチディレクトリに対する Remove-Item を失敗させ、それ以外は本物の Remove-Item に
# 委ねる。モックは常に有効だが素の変数のトグルで制御するため、他の試験への影響はない。
# 変数は素名（他の模擬と同じスコープ辿り）でなければならない——本体実行中に $script: と書くと
# 本体スクリプトのスクリプトスコープに解決されてしまい、トグルが参照できないため。
$failScratchDelete = $false
function Remove-Item {
    param([string]$LiteralPath, [switch]$Recurse, [switch]$Force, $ErrorAction = 'Continue')
    if ($failScratchDelete -and $LiteralPath -like '*velocix-browser-proxy-scratch-*') {
        throw 'simulated scratch deletion failure (test)'
    }
    Microsoft.PowerShell.Management\Remove-Item -LiteralPath $LiteralPath -Recurse:$Recurse -Force:$Force -ErrorAction $ErrorAction
}

$ok = @{ Http = '200'; Size = 1000000; Exit = 0 }
$partial = @{ Http = '200'; Size = 400000; Exit = 18 }

function Invoke-Script {
    <# Runs: 反復ごとの接続結果（全モードに同じ結果を返す）。 #>
    param([string]$Name, [object[]]$Runs)
    $fakeQueue.Clear()
    $fakeModes.Clear()
    foreach ($run in $Runs) { foreach ($mode in 1..3) { foreach ($c in $run.Connections) { $fakeQueue.Enqueue($c) } } }
    $out = Join-Path $fakeRoot $Name
    & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
        -Connections $Runs[0].Connections.Count -Repeat $Runs.Count -OutDir $out 6>$null 3>$null | Out-Null
    $text = Get-Content -LiteralPath (Join-Path $out 'verify-browser-proxy.json') -Raw -Encoding UTF8
    if ($canCheckArtifact) {
        $check = Test-BrowserProxyArtifact -Text $text -FileName 'verify-browser-proxy.json'
        Assert-Equal 0 @($check.Findings).Count "${Name}: 既存の成果物検査で指摘なし"
    }
    Assert-Equal 0 $fakeQueue.Count "${Name}: 全接続を起動した"
    $text | ConvertFrom-Json
}

$modeNames = @('direct', 'proxy-1nic', 'proxy')

Write-Host '=== verify-browser-proxy.ps1 失敗判定と速度統計（模擬 curl）===' -ForegroundColor Cyan

try {
    New-Item -ItemType Directory -Force $fakeRoot | Out-Null
    $childText = if ($fakeOnWindows) { "@ping -n %3 127.0.0.1 >nul`r`n@type %2`r`n@exit %1`r`n" } else { "sleep `"`${3:-0}`"`ncat `"`$2`"`nexit `"`$1`"`n" }
    [System.IO.File]::WriteAllText($fakeChild, $childText)

    # --- 正常な複数接続: 既存フィールドの名前・順序・値を維持 ---------------
    $report = Invoke-Script 'success' @(@{ Connections = @($ok, $ok) }, @{ Connections = @($ok, $ok) })
    Assert-Equal 'Url,Connections,Repeat,Results,Summary,SettingsUnchanged,SettingsBefore,SettingsAfter' (@($report.PSObject.Properties.Name) -join ',') '正常: 最上位フィールドは変更なし'
    Assert-Equal 'direct,direct,socks5h://127.0.0.1:18081,socks5h://127.0.0.1:18081,socks5h://127.0.0.1:18080,socks5h://127.0.0.1:18080' (@($fakeModes)[0..5] -join ',') '正常: モードごとの接続先'
    Assert-Equal 6 @($report.Results).Count '正常: 結果行数（3 モード x 2 反復）'
    foreach ($row in $report.Results) {
        $label = "正常 $($row.Mode)#$($row.Repeat)"
        foreach ($field in 'Mode', 'Connections', 'Seconds', 'AppBytes', 'Mbps', 'PerNic', 'Repeat') {
            Assert-Equal $true (@($row.PSObject.Properties.Name) -contains $field) "${label}: 既存フィールド $field"
        }
        Assert-Equal 2000000 $row.AppBytes "${label}: AppBytes は全接続の合計"
        Assert-Equal $true ($row.Mbps -gt 0) "${label}: Mbps を記録"
        Assert-Equal $true $row.Valid "${label}: Valid"
        Assert-Equal 0 @($row.Failures).Count "${label}: Failures は空"
    }
    foreach ($s in $report.Summary) {
        $speeds = @($report.Results | Where-Object { $_.Mode -eq $s.Mode } | ForEach-Object { $_.Mbps })
        Assert-Equal 'Mode,Runs,AvgMbps,MedianMbps,StdDevMbps' (@($s.PSObject.Properties.Name)[0..4] -join ',') "正常 $($s.Mode): 要約の既存フィールド"
        Assert-Equal 2 $s.Runs "正常 $($s.Mode): Runs"
        Assert-Equal 0 $s.FailedRuns "正常 $($s.Mode): FailedRuns"
        Assert-Equal $true ([math]::Abs($s.AvgMbps - ($speeds[0] + $speeds[1]) / 2) -le 0.1) "正常 $($s.Mode): 平均"
    }

    # Model the early bulk-wait return observed on Windows, without relying on timing.
    $delayed = @{ Http = '200'; Size = 1000000; Exit = 0; Deferred = $true }
    $report = & {
        function Wait-Process { process { } }
        Invoke-Script 'deferred' @(@{ Connections = @($delayed, $delayed) })
    }
    foreach ($row in $report.Results) {
        Assert-Equal $true $row.Valid "deferred $($row.Mode): both children completed"
        Assert-Equal 2000000 $row.AppBytes "deferred $($row.Mode): both outputs collected"
    }

    # --- 1 接続だけ失敗しても、その反復は無効。有効な反復だけを集計する -----
    # Reason は失敗理由に含まれるべき文字列、Bytes は受信済みサイズ（読めなければ null）
    $failures = @(
        @{ Name = 'partial'; Curl = $partial; Reason = 'curl exit code 18'; ExitCode = 18; Http = '200'; Bytes = 400000 }
        @{ Name = 'http-429'; Curl = @{ Http = '429'; Size = 512; Exit = 0 }; Reason = 'HTTP status 429'; ExitCode = 0; Http = '429'; Bytes = 512 }
        @{ Name = 'redirect'; Curl = @{ Http = '302'; Size = 154; Exit = 0 }; Reason = 'HTTP status 302'; ExitCode = 0; Http = '302'; Bytes = 154 }
        @{ Name = 'refused'; Curl = @{ Http = '000'; Size = 0; Exit = 7 }; Reason = 'curl exit code 7'; ExitCode = 7; Http = '000'; Bytes = 0 }
        @{ Name = 'empty'; Curl = @{ Raw = ''; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'garbage'; Curl = @{ Raw = '200,abc'; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'zero-bytes'; Curl = @{ Http = '200'; Size = 0; Exit = 0 }; Reason = 'no bytes downloaded'; ExitCode = 0; Http = '200'; Bytes = 0 }
    )
    foreach ($case in $failures) {
        $report = Invoke-Script $case.Name @(@{ Connections = @($ok, $case.Curl) }, @{ Connections = @($ok, $ok) })
        foreach ($mode in $modeNames) {
            $label = "$($case.Name) $mode"
            $rows = @($report.Results | Where-Object { $_.Mode -eq $mode })
            Assert-Equal $false $rows[0].Valid "${label}: 失敗反復は Valid=false"
            Assert-Equal $null $rows[0].Mbps "${label}: 失敗反復の Mbps は null"
            Assert-Equal (1000000 + [int64]$case.Bytes) $rows[0].AppBytes "${label}: 受信済みバイトは残す"
            Assert-Equal 1 @($rows[0].Failures).Count "${label}: 失敗は 1 接続"
            $f = @($rows[0].Failures)[0]
            Assert-Equal 2 $f.Connection "${label}: 失敗した接続の番号"
            Assert-Equal $case.ExitCode $f.ExitCode "${label}: 終了コード"
            Assert-Equal $case.Http $f.HttpStatus "${label}: HTTP ステータス"
            Assert-Equal $case.Bytes $f.Bytes "${label}: 接続の受信バイト"
            Assert-Equal $true ("$($f.Reason)".Contains($case.Reason)) "${label}: 理由に '$($case.Reason)' を含む（実際: $($f.Reason)）"
            Assert-Equal $true $rows[1].Valid "${label}: 次の反復は有効"

            $s = @($report.Summary | Where-Object { $_.Mode -eq $mode })[0]
            Assert-Equal 1 $s.Runs "${label}: Runs は有効反復だけ"
            Assert-Equal 1 $s.FailedRuns "${label}: FailedRuns"
            Assert-Equal $rows[1].Mbps $s.AvgMbps "${label}: 平均は有効反復の値"
            Assert-Equal $rows[1].Mbps $s.MedianMbps "${label}: 中央値は有効反復の値"
            Assert-Equal 0 $s.StdDevMbps "${label}: 標準偏差は有効反復の値"
        }
    }

    # --- 一時ファイルの安全（VELO-151）: 実行ごとの一時ディレクトリと後始末 -------
    # curl の出力先は OutDir の外の実行固有ディレクトリであること。OutDir に既存の
    # curl-*.txt（利用者のファイルとみなす）があってもバイト単位で保全され、この実行が
    # 作ったものだけが片付けられること——正常終了・起動途中失敗（生存中の子プロセスの
    # 回収）・反復境界失敗・二重障害（WarningPreference=Stop での起動失敗と削除失敗）の
    # 4 通りで確認する。
    # 後始末の走査は、この試験のあいだだけ TMPDIR/TMP/TEMP を実行ごとの専用の probe
    # ディレクトリへ向けて行う（.NET の GetTempPath は呼び出しごとに環境変数を読む）。
    # 同じマシンで他のテスト実行が併行しても、この試験が見る一時ディレクトリは
    # この実行専用になる。環境変数は finally で元へ戻す（未設定だったものは削除）。
    $scratchProbe = Join-Path $fakeRoot 'scratch-probe'
    New-Item -ItemType Directory -Force $scratchProbe | Out-Null
    $savedTempVars = @{}
    foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { $savedTempVars[$v] = [Environment]::GetEnvironmentVariable($v) }
    foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { [Environment]::SetEnvironmentVariable($v, $scratchProbe) }
    # 切り替えが実効があることをその場で確認する（無効なら後続の保全検査が空洞化する）
    Assert-Equal $true ([System.IO.Path]::GetTempPath().TrimEnd([System.IO.Path]::DirectorySeparatorChar) -eq $scratchProbe) `
        '一時ファイル: GetTempPath が probe を返す（環境変数切り替えの実効性）'
    try {
        $userFiles = [ordered]@{
            'curl-direct-1.txt' = "user data 1: the predictable name the old script wrote and deleted`n"
            'curl-direct-9.txt' = "user data 2: unrelated curl-*.txt`n"
            'curl-proxy-2.txt'  = "user data 3: unrelated curl-*.txt`n"
            'notes.txt'         = "user data 4: not a curl file`n"
        }

        function Get-RunScratchDirs {
            @(Get-ChildItem -LiteralPath $scratchProbe -Directory -Filter 'velocix-browser-proxy-scratch-*' -ErrorAction SilentlyContinue |
                ForEach-Object { $_.FullName } | Sort-Object)
        }
        function Set-UserFiles([string]$Dir) {
            New-Item -ItemType Directory -Force $Dir | Out-Null
            foreach ($name in $userFiles.Keys) { [System.IO.File]::WriteAllText((Join-Path $Dir $name), $userFiles[$name]) }
        }
        function Assert-UserFiles([string]$Dir, [string]$Name) {
            foreach ($name in $userFiles.Keys) {
                $path = Join-Path $Dir $name
                $actual = if (Test-Path -LiteralPath $path) { [System.IO.File]::ReadAllBytes($path) } else { @() }
                $expected = [System.Text.Encoding]::UTF8.GetBytes($userFiles[$name])
                $same = $actual.Count -eq $expected.Count
                for ($i = 0; $same -and $i -lt $actual.Count; $i++) { if ($actual[$i] -ne $expected[$i]) { $same = $false } }
                Assert-Equal $true $same "${Name}: $name はバイト単位で保全される"
            }
        }
        function Assert-OutDirListing([string]$Dir, [string[]]$Extra, [string]$Name) {
            $expected = ((@($userFiles.Keys) + $Extra) | Sort-Object) -join ','
            $actual = @(Get-ChildItem -LiteralPath $Dir -File | ForEach-Object { $_.Name } | Sort-Object) -join ','
            Assert-Equal $expected $actual "${Name}: OutDir の内容（この実行の追加: $($Extra -join ',')）"
        }
        function Assert-RedirectsUnderProbe([string]$Name) {
            # 本体が指定したリダイレクト先はすべて専用 probe の配下でなければならない。
            # この検査により、名前フィルターが何も拾わなくても（「削除済み」検査が空洞に
            # なっても）合格にならない。
            $prefix = $scratchProbe + [System.IO.Path]::DirectorySeparatorChar
            $outside = @(@($fakeRedirects) | Where-Object { -not $_.StartsWith($prefix) })
            Assert-Equal 0 $outside.Count "${Name}: リダイレクト先はすべて専用 probe 配下（外: $($outside -join ', ')）"
        }

        # 正常終了: 1 反復（3 モード x 2 接続）を完了し、JSON が書かれる。
        $safeOut = Join-Path $fakeRoot 'scratch-normal'
        Set-UserFiles $safeOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        1..6 | ForEach-Object { $fakeQueue.Enqueue($ok) }
        $scratchBefore = Get-RunScratchDirs
        & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
            -Connections 2 -Repeat 1 -OutDir $safeOut 6>$null 3>$null | Out-Null
        Assert-Equal 0 $fakeQueue.Count '一時ファイル 正常: 全接続を起動した'
        Assert-Equal 6 @($fakeProcs).Count '一時ファイル 正常: 子プロセスは 6 個起動した'
        $safeReport = Get-Content -LiteralPath (Join-Path $safeOut 'verify-browser-proxy.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 3 @($safeReport.Results).Count '一時ファイル 正常: 結果は 3 行（模擬 curl の出力を読めた）'
        Assert-Equal 3 @(@($safeReport.Results) | Where-Object Valid).Count '一時ファイル 正常: 全行が有効'
        Assert-RedirectsUnderProbe '一時ファイル 正常'
        Assert-UserFiles $safeOut '一時ファイル 正常'
        Assert-OutDirListing $safeOut @('verify-browser-proxy.json') '一時ファイル 正常'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 正常: 今回の一時ディレクトリは削除済み'

        # 反復境界での失敗: 1 反復目だけ成功し、2 反復目の起動で失敗する（キューを空にする）。
        # 1 反復目の子プロセスは Wait-Process で終了済みのため、後始末の検証が決定論的になる。
        $failOut = Join-Path $fakeRoot 'scratch-fail'
        Set-UserFiles $failOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        1..6 | ForEach-Object { $fakeQueue.Enqueue($ok) }
        $scratchBefore = Get-RunScratchDirs
        $threw = $false
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 2 -OutDir $failOut 6>$null 3>$null | Out-Null
        }
        catch { $threw = $true }
        Assert-Equal $true $threw '一時ファイル 反復境界失敗: スクリプトは例外で終了する'
        Assert-Equal 0 $fakeQueue.Count '一時ファイル 反復境界失敗: 1 反復目（6 接続）まで完了'
        Assert-RedirectsUnderProbe '一時ファイル 反復境界失敗'
        Assert-UserFiles $failOut '一時ファイル 反復境界失敗'
        Assert-OutDirListing $failOut @() '一時ファイル 反復境界失敗'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 反復境界失敗: 今回の一時ディレクトリは削除済み'

        # 起動途中の失敗: 1 本目が生きている（模擬の遅い転送 DelaySec=8）うちに 2 本目の起動
        # が失敗する。例外が戻った時点で、生存中の子プロセスは停止・終了待ちされており、
        # 標準出力に使った実際のディレクトリは消えていて、既存ファイルはバイト単位で保全
        # されていること。1 本目の Start-Process が成功していること自体が、本体がスクラッチ
        # ディレクトリを作成済みであることの証明になる（存在しなければリダイレクト先の
        # 実 Start-Process が失敗する）。
        $midOut = Join-Path $fakeRoot 'scratch-midfail'
        Set-UserFiles $midOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; DelaySec = 8 })
        $scratchBefore = Get-RunScratchDirs
        $threw = $false
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 1 -OutDir $midOut 6>$null 3>$null | Out-Null
        }
        catch { $threw = $true }
        Assert-Equal $true $threw '一時ファイル 起動途中失敗: スクリプトは例外で終了する'
        Assert-Equal 'direct,direct' (@($fakeModes) -join ',') '一時ファイル 起動途中失敗: 2 本目の起動が試行された'
        Assert-Equal 1 @($fakeProcs).Count '一時ファイル 起動途中失敗: 起動した子プロセスは 1 本目だけ'
        Assert-Equal 0 @(@($fakeProcs) | Where-Object { -not $_.HasExited }).Count '一時ファイル 起動途中失敗: 生存中の子プロセスは停止・終了待ち済み'
        Assert-RedirectsUnderProbe '一時ファイル 起動途中失敗'
        Assert-Equal $false (Test-Path -LiteralPath (Split-Path -Parent $fakeRedirects[0])) '一時ファイル 起動途中失敗: 標準出力に使った実際のディレクトリは削除済み'
        Assert-UserFiles $midOut '一時ファイル 起動途中失敗'
        Assert-OutDirListing $midOut @() '一時ファイル 起動途中失敗'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 起動途中失敗: 今回の一時ディレクトリは削除済み'

        # 二重障害: 呼び出し側の $WarningPreference = 'Stop' の下で、起動失敗とスクラッチ削除
        # 失敗が同時に起きる。後始末の警告は元の起動例外を置き換えてはならない——呼び出し元は
        # 起動例外を捕捉し、削除失敗は警告として記録され、子プロセスの回収と OutDir の保全は
        # 引き続き成立する（削除に失敗するためスクラッチディレクトリは probe に残留する）。
        $dblOut = Join-Path $fakeRoot 'scratch-doublefail'
        Set-UserFiles $dblOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; DelaySec = 8 })
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; ThrowLaunch = 'simulated launch failure (test)' })
        $dblWarn = Join-Path $fakeRoot 'scratch-doublefail-warnings.txt'
        $savedWarningPreference = $WarningPreference
        $WarningPreference = 'Stop'
        $failScratchDelete = $true
        $threw = $false
        $caught = $null
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 1 -OutDir $dblOut 6>$null 3>$dblWarn | Out-Null
        }
        catch { $threw = $true; $caught = $_ }
        finally {
            $failScratchDelete = $false
            $WarningPreference = $savedWarningPreference
        }
        Assert-Equal $true $threw '一時ファイル 二重障害: スクリプトは例外で終了する'
        Assert-Equal 'direct,direct' (@($fakeModes) -join ',') '一時ファイル 二重障害: 2 本目の起動が試行された'
        Assert-Equal 1 @($fakeProcs).Count '一時ファイル 二重障害: 起動した子プロセスは 1 本目だけ'
        Assert-RedirectsUnderProbe '一時ファイル 二重障害'
        Assert-Equal 'simulated launch failure (test)' $caught.Exception.Message '一時ファイル 二重障害: 呼び出し元が捕捉するのは元の起動例外（削除警告の停止例外ではない）'
        $dblWarnText = if (Test-Path -LiteralPath $dblWarn) { Get-Content -LiteralPath $dblWarn -Raw } else { '' }
        # Windows PowerShell 5.1 は 3> のリダイレクト先で長い警告を端末幅で折り返すため、空白を除いて比較する。
        $dblWarnFlat = "$dblWarnText" -replace '\s', ''
        Assert-Equal $true ($dblWarnFlat.Contains('couldnotremovescratchdirectory')) '一時ファイル 二重障害: 削除失敗は警告として記録される'
        Assert-Equal $true ($dblWarnFlat.Contains('simulatedscratchdeletionfailure')) '一時ファイル 二重障害: 警告に削除失敗の理由を含む'
        Assert-Equal 0 @(@($fakeProcs) | Where-Object { -not $_.HasExited }).Count '一時ファイル 二重障害: 削除前に生存中の子プロセスが停止・終了待ち済み'
        Assert-Equal $true (Test-Path -LiteralPath (Split-Path -Parent $fakeRedirects[0])) '一時ファイル 二重障害: 削除失敗のためスクラッチディレクトリは残留（模擬が有効）'
        Assert-UserFiles $dblOut '一時ファイル 二重障害'
        Assert-OutDirListing $dblOut @() '一時ファイル 二重障害'
    }
    finally {
        foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { [Environment]::SetEnvironmentVariable($v, $savedTempVars[$v]) }
    }

    # --- 全反復失敗: JSON は出力され、速度は 0 ではなく null ----------------
    $report = Invoke-Script 'all-failed' @(@{ Connections = @($partial, $partial) }, @{ Connections = @($partial, $ok) })
    Assert-Equal 6 @($report.Results).Count '全失敗: 全反復を記録'
    Assert-Equal 2 @(@($report.Results)[0].Failures).Count '全失敗: 接続ごとに理由を記録'
    foreach ($mode in $modeNames) {
        $s = @($report.Summary | Where-Object { $_.Mode -eq $mode })[0]
        Assert-Equal 0 $s.Runs "全失敗 ${mode}: Runs"
        Assert-Equal 2 $s.FailedRuns "全失敗 ${mode}: FailedRuns"
        foreach ($field in 'AvgMbps', 'MedianMbps', 'StdDevMbps') {
            Assert-Equal $true (@($s.PSObject.Properties.Name) -contains $field) "全失敗 ${mode}: $field を出力"
            Assert-Equal $null $s.$field "全失敗 ${mode}: $field は null"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $fakeRoot) { Remove-Item -LiteralPath $fakeRoot -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
