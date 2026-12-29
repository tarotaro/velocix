<#
.SYNOPSIS
    VELOCIX — B3 の復帰時間（再起動操作 → 最初の Running 復帰）を測定・判定する（VELO-101）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md §6.1 の必須判定。観測ハーネス（observe-longrun.ps1）の
    10 秒間隔のサンプルでは復帰期限の超過を検出しきれないため、別に測定する。

    測定区間: -OperatedAtUtc（停止操作 / 強制終了を実行する直前の UTC 時刻）から、
    再起動後のサービスの復帰を最初に確認した時刻まで。復帰 = 次の両方を満たすこと:
      - IPC status の state が Running で、uptimeSeconds が操作後の経過時間以下
        （再起動前のインスタンスの応答を復帰と数えない）
      - Windows では、SCM の状態も Running で、pid が -PreviousPid と異なる
    期限: B3-a = 30 秒 / B3-b = 90 秒（暫定基準 — Windows 実機での妥当性は未確認）。
    期限を超えても -GiveUpSec までは測定を続け、実際の復帰時間を記録して FAIL にする。

    ポーリングのため、測定値は実際より最大で 1 回分のポーリング時間だけ長くなり得る
    （短くはならない）。

    読み取り専用: サービスの停止・開始・設定変更は行わない（操作は担当者が行う）。
    管理者権限は不要。

.PARAMETER Scenario
    B3-a（sc.exe stop → start）または B3-b（強制終了 → SCM 復旧）。

.PARAMETER OperatedAtUtc
    停止操作 / 強制終了を実行する直前の時刻（[DateTime]::UtcNow で記録したもの）。

.PARAMETER PreviousPid
    操作前のサービスの pid。

.PARAMETER StoppedAtUtc / StartedAtUtc
    B3-a の停止完了・開始要求の時刻（任意・記録のみ。判定には使わない）。

.PARAMETER GiveUpSec
    操作時刻からの測定打ち切り（秒・既定 180）。

.EXAMPLE
    # B3-b（操作を含む全手順は docs/ACCEPTANCE_RUNBOOK.md §6.1）:
    ./scripts/measure-restart-recovery.ps1 -Scenario B3-b -OperatedAtUtc $op -PreviousPid $oldPid

.NOTES
    終了コード: 0 = 期限内に復帰 / 1 = 期限超過または復帰未確認。
    成果物: <OutputDir>/restart_recovery_<シナリオ>_<stamp>.json
            （同名のファイルがあれば書き換えず、<stamp> の後に _2, _3, ... を付けて保存する）
    Windows 実機では未実行（macOS のコンソールモードのみ。SCM の経路は未検証）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('B3-a', 'B3-b')]
    [string]$Scenario,

    [Parameter(Mandatory = $true)]
    [DateTime]$OperatedAtUtc,

    [Parameter(Mandatory = $true)]
    [ValidateRange(1, 2147483647)]
    [int]$PreviousPid,

    [Nullable[DateTime]]$StoppedAtUtc,
    [Nullable[DateTime]]$StartedAtUtc,

    [ValidateRange(91, 3600)]
    [int]$GiveUpSec = 180,

    [string]$ServiceName = 'MultiLAN',
    [string]$PipeName = 'MultiLAN.Ipc.v1',
    [string]$OutputDir = '.\artifacts\longrun'
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixIpc.ps1')

$onWindows = if ($null -ne $IsWindows) { [bool]$IsWindows } else { $env:OS -eq 'Windows_NT' }
$operated = $OperatedAtUtc.ToUniversalTime()
if ($operated -gt [DateTime]::UtcNow) { throw "-OperatedAtUtc が未来の時刻です: $(Format-LongRunUtc $operated)" }

$scmRunningAt = $null
$ipcRunningAt = $null
$recoveredAt = $null
$lastError = $null

while (([DateTime]::UtcNow - $operated).TotalSeconds -lt $GiveUpSec) {
    if ($onWindows -and $null -eq $scmRunningAt) {
        $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
        if ($svc -and $svc.State -eq 'Running' -and $svc.ProcessId -gt 0 -and $svc.ProcessId -ne $PreviousPid) {
            $scmRunningAt = [DateTime]::UtcNow
        }
    }
    if ($null -eq $ipcRunningAt) {
        try {
            $status = (Invoke-VelocixIpcMethods -PipeName $PipeName -Methods @('status') `
                    -ConnectTimeoutMs 500 -ReadTimeoutMs 2000 -PreserveStatusUptimeText)['status']
            $now = [DateTime]::UtcNow
            if (Test-RestartedInstanceRunning -State $status.state -UptimeSeconds $status.uptimeSeconds `
                    -SecondsSinceOperation ($now - $operated).TotalSeconds) {
                $ipcRunningAt = $now
            }
        }
        catch { $lastError = $_.Exception.Message }
    }
    if ($null -ne $ipcRunningAt -and ((-not $onWindows) -or $null -ne $scmRunningAt)) {
        $recoveredAt = if ($null -ne $scmRunningAt -and $scmRunningAt -gt $ipcRunningAt) { $scmRunningAt } else { $ipcRunningAt }
        break
    }
    Start-Sleep -Milliseconds 250
}

$elapsed = if ($null -ne $recoveredAt) { ($recoveredAt - $operated).TotalSeconds } else { $null }
$result = Get-RestartRecoveryVerdict -Scenario $Scenario -ElapsedSec $elapsed

function Format-OptionalUtc($Value) {
    if ($null -eq $Value) { return $null }
    return (Format-LongRunUtc ([DateTime]$Value).ToUniversalTime())
}

$report = [PSCustomObject]@{
    Scenario         = $Scenario
    Verdict          = $result.Verdict
    ElapsedSec       = $result.ElapsedSec
    LimitSec         = $result.LimitSec
    Detail           = $result.Detail
    OperatedAtUtc    = (Format-OptionalUtc $operated)
    StoppedAtUtc     = (Format-OptionalUtc $StoppedAtUtc)
    StartedAtUtc     = (Format-OptionalUtc $StartedAtUtc)
    ScmRunningAtUtc  = (Format-OptionalUtc $scmRunningAt)
    IpcRunningAtUtc  = (Format-OptionalUtc $ipcRunningAt)
    RecoveredAtUtc   = (Format-OptionalUtc $recoveredAt)
    ScmChecked       = $onWindows
    PreviousPid      = $PreviousPid
    GiveUpSec        = $GiveUpSec
    LastIpcError     = $lastError
    Caveat           = '期限（B3-a 30 秒 / B3-b 90 秒）は暫定基準であり、Windows 実機での妥当性は未確認。ScmChecked=false の結果は B3 の証跡にならない。'
}

if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
$path = Save-RestartRecoveryReport -Json ($report | ConvertTo-Json) -OutputDir $OutputDir `
    -Scenario $Scenario -Stamp (Get-Date -Format 'yyyyMMdd-HHmmss')

Write-Host "[$($result.Verdict)] $Scenario — $($result.Detail)"
Write-Host "JSON: $path"
if ($result.Verdict -ne 'PASS') { exit 1 }
exit 0
