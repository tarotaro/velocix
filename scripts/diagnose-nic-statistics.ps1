<#
.SYNOPSIS
    VELOCIX — NIC 統計オブザーバビリティ診断（読み取り専用・VELO-20）

.DESCRIPTION
    Windows 11 実機で、各アダプターの送受信バイトカウンタが「どのソースから
    取得できるか（または取得不能か）」をアダプターごとに診断する。
    VELO-10 受入 FAIL の原因の 1 つ（USB Ethernet に MSFT_NetAdapterStatisticsData
    インスタンスなし → accept-physical-nics.ps1 の送出検証不能）の構造化調査と、
    恒久フォールバック（Win32_PerfRawData_Tcpip_NetworkInterface）の実機検証に
    使う。

    調査内容（アダプターごと）:
      1. Get-NetAdapterStatistics のセレクター別結果:
         -InterfaceIndex / -Name / -InterfaceDescription  each:
         'OK' / 'NoInstance'（CmdletizationQuery_NotFound* — 統計インスタンスなし）/
         'ParameterNotSupported'（この NetAdapter モジュールにパラメーターなし）/
         'Error: ...'（予期しないエラー）
      2. "Network Interface" パフォーマンスカウンターインスタンスの解決:
         Resolve-AdapterPerfCounterInstance（厳密一致のみ）→ インスタンス名 /
         不一致・曖昧の理由
      3. 実効ソースと値: NetAdapterStatistics（優先）→ PerfCounterRaw（フォールバック）
         → None（取得不能）。BytesSent / BytesReceived（累積バイト）。
      4. 配布経路の検証: 同梱ガッター（Get-AdapterStatisticsGetterText）を
         Invoke-AdapterStatisticsSnapshot に注入して採取し、Source と値が
         直接 probe と一致するか確認する。-SampleIntervalSec 指定時は 2 回
         サンプリングして増分（背景トラフィックのみ — このスクリプトは
         トラフィックを生成しない）も記録する。増分を求められない区間は 0 や
         負値にせず null とし、DeltaReason に理由を残す（カウンターの減少は
         送受信別に判定する）。

    位置づけ:
      - 読み取り専用。ネットワーク設定の変更・ドライバー導入・管理者権限・
        トラフィック生成は一切行わない。
      - GetIfEntry2（iphlpapi P/Invoke）は VELO-20 で調査したが採用していない:
        Windows 11 (NT 10.0.26300) 実機で全 ifIndex に対し ERROR_INVALID_PARAMETER (87)
        を返し、SDK ヘッダーなしで MIB_IF_ROW2 レイアウトを検証する手段がない
        （レイアウト誤りはバッファ越え書き込みリスク）。詳細は VELO-20 の報告参照。

    出力:
      - コンソール表 + サマリー
      - -OutputDir 指定時: JSON + CSV（アダプターごとのオブザーバビリティ診断）

.PARAMETER SampleIntervalSec
    配布経路（ガッター + Invoke-AdapterStatisticsSnapshot）の 2 回サンプリング間隔（秒）。
    0（既定）は 1 回のみ。増分列は背景トラフィックのノイズを含むことに注意。

.PARAMETER OutputDir
    JSON / CSV の保存先ディレクトリ（省略時は保存しない）。

.EXAMPLE
    .\diagnose-nic-statistics.ps1
    全アダプターの統計オブザーバビリティをコンソール表示。

.EXAMPLE
    .\diagnose-nic-statistics.ps1 -SampleIntervalSec 10 -OutputDir .\artifacts\diagnostics
    10 秒間隔の再サンプリング済み診断を artifacts\diagnostics に保存。

.NOTES
    作成: Qwen4-win (Windows/QA) / 2026-12-18 (VELO-20)
    必要環境: Windows 10/11 + NetAdapter モジュール（標準同梱）。
      PowerShell 5.1 以上（7 推奨）。
    エンコーディング: UTF-8 (BOM) / LF
#>

