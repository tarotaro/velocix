<#
.SYNOPSIS
    VELOCIX — 受入ゲート実行前 preflight（読み取り専用診断・VELO-78）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md の残存ゲート（M1 download / M1 iperf3 / G2 / B1〜B8）を
    実行する前に、必要条件を 1 コマンドで PASS / FAIL / BLOCKED として報告する。
    判定ロジックは lib/VelocixPreflight.ps1（純粋関数・クロスプラットフォームテスト済み）。
    このスクリプトは「事実の収集」のみを行い、判定は行わない。

    チェック対象（ゲート別・runbook §1.1/§1.3/§2.1/§3.1/§4.1/§6 反映）:
      M1 共通      — 測定先アドレス（IPv4）/ 対象 NIC 候補 2 本以上 / 到達性 probe /
                     成果物ディレクトリ
      M1 iperf3    — iperf3 実行ファイル / ポート計画（iperf3 と MultiConn シンクの分離）/
                     実行モード（Mode / Reverse の整合）
      M1 download  — multilan CLI / 測定先（multilan source）到達性 / 成果物ディレクトリ
      G2           — 管理者権限 / 未署名 MSI / .NET 10 ランタイム / 成果物ディレクトリ
      B1〜B8       — SCM 登録サービス / 管理者権限（B3/B5）/ .NET 10 / Tailscale（B4）/
                     成果物ディレクトリ

    判定モデル（3 値 — lib/VelocixPreflight.ps1 と同じ）:
      PASS    — 要件を確認でき、充足している
      FAIL    — 要件を確認できたが未充足（Remediation = 修正/解除コマンド）
      BLOCKED — この環境では評価手段がない（Remediation = 解除条件）
    終了コード:
      0 = 全チェック PASS（スコープ内ゲート実行の準備が整っている）
      1 = FAIL が 1 件以上（exit 2 より優先）
      2 = FAIL はないが BLOCKED が 1 件以上（この環境では完全評価不能）

    安全境界（runbook §1.1 の「読み取り + 明示宛先のトラフィック生成のみ」内）:
      - Windows ネットワーク設定（ルート/DNS/プロキシ/アダプター/ファイアウォール）を
        変更しない。レジストリ書き込みなし。サービス操作なし。
      - 実測（帯域測定・トラフィック生成）は行わない。到達性確認は**明示指定した
        測定先への単一 TCP 接続**（iperf3 の制御接続 1 本を即閉じる。計測ではない）。
        -SkipReachability でスキップ可（スキップした probe は BLOCKED として報告）。
      - NIC 検出・サービス/ランタイム/MSI の検索はすべて読み取り（Get-NetAdapter /
        Get-Service / dotnet --list-runtimes / Get-ChildItem）。
      - 唯一の書き込み: 成果物ディレクトリの**書き込み可能性確認のための一時
        ファイルの作成と削除**（成果物ディレクトリ内の一意な一時ファイル。
        -SkipWriteProbe でスキップ可 → 書き込み可能性は BLOCKED として報告）。
      - ゲート実施の自動実行はしない（verify-bandwidth.ps1 等は起動しない）。

    注意（誠実な報告）:
      - このスクリプト自体の Windows 実機実行は未検証（macOS 上の構文チェックと
        クロスプラットフォームのロジックテスト scripts/tests/Test-VelocixPreflight.ps1
        のみ）。Windows 固有情報の収集パス（Get-NetAdapter 等）は実機で初回調整が
        必要になり得る — BLOCKED/FAIL の報告は正直であり、スクリプトのクラッシュには
        ならない設計（収集は try/catch し、失敗は BLOCKED 側の事実として渡す）。
      - preflight の PASS は「実行の準備が整った」であり、ゲート自体の PASS ではない。

.EXAMPLE
    # 全ゲート分まとめて診断（既定スコープ All）:
    pwsh -File scripts/preflight-acceptance.ps1

.EXAMPLE
    # M1 iperf3 ゲートのみ・測定先指定・到達性 probe 付き:
    pwsh -File scripts/preflight-acceptance.ps1 -Scope M1-iperf3 -ServerIp 192.168.0.53

