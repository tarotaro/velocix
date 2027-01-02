<#
.SYNOPSIS
    VELOCIX — 帯域計測の前後に残す Tailscale の証跡の回帰テスト（VELO-331）

.DESCRIPTION
    1. lib/VelocixTailscaleEvidence.ps1 の採取関数を、合成したアダプターとルートで確認する。
    2. verify-bandwidth.ps1 本体を最後まで実行し、測定中の変化が結果 JSON に残ること、
       既存の表示項目・判定・成果物検査の結果が変わらないことを確認する。

    NIC・ルート・接続確認・iperf3 はこのファイルの定義で置き換える（ネットワーク通信・
    Tailscale の操作・権限昇格なし）。H3 / T5 / B4 の実機検証ではない。

.EXAMPLE
    pwsh -File scripts/tests/Test-TailscaleEvidence.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    # $null は $null とだけ一致する（0 や '' と同一視しない）
    $eq = if ($null -eq $Expected -or $null -eq $Actual) { $null -eq $Expected -and $null -eq $Actual } else { $Expected -ceq $Actual }
    if ($eq) { $script:Pass++; Write-Verbose "PASS: $Name" }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# --- 合成データ -------------------------------------------------------------
$tailscaleGuid = '{37217669-42DA-4657-A55B-0D995D328250}'
$otherGuid = '{00000000-0000-0000-0000-000000000001}'

function New-Adapter {
    param([string]$Name, [string]$Description, $Index, [string]$Guid, [string]$Status = 'Up')
    [PSCustomObject]@{
        Name = $Name; InterfaceDescription = $Description; ifIndex = $Index; InterfaceGuid = $Guid; Status = $Status
        Virtual = $true; PhysicalMediaType = 'Unspecified'; LinkSpeed = '100 Gbps'; MacAddress = ''
    }
}
function New-Route {
    param($Index, $Prefix, $NextHop = '0.0.0.0', $Metric = 0)
    [PSCustomObject]@{ InterfaceIndex = $Index; DestinationPrefix = $Prefix; NextHop = $NextHop; RouteMetric = $Metric }
}
$lan = New-Adapter 'Ethernet' 'Synthetic LAN' 9001 $otherGuid
$lan.Virtual = $false; $lan.PhysicalMediaType = '802.3'; $lan.LinkSpeed = '2.5 Gbps'
$tailscale = New-Adapter 'Tailscale' 'Tailscale Tunnel' 12 $tailscaleGuid

