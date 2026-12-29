<#
.SYNOPSIS
    VELOCIX — Phase 7 長時間観測ハーネス: サービスの IPC サンプリング + 異常検出 + 永続化（VELO-16）

.DESCRIPTION
    MultiLAN.Service（コンソールモードまたは SCM 登録済みサービス）を
    **読み取り専用**で観測するハーネス。IPC（status / nics / statistics —
    Phase 4 の読み取り専用メソッドのみ）を周期サンプリングし、
    サービス状態遷移・uptime/統計リセット・IPC gap・NIC 健康状態変化・
    プロセス生死・メモリ傾向をイベント化して JSON/CSV/JSONL に永続化する。

    2 つのモード:
      - managed（既定）: このスクリプトがサービスを起動して観測する
        （任意 OS で可 — macOS/Linux のコンソールモード + Unix ドメインソケット
        IPC、Windows ではコンソールモードまたは -ServicePath 指定の exe）。
        観測終了後、このスクリプトがプロセスを停止して後始末する。
      - attach（-Attach）: すでに起動中のサービスに接続して観測する
        （Windows の SCM サービスや別ターミナルのコンソールモード）。
        -ServicePid を指定するとプロセス生死とメモリも追跡する
        （再起動シナリオ: サービスの再起動中に観測を継続し、
         uptime-reset / ipc-gap イベントと復旧を確認する — -ExpectRestart と併用）。

    判定（docs/BUILD_GUIDE.md セクション 11.5 の観測仕様）:
      PASS — 全チェック充足（有効サンプルあり・IPC 可用性・Error 状態なし・
             予期しない再起動なし・再起動シナリオ（-ExpectRestart）は再起動が
             観測されている・観測時間が下限以上・時刻単調・パースエラーなし・
             managed 終了コード 0）
      FAIL — いずれかのチェック不足（理由は Checks / Notes に列挙）
      偽 PASS 防止（VELO-97）:
      - -ExpectRestart 指定時に再起動（uptime-reset）の観測 0 件は FAIL —
        実施されていない再起動シナリオを PASS にしない（B3）。
      - IPC 成功 0 件のとき、Error 状態 / 再起動 / 時刻単調のチェックは
        「未観測」を充足と扱わない（Pass=false）。
      - 観測時間は「max(要求時間 / 2, 要求時間 - max(2 x サンプリング間隔,
        120 秒))」以上が必要（大幅不足を PASS にしない。/2 の下限は
        VELO-97 レビュー修正 — 要求時間 120 秒以下でも下限が効く）。
      - サービスが観測の完走前に終了した場合（EarlyServiceExit）は終了
        コード 0 でも FAIL — 打ち切り観測を完全な観測として PASS にしない
        （VELO-97 レビュー修正）。
      ※ 短時間観測の PASS は「観測パイプラインとサービスライフサイクルが
        当該時間帯に健全だったこと」であり、5〜24 時間の長時間安定性の
        証明ではない（実機ゲートは別途 — セクション 11.4）。

    二重計上防止（セクション 11.5 の規則 R1–R6 を実装）:
      - イベント/デルタは隣接サンプルペアからのみ算出（各遷移 1 回記録）。
      - 統計リセット / IPC gap を挟むインターバルはスループット統計から除外
        （行は Valid=false / Note 付きで intervals CSV に残す — 静かに消さない）。
      - 要約はインターバル速率の合計を出さない（平均・中央値・最大のみ）。
      - uptime / 統計のリセットは負のデルタではなくイベントとして記録。

    安全上の注意:
      - 読み取り専用。IPC は Phase 4 の読み取り専用メソッド（status/nics/
        statistics）のみを使用する。ネットワーク設定変更・ドライバー・
        管理者権限・TRAFFIC 生成なし（サービス自体がトラフィックを誘導しない
        Phase 4 であるため、本ハーネスはトラフィックを生成しない）。
      - managed モードの終了時停止は Windows では Stop-Process（強制終了）
        であり、Graceful 停止（Ctrl+C / sc stop）の検証は別シナリオ
        （セクション 11.7 の手順 4）。Unix では SIGTERM（Graceful）。
      - 同一パイプ名で複数サービスを同時起動しないこと
        （Unix ドメインソケット / 名前パイプは 1 名 = 1 リッスン）。

    成果物（-OutputDir、既定 .\artifacts\longrun）:
      - longrun_samples_<stamp>.jsonl  — サンプル原件（1 行 = 1 サンプル・追記専用）
      - longrun_events_<stamp>.csv     — イベント 1 行 = 1 イベント（Index+Type 一意）
      - longrun_intervals_<stamp>.csv  — インターバルスループット（監査用・無効行含む）
      - longrun_summary_<stamp>.json   — パラメータ・要約・判定・ログエビデンス
      - service_log_<stamp>.log / _err — サービスの stdout/stderr（managed モードのみ）
      一式は観測の開始前に空ファイルとして確保する（VELO-156）。同じ <stamp> のファイルが
      1 つでもあれば書き換えず、一式すべての <stamp> の後に _2, _3, ... を付ける。
      途中で中断した回には 0 バイトのファイルが残る（判定なし — 完了した観測ではない）。

    既知の制限（誠実な報告）:
      - このスクリプト自体の Windows 実機実行は未検証（macOS 上の実行走査のみ。
        ロジックは scripts/tests/Test-VelocixLongRun.ps1 で合成データ検証済み）。
      - NIC カウンタ（Get-NetAdapterStatistics）サンプリングは含まない
        （Windows 固有情報。実送出 NIC の検証は accept-physical-nics.ps1 の役割）。
      - スループットはアプリレベル（エンジンの総送信バイト）。Phase 4 サービスは
        トラフィックを誘導しないため、既定の長時間観測では统计はゼロのままで
        正常（ライフサイクル・健康状態・IPC の観測が目的）。
      - Unix で attach するサービスと別 TMPDIR の場合、.NET の名前パイプ →
        Unix ドメインソケット写像先が異なり接続できない
        （同一環境からの起動なら一致する）。