.EXAMPLE
    # オフライン診断（probe しない — 到達性は BLOCKED として報告）:
    pwsh -File scripts/preflight-acceptance.ps1 -Scope M1 -ServerIp 192.168.0.53 -SkipReachability

.EXAMPLE
    # JSON レポートを保存して CI/issue に添付:
    pwsh -File scripts/preflight-acceptance.ps1 -Scope M1 -ServerIp 192.168.0.53 -ReportPath artifacts\preflight-m1.json

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    必要環境: PowerShell 5.1 以上（7 推奨）。Windows 以外でも実行可能 —
      Windows 固有条件は BLOCKED として報告される（診断は完走する）。
    エビデンス保存形式とブロッカー解除条件は docs/ACCEPTANCE_RUNBOOK.md §11 を参照。
    エンコーディング: UTF-8 (BOM あり) / LF — 日本語 Windows の PowerShell 5.1 は BOM なしを CP932 として読む。
#>

[CmdletBinding()]
param(
    # 診断スコープ（All = 残存ゲート全部 / M1 = download + iperf3 / 各ゲート個別）
    [ValidateSet('All', 'M1', 'M1-download', 'M1-iperf3', 'G2', 'B')]
    [string]$Scope = 'All',

    # 測定先（LAN 内 10GbE サーバー・許可済み）。省略時はアドレス未指定として FAIL
    [AllowNull()][string]$ServerIp,

    # iperf3 サーバーのベースポート（Aggregate / Both は NIC i が ServerPort + i へ接続）
    [ValidateRange(1, 65535)]
    [int]$ServerPort = 5201,

    # MultiConn 用シンクポート（iperf3 とは別ポート — VELO-27 実機確認）。
    # MultiConn の実測では、この値を verify-bandwidth.ps1 の -ServerPort に指定する
    [ValidateRange(1, 65535)]
    [int]$SinkPort = 5301,

    # iperf3 実行ファイル（PATH 上またはフルパス）
    [string]$Iperf3Path = 'iperf3',

    # multilan CLI（省略時はリポジトリの既定ビルド成果物パスを検出）
    [AllowNull()][string]$CliPath,

    # verify-bandwidth.ps1 の実行計画（M1-iperf3 の「実行モード」検査とポート計画用）
    [ValidateSet('Single', 'Aggregate', 'MultiConn', 'Both')]
    [string]$Mode = 'Both',

    # verify-bandwidth.ps1 -Reverse（download 方向）を計画しているか
    [switch]$Reverse,

    # 無線アダプターも候補に含める（verify-bandwidth.ps1 -IncludeWifi と同じ意味）
    [switch]$IncludeWifi,

    # 到達性 probe をスキップ（スキップした probe は BLOCKED として報告）
    [switch]$SkipReachability,

    # 到達性 probe のタイムアウト（秒）
    [ValidateRange(1, 30)]
    [int]$ProbeTimeoutSec = 3,

    # 成果物ディレクトリの書き込み可能性 probe（一時ファイル作成と削除）をスキップ
    [switch]$SkipWriteProbe,

    # MSI（VELOCIX-*-x64.msi）の探索ルート（既定: カレントディレクトリ）
    [string]$MsiSearchRoot = '.',

    # 成果物ディレクトリのルート（既定: <リポジトリルート>/artifacts — runbook §7.1）
    [AllowNull()][string]$ArtifactRoot,

    # リポジトリルート（既定: このスクリプトの親の親）
    [AllowNull()][string]$RepoRoot,

    # JSON レポートの保存先（省略時は保存しない — コンソール出力のみ）
    [AllowNull()][string]$ReportPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixPreflight.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not $ArtifactRoot) { $ArtifactRoot = Join-Path $RepoRoot 'artifacts' }

$script:IsWindowsPlatform = if ($null -ne $IsWindows) { [bool]$IsWindows } else { $env:OS -eq 'Windows_NT' }