[CmdletBinding()]
param(
    # 配布経路の 2 回サンプリング間隔（秒）。0 = 1 回のみ
    [ValidateRange(0, 3600)]
    [int]$SampleIntervalSec = 0,

    # JSON / CSV の保存先ディレクトリ（省略時は保存しない）
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')

if (-not (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue)) {
    throw 'Get-NetAdapter が見つかりません。NetAdapter モジュール（Windows 10/11 標準）が必要です。本スクリプトは Windows 専用です。'
}

Write-Host '=== VELOCIX NIC 統計オブザーバビリティ診断 (diagnose-nic-statistics.ps1) ===' -ForegroundColor Cyan
Write-Host "Computer: $env:COMPUTERNAME / 取得: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"

# ---------------------------------------------------------------------------
# [1] Get-NetAdapterStatistics サポート状況（VELO-18 計画 + 生パラメーター一覧）
# ---------------------------------------------------------------------------
$statsCommand = Get-Command Get-NetAdapterStatistics -ErrorAction SilentlyContinue
$supportedParams = if ($statsCommand) { @($statsCommand.Parameters.Keys) } else { @() }
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters $(if ($statsCommand) { $supportedParams } else { $null })

Write-Host ''
Write-Host '--- Get-NetAdapterStatistics サポート状況 ---'
Write-Host "モジュール: $(if ($statsCommand) { "$($statsCommand.ModuleName) $($statsCommand.Module.Version)" } else { '検出されません' })"
Write-Host "セレクター計画: Available=$($plan.Available) Selector='$($plan.Selector)'"
Write-Host "理由: $($plan.Reason)"

# ---------------------------------------------------------------------------
# [2] Win32_PerfRawData_Tcpip_NetworkInterface インスタンス一覧（フォールバックソース）
# ---------------------------------------------------------------------------
$perfInstanceNames = @()
$perfError = $null
try {
    $perfInstanceNames = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop |
        ForEach-Object { [string]$_.Name })
}
catch {
    $perfError = $_.Exception.Message
}

Write-Host ''
Write-Host '--- Win32_PerfRawData_Tcpip_NetworkInterface（フォールバックソース）---'
if ($null -ne $perfError) {
    Write-Host "クエリ失敗（フォールバック不可）: $perfError" -ForegroundColor Yellow
}
else {
    Write-Host "インスタンス $($perfInstanceNames.Count) 個:"
    foreach ($n in $perfInstanceNames) { Write-Host "  - $n" }
}

# ---------------------------------------------------------------------------
# [3] アダプターごとの直接 probe
# ---------------------------------------------------------------------------
$adapters = @(Get-NetAdapter)
$selectors = @('InterfaceIndex', 'Name', 'InterfaceDescription')

function Invoke-NasSelectorProbe {
    param(
        [Parameter(Mandatory)][string]$Selector,
        [Parameter(Mandatory)][object]$Adapter,
        [Parameter(Mandatory)][string[]]$SupportedParameters
    )
    $supported = $false
    foreach ($p in $SupportedParameters) {
        if ([string]::Equals([string]$p, $Selector, [StringComparison]::OrdinalIgnoreCase)) { $supported = $true; break }
    }
    if (-not $supported) {
        return [PSCustomObject]@{ Selector = $Selector; Result = 'ParameterNotSupported'; SentBytes = $null; ReceivedBytes = $null }
    }
    $params = @{}
    switch ($Selector) {
        'InterfaceIndex'       { $params['InterfaceIndex'] = [int]$Adapter.ifIndex }
        'Name'                 { $params['Name'] = [string]$Adapter.Name }
        'InterfaceDescription' { $params['InterfaceDescription'] = [string]$Adapter.InterfaceDescription }
    }
    try {
        $r = @(Get-NetAdapterStatistics @params -ErrorAction Stop)
        if ($r.Count -eq 0) {
            return [PSCustomObject]@{ Selector = $Selector; Result = 'NoInstance (0 results)'; SentBytes = $null; ReceivedBytes = $null }
        }
        if ($r.Count -gt 1) {
            $r = @($r | Where-Object { [string]$_.Name -eq [string]$Adapter.Name })
            if ($r.Count -ne 1) {
                return [PSCustomObject]@{ Selector = $Selector; Result = "Ambiguous ($($r.Count) results)"; SentBytes = $null; ReceivedBytes = $null }
            }
        }
        return [PSCustomObject]@{
            Selector      = $Selector
            Result        = 'OK'
            SentBytes     = [long]$r[0].SentBytes
            ReceivedBytes = [long]$r[0].ReceivedBytes
        }
    }
    catch {
        $fqid = [string]$_.FullyQualifiedErrorId
        $result = if ($fqid -like 'CmdletizationQuery_NotFound*') { "NoInstance ($fqid)" } else { "Error: $fqid $($_.Exception.Message)" }
        return [PSCustomObject]@{ Selector = $Selector; Result = $result; SentBytes = $null; ReceivedBytes = $null }
    }
}