.PARAMETER DurationSec
    観測時間（秒・既定 300）。5〜24 時間の長時間運転は実機ゲートで指定する。

.PARAMETER SampleIntervalSec
    サンプリング間隔（秒・既定 10）。

.PARAMETER PipeName
    IPC パイプ名（既定 MultiLAN.Ipc.v1 = IpcProtocol.DefaultPipeName）。
    サービス側の変更（appsettings の PipeName）と一致させること。

.PARAMETER Attach
    起動中のサービスに接続して観測する（managed 起動をスキップ）。

.PARAMETER ServicePid
    attach モードで追跡するサービスプロセス ID（任意。指定時は
    プロセス生死とメモリ使用量もサンプリングする）。

.PARAMETER ServicePath
    managed モードのサービスバイナリ（.dll → dotnet 起動 / .exe → 直接起動）。
    省略時はリポジトリの src/MultiLAN.Service をビルドして使用。

.PARAMETER RepoRoot / SkipBuild
    リポジトリルート（既定は本スクリプトの親ディレクトリ）/ ビルド省略。

.PARAMETER ExpectRestart
    再起動シナリオ検証中: uptime-reset と Stopping/Stopped 状態を
    予期イベント（Info）として扱い、判定 FAIL にしない。

.PARAMETER MinAvailabilityPercent
    IPC 可用性の下限（%・既定 99）。-ExpectRestart を指定しても再起動中の失敗サンプルは
    可用性から除外されないため、再起動シナリオでは下限を明示する（runbook §6.1）。

.PARAMETER MaxMemoryGrowthMBPerHour
    ワーキングセット増加のしきい値（MB/h・既定 0 = 報告のみ・FAIL にしない）。
    超過は注記のみ（GC 影響を含むヒューリスティックのため）。

.PARAMETER ConnectTimeoutMs / StartupTimeoutSec / OutputDir
    IPC 接続タイムアウト（既定 5000）/ 起動待ち上限（既定 30）/ 成果物ディレクトリ。

.PARAMETER IpcReadTimeoutMs
    IPC 読み取り/書き込みタイムアウト（ms・既定 15000・VELO-74）。
    NamedPipeClientStream の読みは元来無期限ブロックし、稀なパイプ再生成
    ウィンドウでハーネス自体が無期限ハングし得た（VELO-72 所見 F4 —
    付録E.2）。2 回目レビュー（VELO-75）では書き込みもバウンドした
    （Windows では相手 accept 時の同期 Write が無期限ブロックし得る —
    Qwen4-win probe 実測）。本パラメータは lib/VelocixIpc.ps1 の有限
    タイムアウト読み**と書き込みの両方**に渡り、期限到達時は「パイプ名・
    メソッド・バイト数内訳」付きの明確な失敗としてサンプルの ipcError に
    記録され観測は続く（無期限ハングにはならない）。

.EXAMPLE
    # 任意 OS での smoke 観測（5 分・10 秒間隔・サービスを自動起動）:
    ./scripts/observe-longrun.ps1

.EXAMPLE
    # Windows: SCM 登録済みサービスにアタッチして 1 時間観測:
    # （pid は Get-CimInstance で取得する — Get-Service の ServiceController に
    #   は PID プロパティがなく、(Get-Service MultiLAN).PID は $null になる。
    #   -ServicePid は ValidateRange(1, …) のため $null / 0 を渡すと引数エラー
    #   で開始できない（fail-fast）。サービス停止中は ProcessId も 0 なので
    #   同じく引数エラー — 観測前にサービスが起動していること: VELO-97）
    ./scripts/observe-longrun.ps1 -Attach `
        -ServicePid (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId `
        -DurationSec 3600