# ===========================================================================
# 事実の収集（すべて読み取り。失敗は例外ではなく BLOCKED 側の事実として渡す）
# ===========================================================================

function Get-PreflightFacts {
    $facts = @{}
    $facts['IsWindows'] = $script:IsWindowsPlatform

    # --- 管理者権限（Windows のみ） ---
    $isAdmin = $null
    if ($script:IsWindowsPlatform) {
        try {
            $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
            $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
            $isAdmin = $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
        }
        catch { $isAdmin = $null }
    }
    $facts['IsAdmin'] = $isAdmin

    # --- NIC 候補（Windows のみ・verify-bandwidth.ps1 の候補判定と同一の除外ロジック） ---
    $nicCandidates = $null
    $nicQueryError = $null
    $foundNics = [System.Collections.Generic.List[object]]::new()
    if ($script:IsWindowsPlatform) {
        try {
            if (-not (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue)) {
                $nicQueryError = 'Get-NetAdapter が見つからない（NetAdapter モジュールが必要）'
            }
            else {
                $all = @(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' })
                foreach ($a in $all) {
                    $ipv4 = $null
                    try {
                        $ipv4Obj = Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction Stop |
                            Where-Object { $_.IPAddress -notlike '169.254.*' } | Select-Object -First 1
                        if ($ipv4Obj) { $ipv4 = $ipv4Obj.IPAddress }
                    }
                    catch { $ipv4 = $null }
                    $reason = Get-AdapterExclusionReason -Name $a.Name -Description $a.InterfaceDescription `
                        -Virtual $a.Virtual -PhysicalMediaType $a.PhysicalMediaType `
                        -IncludeWifi ([bool]$IncludeWifi) -Status $a.Status -IPv4 $ipv4
                    if (-not $reason) {
                        $linkMbps = 0
                        try { $linkMbps = Convert-LinkSpeedToMbps -LinkSpeed $a.LinkSpeed } catch { $linkMbps = 0 }
                        $foundNics.Add([PSCustomObject]@{
                                Name          = $a.Name
                                IfIndex       = $a.ifIndex
                                IPv4          = $ipv4
                                LinkSpeedMbps = $linkMbps
                            })
                    }
                }
                $nicCandidates = $foundNics.ToArray()
            }
        }
        catch {
            $nicCandidates = $null
            $nicQueryError = $_.Exception.Message
        }
    }
    $facts['NicCandidates'] = $nicCandidates
    $facts['NicQueryError'] = $nicQueryError

    # --- iperf3 実行ファイル ---
    $iperf3Found = $null
    try {
        if ($Iperf3Path -match '[\\/]') {
            $iperf3Found = Test-Path -LiteralPath $Iperf3Path -PathType Leaf
        }
        else {
            $iperf3Found = [bool](Get-Command $Iperf3Path -ErrorAction SilentlyContinue)
        }
    }
    catch { $iperf3Found = $false }
    $facts['Iperf3Found'] = $iperf3Found
    $facts['Iperf3Path'] = $Iperf3Path

    # --- multilan CLI ---
    $cliFound = $null
    $cliPathOut = $null
    try {
        if ($CliPath) {
            $cliPathOut = $CliPath
            $cliFound = Test-Path -LiteralPath $CliPath -PathType Leaf
        }
        else {
            $exeName = if ($script:IsWindowsPlatform) { 'multilan.exe' } else { 'multilan' }
            $candidate = Join-Path $RepoRoot (Join-Path 'src/MultiLAN.Cli/bin/Release/net10.0' $exeName)
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $cliFound = $true
                $cliPathOut = $candidate
            }
            else {
                $cmd = Get-Command multilan -ErrorAction SilentlyContinue
                if ($cmd) { $cliFound = $true; $cliPathOut = $cmd.Source }
                else { $cliFound = $false; $cliPathOut = $candidate }
            }
        }
    }
    catch { $cliFound = $false }
    $facts['CliFound'] = $cliFound
    $facts['CliPath'] = $cliPathOut

    # --- 測定先 ---
    $facts['ServerIp'] = $ServerIp
    $facts['ServerPort'] = $ServerPort
    $facts['SinkPort'] = $SinkPort

    # --- .NET 10 ランタイム（dotnet --list-runtimes は読み取り） ---
    $dotNet10 = $null
    try {
        $dotnetCmd = Get-Command dotnet -ErrorAction Stop
        $runtimes = @(& $dotnetCmd.Source --list-runtimes 2>$null)
        # G2/B は framework-dependent: NETCore.App と WindowsDesktop.App（GUI）の 10.x
        $hasCore = [bool]($runtimes | Where-Object { $_ -match 'Microsoft\.NETCore\.App 10\.' })
        $hasDesktop = $null -eq ($runtimes | Where-Object { $_ -match 'Microsoft\.WindowsDesktop\.App' }) -or
            [bool]($runtimes | Where-Object { $_ -match 'Microsoft\.WindowsDesktop\.App 10\.' })
        # WindowsDesktop.App は Windows 実機の GUI に必要。非 Windows での検出は
        # G2/B の評価に使うものではないが、値としては正直に報告する。
        $dotNet10 = ($hasCore -and $hasDesktop)
    }
    catch { $dotNet10 = $null }
    $facts['DotNet10Runtime'] = $dotNet10

    # --- MSI 探索 ---
    $msiPaths = $null
    try {
        if (Test-Path -LiteralPath $MsiSearchRoot) {
            $msiPaths = @(Get-ChildItem -LiteralPath $MsiSearchRoot -Filter 'VELOCIX-*-x64.msi' -File -ErrorAction Stop |
                    ForEach-Object { $_.FullName })
        }
    }
    catch { $msiPaths = $null }
    $facts['MsiPaths'] = $msiPaths

    # --- SCM サービス登録（Windows のみ） ---
    $serviceRegistered = $null
    $serviceStatus = $null
    if ($script:IsWindowsPlatform) {
        try {
            $svc = Get-Service -Name 'MultiLAN' -ErrorAction Stop
            $serviceRegistered = $true
            $serviceStatus = [string]$svc.Status
        }
        catch [System.Exception] {
            # ServiceNotFound は「未登録」として確定（BLOCKED ではない）
            if ($_.Exception.Message -match 'cannot find any status|見つかりません|No matching services') {
                $serviceRegistered = $false
            }
            else {
                $serviceRegistered = $null
            }
        }
    }
    $facts['ServiceRegistered'] = $serviceRegistered
    $facts['ServiceStatus'] = $serviceStatus

    # --- Tailscale（Windows のみ・アダプター Up で判定 — 読み取り） ---
    $tailscaleUp = $null
    if ($script:IsWindowsPlatform) {
        try {
            if (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue) {
                $tailscaleUp = [bool](@(Get-NetAdapter |
                        Where-Object { $_.Name -match 'Tailscale' -and $_.Status -eq 'Up' }).Count -gt 0)
            }
        }
        catch { $tailscaleUp = $null }
    }
    $facts['TailscaleUp'] = $tailscaleUp

    # --- 到達性 probe（明示指定した測定先への単一 TCP 接続のみ） ---
    $probes = $null
    $gatesNow = @(Get-PreflightScopeGates -Scope $Scope)
    $isM1 = ($gatesNow -contains 'M1-download') -or ($gatesNow -contains 'M1-iperf3')
    if ($isM1 -and $ServerIp) {
        $probes = [System.Collections.Generic.List[object]]::new()
        # 判定側（New-PreflightReport）と同じポート計画を使う（候補数が不明なら 1 ポートのみ）
        $knownNicCount = if ($null -ne $nicCandidates) { @($nicCandidates).Count } else { 0 }
        $plan = Get-PreflightPortPlan -ServerPort $ServerPort -SinkPort $SinkPort -NicCount $knownNicCount -Mode $Mode

        # 範囲超過の計画は実測側が拒否する。接続せず、判定側が設定エラーとして報告する。
        if (($gatesNow -contains 'M1-iperf3') -and -not $plan.RangeExceeded) {
            $nicCount = $plan.Iperf3Ports.Count
            for ($i = 0; $i -lt $nicCount; $i++) {
                $port = $plan.Iperf3Ports[$i]
                $label = if ($nicCount -gt 1) { "iperf3 サーバー (NIC $i ・ポート $port)" } else { "iperf3 サーバー (ポート $port)" }
                $probes.Add((New-PreflightProbe -ServerIp $ServerIp -Port $port -Label $label `
                        -Remediation "サーバー側で iperf3 -s -p $port を起動する（Aggregate / Both は NIC 数ぶん別ポート — runbook §4.1）" `
                        -Skip:([bool]$SkipReachability) -TimeoutSec $ProbeTimeoutSec))
            }
            # MultiConn 用シンク（T2b は M1 ゲート必須 — F2）
            $probes.Add((New-PreflightProbe -ServerIp $ServerIp -Port $SinkPort -Label "MultiConn シンク (ポート $SinkPort)" `
                    -Remediation "サーバー側で MultiConn 用シンクを起動する: verify-bandwidth.ps1 -Sink -ListenPort $SinkPort（ファイアウォール例外が必要 — runbook §4.1）" `
                    -Skip:([bool]$SkipReachability) -TimeoutSec $ProbeTimeoutSec))
        }
        if ($gatesNow -contains 'M1-download') {
            $probes.Add((New-PreflightProbe -ServerIp $ServerIp -Port $ServerPort -Label 'download 測定先 (multilan source)' `
                    -Remediation "受信側マシンで multilan source --port $ServerPort を起動する（runbook §3.1）" `
                    -Skip:([bool]$SkipReachability) -TimeoutSec $ProbeTimeoutSec))
        }
    }
    $facts['ReachabilityProbes'] = if ($null -ne $probes -and $probes.Count -gt 0) { @($probes) } else { $null }

    # --- 成果物ディレクトリ（スコープ内のゲートのみ・読み取り + 任意の書き込み probe） ---
    $dirMap = [ordered]@{
        'M1-download' = Join-Path $ArtifactRoot 'm1-download'
        'M1-iperf3'   = $ArtifactRoot
        'G2'          = Join-Path $ArtifactRoot 'g2'
        'B1-B8'       = Join-Path $ArtifactRoot 'longrun'
    }
    $dirs = [System.Collections.Generic.List[object]]::new()
    foreach ($gateTag in $gatesNow) {
        $path = $dirMap[$gateTag]
        $exists = Test-Path -LiteralPath $path -PathType Container
        $writable = $null
        if ($exists) {
            $writable = Test-PreflightDirectoryWrite -Path $path -SkipWriteProbe:$SkipWriteProbe
        }
        $dirs.Add([PSCustomObject]@{ Gate = $gateTag; Path = $path; Exists = $exists; Writable = $writable })
    }
    $facts['ArtifactDirs'] = @($dirs)

    return $facts
}