$rows = @()
foreach ($a in $adapters) {
    $probes = @{}
    $nasOk = $false
    $nasSent = $null
    $nasRecv = $null
    foreach ($s in $selectors) {
        $p = Invoke-NasSelectorProbe -Selector $s -Adapter $a -SupportedParameters $supportedParams
        $probes[$s] = $p
        if ($p.Result -eq 'OK' -and -not $nasOk) {
            $nasOk = $true
            $nasSent = $p.SentBytes
            $nasRecv = $p.ReceivedBytes
        }
    }

    $perfResolve = Resolve-AdapterPerfCounterInstance -Description ([string]$a.InterfaceDescription) -InstanceNames $perfInstanceNames
    $perfSent = $null
    $perfRecv = $null
    $perfReadError = $null
    if ($perfResolve.Matched) {
        try {
            $p = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop |
                Where-Object { [string]$_.Name -eq $perfResolve.InstanceName })
            if ($p.Count -eq 1) {
                $perfSent = [long]$p[0].BytesSentPersec
                $perfRecv = [long]$p[0].BytesReceivedPersec
            }
            else {
                $perfReadError = "インスタンス '$($perfResolve.InstanceName)' の再クエリで $($p.Count) 件"
            }
        }
        catch {
            $perfReadError = $_.Exception.Message
        }
    }

    $effectiveSource = if ($nasOk) { 'NetAdapterStatistics' } elseif ($null -ne $perfSent) { 'PerfCounterRaw' } else { 'None' }
    $effectiveSent = if ($nasOk) { $nasSent } elseif ($null -ne $perfSent) { $perfSent } else { $null }
    $effectiveRecv = if ($nasOk) { $nasRecv } elseif ($null -ne $perfRecv) { $perfRecv } else { $null }

    $rows += [PSCustomObject]@{
        Name                  = [string]$a.Name
        IfIndex               = [int]$a.ifIndex
        Description           = [string]$a.InterfaceDescription
        Status                = [string]$a.Status
        LinkSpeed             = [string]$a.LinkSpeed
        NasInterfaceIndex     = $probes['InterfaceIndex'].Result
        NasName               = $probes['Name'].Result
        NasInterfaceDescription = $probes['InterfaceDescription'].Result
        NasSentBytes          = $nasSent
        NasReceivedBytes      = $nasRecv
        PerfInstanceMatched   = $perfResolve.Matched
        PerfInstanceName      = $perfResolve.InstanceName
        PerfResolveReason     = $perfResolve.Reason
        PerfReadError         = $perfReadError
        PerfSentBytes         = $perfSent
        PerfReceivedBytes     = $perfRecv
        EffectiveSource       = $effectiveSource
        EffectiveSentBytes    = $effectiveSent
        EffectiveReceivedBytes = $effectiveRecv
        Observability         = $(if ($effectiveSource -ne 'None') { 'Observable' } else { 'NotObservable' })
    }
}

Write-Host ''
Write-Host '--- アダプターごとの統計オブザーバビリティ ---'
$rows |
    Format-Table Name, IfIndex, NasName, NasInterfaceDescription, PerfInstanceMatched, EffectiveSource, Observability -AutoSize |
    Out-String -Width 240 | Write-Host