.EXAMPLE
    # 再起動シナリオ（B3-a: 別ターミナル/管理者で sc.exe stop → sc.exe start する間観測を継続。
    # 下限の根拠と B3-b の値は docs/ACCEPTANCE_RUNBOOK.md §6.1）:
    ./scripts/observe-longrun.ps1 -Attach -ServicePid 4321 -DurationSec 600 -SampleIntervalSec 10 `
        -ExpectRestart -MinAvailabilityPercent 93

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-17 (VELO-16)
    必要環境: PowerShell 5.1 以上（7 推奨）、managed モードでは .NET SDK または
      -ServicePath 指定のビルド済みバイナリ。attach モードでは OS 中立。
    このスクリプトは macOS 環境で作成（Windows 実機未実行 — 誠実な報告:
    未検証）。ロジック部分の静的検証は scripts/tests/Test-VelocixLongRun.ps1
    （解析ロジック）と scripts/tests/Test-VelocixIpc.ps1（IPC クライアント +
    VELO-74 の読み取りタイムアウト・クロスプラットフォーム）、
    構文チェックは scripts/build.ps1（CI 含む）で実施。
    実機ゲート手順全体は docs/BUILD_GUIDE.md セクション 11。
    エンコーディング: UTF-8 (BOM 付き) / LF — VELO-123: 日本語 Windows PowerShell 5.1 は BOM なしファイルを ANSI (CP932) として解析し構文エラーになるため BOM 必須（scripts/tests/Test-LongRunPs51Compat.ps1 で検査）。
#>

[CmdletBinding()]
param(
    [ValidateRange(10, 604800)]
    [double]$DurationSec = 300,

    [ValidateRange(1, 3600)]
    [int]$SampleIntervalSec = 10,

    [string]$PipeName = 'MultiLAN.Ipc.v1',

    [switch]$Attach,

    [ValidateRange(1, 2147483647)]
    [int]$ServicePid = 0,

    [string]$ServicePath,

    [string]$RepoRoot,

    [switch]$SkipBuild,

    [switch]$ExpectRestart,

    [ValidateRange(1, 100)]
    [double]$MinAvailabilityPercent = 99,

    [ValidateRange(0, 1000000)]
    [double]$MaxMemoryGrowthMBPerHour = 0,

    [ValidateRange(500, 60000)]
    [int]$ConnectTimeoutMs = 5000,

    # VELO-74（付録E.2-F4）: レスポンス読み取りの有限タイムアウト。
    [ValidateRange(500, 300000)]
    [int]$IpcReadTimeoutMs = 15000,

    [ValidateRange(5, 600)]
    [int]$StartupTimeoutSec = 30,

    [string]$OutputDir = '.\artifacts\longrun'
)

$ErrorActionPreference = 'Stop'

# PS 7.3+: $ErrorActionPreference='Stop' 下でネイティブコマンドの終了コードが
# 例外になる挙動を無効化する（$LASTEXITCODE を自前で判定するため。
# PowerShell 5.1 では未定義の変数に代入するだけで、害はない）。
$PSNativeCommandUseErrorActionPreference = $false

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixLongRunOutput.ps1')
# VELO-74: IPC クライアント（IpcProtocol: 4 バイト LittleEndian 長さ前置 +
# UTF-8 JSON。プロトコルバージョン 1 は IpcProtocol.Version と同期させること —
# 不一致はサーバーが ProtocolMismatch エラーを返し、サンプルの ipcError に
# 明示的に記録される（黙って誤読しない）。）を lib/VelocixIpc.ps1 に抽出。
# レスポンス読みは有限タイムアウト付き（付録E.2-F4 の無期限ハング防止）。
. (Join-Path $PSScriptRoot 'lib/VelocixIpc.ps1')

$script:IsWindowsPlatform = if ($null -ne $IsWindows) { [bool]$IsWindows } else { $env:OS -eq 'Windows_NT' }
$script:IpcRequestId = 0

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }

if ($Attach -and $ServicePath) {
    throw '-Attach モードでは -ServicePath は使えません（起動するサービスがないため）。'
}

# ===========================================================================
# サンプル採取（IPC 3 メソッド + プロセス情報。失敗は例外ではなく
# サンプル内の ipcOk=false / ipcError として記録する — 観測を継続するため）
# ===========================================================================

function Get-LongRunSampleRecord {
    param(
        [int]$Seq,
        [int]$ObservePid
    )

    $record = [PSCustomObject]@{
        seq          = $Seq
        timestampUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
        ipcOk        = $false
        ipcError     = $null
        processAlive = $null
        status       = $null
        statistics   = $null
        nics         = $null
        process      = $null
    }

    if ($ObservePid -gt 0) {
        $gp = Get-Process -Id $ObservePid -ErrorAction SilentlyContinue
        if ($gp) {
            $record.processAlive = $true
            $wsMB = $null
            try {
                if ($gp.PSObject.Properties['WorkingSet64'] -and $gp.WorkingSet64) {
                    $wsMB = [math]::Round([double]$gp.WorkingSet64 / 1MB, 1)
                }
            }
            catch { $wsMB = $null }
            $record.process = [PSCustomObject]@{ pid = $ObservePid; workingSetMB = $wsMB }
        }
        else {
            $record.processAlive = $false
        }
    }

    try {
        $res = Invoke-VelocixIpcMethods -PipeName $PipeName -Methods @('status', 'nics', 'statistics') `
            -ConnectTimeoutMs $ConnectTimeoutMs -ReadTimeoutMs $IpcReadTimeoutMs
        $record.ipcOk = $true
        $record.status = $res['status']
        $record.statistics = $res['statistics']
        if ($res['nics'] -and $res['nics'].PSObject.Properties['nics'] -and $res['nics'].nics) {
            $record.nics = @($res['nics'].nics | ForEach-Object {
                    [PSCustomObject]@{
                        name         = [string]$_.name
                        isCandidate  = if ($_.PSObject.Properties['isCandidate']) { [bool]$_.isCandidate } else { $false }
                        healthState  = if ($_.PSObject.Properties['healthState'] -and $null -ne $_.healthState) { [string]$_.healthState } else { $null }
                        healthReason = if ($_.PSObject.Properties['healthReason'] -and $null -ne $_.healthReason) { [string]$_.healthReason } else { '' }
                    }
                })
        }
        else {
            $record.nics = @()
        }
    }
    catch {
        $record.ipcError = $_.Exception.Message
    }

    return $record
}