# 到達性 probe（単一 TCP 接続・タイムアウト付き・即閉じる）。
# トラフィック生成ではない（iperf3 の制御接続 1 本を即切断するのと同じ形状）。
function New-PreflightProbe {
    param(
        [Parameter(Mandatory = $true)][string]$ServerIp,
        [Parameter(Mandatory = $true)][int]$Port,
        [Parameter(Mandatory = $true)][string]$Label,
        [AllowEmptyString()][string]$Remediation = '',
        [bool]$Skip = $false,
        [int]$TimeoutSec = 3
    )
    if ($Skip) {
        return [PSCustomObject]@{
            Label = $Label; Host = $ServerIp; Port = $Port
            Ok = $false; Skipped = $true; Error = $null; Remediation = $Remediation
        }
    }
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $task = $client.ConnectAsync($ServerIp, $Port)
        if ($task.Wait([TimeSpan]::FromSeconds($TimeoutSec))) {
            if ($client.Connected) {
                return [PSCustomObject]@{
                    Label = $Label; Host = $ServerIp; Port = $Port
                    Ok = $true; Skipped = $false; Error = $null; Remediation = $Remediation
                }
            }
            return [PSCustomObject]@{
                Label = $Label; Host = $ServerIp; Port = $Port
                Ok = $false; Skipped = $false; Error = '接続が確立しなかった'; Remediation = $Remediation
            }
        }
        return [PSCustomObject]@{
            Label = $Label; Host = $ServerIp; Port = $Port
            Ok = $false; Skipped = $false; Error = "タイムアウト（${TimeoutSec} 秒）"; Remediation = $Remediation
        }
    }
    catch {
        $msg = $_.Exception.Message
        if ($_.Exception.InnerException) { $msg = $_.Exception.InnerException.Message }
        return [PSCustomObject]@{
            Label = $Label; Host = $ServerIp; Port = $Port
            Ok = $false; Skipped = $false; Error = $msg; Remediation = $Remediation
        }
    }
    finally {
        $client.Dispose()
    }
}