# State は現在の環境、StateAfter は測定（偽の iperf3）が始まった後の環境
# StateLate は集計が始まった後の環境（指定時だけ切り替える）
$world = @{ State = $null; StateAfter = $null; StateLate = $null }

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param()
    if ($world.State.AdapterError) { Write-Error $world.State.AdapterError; return }
    $world.State.Adapters
}
function Get-NetRoute {
    [CmdletBinding()] param($InterfaceIndex, $DestinationPrefix)
    if ($world.State.RouteError) { Write-Error $world.State.RouteError; return }
    $rows = @($world.State.Routes | Where-Object {
            ($null -eq $InterfaceIndex -or $world.State.IgnoreIndex -or $_.InterfaceIndex -eq $InterfaceIndex) -and
            (-not $DestinationPrefix -or $_.DestinationPrefix -eq $DestinationPrefix) })
    # 実際のコマンドレットは 0 件でもエラーを返す
    if ($rows.Count -eq 0) { Write-Error 'No matching MSFT_NetRoute objects' -ErrorId 'CmdletizationQuery_NotFound_InterfaceIndex' -Category ObjectNotFound; return }
    $rows
}
# 本体の最初の集計表示（サマリー）を合図に、測定後の環境変化を起こす
function Write-Host {
    param($Object, $ForegroundColor)
    if ($world.StateLate -and "$Object" -eq '=== サマリー ===') { $world.State = $world.StateLate; $world.StateLate = $null }
    Microsoft.PowerShell.Utility\Write-Host @PSBoundParameters
}
function Get-NetIPAddress {
    [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
    [PSCustomObject]@{ IPAddress = '192.0.2.1'; PrefixLength = 24 }
}
# セレクターのない定義なので、カウンタ採取は「利用不可」になる（実 NIC を読まない）
function Get-NetAdapterStatistics { param() }
function Get-CimInstance { [CmdletBinding()] param($ClassName) }
function Invoke-FakeIperf3 { throw 'must not be executed' }
function New-Object {
    param([string]$TypeName)
    if ($TypeName -ne 'System.Net.Sockets.TcpClient') { throw "unexpected New-Object $TypeName" }
    $wait = [PSCustomObject]@{} | Add-Member -PassThru ScriptMethod WaitOne { $true }
    $client = [PSCustomObject]@{ Connected = $true; Wait = $wait }
    $client | Add-Member ScriptMethod BeginConnect { [PSCustomObject]@{ AsyncWaitHandle = $this.Wait } }
    $client | Add-Member -PassThru ScriptMethod Close { }
}
function Start-Process {
    param($FilePath, [switch]$PassThru, $WindowStyle, $ArgumentList, $RedirectStandardOutput, $RedirectStandardError)
    if ($FilePath -ne 'Invoke-FakeIperf3') { throw "unexpected Start-Process $FilePath" }
    $world.State = $world.StateAfter
    [System.IO.File]::WriteAllText($RedirectStandardOutput,
        '{ "end": { "sum_sent": { "bytes": 1048576000, "bits_per_second": 2000000000 }, "sum_received": { "bytes": 1048576000, "bits_per_second": 2000000000 } } }')
    [PSCustomObject]@{ Handle = 1; ExitCode = 0 } | Add-Member -PassThru ScriptMethod WaitForExit { $true }
}

. (Join-Path $PSScriptRoot '../lib/VelocixTailscaleEvidence.ps1')
. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

# 保存後に読む形で検査する（空配列と null の区別が JSON で失われないことも確認する）
function Get-SavedEvidence {
    param([hashtable]$State)
    $world.State = $State
    return (Get-TailscaleEvidence | ConvertTo-Json -Depth 10 | ConvertFrom-Json)
}
function Get-RouteText { param($Adapter) (@($Adapter.Routes | ForEach-Object { "$($_.DestinationPrefix)>$($_.NextHop)>$($_.RouteMetric)" }) -join ',') }
# 採取結果の差分を 1 行の文字列にする。保存済み JSON の照合は compare-tailscale-evidence.ps1 が行う
function Compare-Evidence {
    param($Before, $After)
    $lines = {
        param($side)
        foreach ($a in $side.Adapters) {
            "$($a.InterfaceGuid)|$($a.Name)|$($a.InterfaceIndex)|$($a.Status)|$($a.Identity)|$($a.InterfaceDescription)"
            foreach ($r in $a.Routes) { "$($a.InterfaceGuid)|$($r.DestinationPrefix)|$($r.NextHop)|$($r.RouteMetric)" }
        }
    }
    return (@(Compare-Object @(& $lines $Before) @(& $lines $After) | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" } | Sort-Object) -join ' ')
}

Write-Host '=== Tailscale の証跡: 採取関数（合成データ）===' -ForegroundColor Cyan

$routesA = @((New-Route 12 '100.64.0.2/32'), (New-Route 12 'fd7a:115c:a1e0::/48' 'fd7a:115c:a1e0::53'), (New-Route 12 '100.64.0.1/32' '0.0.0.0' 256))
$base = @{ Adapters = @($lan, $tailscale); Routes = @($routesA) + @(New-Route 9001 '0.0.0.0/0' '192.0.2.254') }

$e = Get-SavedEvidence $base
Assert-Equal 'Ok' $e.Status '正常: Status'
Assert-Equal '' $e.Detail '正常: Detail'
Assert-Equal 2 $e.ScannedAdapterCount '正常: 走査したアダプター数'
Assert-Equal 1 @($e.Adapters).Count '正常: 対象は Tailscale だけ'
Assert-Equal 'Tailscale' $e.Adapters[0].Identity '正常: Identity'
Assert-Equal 'InterfaceGuid,InterfaceDescription,Name' ($e.Adapters[0].IdentityBasis -join ',') '正常: IdentityBasis'
Assert-Equal "$tailscaleGuid|12|Up" "$($e.Adapters[0].InterfaceGuid)|$($e.Adapters[0].InterfaceIndex)|$($e.Adapters[0].Status)" '正常: 識別子と状態'
Assert-Equal 'Ok' $e.Adapters[0].RouteStatus '正常: RouteStatus'
Assert-Equal '100.64.0.1/32>0.0.0.0>256,100.64.0.2/32>0.0.0.0>0,fd7a:115c:a1e0::/48>fd7a:115c:a1e0::53>0' (Get-RouteText $e.Adapters[0]) '正常: ルートは整列済みで、別インターフェイスを含まない'

# 同じ内容なら、取得順が違っても差分にならない
$same = Get-SavedEvidence @{ Adapters = @($tailscale, $lan); Routes = @($routesA[2], $routesA[0], $routesA[1]) }
Assert-Equal '' (Compare-Evidence $e $same) '順序だけの違い: 差分なし'

# 同数のルートの入れ替わり
$swapped = Get-SavedEvidence @{ Adapters = @($lan, $tailscale); Routes = @($routesA[1], $routesA[2], (New-Route 12 '100.64.0.9/32')) }
Assert-Equal @($e.Adapters[0].Routes).Count @($swapped.Adapters[0].Routes).Count '同数のルート変更: 件数は同じ'
Assert-Equal "<=$tailscaleGuid|100.64.0.2/32|0.0.0.0|0 =>$tailscaleGuid|100.64.0.9/32|0.0.0.0|0" (Compare-Evidence $e $swapped) '同数のルート変更: 差分で分かる'

# アダプターの変化
$down = Get-SavedEvidence @{ Adapters = @($lan, (New-Adapter 'Tailscale' 'Tailscale Tunnel' 12 $tailscaleGuid 'Disconnected')); Routes = $routesA }
Assert-Equal "<=$tailscaleGuid|Tailscale|12|Up|Tailscale|Tailscale Tunnel =>$tailscaleGuid|Tailscale|12|Disconnected|Tailscale|Tailscale Tunnel" (Compare-Evidence $e $down) 'アダプターの状態変化: 差分で分かる'

# 説明だけが変わり、Tailscale と特定できなくなった場合（GUID・名前・ifIndex・状態・ルートは同じ）
$identified = Get-SavedEvidence @{ Adapters = @(New-Adapter 'vpn' 'Tailscale Tunnel' 12 $otherGuid); Routes = $routesA }
$unconfirmed = Get-SavedEvidence @{ Adapters = @(New-Adapter 'vpn' 'Wintun Userspace Tunnel' 12 $otherGuid); Routes = $routesA }
Assert-Equal 'Ok|Ok' "$($identified.Status)|$($unconfirmed.Status)" '識別結果の変化: 前後とも Ok'
Assert-Equal "<=$otherGuid|vpn|12|Up|Tailscale|Tailscale Tunnel =>$otherGuid|vpn|12|Up|Unconfirmed|Wintun Userspace Tunnel" (Compare-Evidence $identified $unconfirmed) '識別結果の変化: 差分で分かる'

# 要求したインターフェイス以外の行が返っても含めない
$foreign = Get-SavedEvidence @{ Adapters = @($lan, $tailscale); IgnoreIndex = $true; Routes = @((New-Route 12 '100.64.0.1/32'), (New-Route 9001 '100.64.0.5/32')) }
Assert-Equal '100.64.0.1/32>0.0.0.0>0' (Get-RouteText $foreign.Adapters[0]) '別インターフェイスの 100.64.* は含めない'
Assert-Equal 'Ok' $foreign.Status '別インターフェイスの行を除いても Ok'

# 空結果と取得失敗の区別
$none = Get-SavedEvidence @{ Adapters = @($lan); Routes = @(New-Route 9001 '100.64.0.5/32') }
Assert-Equal 'Ok' $none.Status '未検出: Status'
Assert-Equal $true ($none.Adapters -is [array] -and $none.Adapters.Count -eq 0) '未検出: Adapters は空配列'
Assert-Equal 1 $none.ScannedAdapterCount '未検出: 走査したアダプター数'

$failed = Get-SavedEvidence @{ AdapterError = 'Access is denied' }
Assert-Equal 'Failed' $failed.Status 'アダプター取得失敗: Status'
Assert-Equal $null $failed.Adapters 'アダプター取得失敗: Adapters は null'
Assert-Equal $null $failed.ScannedAdapterCount 'アダプター取得失敗: 走査数は null'
Assert-Equal $true $failed.Detail.Contains('Access is denied') 'アダプター取得失敗: 理由'

$noRoutes = Get-SavedEvidence @{ Adapters = @($lan, $tailscale); Routes = @() }
Assert-Equal 'Ok|Ok' "$($noRoutes.Status)|$($noRoutes.Adapters[0].RouteStatus)" 'ルート 0 件: 取得は成功'
Assert-Equal $true ($noRoutes.Adapters[0].Routes -is [array] -and $noRoutes.Adapters[0].Routes.Count -eq 0) 'ルート 0 件: Routes は空配列'

$routeFailed = Get-SavedEvidence @{ Adapters = @($lan, $tailscale); RouteError = 'Access is denied' }
Assert-Equal 'Partial|Failed' "$($routeFailed.Status)|$($routeFailed.Adapters[0].RouteStatus)" 'ルート取得失敗: Status'
Assert-Equal $null $routeFailed.Adapters[0].Routes 'ルート取得失敗: Routes は null'
Assert-Equal $true $routeFailed.Detail.Contains('Access is denied') 'ルート取得失敗: 理由'

# 不明な値
$missingMetric = Get-SavedEvidence @{ Adapters = @($tailscale); Routes = @(New-Route 12 '100.64.0.1/32' '0.0.0.0' $null) }
Assert-Equal 'Partial|Partial' "$($missingMetric.Status)|$($missingMetric.Adapters[0].RouteStatus)" 'メトリック欠測: Status'
Assert-Equal $null $missingMetric.Adapters[0].Routes[0].RouteMetric 'メトリック欠測: 0 にしない'

$noIndex = Get-SavedEvidence @{ Adapters = @(New-Adapter 'Tailscale' 'Tailscale Tunnel' $null $tailscaleGuid); Routes = $routesA }
Assert-Equal 'Partial|Failed' "$($noIndex.Status)|$($noIndex.Adapters[0].RouteStatus)" 'ifIndex 欠測: 全ルートを代わりに記録しない'
Assert-Equal $null $noIndex.Adapters[0].Routes 'ifIndex 欠測: Routes は null'

$unnamed = Get-SavedEvidence @{ Adapters = @($lan, (New-Adapter 'X' '' 30 $otherGuid)); Routes = @() }
Assert-Equal 'Partial' $unnamed.Status '説明が欠測したアダプター: 未検出と断定しない'
Assert-Equal 0 @($unnamed.Adapters).Count '説明が欠測したアダプター: 対象に含めない'

# 別の VPN を Tailscale と断定しない
foreach ($case in @(
        @('Wintun だけが一致', 'OtherVPN', 'Wintun Userspace Tunnel', $otherGuid, 'Unconfirmed', 'WintunDescription'),
        @('接続名だけが一致', 'Tailscale', 'WireGuard Tunnel', $otherGuid, 'Unconfirmed', 'Name'),
        @('接続名を変更した Tailscale', 'vpn', 'Wintun Userspace Tunnel', $tailscaleGuid.ToLowerInvariant(), 'Tailscale', 'InterfaceGuid,WintunDescription'),
        @('GUID の異なる Tailscale', 'vpn', 'Tailscale Tunnel #2', $otherGuid, 'Tailscale', 'InterfaceDescription'))) {
    $r = Get-SavedEvidence @{ Adapters = @(New-Adapter $case[1] $case[2] 40 $case[3]); Routes = @(New-Route 40 '10.0.0.0/8') }
    Assert-Equal $case[4] $r.Adapters[0].Identity "$($case[0]): Identity"
    Assert-Equal $case[5] ($r.Adapters[0].IdentityBasis -join ',') "$($case[0]): IdentityBasis"
}
$both = Get-SavedEvidence @{ Adapters = @($tailscale, (New-Adapter 'OtherVPN' 'Wintun Userspace Tunnel' 40 $otherGuid)); Routes = @((New-Route 12 '100.64.0.1/32'), (New-Route 40 '100.64.0.7/32')) }
foreach ($a in $both.Adapters) {
    Assert-Equal $(if ($a.Identity -eq 'Tailscale') { '100.64.0.1/32>0.0.0.0>0' } else { '100.64.0.7/32>0.0.0.0>0' }) (Get-RouteText $a) "別 VPN と併存: $($a.Name) のルートだけを持つ"
}

Write-Host '=== verify-bandwidth.ps1 の結果 JSON（合成 NIC）===' -ForegroundColor Cyan

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-tailscale-$([guid]::NewGuid().ToString('N'))"
$reports = @{}
try {
    $swappedState = @{ Adapters = @($lan, $tailscale); Routes = @($routesA[1], $routesA[2], (New-Route 12 '100.64.0.9/32')) }
    foreach ($case in @(
            @{ Key = 'same'; After = $base; Diff = '' }
            @{ Key = 'swapped'; After = $swappedState; Diff = "<=$tailscaleGuid|100.64.0.2/32|0.0.0.0|0 =>$tailscaleGuid|100.64.0.9/32|0.0.0.0|0" }
            # 測定が終わり、集計が始まってからの変化は After に入れない
            @{ Key = 'late'; After = $base; Late = $swappedState; Diff = '' }
            @{ Key = 'routeError'; After = @{ Adapters = @($lan, $tailscale); RouteError = 'Access is denied' } }
            @{ Key = 'adapterError'; After = @{ AdapterError = 'Access is denied' } })) {
        $key = $case.Key
        $out = Join-Path $root $key
        $world.State = $base
        $world.StateAfter = $case.After
        $world.StateLate = $case.Late
        $message = ''
        try {
            & (Join-Path $PSScriptRoot '../verify-bandwidth.ps1') -ServerIp '192.0.2.100' -Mode Both -Runs 1 -DurationSec 5 `
                -Iperf3Path 'Invoke-FakeIperf3' -OutputDir $out 6>$null 3>$null
        }
        catch { $message = $_.Exception.Message }
        Assert-Equal '' $message "${key}: 最後まで完了する"
        Assert-Equal $null $world.StateLate "${key}: 集計中の変化を起こした"
        $file = @(Get-ChildItem -Path $out -Filter 'velocix-verify_*.json' -ErrorAction SilentlyContinue)
        Assert-Equal 1 $file.Count "${key}: 結果 JSON 1 件"
        if ($file.Count -ne 1) { continue }

        $text = Get-Content -LiteralPath $file[0].FullName -Raw -Encoding UTF8
        $report = $text | ConvertFrom-Json
        $reports[$key] = $report
        $evidence = $report.TailscaleEvidence
        Assert-Equal 1 $evidence.SchemaVersion "${key}: SchemaVersion"
        Assert-Equal 'Ok' $evidence.Before.Status "${key}: 測定前は測定開始前の状態"
        Assert-Equal 3 @($evidence.Before.Adapters[0].Routes).Count "${key}: 測定前のルート"
        if ($case.ContainsKey('Diff')) { Assert-Equal $case.Diff (Compare-Evidence $evidence.Before $evidence.After) "${key}: 前後の差分" }

        # 成果物検査は新旧どちらの形式でも同じ結果になる
        $check = Test-VelocixVerifyArtifact -Text $text -FileName $file[0].Name
        Assert-Equal 0 @($check.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count "${key}: 成果物検査でエラーなし"
        $report.PSObject.Properties.Remove('TailscaleEvidence')
        $old = Test-VelocixVerifyArtifact -Text ($report | ConvertTo-Json -Depth 10) -FileName $file[0].Name
        Assert-Equal ($check.Findings | ConvertTo-Json -Depth 5) ($old.Findings | ConvertTo-Json -Depth 5) "${key}: 旧形式でも検査結果が同じ"
        $report | Add-Member NoteProperty TailscaleEvidence $evidence
    }

    # 既存の文字列では入れ替わりが分からず、証跡では分かる
    Assert-Equal 'Tailscale: Up (3 件の Tailscale ルート)' $reports['swapped'].TailscaleBefore '既存の表示項目: 測定前'
    Assert-Equal $reports['swapped'].TailscaleBefore $reports['swapped'].TailscaleAfter '既存の表示項目: 入れ替わりでは変わらない'
    Assert-Equal 'Partial|Failed' "$($reports['routeError'].TailscaleEvidence.After.Status)|$($reports['routeError'].TailscaleEvidence.After.Adapters[0].RouteStatus)" 'routeError: 取得失敗として残る'
    Assert-Equal 'Failed' $reports['adapterError'].TailscaleEvidence.After.Status 'adapterError: 取得失敗として残る'
    Assert-Equal 'Tailscale アダプター未検出' $reports['adapterError'].TailscaleAfter 'adapterError: 既存の表示項目は従来どおり'

    # 証跡の内容は測定結果と判定に影響しない
    foreach ($key in 'swapped', 'routeError', 'adapterError') {
        foreach ($section in 'Gate', 'Acceptance') {
            Assert-Equal ($reports['same'].$section | ConvertTo-Json -Depth 10) ($reports[$key].$section | ConvertTo-Json -Depth 10) "${key}: $section は不変"
        }
        Assert-Equal $reports['same'].Results[0].SentBitsPerSecond $reports[$key].Results[0].SentBitsPerSecond "${key}: 測定値は不変"
    }

    # 本体が保存した JSON を compare-tailscale-evidence.ps1 で照合する（VELO-332）
    Remove-Item -Path function:New-Object
    foreach ($case in @(
            @('same', 'NO_DIFFERENCE', '', 0), @('late', 'NO_DIFFERENCE', '', 0), @('swapped', 'DIFFERENCE_FOUND', '', 3),
            @('routeError', 'INSUFFICIENT', 'CapturePartial:After', 2), @('adapterError', 'INSUFFICIENT', 'CaptureFailed:After', 2))) {
        $file = (Get-ChildItem -Path (Join-Path $root $case[0]) -Filter 'velocix-verify_*.json').FullName
        $result = & (Join-Path $PSScriptRoot '../compare-tailscale-evidence.ps1') -Path $file
        Assert-Equal $case[3] $LASTEXITCODE "$($case[0]): 照合の終了コード"
        Assert-Equal "$($case[1]) $($case[2])" "$($result.Status) $(@($result.Reasons | ForEach-Object { "$($_.Code):$($_.Side)" }) -join ' ')" "$($case[0]): 照合の結果"
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