# ===========================================================================
# サービスの解決と起動（managed モード）
# ===========================================================================

function Resolve-LongRunService {
    param(
        [string]$ServicePath,
        [string]$RepositoryRoot,
        [switch]$SkipBuild
    )

    if ($ServicePath) {
        if (-not (Test-Path $ServicePath)) {
            throw "サービスバイナリが見つかりません: $ServicePath"
        }
        $ext = [System.IO.Path]::GetExtension($ServicePath).ToLowerInvariant()
        if ($ext -eq '.exe') {
            return @{ Exe = $ServicePath; Arguments = '--console'; Description = $ServicePath }
        }
        if ($ext -eq '.dll') {
            $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
            if (-not $dotnet) { $dotnet = 'dotnet' }
            return @{ Exe = $dotnet; Arguments = ('"{0}" --console' -f $ServicePath); Description = "$dotnet `"$ServicePath`"" }
        }
        throw "-ServicePath は .dll または .exe を指定してください: $ServicePath"
    }

    if (-not $SkipBuild) {
        if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
            throw 'dotnet CLI が見つかりません。-ServicePath でビルド済みバイナリを指定するか、.NET SDK をインストールしてください。'
        }
        $csproj = Join-Path $RepositoryRoot 'src/MultiLAN.Service/MultiLAN.Service.csproj'
        if (-not (Test-Path $csproj)) {
            throw "サービスプロジェクトが見つかりません: $csproj （-RepoRoot を指定してください）"
        }
        Write-Host 'MultiLAN.Service をビルドします (dotnet build -c Release)...'
        & dotnet build $csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw "dotnet build が失敗しました (exit $LASTEXITCODE)" }
    }

    $binDir = Join-Path $RepositoryRoot 'src/MultiLAN.Service/bin/Release'
    if (Test-Path $binDir) {
        $exe = @(Get-ChildItem -Path $binDir -Recurse -Filter 'MultiLAN.Service.exe' -ErrorAction SilentlyContinue |
            Select-Object -First 1)
        if ($exe.Count -gt 0) {
            return @{ Exe = $exe[0].FullName; Arguments = '--console'; Description = $exe[0].FullName }
        }
        $dll = @(Get-ChildItem -Path $binDir -Recurse -Filter 'MultiLAN.Service.dll' -ErrorAction SilentlyContinue |
            Select-Object -First 1)
        if ($dll.Count -gt 0) {
            $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
            if (-not $dotnet) { $dotnet = 'dotnet' }
            return @{ Exe = $dotnet; Arguments = ('"{0}" --console' -f $dll[0].FullName); Description = "$dotnet `"$($dll[0].FullName)`"" }
        }
    }
    throw 'ビルド済みのサービスバイナリが見つかりません。-SkipBuild なしで再実行するか、-ServicePath で指定してください。'
}

function Stop-LongRunService {
    <# managed モードの後始末。Unix では SIGTERM（Graceful — .NET ホストが
       正常シャットダウンして exit 0）。Windows では Stop-Process（強制終了）:
       Graceful 停止（Ctrl+C / sc stop）の検証は別シナリオ
       （docs/BUILD_GUIDE.md セクション 11.7 手順 4）。 #>
    param($Proc)

    if ($Proc.HasExited) { return }
    if ($script:IsWindowsPlatform) {
        Stop-Process -Id $Proc.Id -ErrorAction SilentlyContinue
    }
    else {
        & /bin/kill '-TERM' $Proc.Id 2>$null
    }
    if (-not $Proc.WaitForExit(10000)) {
        Write-Warning 'サービスが 10 秒以内に終了しませんでした。強制終了します。'
        if ($script:IsWindowsPlatform) {
            Stop-Process -Id $Proc.Id -Force -ErrorAction SilentlyContinue
        }
        else {
            & /bin/kill '-KILL' $Proc.Id 2>$null
        }
        $Proc.WaitForExit(5000) | Out-Null
    }
}

# ===========================================================================
# メイン
# ===========================================================================

$ManagedMode = -not $Attach
$ObservePid = $ServicePid
$proc = $null
$svc = $null
$copyOut = $null
$copyErr = $null
$fsOut = $null
$fsErr = $null
$serviceLogOut = $null
$serviceLogErr = $null
$managedExitCode = $null
$earlyExit = $false
$ready = $false

if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}
Write-Host '=== VELOCIX 長時間観測ハーネス (scripts/observe-longrun.ps1) ===' -ForegroundColor Cyan
Write-Host "モード        : $(if ($ManagedMode) { 'managed（サービスを起動して観測）' } else { 'attach（起動中サービスに接続）' })"
Write-Host "観測時間      : $DurationSec s（間隔 $SampleIntervalSec s）"
Write-Host "パイプ        : $PipeName"
if ($ExpectRestart) { Write-Host '再起動シナリオ: -ExpectRestart（uptime-reset / Stopping・Stopped を予期イベント扱い）' }
Write-Host "成果物        : $OutputDir"