# ===========================================================================
# 実行: 事実収集 → 判定（純粋関数）→ 表示 → 終了コード
# ===========================================================================

Write-Host '=== VELOCIX 受入 Preflight（読み取り専用診断・VELO-78） ===' -ForegroundColor Cyan
Write-Host ("Scope: {0} / Mode: {1}{2} / 測定先: {3} / RepoRoot: {4}" -f `
        $Scope, $Mode, $(if ($Reverse) { ' -Reverse' } else { '' }),
        $(if ($ServerIp) { $ServerIp } else { '<未指定>' }), $RepoRoot)
Write-Host '判定は「実行の準備が整ったか」であり、ゲート自体の PASS ではない。' -ForegroundColor Yellow

$facts = Get-PreflightFacts
$report = New-PreflightReport -Scope $Scope -Facts $facts -Mode $Mode -Reverse ([bool]$Reverse)

# --- 表示（ゲート順にグループ化） ---
$gateOrder = @('M1-download', 'M1-iperf3', 'M1', 'G2', 'B1-B8')
foreach ($gateTag in $gateOrder) {
    $group = @($report.Checks | Where-Object { $_.Gate -eq $gateTag })
    if ($group.Count -eq 0) { continue }
    Write-Host ''
    Write-Host "--- [$gateTag] ---" -ForegroundColor Cyan
    foreach ($chk in $group) {
        $color = switch ($chk.Result) { 'PASS' { 'Green' } 'FAIL' { 'Red' } 'BLOCKED' { 'Yellow' } }
        Write-Host ("  [{0}] {1}" -f $chk.Result, $chk.Item) -ForegroundColor $color
        if ($chk.Detail) { Write-Host "       $($chk.Detail)" }
        if ($chk.Result -ne 'PASS' -and $chk.Remediation) {
            Write-Host "       → 修正/解除: $($chk.Remediation)" -ForegroundColor DarkGray
        }
    }
}

Write-Host ''
Write-Host '=== サマリー ===' -ForegroundColor Cyan
Write-Host ("  PASS {0} / FAIL {1} / BLOCKED {2}  → 判定: {3}（終了コード {4}）" -f `
        $report.Counts.PASS, $report.Counts.FAIL, $report.Counts.BLOCKED, $report.Verdict, $report.ExitCode)
switch ($report.ExitCode) {
    0 { Write-Host '=> スコープ内ゲート実行の準備が整っています（各ゲート手順は runbook §2〜§6）。' -ForegroundColor Green }
    1 { Write-Host '=> FAIL 項目を修正（上の「修正/解除」行）してからゲートを実施してください。' -ForegroundColor Red }
    2 { Write-Host '=> BLOCKED 項目の解除条件（上の「修正/解除」行）が揃うまで完全評価はできません。' -ForegroundColor Yellow }
}

# --- 任意の JSON レポート保存 ---
if ($ReportPath) {
    $reportDir = Split-Path -Parent $ReportPath
    if ($reportDir -and -not (Test-Path -LiteralPath $reportDir)) {
        New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
    Write-Host ''
    Write-Host "JSON: $ReportPath"
}

exit $report.ExitCode