$observable = @($rows | Where-Object { $_.Observability -eq 'Observable' })
$notObservable = @($rows | Where-Object { $_.Observability -eq 'NotObservable' })
$viaPerf = @($rows | Where-Object { $_.EffectiveSource -eq 'PerfCounterRaw' })
Write-Host ("統計取得可能: {0}/{1} アダプター（うちフォールバックソース経由: {2}）" -f $observable.Count, $rows.Count, $viaPerf.Count)
foreach ($no in $notObservable) {
    Write-Host ("  [取得不能] {0} (ifIndex {1}): NAS=NotFound / Perf={2}" -f $no.Name, $no.IfIndex, $no.PerfResolveReason)
}
foreach ($vp in $viaPerf) {
    Write-Host ("  [フォールバック] {0} (ifIndex {1}): ソース=PerfCounterRaw インスタンス='{2}'" -f $vp.Name, $vp.IfIndex, $vp.PerfInstanceName)
}

# ---------------------------------------------------------------------------
# [4] 配布経路の検証（同梱ガッター + Invoke-AdapterStatisticsSnapshot）
# ---------------------------------------------------------------------------
function Get-SnapshotDelta {
    <# 1 アダプターの前後スナップショットから送受信別の増分を求める。求められない方向は
       null とし、理由を DeltaReason に残す（両方向とも有効なら DeltaReason は null）。 #>
    param(
        [Parameter(Mandatory)][object]$Adapter,
        [AllowNull()][object]$Before,
        [AllowNull()][object]$After
    )
    $source = "$($Before.Source) → $($After.Source)"
    $sentDelta = $null
    $receivedDelta = $null
    $reasons = @()

    foreach ($side in @(@{ Label = '測定前'; Record = $Before }, @{ Label = '測定後'; Record = $After })) {
        if ($null -eq $side.Record) {
            $reasons += "$($side.Label)のスナップショットなし"
        }
        elseif (-not $side.Record.Ok) {
            $reasons += "$($side.Label)の取得失敗 ($($side.Record.Failure): $($side.Record.Detail))"
        }
    }

    if ($reasons.Count -eq 0) {
        if ($Before.Source -ne $After.Source) {
            $reasons += "カウンター取得元が変更 ($source) — 増分を比較不能"
        }
        else {
            $source = $Before.Source
            # 累積カウンターの減少はリセット等を示し、区間の転送量は分からない
            if ($After.SentBytes -lt $Before.SentBytes) {
                $reasons += "送信カウンターが減少 ($($Before.SentBytes) → $($After.SentBytes)) — リセットの疑い"
            }
            else { $sentDelta = $After.SentBytes - $Before.SentBytes }
            if ($After.ReceivedBytes -lt $Before.ReceivedBytes) {
                $reasons += "受信カウンターが減少 ($($Before.ReceivedBytes) → $($After.ReceivedBytes)) — リセットの疑い"
            }
            else { $receivedDelta = $After.ReceivedBytes - $Before.ReceivedBytes }
        }
    }

    # 値なしの if 式を代入すると 5.1 の JSON で null ではなく {} になるため、明示的に null を使う
    $deltaReason = $null
    if ($reasons.Count -gt 0) { $deltaReason = $reasons -join ' / ' }
    return [PSCustomObject]@{
        Name                = $Adapter.Name
        IfIndex             = $Adapter.ifIndex
        Source              = $source
        SentDeltaBytes      = $sentDelta
        ReceivedDeltaBytes  = $receivedDelta
        DeltaReason         = $deltaReason
    }
}

$snapshotBefore = @()
$snapshotAfter = @()
$deltas = @()

