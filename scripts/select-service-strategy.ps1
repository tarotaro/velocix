<#
.SYNOPSIS
    VELOCIX — サービスの分散方式を表示・保存する（VELO-294）

.DESCRIPTION
    起動中のサービスに名前パイプで問い合わせる。設定ファイルを書くのはサービスだけで、
    このスクリプトはファイルに触れない。管理者権限は不要。

    -Strategy を省略すると、使用中の方式と保存済みの方式を表示するだけで何も変更しない。
    指定すると確認のうえ保存する。保存した方式は次回のサービス起動から使われ、それまでは
    使用中の方式も既存の接続も変わらない。サービスの再起動は行わない。

.PARAMETER Strategy
    RoundRobin / WeightedByLinkSpeed / LeastConnections / Adaptive

.PARAMETER PipeName
    サービスのパイプ名（既定: MultiLAN.Ipc.v1）。

.EXAMPLE
    ./scripts/select-service-strategy.ps1
    ./scripts/select-service-strategy.ps1 -Strategy WeightedByLinkSpeed

.NOTES
    終了コード: 0 = 表示・保存した、または確認で取り消した / 1 = 失敗（何も変更していない）/
    2 = 保存を要求したが結果を確認できない（保存済みのことがある。-Strategy なしで実行して確認する）。
    エンコーディング: UTF-8 (BOM 付き) / LF（Windows PowerShell 5.1 のため）。
#>

[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [ValidateSet('RoundRobin', 'WeightedByLinkSpeed', 'LeastConnections', 'Adaptive')]
    [string]$Strategy,

    [string]$PipeName = 'MultiLAN.Ipc.v1'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib/VelocixIpc.ps1')

function Show-Strategy($State) {
    Write-Output "使用中の方式: $($State.active)"
    if ($State.saved) { Write-Output "保存済みの方式: $($State.saved)" }
    else { Write-Output '保存済みの方式: なし' }
    if ($State.restartRequired) { Write-Output '保存済みの方式は、次回のサービス起動から使われます。' }
    if (-not $State.isPersistent) { Write-Output 'このサービスには設定ファイルがないため、方式を保存できません（コンソールモード）。' }
    if ($State.detail) { Write-Output "注意: $($State.detail)" }
}

$requested = $false
try {
    $state = (Invoke-VelocixIpcMethods -PipeName $PipeName -Methods 'engine.strategy' -ConnectTimeoutMs 5000).'engine.strategy'
    if ($Strategy -and $PSCmdlet.ShouldProcess('VELOCIX サービス', "分散方式 $Strategy を保存（次回のサービス起動から使用）")) {
        $change = @{ strategy = $Strategy; baseRevision = $state.revision; userConsent = $true }
        $requested = $true
        $state = (Invoke-VelocixIpcMethods -PipeName $PipeName -Methods 'engine.strategy.set' -ConnectTimeoutMs 5000 `
                -Parameters @{ 'engine.strategy.set' = $change }).'engine.strategy.set'
    }
    Show-Strategy $state
    exit 0
}
catch {
    # サービスは保存を終えてから応答する。拒否と分かる応答以外（切断・タイムアウト・InternalError）では、
    # 保存済みかどうかは分からない。
    $refused = 'IPC エラー \(engine\.strategy\.set\): (UnknownMethod|ProtocolMismatch|InvalidRequest|PayloadTooLarge|ConsentRequired|InvalidParams|Conflict|OperationFailed)$'
    if ($requested -and $_.Exception.Message -notmatch $refused) {
        [Console]::Error.WriteLine("結果を確認できません（保存済みのことがあります）: $($_.Exception.Message)")
        [Console]::Error.WriteLine("保存済みの方式を確認してください: ./scripts/select-service-strategy.ps1 -PipeName $PipeName")
        exit 2
    }
    $reason = switch -Regex ($_.Exception.Message) {
        ': UnknownMethod$' { 'このサービスは分散方式の保存に対応していません（古いバージョン）。'; break }
        ': Conflict$' { '別のクライアントが先に方式を変更したか、サービスが再起動しました。現在の設定を確認してから、もう一度実行してください。'; break }
        ': OperationFailed$' { '保存できませんでした。サービスのログを確認してください（コンソールモードでは EngineStrategyFile の指定が必要です）。'; break }
        default { $_ }
    }
    [Console]::Error.WriteLine("失敗（何も変更していません）: $reason")
    exit 1
}