if ($ManagedMode) {
    $svc = Resolve-LongRunService -ServicePath $ServicePath -RepositoryRoot $RepoRoot -SkipBuild:$SkipBuild
}

# --- 成果物一式の確保（VELO-156）---
# サービスの解決・ビルドが失敗しても空ファイルを残さないよう、その後・起動の前に行う。
$outputSet = New-LongRunOutputSet -OutputDir $OutputDir -Stamp (Get-Date -Format 'yyyyMMdd-HHmmss') `
    -IncludeServiceLog:$ManagedMode
$samplesPath = $outputSet.Samples
$eventsPath = $outputSet.Events
$intervalsPath = $outputSet.Intervals
$summaryPath = $outputSet.Summary
$serviceLogOut = $outputSet.ServiceLog
$serviceLogErr = $outputSet.ServiceLogErr

# --- サービス起動（managed）---
if ($ManagedMode) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $svc.Exe
    $psi.Arguments = $svc.Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    # appsettings.json はバイナリと同じディレクトリに配置されるため、
    # そこを作業ディレクトリにすると設定が読み込まれる（見つからなければ既定値）。
    $psi.WorkingDirectory = (Get-Item $svc.Exe).Directory.FullName
    $proc = [System.Diagnostics.Process]::Start($psi)
    $ObservePid = $proc.Id
    Write-Host "サービス起動  : $($svc.Description) (pid $($proc.Id))"
    Write-Host "サービスログ  : $serviceLogOut"

    $fsOut = [System.IO.File]::Create($serviceLogOut)
    $fsErr = [System.IO.File]::Create($serviceLogErr)
    $copyOut = $proc.StandardOutput.BaseStream.CopyToAsync($fsOut)
    $copyErr = $proc.StandardError.BaseStream.CopyToAsync($fsErr)

    # 起動待ち（IPC が応答するまで。プロセスの早期終了は即時失敗）
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSec)
    while ($true) {
        if ($proc.HasExited) {
            throw "サービスプロセスが起動直後に終了しました (exit $($proc.ExitCode))。ログを確認: $serviceLogOut"
        }
        try {
            # 起動プローブ: 試行は StartupTimeoutSec まで繰り返されるため、
            # 1 回あたりは接続 2 秒 + 読み取り min(設定値, 5 秒) まで
            # 明確に bounded にする（VELO-74: 読み取りの無期限ブロック防止）。
            $null = Invoke-VelocixIpcMethods -PipeName $PipeName -Methods @('status') -ConnectTimeoutMs 2000 `
                -ReadTimeoutMs ([Math]::Min($IpcReadTimeoutMs, 5000))
            $ready = $true
            break
        }
        catch {
            if ((Get-Date) -ge $deadline) { break }
            Start-Sleep -Milliseconds 500
        }
    }
}
else {
    $ready = $true # attach モード: 接続試行はサンプリングループ内で行う
}