if ($plan.Available) {
    # 配布経路と同じ準備: アダプターに PerfInstanceName を注記して注入する
    $annotated = @($rows | ForEach-Object {
            [PSCustomObject]@{
                ifIndex            = $_.IfIndex
                Name               = $_.Name
                InterfaceDescription = $_.Description
                PerfInstanceName   = $(if ($_.PerfInstanceMatched) { $_.PerfInstanceName } else { $null })
            }
        })
    $getterText = Get-AdapterStatisticsGetterText

    Write-Host ''
    Write-Host '--- 配布経路の検証（Get-AdapterStatisticsGetterText + Invoke-AdapterStatisticsSnapshot）---'
    $snapshotBefore = @(Invoke-AdapterStatisticsSnapshot -Adapters $annotated `
            -StatisticsGetterText $getterText -SelectorName $plan.Selector -TimeoutSec 10)
    foreach ($r in $snapshotBefore) {
        $status = if ($r.Ok) { "Ok Source=$($r.Source) Sent=$($r.SentBytes) Recv=$($r.ReceivedBytes)" } else { "$($r.Failure): $($r.Detail)" }
        Write-Host ("  {0} (ifIndex {1}): {2}" -f $r.Name, $r.IfIndex, $status)
    }

    if ($SampleIntervalSec -gt 0) {
        Write-Host "${SampleIntervalSec} 秒後に再サンプリングします（このスクリプトはトラフィックを生成しません — 増分は背景トラフィックのみ）..." -ForegroundColor Yellow
        Start-Sleep -Seconds $SampleIntervalSec
        $snapshotAfter = @(Invoke-AdapterStatisticsSnapshot -Adapters $annotated `
                -StatisticsGetterText $getterText -SelectorName $plan.Selector -TimeoutSec 10)
        foreach ($adapter in $annotated) {
            $before = $snapshotBefore | Where-Object { $_.IfIndex -eq $adapter.ifIndex } | Select-Object -First 1
            $after = $snapshotAfter | Where-Object { $_.IfIndex -eq $adapter.ifIndex } | Select-Object -First 1
            $deltas += Get-SnapshotDelta -Adapter $adapter -Before $before -After $after
        }
        Write-Host ''
        Write-Host '--- サンプリング増分（背景トラフィック）---'
        $deltas | Format-Table Name, IfIndex, Source, SentDeltaBytes, ReceivedDeltaBytes -AutoSize |
            Out-String -Width 200 | Write-Host
        foreach ($d in @($deltas | Where-Object { $null -ne $_.DeltaReason })) {
            Write-Host ("  [欠測理由] {0} (ifIndex {1}): {2}" -f $d.Name, $d.IfIndex, $d.DeltaReason) -ForegroundColor Yellow
        }
    }
}
else {
    Write-Host ''
    Write-Host "配布経路の検証をスキップします: $($plan.Reason)" -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# [5] 出力（JSON / CSV）
# ---------------------------------------------------------------------------
if ($OutputDir) {
    $OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
    [IO.Directory]::CreateDirectory($OutputDir) | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $stem = "nic-statistics-diagnosis_${stamp}_$(New-Guid)"
    $jsonPath = Join-Path $OutputDir "$stem.json"
    $csvPath = Join-Path $OutputDir "$stem.csv"

    $report = [PSCustomObject]@{
        GeneratedAt      = (Get-Date).ToString('s')
        ComputerName     = $env:COMPUTERNAME
        SampleIntervalSec = $SampleIntervalSec
        StatisticsPlan   = [PSCustomObject]@{
            Available  = $plan.Available
            Selector   = $plan.Selector
            Reason     = $plan.Reason
            ModuleInfo = $(if ($statsCommand) { "$($statsCommand.ModuleName) $($statsCommand.Module.Version)" } else { $null })
        }
        PerfCounterClass = [PSCustomObject]@{
            Available     = ($null -eq $perfError)
            InstanceNames = $perfInstanceNames
            Error         = $perfError
        }
        Adapters         = $rows
        ShippedPath      = [PSCustomObject]@{
            Ran     = $plan.Available
            Before  = $snapshotBefore
            After   = $snapshotAfter
            Deltas  = $deltas
        }
    }
    # Reserve both names exclusively before invoking the existing serializers.
    $ownedPaths = @()
    try {
        foreach ($path in @($jsonPath, $csvPath)) {
            $file = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
            $ownedPaths += $path
            $file.Dispose()
        }
        $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $jsonPath -Encoding UTF8
        $rows | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding UTF8
    }
    catch {
        foreach ($path in $ownedPaths) { [IO.File]::Delete($path) }
        throw
    }

    Write-Host ''
    Write-Host "JSON: $jsonPath"
    Write-Host "CSV : $csvPath"
}

Write-Host ''
Write-Host '完了（読み取りのみ。ネットワーク設定の変更・トラフィック生成は行っていません）。'