# --- サンプリングループ ---
$writer = $null
try {
    if (-not $ready) {
        Write-Warning "サービスが ${StartupTimeoutSec} 秒以内に IPC 応答しませんでした（FAIL として記録します）。"
    }
    else {
        $writer = New-Object System.IO.StreamWriter($samplesPath, $false, (New-Object System.Text.UTF8Encoding($false)))
        $writer.AutoFlush = $true
        $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
        $seq = 0
        while ($stopwatch.Elapsed.TotalSeconds -lt $DurationSec) {
            if ($ManagedMode -and $proc.HasExited) {
                # サービスの早期終了: 最後のサンプル（processAlive=false になる）を記録して終了
                $seq++
                $rec = Get-LongRunSampleRecord -Seq $seq -ObservePid $ObservePid
                $writer.WriteLine(($rec | ConvertTo-Json -Compress -Depth 6))
                $earlyExit = $true
                Write-Warning "サービスプロセスが観測中に終了しました (exit $($proc.ExitCode))。観測を打ち切ります。"
                break
            }
            $seq++
            $rec = Get-LongRunSampleRecord -Seq $seq -ObservePid $ObservePid
            $writer.WriteLine(($rec | ConvertTo-Json -Compress -Depth 6))
            $waitSec = [math]::Min(($seq * $SampleIntervalSec) - $stopwatch.Elapsed.TotalSeconds,
                $DurationSec - $stopwatch.Elapsed.TotalSeconds)
            if ($waitSec -gt 0) { Start-Sleep -Seconds $waitSec }
        }
        Write-Host "サンプリング完了: $seq サンプル（$($stopwatch.Elapsed.TotalSeconds.ToString('F1')) s）"
    }
}
finally {
    if ($writer) { $writer.Dispose() }
    if ($ManagedMode -and $proc) {
        Stop-LongRunService -Proc $proc
        if ($proc.HasExited) { $managedExitCode = $proc.ExitCode }
        if ($copyOut) { $copyOut.Wait(5000) | Out-Null }
        if ($copyErr) { $copyErr.Wait(5000) | Out-Null }
        if ($fsOut) { $fsOut.Dispose() }
        if ($fsErr) { $fsErr.Dispose() }
    }
}

# ===========================================================================
# 解析と永続化
# ===========================================================================

$sampleObjects = @()
$parseErrors = @()
if (Test-Path -LiteralPath $samplesPath) {
    foreach ($line in @(Get-Content -LiteralPath $samplesPath)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $sampleObjects += ,(ConvertFrom-LongRunSample -Json $line) }
        catch { $parseErrors += $_.Exception.Message }
    }
}

$events = @(Get-LongRunEvents -Samples $sampleObjects -ExpectRestart:$ExpectRestart)
$summary = Get-LongRunSummary -Samples $sampleObjects -Events $events
$intervals = @(Get-LongRunThroughputIntervals -Samples $sampleObjects)
$intervalStats = Get-LongRunIntervalStats -Intervals $intervals

$logLines = @()
if ($serviceLogOut -and (Test-Path -LiteralPath $serviceLogOut)) { $logLines = @(Get-Content -LiteralPath $serviceLogOut) }
$evidence = Measure-ServiceLogEvidence -Lines $logLines
$stderrLines = @()
if ($serviceLogErr -and (Test-Path -LiteralPath $serviceLogErr)) { $stderrLines = @(Get-Content -LiteralPath $serviceLogErr | ForEach-Object { $_.ToString() }) }

# VELO-97: 観測時間不足（大幅不足）を FAIL 化する下限。
# 通常実行の観測時間は DurationSec - SampleIntervalSec 程度（IPC 読み取り
# 待ちでさらに少し短くなる場合がある）ため、間隔連動項は「大幅不足」だけ
# を捕捉する。「要求時間 / 2」の下限は VELO-97 レビュー修正（Claude-mac）—
# 旧式 max(0, …) は要求時間 120 秒以下で下限 0 になりチェックが消えていた。
# VelocixArtifactCheck.ps1 の Test-LongRunSummaryArtifact も同じ式を
# 使う — 変更時は両者を同期こと。
$minObservedDurationSec = [Math]::Max($DurationSec / 2,
    $DurationSec - [Math]::Max(2 * $SampleIntervalSec, 120))

# VELO-97 レビュー修正: サービスの早期終了（観測完走前の打ち切り、
# EarlyServiceExit）は終了コード 0（正常終了）でも FAIL —
# 完全な観測として PASS にしない。
$verdict = Get-LongRunVerdict -Summary $summary `
    -ExpectRestart:$ExpectRestart `
    -MinAvailabilityPercent $MinAvailabilityPercent `
    -MaxMemoryGrowthMBPerHour $MaxMemoryGrowthMBPerHour `
    -ManagedMode:([bool]$ManagedMode) `
    -ManagedExitCode $(if ($ManagedMode -and $null -ne $managedExitCode) { $managedExitCode } else { $null }) `
    -ParseErrors $parseErrors `
    -MinObservedDurationSec $minObservedDurationSec `
    -EarlyServiceExit:([bool]$earlyExit)

# --- イベント CSV（1 行 = 1 イベント。空でもヘッダのみ書いて形状を安定）---
if ($events.Count -gt 0) {
    $events | Export-Csv -LiteralPath $eventsPath -NoTypeInformation -Encoding UTF8
}
else {
    'Index,TimestampUtc,Type,Severity,Detail,From,To,Nic,DurationSec,Count,Explained' |
        Set-Content -LiteralPath $eventsPath -Encoding UTF8
}

# --- インターバル CSV（監査用。無効行も残す — 静かに除外しない）---
if ($intervals.Count -gt 0) {
    $intervals | Export-Csv -LiteralPath $intervalsPath -NoTypeInformation -Encoding UTF8
}
else {
    'FromUtc,ToUtc,Seconds,BytesDelta,Gbps,Valid,Note' |
        Set-Content -LiteralPath $intervalsPath -Encoding UTF8
}

# --- サマリー JSON ---
$report = [PSCustomObject]@{
    GeneratedAt      = (Get-Date).ToString('s')
    Verdict          = $verdict.Verdict
    Checks           = $verdict.Checks
    Notes            = $verdict.Notes
    Mode             = $(if ($ManagedMode) { 'managed' } else { 'attach' })
    Parameters       = [PSCustomObject]@{
        DurationSec              = $DurationSec
        SampleIntervalSec        = $SampleIntervalSec
        PipeName                 = $PipeName
        ExpectRestart            = [bool]$ExpectRestart
        MinAvailabilityPercent   = $MinAvailabilityPercent
        MaxMemoryGrowthMBPerHour = $MaxMemoryGrowthMBPerHour
        ConnectTimeoutMs         = $ConnectTimeoutMs
        StartupTimeoutSec        = $StartupTimeoutSec
        Service                  = $(if ($svc) { $svc.Description } else { $null })
        ServicePid               = $(if ($ObservePid -gt 0) { $ObservePid } else { $null })
    }
    ServiceExitCode  = $managedExitCode
    EarlyServiceExit = [bool]$earlyExit
    ServiceReady     = [bool]$ready
    LogEvidence      = $evidence
    ServiceStderr    = [PSCustomObject]@{
        LineCount = $stderrLines.Count
        Lines     = $(if ($stderrLines.Count -gt 0 -and $stderrLines.Count -le 20) { $stderrLines } else { @() })
    }
    Summary          = $summary
    Throughput       = $intervalStats
    Artifacts        = [PSCustomObject]@{
        Samples       = $samplesPath
        Events        = $eventsPath
        Intervals     = $intervalsPath
        Summary       = $summaryPath
        ServiceLog    = $serviceLogOut
        ServiceLogErr = $serviceLogErr
    }
    Caveats          = @(
        '本観測はサービス ライフサイクル / IPC / NIC 健康状態の観測であり、帯域測定ではない。帯域合算は M1 ゲート（scripts/verify-bandwidth.ps1 + docs/VALIDATION_PLAN.md）と物理 NIC 受入（scripts/accept-physical-nics.ps1）が正本。',
        'スループットはアプリレベル（エンジンの総送信バイト）。実送出の主要根拠は NIC カウンタ検証（実機ゲート・accept-physical-nics.ps1）。',
        'メモリ増加はヒューリスティック（GC 影響を含む）。PASS 判定でもリーク不在の証明ではない。',
        'VELO-60 以降（ADR 0015）: エンジン再構築またぎに統計は累積保持されるため、再構築を原因とする stats リセットは起こらない。イベント（stats-reset）として記録し、スループット統計から除外する。再起動を伴わない stats-reset は回帰の疑いとしてサービスログと突き合わせのこと（VELO-64・runbook §9.2/§9.3）。',
        '短時間観測の PASS は 5〜24 時間の長時間安定性の証明ではない。長時間運転は実機ゲート（docs/BUILD_GUIDE.md セクション 11.4 のブロッカー一覧）で実施すること。'
    )
}
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $summaryPath -Encoding UTF8

# --- 結果表示 ---
Write-Host ''
Write-Host '=== チェック一覧 ===' -ForegroundColor Cyan
foreach ($chk in $verdict.Checks) {
    $mark = if ($chk.Pass) { 'PASS' } else { 'FAIL' }
    Write-Host ("  [{0}] {1} — {2}" -f $mark, $chk.Item, $chk.Detail)
}

Write-Host ''
Write-Host '=== 観測要約 ===' -ForegroundColor Cyan
Write-Host ("  サンプル: {0}（成功 {1} / 失敗 {2}）可用性 {3} % / 観測時間 {4} s" -f `
        $summary.SampleCount, $summary.OkSampleCount, $summary.FailedSampleCount,
        $summary.AvailabilityPercent, $summary.ObservedDurationSec)
Write-Host ("  サービス状態: 観測 {0} / 最終 {1} / 再起動 {2} 回 / stats-reset {3} 件（説明なし {4}）" -f `
        $summary.StatesObserved, $summary.FinalState, $summary.RestartCount,
        $summary.StatsResetCount, $summary.StatsResetUnexplainedCount)
Write-Host ("  IPC gap: {0} 件（最長 {1} s）/ 健康状態遷移: {2} 件 / 最終健康状態: {3}" -f `
        $summary.IpcGapCount, $(if ($null -eq $summary.LongestGapSec) { 'n/a' } else { $summary.LongestGapSec }),
        $summary.HealthTransitionsCount,
        $(if ($summary.FinalHealth.Count -gt 0) { ($summary.FinalHealth | ForEach-Object { "$($_.Nic)=$($_.HealthState)" }) -join ', ' } else { '追跡 NIC なし' }))
if ($null -ne $summary.MemoryWorkingSetFirstMB) {
    Write-Host ("  メモリ (WorkingSet): 開始 {0} MB → 終了 {1} MB（Min {2} / Max {3} / 平均 {4}・増加 {5} MB/h）" -f `
            $summary.MemoryWorkingSetFirstMB, $summary.MemoryWorkingSetLastMB,
            $summary.MemoryWorkingSetMinMB, $summary.MemoryWorkingSetMaxMB,
            $summary.MemoryWorkingSetAvgMB,
            $(if ($null -eq $summary.MemoryGrowthMBPerHour) { 'n/a' } else { $summary.MemoryGrowthMBPerHour }))
}
if ($ManagedMode) {
    Write-Host ("  サービス終了コード: {0}$(if ($earlyExit) { '（観測中の早期終了あり）' })" -f $managedExitCode)
    Write-Host ("  ログエビデンス:  started={0} inventoryChanged={1} engineCreated={2} detectionFailed={3} ipcFatal={4}" -f `
            $evidence.Counts.HostStarted, $evidence.Counts.InventoryChanged,
            $evidence.Counts.EngineCreated, $evidence.Counts.DetectionFailed, $evidence.Counts.IpcFatalError)
}
if ($intervalStats.ValidCount -gt 0) {
    Write-Host ("  スループット（有効インターバルのみ）: 平均 {0} / 中央値 {1} / 最大 {2} Gbps（{3}/{4} 行）" -f `
            $intervalStats.MeanGbps, $intervalStats.MedianGbps, $intervalStats.MaxGbps,
            $intervalStats.ValidCount, $intervalStats.IntervalCount)
}
foreach ($note in $verdict.Notes) {
    Write-Host "  注: $($note.Trim())" -ForegroundColor Yellow
}

$verdictColor = if ($verdict.Verdict -eq 'PASS') { 'Green' } else { 'Red' }
Write-Host ''
Write-Host "=> 総合判定: $($verdict.Verdict)" -ForegroundColor $verdictColor
Write-Host '   注: 短時間観測の PASS は長時間安定性の証明ではない（実機ゲートは docs/BUILD_GUIDE.md セクション 11）。' -ForegroundColor Yellow

Write-Host ''
Write-Host "JSONL (samples)  : $samplesPath"
Write-Host "CSV   (events)   : $eventsPath"
Write-Host "CSV   (intervals): $intervalsPath"
Write-Host "JSON  (summary)  : $summaryPath"
if ($ManagedMode) {
    Write-Host "ログ  (service)          : $serviceLogOut"
    Write-Host "ログ  (service stderr)   : $serviceLogErr"
}
Write-Host ''
Write-Host '完了。判定とイベント（events CSV）、およびサマリー JSON をレビューしてください。'

if ($verdict.Verdict -eq 'FAIL') { exit 1 }
exit 0
