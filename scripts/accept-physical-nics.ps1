<#
.SYNOPSIS
    VELOCIX — Windows 物理 NIC 実機受入ゲート: MultiLAN.Cli (list/transfer) 測定 + NIC カウンタ検証（VELO-8）

.DESCRIPTION
    Windows 11 x64 実機で、製品 CLI（MultiLAN.Cli）と LAN 内の外部 TCP 受信側を
   組み合わせた、第三者が再現可能な単独 NIC / 複数 NIC 比較手順:

      1. multilan list --json    — 製品の NIC 検出・候補判定（Get-NetAdapter
                                   診断との cross-check は情報として併記）
       2. 単独 NIC ベースライン   — multilan transfer --nic-exact <name>
                                   （--nic-exact 非対応の古い CLI では --nic <name>。
                                    候補ごとに Runs 回）
      3. 複数 NIC 同時           — multilan transfer（全候補、Runs 回）
      4. 実送出 NIC 確認         — 各測定の前後で NIC カウンタを採取し（VELO-18:
                                   Get-NetAdapterStatistics セレクター計画 + アダプター
                                   ごとのタイムアウト / VELO-20: 統計インスタンスなしの
                                   アダプターは Win32_PerfRawData_Tcpip_NetworkInterface
                                   の累積バイトへフォールバック — 実測: USB Ethernet）、
                                   対象 NIC のカウンタ増分 >= MinSentRatio x アプリ転送量
                                   （既定 0.9）を検証する。判定は PASS / FAIL /
                                   NOT_OBSERVABLE に分けて記録する（VELO-20:
                                   「カウンタ取得不能」（環境制限）と「未送出」
                                   （実失敗信号）を混同しない）。単独測定では対象外
                                   NIC の静寂も必須（カウンタ取得不能の対象外 NIC は
                                   静寂チェック不能として Note に記録）
      5. 合計スループット        — 平均・中央値・CoV（変動係数）+ 合算比
                                   （Aggregate 平均 / 最速単独 NIC 平均）と合算効率
      6. Tailscale 併存（H3）    — -CheckTailscale 時: アダプター/ルート状態と
                                   tailscale status（読み取り）を前後で記録
      7. 停止後復元（H4）        — 受信側への TCP 再接続 + （任意）DNS プローブで判定。
                                   既定ルート (0.0.0.0/0) と IPv4 インターフェース
                                   メトリックの前後比較は記録のみ（不変 / 変化 /
                                   判定不能 — VELO-119）
      8. 永続化                  — 実行パラメータ・チェック一覧・総合判定・run ごと
                                   ・NIC ごとカウンタ増分を JSON/CSV に保存

    受信側（-ServerIp 必須・既定値なし = 意図しない通信先を作らない）:
      LAN 内で任意のバイト列を受け流す「生 TCP シンク」であること:
        multilan sink --port 5201                        （受信側マシン）
        .\verify-bandwidth.ps1 -Sink -ListenPort 5201    （同等）
      重要: iperf3 -s は multilan transfer と非互換（iperf3 は独自制御プロトコルを
      要求し、生バイト列を受け付けない）。iperf3 ベースの帯域測定は
      scripts/verify-bandwidth.ps1（M1 ゲート）の役割であり、本スクリプトでは
      使用しない。受信側に接続して 64 バイトのカナリア書き込み事前チェックを行うが、
      これは接続性確認でありプロトコルの互換性保証ではない。

    安全上の注意:
      - 管理者権限不要。ドライバー導入なし。Windows ネットワーク設定の変更なし
        （Get-NetRoute 等の読み取りのみ）。
      - トラフィックは -ServerIp で明示指定した受信側へのみ送信する。
        第三者（Speedtest 等）への自動大量通信は一切行わない。
      - 既定の転送量は控えめ（4 接続 x 8MB/接続/run）。-ConnectionsPerNic /
        -BytesPerConnection / -Runs で調整し、実行前に予定転送量を表示する。
      - 測定中に他の大容量転送を行わないこと（カウンタ検証のノイズになる）。

    NIC 指定（VELO-12: --nic-exact 対応）:
      単独 NIC ベースラインは、CLI が --nic-exact をサポートする場合は
      multilan transfer --nic-exact <name>（完全一致・部分一致なし・大文字小文字を
      区別しない。アダプター名 / アダプター Id / IPv4 ifIndex に対し、送信前に
      一意性検証 — 不一致・曖昧・候補外はいずれも exit 2 で送信なし）を使用する。
      サポート判定は multilan --help の出力スキャンで行う（古い CLI は未知のオプションを
      黙って無視し得るため、サポートを仮定しない）。
      古い CLI（--nic-exact 未サポート）では従来どおり --nic <name>（部分一致）に
      フォールバックする。その場合、他の NIC 名がターゲット名を含む構成
      （Windows 既定名の "Ethernet" と "Ethernet 2" 等）では単独 NIC を一意に
      指定できず、本スクリプトは実行前に曖昧性を検出し該当 NIC の単独ベースラインを
      BLOCKED として記録する（混測 run は統計に含めない → 判定 PARTIAL）。
      --nic-exact 使用時も「完全一致する名前が重複する」NIC は同様に BLOCKED
      （CLI は exit 2 で送信前失敗するため、計測前に除外する）。
      詳細は docs/BUILD_GUIDE.md セクション 9 および VELO-12 参照。

    結果の位置づけ（誠実な報告）:
      - スループットはアプリレベル（CLI が書き込んだバイト数）。実送出の主要根拠は
        NIC カウンタ検証（Verified）であり、その乖離はオフロード影響として分析する。
      - 経過時間は CLI プロセス起動 + 接続確立を含む → スループットは下限値。
      - 本スクリプトの判定は「製品 CLI の実機受入ゲート」であり、M1 ゲートの定量
        基準（帯域合算の実証）は docs/VALIDATION_PLAN.md セクション 3.3 に従う。
      - 終了コード: 0 = PASS / PARTIAL（_PARTIAL は要確認） / 1 = FAIL /
        非 0・例外 = 実行エラー。

.PARAMETER ServerIp
    （必須）受信側の IP アドレス。LAN 内の許可されたマシン。既定値なし。

.PARAMETER ServerPort
    受信側ポート（既定 5201 = multilan sink / iperf3 の既定ポート）。

.PARAMETER Strategy
    分散方式（rr / weighted / leastconn）。既定 rr（決定論的）。

.PARAMETER ConnectionsPerNic
    NIC ごとの接続数。単独 run ではこの数、複数 NIC run では NIC 数 x この数。

.PARAMETER BytesPerConnection
    接続ごとの送信バイト数（既定 8MB = 8388608）。

.PARAMETER Runs
    各測定の反復回数（既定 3。CoV は 2 回以上で算出）。

.PARAMETER CliPath
    multilan 実行ファイルのパス。省略時は PATH の multilan →
    リポジトリビルド（dotnet build src/MultiLAN.Cli -c Release）の順に解決。

.PARAMETER RepoRoot
    リポジトリルート（CLI のビルドに使用）。既定は本スクリプトの親ディレクトリ。

.PARAMETER SkipBuild
    ビルドをスキップし、既存のビルド成果物（または PATH）を使う。

.PARAMETER IncludeWifi
    multilan に --include-wireless を転送し、無線も候補に含める。

.PARAMETER OutputDir
    成果物の親ディレクトリ（既定 .\artifacts\acceptance）。起動ごとに専用の子ディレクトリを作成する。

.PARAMETER MinSentRatio
    実送出 NIC 確認の閾値: 対象 NIC のカウンタ増分 >= MinSentRatio x アプリ転送量。

.PARAMETER QuietThresholdMB / QuietRelativePercent
    単独測定の対象外 NIC 静寂閾値 = max(QuietThresholdMB, 転送量 x QuietRelativePercent%)。

.PARAMETER MinAggregationRatio / MaxCoV
    合算判定: Aggregate 平均 >= MinAggregationRatio x 最速単独 NIC 平均、
    Aggregate の CoV <= MaxCoV（VALIDATION_PLAN.md の M1 定量ゲートと同じ既定値。
    ただし本スクリプトの測定はアプリレベルであり、M1 ゲート全体は
    verify-bandwidth.ps1 + VALIDATION_PLAN.md を正とする）。

.PARAMETER CheckTailscale
    Tailscale 併存チェック（H3）を実行する。Tailscale が存在しない場合は
    「要求済みだが検証不能」として FAIL 扱う（黙って成功にしない）。

.PARAMETER RestoreProbeDomain
    停止後復元チェック（H4）に DNS プローブを追加する（このドメインの解決成功を要求）。

.PARAMETER OpTimeoutSec
    multilan transfer に --op-timeout として渡す（1 操作あたりの上限秒。既定 120）。

.EXAMPLE
    # 0. 受信側マシン（LAN 内・許可済み）で:
    multilan sink --port 5201

.EXAMPLE
    # 1. 事前診断（トラフィックなし・安全・初回は必須）:
    .\nic-inventory.ps1 -SampleIntervalSec 10

.EXAMPLE
    # 2. 単独 / 複数 NIC の受入測定（3 反復）+ Tailscale 併存 + 復元チェック:
    .\accept-physical-nics.ps1 -ServerIp 192.168.1.50 -Runs 3 -CheckTailscale

.EXAMPLE
    # 3. 既ビルドの CLI を使う（ビルド省略）:
    .\accept-physical-nics.ps1 -ServerIp 192.168.1.50 -CliPath C:\tools\multilan.exe -SkipBuild

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8)
    修正: Qwen4-win (Windows/QA) / 2026-12-18 (VELO-20) —
      カウンタ採取を VELO-18 のセレクター計画 + タイムアウト機構に統一し、
      統計インスタンスなしのアダプター（実測: USB Ethernet）向けに
      Win32_PerfRawData_Tcpip_NetworkInterface フォールバックを追加。
      送出検証の判定を PASS / FAIL / NOT_OBSERVABLE に分離
      （「取得不能」と「未送出」の混同防止・判定は PARTIAL へ）。
    必要環境: Windows 11 x64 実機、物理 NIC 2 本以上（Up・IPv4 あり）、
      LAN 内受信側（multilan sink 等）、.NET 10 SDK またはビルド済み multilan。
      PowerShell 5.1 以上（7 推奨）。
    検証状況（誠実な報告）:
      - VELO-8 版は macOS 環境で作成のため作成時点では Windows 実機未実行。
      - VELO-10 実機実行（2026-12-18, MURAKUMO）はカウンタ取得にローカル
        （未コミット）修正を適用した状態での実行だった。
      - VELO-20 版: カウンタ経路は Windows 11 実機（MURAKUMO）で
        scripts/diagnose-nic-statistics.ps1 により検証済み（USB NIC の
        フォールバック取得含む）。判定ロジックは
        scripts/tests/Test-VelocixAcceptance.ps1 / Test-NicInventoryStatistics.ps1
        （合成データ）で検証。本スクリプトの受入測定一連の実機再実行は
        受信側（multilan sink）の起動待ち — 未実行を成功扱いしない。
    実機ゲート手順全体は docs/BUILD_GUIDE.md セクション 9。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-119)。
#>

[CmdletBinding()]
param(
    # 受信側の IP（必須・既定値なし: 意図しない宛先への通信を防ぐ）
    [Parameter(Mandatory = $true)]
    [string]$ServerIp,

    [ValidateRange(1, 65535)]
    [int]$ServerPort = 5201,

    [ValidateSet('rr', 'weighted', 'leastconn')]
    [string]$Strategy = 'rr',

    [ValidateRange(1, 64)]
    [int]$ConnectionsPerNic = 4,

    # 接続ごとの送信バイト数（既定 8MB。下限 1MB / 上限 1GB）
    [ValidateRange(1048576, 1073741824)]
    [long]$BytesPerConnection = 8388608,

    [ValidateRange(1, 100)]
    [int]$Runs = 3,

    [string]$CliPath,

    [string]$RepoRoot,

    [switch]$SkipBuild,

    [switch]$IncludeWifi,

    [string]$OutputDir = '.\artifacts\acceptance',

    # 実送出 NIC 確認: 対象 NIC のカウンタ増分 >= MinSentRatio x アプリ転送量
    [ValidateRange(0.1, 1.5)]
    [double]$MinSentRatio = 0.9,

    # 対象外 NIC 静寂閾値（固定 MB）
    [double]$QuietThresholdMB = 1.0,

    # 対象外 NIC 静寂閾値（転送量比 %。QuietThresholdMB と大きい方を採用）
    [double]$QuietRelativePercent = 0.5,

    # 合算判定: Aggregate 平均 >= MinAggregationRatio x 最速単独 NIC 平均
    [double]$MinAggregationRatio = 1.8,

    # 合算判定: Aggregate の CoV 上限
    [double]$MaxCoV = 0.10,

    # Tailscale 併存チェック（H3）
    [switch]$CheckTailscale,

    # 復元チェック（H4）に DNS プローブを追加
    [string]$RestoreProbeDomain,

    # multilan transfer --op-timeout（秒）
    [ValidateRange(10, 3600)]
    [int]$OpTimeoutSec = 120
)

$ErrorActionPreference = 'Stop'

# PS 7.3+: $ErrorActionPreference='Stop' 下でネイティブコマンドの終了コードが
# 例外になる挙動を無効化する（$LASTEXITCODE を自前で判定するため。
# PowerShell 5.1 では未定義の変数に代入するだけで、害はない）。
$PSNativeCommandUseErrorActionPreference = $false

. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixDefaultRoute.ps1')

if (-not (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue)) {
    throw 'Get-NetAdapter が見つかりません。NetAdapter モジュール（Windows 10/11 標準）が必要です。本スクリプトは Windows 専用です。'
}

# --- NIC カウンタ採取の計画とフォールバックソース（VELO-18 / VELO-20）---
#   パラメーターセットは Windows のバージョン / NetAdapter モジュールの個体により
#   異なる（実測: NetAdapter 2.0.0.0 には -InterfaceIndex が存在しない —
#   ParameterBindingException は -ErrorAction では抑止できない終了時エラー）。
#   セレクターは計画し、各アダプターの取得は子ランスペース + タイムアウトで行う
#   （nic-inventory.ps1 と同じ機構・lib/VelocixAcceptance.ps1）。
#   統計インスタンスなしのアダプター（実測: USB Ethernet）は
#   Win32_PerfRawData_Tcpip_NetworkInterface の累積バイトへフォールバックする
#   （ガッター = Get-AdapterStatisticsGetterText。インスタンス名は
#   Resolve-AdapterPerfCounterInstance で厳密解決し、アダプターに注記する）。
$script:StatisticsTimeoutSec = 10

$statsCommand = Get-Command Get-NetAdapterStatistics -ErrorAction SilentlyContinue
$script:StatisticsPlan = Get-NetAdapterStatisticsPlan `
    -SupportedParameters $(if ($statsCommand) { @($statsCommand.Parameters.Keys) } else { $null })
$script:StatisticsGetterText = Get-AdapterStatisticsGetterText

$script:PerfInstanceNames = @()
$script:PerfInstanceQueryError = $null
try {
    $script:PerfInstanceNames = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop |
        ForEach-Object { [string]$_.Name })
}
catch {
    $script:PerfInstanceQueryError = $_.Exception.Message
}

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }

# ===========================================================================
# ユーティリティ
# ===========================================================================

# multilan CLI の解決: -CliPath → PATH の multilan → リポジトリの dotnet build
function Resolve-MultiLanCli {
    param(
        [string]$CliPath,
        [string]$RepositoryRoot,
        [switch]$SkipBuild
    )

    if ($CliPath) {
        $cmd = Get-Command $CliPath -ErrorAction SilentlyContinue
        if (-not $cmd) {
            throw "CLI が見つかりません: $CliPath （-CliPath を確認するか、multilan を PATH に追加してください）"
        }
        return @{ Exe = $cmd.Source; ArgPrefix = @(); Description = $cmd.Source }
    }

    $onPath = Get-Command multilan -ErrorAction SilentlyContinue
    if ($onPath) {
        return @{ Exe = $onPath.Source; ArgPrefix = @(); Description = "multilan (PATH: $($onPath.Source))" }
    }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'multilan が PATH になく dotnet CLI も見つかりません。ビルド済みバイナリを -CliPath で指定するか、.NET 10 SDK をインストールしてください。'
    }

    $csproj = Join-Path $RepositoryRoot 'src/MultiLAN.Cli/MultiLAN.Cli.csproj'
    if (-not (Test-Path $csproj)) {
        throw "CLI プロジェクトが見つかりません: $csproj （-RepoRoot を指定してください）"
    }

    if (-not $SkipBuild) {
        Write-Host 'MultiLAN.Cli をビルドします (dotnet build -c Release)...'
        & dotnet build $csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw "dotnet build が失敗しました (exit $LASTEXITCODE)" }
    }

    # アセンブリ名は multilan（MultiLAN.Cli.csproj の AssemblyName。
    # Windows では multilan.exe / multilan.dll として出力される）。
    $binDir = Join-Path $RepositoryRoot 'src/MultiLAN.Cli/bin/Release'
    if (Test-Path $binDir) {
        $exe = @(Get-ChildItem -Path $binDir -Recurse -Filter 'multilan.exe' -ErrorAction SilentlyContinue |
            Select-Object -First 1)
        if ($exe.Count -gt 0) {
            return @{ Exe = $exe[0].FullName; ArgPrefix = @(); Description = $exe[0].FullName }
        }
        $dll = @(Get-ChildItem -Path $binDir -Recurse -Filter 'multilan.dll' -ErrorAction SilentlyContinue |
            Select-Object -First 1)
        if ($dll.Count -gt 0) {
            $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
            if (-not $dotnet) { $dotnet = 'dotnet' }
            return @{ Exe = $dotnet; ArgPrefix = @($dll[0].FullName); Description = "$dotnet $($dll[0].FullName)" }
        }
    }
    throw 'ビルド済みの CLI バイナリが見つかりません。-SkipBuild なしで再実行するか、-CliPath で指定してください。'
}

# multilan を 1 回実行する（stdout/stderr をファイルへ、経過時間計測付き）
function Invoke-MultiLan {
    param(
        [string[]]$CliArguments,
        [string]$StdOutFile,
        [string]$StdErrFile
    )

    $allArgs = @($script:Cli.ArgPrefix + $CliArguments)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $script:Cli.Exe @allArgs 1>$StdOutFile 2>$StdErrFile
    $code = $LASTEXITCODE
    $sw.Stop()

    $stdout = if (Test-Path $StdOutFile) { Get-Content $StdOutFile -Raw -ErrorAction SilentlyContinue } else { $null }
    if ($null -eq $stdout) { $stdout = '' }
    $stderr = if (Test-Path $StdErrFile) { Get-Content $StdErrFile -Raw -ErrorAction SilentlyContinue } else { $null }
    if ($null -eq $stderr) { $stderr = '' }

    return [PSCustomObject]@{
        ExitCode       = $code
        ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 3)
        # VELO-141: 合算比の判定用（ElapsedSeconds は表示・保存用の丸め値）
        ElapsedSecondsUnrounded = $sw.Elapsed.TotalSeconds
        StdOut         = $stdout
        StdErr         = $stderr
    }
}

# 候補 NIC のカウンタ スナップショット（ifIndex -> Sent/Recv bytes + 取得元）+ 診断
# （VELO-18 / VELO-20: セレクター計画 + アダプターごとタイムアウト +
#  統計インスタンスなしはパフォーマンスカウンターフォールバック）。
# 戻り値: @{ Snapshot = @{ ifIndex = @{ SentBytes; ReceivedBytes; Source } };
#            Diagnostics = Invoke-AdapterStatisticsSnapshot の記録配列;
#            SnapshotUnavailableReason = 計画非対応時の理由 }
function Get-CounterSnapshot {
    param([int[]]$IfIndexes)
    $result = [PSCustomObject]@{
        Snapshot                  = @{}
        Diagnostics               = @()
        SnapshotUnavailableReason = $null
    }
    if (-not $script:StatisticsPlan.Available) {
        $result.SnapshotUnavailableReason = $script:StatisticsPlan.Reason
        return $result
    }
    $adapters = @(Get-NetAdapter | Where-Object { $IfIndexes -contains [int]$_.ifIndex } | ForEach-Object {
            $resolve = Resolve-AdapterPerfCounterInstance `
                -Description ([string]$_.InterfaceDescription) `
                -InstanceNames $script:PerfInstanceNames
            [PSCustomObject]@{
                ifIndex              = [int]$_.ifIndex
                Name                 = [string]$_.Name
                InterfaceDescription = [string]$_.InterfaceDescription
                PerfInstanceName     = $(if ($resolve.Matched) { $resolve.InstanceName } else { $null })
            }
        })
    $records = @(Invoke-AdapterStatisticsSnapshot `
            -Adapters $adapters `
            -StatisticsGetterText $script:StatisticsGetterText `
            -SelectorName $script:StatisticsPlan.Selector `
            -TimeoutSec $script:StatisticsTimeoutSec)
    foreach ($r in $records) {
        if ($r.Ok) {
            $result.Snapshot[[int]$r.IfIndex] = @{
                SentBytes     = [long]$r.SentBytes
                ReceivedBytes = [long]$r.ReceivedBytes
                Source        = [string]$r.Source
            }
        }
    }
    $result.Diagnostics = $records
    return $result
}

# スナップショットに対象 ifIndex が無い（取得失敗 / アダプター変更）ときの理由文字列
function Get-SnapshotMissReason {
    param($Snap, [int]$IfIndex)
    if ($null -ne $Snap -and $Snap.PSObject.Properties['SnapshotUnavailableReason'] -and $Snap.SnapshotUnavailableReason) {
        return [string]$Snap.SnapshotUnavailableReason
    }
    $rec = @()
    if ($null -ne $Snap) { $rec = @($Snap.Diagnostics | Where-Object { $_.IfIndex -eq $IfIndex }) }
    if ($rec.Count -gt 0) {
        if (-not [string]::IsNullOrWhiteSpace([string]$rec[0].Detail)) { return [string]$rec[0].Detail }
        if (-not [string]::IsNullOrWhiteSpace([string]$rec[0].Failure)) { return [string]$rec[0].Failure }
    }
    return 'スナップショットに該当アダプターの記録なし（アダプター構成が測定中に変更された可能性）'
}

# 受信側の生 TCP 接続 + カナリア書き込み（64 バイト）確認
function Test-RawTcpReceiver {
    param([string]$Ip, [int]$Port)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $client.BeginConnect($Ip, $Port, $null, $null)
        $ok = $iar.AsyncWaitHandle.WaitOne(5000)
        if (-not $ok -or -not $client.Connected) {
            return [PSCustomObject]@{ Ok = $false; Detail = 'TCP 接続失敗/タイムアウト (5s)' }
        }
        $stream = $client.GetStream()
        $canary = New-Object byte[] 64
        for ($i = 0; $i -lt 64; $i++) { $canary[$i] = 0x5A }
        $stream.Write($canary, 0, 64)
        $stream.Flush()
        return [PSCustomObject]@{ Ok = $true; Detail = '接続 + 64 バイト カナリア書き込み成功' }
    }
    catch {
        return [PSCustomObject]@{ Ok = $false; Detail = $_.Exception.Message }
    }
    finally {
        $client.Close()
    }
}

# ServerIp がローカルホストの IP か（ループバック then カウンタ検証無効の警告用）
function Test-IsLocalAddress {
    param([string]$Ip)
    try {
        foreach ($ni in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            foreach ($ua in $ni.GetIPProperties().UnicastAddresses) {
                if ($ua.Address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork -and
                    $ua.Address.IPToString -eq $Ip) {
                    return $true
                }
            }
        }
    }
    catch { }
    return $false
}

# Tailscale 状態スナップショット（アダプター + ルート。読み取りのみ）
function Get-TailscaleSnapshot {
    $tsAdapters = @(Get-NetAdapter -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*Tailscale*' -or $_.InterfaceDescription -like '*Tailscale*' -or $_.InterfaceDescription -like '*Wintun*' })
    $routes = @(Get-NetRoute -ErrorAction SilentlyContinue)
    return [PSCustomObject]@{
        AdapterCount    = $tsAdapters.Count
        Adapters        = @($tsAdapters | ForEach-Object {
                [PSCustomObject]@{ Name = [string]$_.Name; IfIndex = [int]$_.ifIndex; Status = [string]$_.Status }
            })
        CgnatRouteCount = @($routes | Where-Object { $_.DestinationPrefix -like '100.64.*' }).Count
        UlaRouteCount   = @($routes | Where-Object { $_.DestinationPrefix -like 'fd7a:*' }).Count
        AnyUp           = @($tsAdapters | Where-Object { $_.Status -eq 'Up' }).Count -gt 0
    }
}

# tailscale status（読み取り）をタイムアウト付きで実行。CLI が無ければ Ran=$false
function Invoke-TailscaleStatus {
    param([string]$OutFile)
    $ts = Get-Command tailscale -ErrorAction SilentlyContinue
    if (-not $ts) {
        return [PSCustomObject]@{ Ran = $false; ExitCode = $null; Output = 'tailscale CLI が見つかりません（アダプター状態のみで判定）' }
    }
    $p = $null
    try {
        $p = Start-Process -FilePath $ts.Source -ArgumentList @('status') -NoNewWindow -PassThru `
            -RedirectStandardOutput $OutFile -RedirectStandardError "$OutFile.err"
        if (-not $p.WaitForExit(15000)) {
            # 自分が起動した tailscale status プロセスのみ終了させる（読み取りクエリ）
            $p.Kill()
            return [PSCustomObject]@{ Ran = $true; ExitCode = $null; Output = 'タイムアウト (15s)' }
        }
        $out = if (Test-Path $OutFile) { (Get-Content $OutFile -Raw -ErrorAction SilentlyContinue) } else { '' }
        if ($null -eq $out) { $out = '' }
        return [PSCustomObject]@{ Ran = $true; ExitCode = $p.ExitCode; Output = $out.Trim() }
    }
    catch {
        return [PSCustomObject]@{ Ran = $false; ExitCode = $null; Output = "実行失敗: $($_.Exception.Message)" }
    }
}

# ===========================================================================
# 事前準備
# ===========================================================================

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$runName = "run_${stamp}_$([guid]::NewGuid().ToString('N'))"
$parentDir = New-Item -ItemType Directory -Path $OutputDir -Force
$OutputDir = (New-Item -ItemType Directory -Path $parentDir.FullName -Name $runName -ErrorAction Stop).FullName
Write-Host "実行証跡: $OutputDir"

Write-Host '=== VELOCIX 物理 NIC 実機受入ゲート (accept-physical-nics.ps1) ===' -ForegroundColor Cyan
Write-Host "受信側: ${ServerIp}:${ServerPort} / 戦略: $Strategy / 反復: $Runs 回"

# --- CLI 解決 ---
$script:Cli = Resolve-MultiLanCli -CliPath $CliPath -RepositoryRoot $RepoRoot -SkipBuild:$SkipBuild
Write-Host "CLI: $($script:Cli.Description)"

# --- CLI の --nic-exact サポート判定（VELO-12）---
# 古い CLI ビルドは未知のオプションを黙って無視し得るため、サポートを仮定せず
# --help の出力で確認する（CLI 側 CliExitCodeTests が --help に --nic-exact が
# 含まれることを保証している）。トラフィックは発生しない（読み取りのみの実行）。
$helpFile = Join-Path $OutputDir "cli_help.txt"
$helpRes = Invoke-MultiLan -CliArguments @('--help') -StdOutFile $helpFile -StdErrFile "$helpFile.err"
$script:SupportsNicExact = ($helpRes.ExitCode -eq 0) -and ($helpRes.StdOut -match '--nic-exact')
$script:NicSelectionMode = if ($script:SupportsNicExact) { 'exact (--nic-exact)' } else { 'partial (--nic, 旧 CLI)' }
Write-Host "NIC 指定モード: $script:NicSelectionMode"

# --- 受信側チェック（生 TCP + カナリア）---
$receiverCheck = Test-RawTcpReceiver -Ip $ServerIp -Port $ServerPort
if (-not $receiverCheck.Ok) {
    throw "受信側に接続できません: ${ServerIp}:${ServerPort} ($($receiverCheck.Detail))`n" +
          '受信側で「生 TCP シンク」を起動してください（例: multilan sink --port 5201 / verify-bandwidth.ps1 -Sink）。' +
          'iperf3 -s は multilan transfer と非互換です（独自制御プロトコル）。'
}
Write-Host "受信側チェック: OK ($($receiverCheck.Detail))"

if (Test-IsLocalAddress -Ip $ServerIp) {
    Write-Warning '受信側 IP がこのホストのローカルアドレスです。ループバック経由では物理 NIC のカウンタが増分せず、実送出検証は通りません（受入ゲートには LAN 内別マシンの受信側を推奨）。'
}

# --- multilan list --json（製品の検出）---
$listFile = Join-Path $OutputDir "list_$stamp.json"
$listRes = Invoke-MultiLan -CliArguments @('list', '--json') -StdOutFile $listFile -StdErrFile "$listFile.err"
if ($listRes.ExitCode -ne 0) {
    throw "multilan list が失敗しました (exit $($listRes.ExitCode)): $($listRes.StdErr)"
}
$adapterRows = @(ConvertFrom-AdapterListJson -Json $listRes.StdOut)

# --nic-exact の曖昧性事前チェックには「全アダプター（候補外を含む）」の名前が必要:
# CLI の --nic-exact は候補だけでなく全アダプターと照合するため（除外済みアダプターが
# 同名なら曖昧 → CLI は送信前に exit 2）。list --json は既定で候補のみを表示するため、
# exact モードでは --all で全件を別途取得する（読み取りのみ・トラフィックなし）。
$allAdapterRows = $adapterRows
if ($script:SupportsNicExact) {
    $allListFile = Join-Path $OutputDir "list_all_$stamp.json"
    $allListRes = Invoke-MultiLan -CliArguments @('list', '--all', '--json') -StdOutFile $allListFile -StdErrFile "$allListFile.err"
    if ($allListRes.ExitCode -ne 0) {
        throw "multilan list --all が失敗しました (exit $($allListRes.ExitCode)): $($allListRes.StdErr)"
    }
    $allAdapterRows = @(ConvertFrom-AdapterListJson -Json $allListRes.StdOut)
}

Write-Host ''
Write-Host '--- multilan list（製品の候補判定）---'
$adapterRows |
    Format-Table Name, IfIndex, LinkSpeedMbps, IPv4, IsCandidate, ExclusionReason -AutoSize |
    Out-String -Width 240 | Write-Host

$candidates = @($adapterRows | Where-Object { $_.IsCandidate -and $_.IfIndex -gt 0 -and $_.IPv4 })
$candidateIfIndexes = @($candidates | ForEach-Object { $_.IfIndex })

if ($candidates.Count -eq 0) {
    throw '候補 NIC が 0 件です。multilan list の出力（ExclusionReason）と nic-inventory.ps1 でアダプター状態を確認してください。'
}
if ($candidates.Count -lt 2) {
    Write-Warning "候補 NIC が $($candidates.Count) 件のみです。単独 NIC ベースラインのみ実行し、合算比較は行いません（判定は PARTIAL になります）。"
}

# --- 診断 cross-check（Get-NetAdapter ベース、情報のみ・判定に影響しない）---
function Get-DiagnosticCandidates {
    param([bool]$IncludeWifi)
    $allIpv4 = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike '169.254.*' })
    $names = @()
    foreach ($a in @(Get-NetAdapter)) {
        $primary = @($allIpv4 | Where-Object { [int]$_.InterfaceIndex -eq [int]$a.ifIndex }) | Select-Object -First 1
        $reason = Get-AdapterExclusionReason -Name ([string]$a.Name) -Description ([string]$a.InterfaceDescription) `
            -Virtual $a.Virtual -PhysicalMediaType ([string]$a.PhysicalMediaType) -IncludeWifi:$IncludeWifi `
            -Status ([string]$a.Status) -IPv4 $(if ($primary) { [string]$primary.IPAddress } else { $null })
        if ($null -eq $reason) { $names += [string]$a.Name }
    }
    return $names
}
$diagCandidates = @(Get-DiagnosticCandidates -IncludeWifi:$IncludeWifi)
$productCandidateNames = @($candidates | ForEach-Object { $_.Name })
$crossCheckDiff = @(Compare-Object -ReferenceObject $productCandidateNames -DifferenceObject $diagCandidates)
if ($crossCheckDiff.Count -gt 0) {
    Write-Host ''
    Write-Host '[情報] 診断 (Get-NetAdapter) と multilan list の候補判定に差があります（判定基準の違い。エラーではありません）:' -ForegroundColor Yellow
    foreach ($d in $crossCheckDiff) {
        $side = if ($d.SideIndicator -eq '<=') { 'list のみ' } else { '診断のみ' }
        Write-Host "  - $side : $($d.InputObject)"
    }
}

# --- NIC 指定の曖昧性事前検出 ---
# exact モード（VELO-12）: 単独ベースラインは --nic-exact <name>（完全一致）を使用する。
#   曖昧性は「完全一致する名前が全アダプター中複数個ある」ケースのみ
#   （Id / ifIndex は Windows 上でアダプターごとに一意。名前以外のクロスフィールド
#    衝突は CLI 自身の exit 2 = 送信前失敗が受け皿 → 下の CLI 失敗行として記録される）。
# partial モード（--nic-exact 非対応の古い CLI）: 従来どおり --nic の部分一致曖昧性
#   （候補名同士の包含関係。CLI は候補バインドに部分一致フィルターを適用するため、
#    照合対象は候補のみでよい）。
foreach ($c in $candidates) {
    if ($script:SupportsNicExact) {
        $amb = Test-NicExactNameAmbiguity -TargetName $c.Name -AllNames ($allAdapterRows | ForEach-Object { $_.Name })
        if ($amb.Ambiguous) {
            Write-Warning "NIC '$($c.Name)' は完全一致する名前が重複します（一致: $($amb.Matches -join ', ')）。--nic-exact で一意に指定できないため単独ベースラインは BLOCKED になります。"
        }
    }
    else {
        $amb = Test-NicFilterAmbiguity -TargetName $c.Name -AllNames ($adapterRows | ForEach-Object { $_.Name })
        if ($amb.Ambiguous) {
            Write-Warning "NIC '$($c.Name)' は --nic 部分一致が曖昧です（一致: $($amb.Matches -join ', ')）。単独ベースラインは BLOCKED になります（既知の制限: docs/BUILD_GUIDE.md セクション 9）。--nic-exact 対応 CLI（VELO-12 以降）では解消します。"
        }
    }
    $c | Add-Member -NotePropertyName FilterAmbiguous -NotePropertyValue ([bool]$amb.Ambiguous)
    $c | Add-Member -NotePropertyName FilterMatches -NotePropertyValue ($amb.Matches -join ', ')
}

# --- Tailscale 事前状態（H3）---
$tsBefore = $null
$tsStatusBefore = $null
if ($CheckTailscale) {
    $tsBefore = Get-TailscaleSnapshot
    Write-Host ''
    Write-Host "Tailscale 事前状態: アダプター $($tsBefore.AdapterCount) 個 (Up: $($tsBefore.AnyUp)) / CGNAT ルート $($tsBefore.CgnatRouteCount) / ULA ルート $($tsBefore.UlaRouteCount)"
    $tsStatusBefore = Invoke-TailscaleStatus -OutFile (Join-Path $OutputDir "tailscale_status_before_$stamp.txt")
    if ($tsStatusBefore.Ran) {
        Write-Host "tailscale status (exit $($tsStatusBefore.ExitCode)): $(($tsStatusBefore.Output -split "`n" | Select-Object -First 1))"
    }
}

# --- 既定ルート事前スナップショット（H4）---
$routeSnapshotBefore = Get-DefaultRouteSnapshot
$ipv6SnapshotBefore = Get-DefaultRouteSnapshot -AddressFamily IPv6

# --- 実行計画の表示（安全: 送信先と予定転送量）---
$unblockedNics = @($candidates | Where-Object { -not $_.FilterAmbiguous })
$plannedSingleRuns = $unblockedNics.Count * $Runs
$plannedAggRuns = 0
if ($candidates.Count -ge 2) { $plannedAggRuns = $Runs }
$aggConnections = $ConnectionsPerNic * $candidates.Count
$estimatedMB = [math]::Round(
    ($plannedSingleRuns * $ConnectionsPerNic * $BytesPerConnection +
     $plannedAggRuns * $aggConnections * $BytesPerConnection) / 1MB, 1)

Write-Host ''
Write-Host '--- 実行計画 ---'
Write-Host ("単独 NIC: {0} NIC x {1} run x {2} 接続 x {3:N1} MB/接続" -f $unblockedNics.Count, $Runs, $ConnectionsPerNic, ($BytesPerConnection / 1MB))
if ($candidates.Count -ge 2) {
    Write-Host ("複数 NIC: {0} run x {1} 接続（{2} NIC x {3}）x {4:N1} MB/接続" -f $Runs, $aggConnections, $candidates.Count, $ConnectionsPerNic, ($BytesPerConnection / 1MB))
}
Write-Host ("予定転送量 合計 約 {0:N1} MB — 送信先は {1}:${2} のみ" -f $estimatedMB, $ServerIp, $ServerPort)
Write-Host '管理者権限・ドライバー・ネットワーク設定変更なし。トラフィックは上記送信先へのみ発生します。' -ForegroundColor Yellow

# --- カウンタ取得源の状態（VELO-18 / VELO-20: 読み取り専用クエリの結果を表示）---
if (-not $script:StatisticsPlan.Available) {
    Write-Warning "NIC カウンタの採取をスキップします: $($script:StatisticsPlan.Reason) — 全 NIC の送出検証は NOT_OBSERVABLE になります（判定は PARTIAL 側）。"
}
else {
    Write-Host "NIC カウンタ: -$($script:StatisticsPlan.Selector) セレクター + タイムアウト $($script:StatisticsTimeoutSec) 秒/アダプター"
}
if ($null -ne $script:PerfInstanceQueryError) {
    Write-Warning "Win32_PerfRawData_Tcpip_NetworkInterface のクエリに失敗しました（フォールバックソース利用不可 — 統計インスタンスなしの NIC は NOT_OBSERVABLE になります）: $($script:PerfInstanceQueryError)"
}
else {
    Write-Host "カウンタフォールバックソース: Win32_PerfRawData_Tcpip_NetworkInterface（インスタンス $($script:PerfInstanceNames.Count) 個）"
}

# ===========================================================================
# 測定
# ===========================================================================

$runRows = @()      # run 単位（CSV/JSON）
$perNicRows = @()   # NIC 単位（CSV/JSON）

# VELO-141: 合算比の判定に使う未丸めの観測値（bits/s）。runRows の TotalGbps は丸め済みで、
# 列も CSV に出るため別に持つ。統計系列と同じく CLI/JSON 失敗の run は含まない。
$singleBpsByNic = @{}   # NIC 名 -> run ごとの値
$aggBps = @()

function New-RunRow {
    param(
        [string]$Mode,
        [string]$Scope,
        [int]$Run,
        [double]$ElapsedSeconds,
        [int]$Connections,
        [double]$AppMB,
        [double]$TotalGbps,
        [int]$Established,
        [int]$Failed,
        [bool]$Verified,
        # VELO-20: 送出検証の分類（PASS / FAIL / NOT_OBSERVABLE / ''=未実施）。
        # RealFailure: 実失敗信号（混測・完了接続 0・失敗接続・送出検証 FAIL・
        # 対象外 NIC の増分超過・CLI/JSON 失敗）。NOT_OBSERVABLE（取得不能）は
        # RealFailure に含めない — 「取得不能」と「未送出」を混同しないため。
        [string]$SendCheck = '',
        [bool]$RealFailure = $false,
        [string]$Note
    )
    return [PSCustomObject]@{
        Timestamp      = (Get-Date).ToString('s')
        Mode           = $Mode
        Scope          = $Scope
        Run            = $Run
        ElapsedSeconds = $ElapsedSeconds
        Connections    = $Connections
        AppMB          = $AppMB
        TotalGbps      = $TotalGbps
        Established    = $Established
        Failed         = $Failed
        Verified       = $Verified
        SendCheck      = $SendCheck
        RealFailure    = $RealFailure
        Note           = $Note
    }
}

# ---------------------------------------------------------------------------
# 単独 NIC ベースライン（--nic-exact <name>、旧 CLI では --nic <name>）
# ---------------------------------------------------------------------------
foreach ($nic in $candidates) {
    if ($nic.FilterAmbiguous) {
        $blockedNote = if ($script:SupportsNicExact) {
            "BLOCKED: --nic-exact の完全一致名前重複（一致: $($nic.FilterMatches)）。一意に指定不能"
        }
        else {
            "BLOCKED: --nic 部分一致が曖昧（一致: $($nic.FilterMatches)）。既知の制限（docs/BUILD_GUIDE.md セクション 9）"
        }
        $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run 0 -ElapsedSeconds 0 -Connections 0 `
            -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
            -Note $blockedNote
        continue
    }

    for ($r = 1; $r -le $Runs; $r++) {
        Write-Host ''
        Write-Host "=== [Single] NIC=$($nic.Name) (ifIndex $($nic.IfIndex)) Run $r/$Runs ===" -ForegroundColor Cyan

        $beforeSnap = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
        $before = $beforeSnap.Snapshot
        $outFile = Join-Path $OutputDir "transfer_single_if$($nic.IfIndex)_run$r.json"
        # NIC 指定: --nic-exact（完全一致・VELO-12）が使える場合は常にそれを使う。
        # 解決に失敗した場合（名前重複等 — 事前チェックで通常は除外済み）CLI は
        # 送信前に exit 2 で失敗し、下の「CLI 失敗」行として記録される（混測しない）。
        $nicSelector = if ($script:SupportsNicExact) { '--nic-exact' } else { '--nic' }
        $cliArgs = @('transfer', '--host', $ServerIp, '--port', "$ServerPort",
            '--connections', "$ConnectionsPerNic", '--bytes', "$BytesPerConnection",
            '--strategy', $Strategy, $nicSelector, $nic.Name, '--op-timeout', "$OpTimeoutSec", '--json')
        if ($IncludeWifi) { $cliArgs += '--include-wireless' }

        $res = Invoke-MultiLan -CliArguments $cliArgs -StdOutFile $outFile -StdErrFile "$outFile.err"
        $afterSnap = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
        $after = $afterSnap.Snapshot

        if ($res.ExitCode -ne 0) {
            $errPreview = ($res.StdErr -split "`n" | Select-Object -First 2) -join ' / '
            Write-Warning "multilan transfer 失敗 (exit $($res.ExitCode)): $errPreview"
            $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $ConnectionsPerNic -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
                -RealFailure $true `
                -Note "CLI 失敗 (exit $($res.ExitCode))"
            continue
        }

        try {
            $stats = ConvertFrom-TransferStats -Json $res.StdOut
        }
        catch {
            Write-Warning "transfer JSON の解析に失敗: $($_.Exception.Message)"
            $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $ConnectionsPerNic -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
                -RealFailure $true `
                -Note "JSON 解析失敗: $($_.Exception.Message)"
            continue
        }

        # 混測ガード: PerNic にターゲット以外の NIC が含まれたらその run は無効
        $foreign = @($stats.PerNic | Where-Object { $_.InterfaceIndex -ne $nic.IfIndex })
        $targetEntry = @($stats.PerNic | Where-Object { $_.InterfaceIndex -eq $nic.IfIndex }) | Select-Object -First 1
        $appBytes = if ($targetEntry) { $targetEntry.BytesSent } else { [long]0 }

        # 実送出 NIC 検証（対象 NIC のカウンタ増分 — PASS / FAIL / NOT_OBSERVABLE、VELO-20）。
        # 「カウンタ取得成功なし」（環境制限 → NOT_OBSERVABLE）と「増分が閾値未満」
        # （実失敗信号 → FAIL）を混同しない。before/after の取得元が異なる場合は
        # 累積値の起点が異なるため増分を比較できない → NOT_OBSERVABLE。
        $sendCheck = 'NOT_OBSERVABLE'
        $ver = $null
        $counterDelta = $null
        $counterSource = $null
        $verNote = ''
        $beforeEntry = if ($before.ContainsKey($nic.IfIndex)) { $before[$nic.IfIndex] } else { $null }
        $afterEntry = if ($after.ContainsKey($nic.IfIndex)) { $after[$nic.IfIndex] } else { $null }
        if ($null -eq $beforeEntry -or $null -eq $afterEntry) {
            $missSnap = if ($null -eq $beforeEntry) { $beforeSnap } else { $afterSnap }
            $verNote = 'カウンタ取得成功なし: ' + (Get-SnapshotMissReason -Snap $missSnap -IfIndex $nic.IfIndex)
        }
        elseif ($beforeEntry.Source -ne $afterEntry.Source) {
            $verNote = "カウンタ取得元が前後スナップショットで変更 ($($beforeEntry.Source) → $($afterEntry.Source)) — 増分を比較不能"
        }
        else {
            $counterDelta = $afterEntry.SentBytes - $beforeEntry.SentBytes
            $counterSource = $afterEntry.Source
            $outcome = Get-SendVerificationOutcome -CounterDeltaBytes $counterDelta -AppBytes $appBytes -MinRatio $MinSentRatio
            $sendCheck = $outcome.Outcome
            $ver = $outcome.Verification
            if ($sendCheck -ne 'PASS') { $verNote = $outcome.Reason }
        }

        # 対象外 NIC の静寂確認（カウンタ取得不能 / 取得元変更の対象外 NIC は
        # 静寂チェック不能としてスキップし、Note に記録する — VELO-20）
        $quietThresholdMB = Get-EffectiveQuietThresholdMB -AppBytes $appBytes -FixedMB $QuietThresholdMB -RelativePercent $QuietRelativePercent
        $otherMaxMB = 0.0
        $othersQuiet = $true
        $quietUnchecked = @()
        foreach ($other in $candidates) {
            if ($other.IfIndex -eq $nic.IfIndex) { continue }
            $b = if ($before.ContainsKey($other.IfIndex)) { $before[$other.IfIndex] } else { $null }
            $a = if ($after.ContainsKey($other.IfIndex)) { $after[$other.IfIndex] } else { $null }
            if ($null -eq $b -or $null -eq $a -or $b.Source -ne $a.Source) { $quietUnchecked += $other.Name; continue }
            $d = $a.SentBytes - $b.SentBytes
            $maxMB = [math]::Max([math]::Abs($d), 0) / 1MB
            if ($maxMB -gt $otherMaxMB) { $otherMaxMB = $maxMB }
            if ($maxMB -gt $quietThresholdMB) { $othersQuiet = $false }
        }

        $gbps = if ($res.ElapsedSeconds -gt 0) { [math]::Round($appBytes * 8 / $res.ElapsedSeconds / 1e9, 3) } else { 0 }
        if (-not $singleBpsByNic.ContainsKey($nic.Name)) { $singleBpsByNic[$nic.Name] = @() }
        $singleBpsByNic[$nic.Name] += $(if ($res.ElapsedSecondsUnrounded -gt 0) { $appBytes * 8 / $res.ElapsedSecondsUnrounded } else { 0 })
        # 成否はスナップショット時点の状態別数ではなく「完了接続」で判定する:
        # 接続は正常完了すると Established → Closed へ遷移するため、実行終了時の
        # 成功 run は Established=0・Closed=N・Failed=0 となり得る。
        $completedConnections = $stats.Established + $stats.Closed
        # 実失敗信号（RealFailure）: 混測 / 完了接続 0 / 失敗接続 / 送出検証 FAIL /
        # 対象外 NIC の増分超過。NOT_OBSERVABLE（取得不能）は含めない（VELO-20）。
        $realFailure = ($foreign.Count -gt 0) -or ($completedConnections -le 0) -or ($stats.Failed -gt 0) -or
            ($sendCheck -eq 'FAIL') -or (-not $othersQuiet)
        # Verified（厳密）: 実失敗なし かつ 対象 NIC の送出検証が PASS（取得不能は
        # PASS ではない — だが RealFailure でもない）。
        $verified = (-not $realFailure) -and ($sendCheck -eq 'PASS')

        $noteParts = @()
        if ($foreign.Count -gt 0) { $noteParts += "混測: 対象外 NIC の PerNic エントリ $($foreign.Count) 件" }
        if ($completedConnections -le 0) { $noteParts += '完了接続 0' }
        if ($stats.Failed -gt 0) { $noteParts += "失敗接続 $($stats.Failed)" }
        if ($verNote) { $noteParts += $verNote }
        if (-not $othersQuiet) { $noteParts += "対象外 NIC 増分 $([math]::Round($otherMaxMB, 2)) MB > 閾値 $([math]::Round($quietThresholdMB, 2)) MB" }
        if ($quietUnchecked.Count -gt 0) { $noteParts += "対象外 NIC の静寂チェック不能（カウンタ取得成功なし）: $($quietUnchecked -join ', ')" }

        $mark = switch ($sendCheck) {
            'PASS'           { if ($verified) { 'OK' } else { 'NG' } }
            'FAIL'           { 'NG' }
            default          { 'N/O' }
        }
        if ($ver) {
            Write-Host ("  送出検証 [$mark/$sendCheck] NIC カウンタ増分 {0:N1} MB / アプリ転送 {1:N1} MB (比 {2}, 閾値 {3}, ソース {4}) / 対象外 NIC 最大 {5:N2} MB (閾値 {6:N1} MB)" -f `
                $ver.CounterMB, $ver.AppMB, $ver.Ratio, $MinSentRatio, $counterSource, $otherMaxMB, $quietThresholdMB)
        }
        else {
            Write-Host "  送出検証 [$mark/$sendCheck] $($noteParts -join '; ')"
        }
        Write-Host ("  {0:N2} Gbps（アプリ転送 {1:N1} MB / 経過 {2:N1} 秒・CLI 起動+接続確立を含む）" -f $gbps, ($appBytes / 1MB), $res.ElapsedSeconds)

        $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run $r -ElapsedSeconds $res.ElapsedSeconds `
            -Connections $ConnectionsPerNic -AppMB ([math]::Round($appBytes / 1MB, 2)) -TotalGbps $gbps `
            -Established $stats.Established -Failed $stats.Failed -Verified $verified `
            -SendCheck $sendCheck -RealFailure $realFailure -Note ($noteParts -join '; ')

        $perNicRows += [PSCustomObject]@{
            Timestamp     = (Get-Date).ToString('s')
            Mode          = 'Single'
            Scope         = $nic.Name
            Run           = $r
            Nic           = $nic.Name
            IfIndex       = $nic.IfIndex
            AppMB         = [math]::Round($appBytes / 1MB, 2)
            # VELO-20: 取得不能時は 0 ではなく null（「未送出」と混同しない）
            CounterDeltaMB = $(if ($null -ne $counterDelta) { [math]::Round($counterDelta / 1MB, 2) } else { $null })
            Ratio         = $(if ($ver) { $ver.Ratio } else { $null })
            Ok            = $(if ($ver) { $ver.Ok } else { $null })
            SendCheck     = $sendCheck
            CounterSource = $counterSource
            OthersQuietMB = [math]::Round($otherMaxMB, 2)
            QuietThresholdMB = [math]::Round($quietThresholdMB, 2)
            Verified      = $verified
            Note          = ($noteParts -join '; ')
        }
    }
}

# ---------------------------------------------------------------------------
# 複数 NIC 同時（multilan transfer — 全候補、--nic 不使用）
# ---------------------------------------------------------------------------
$aggRan = $false
if ($candidates.Count -ge 2) {
    $aggRan = $true
    for ($r = 1; $r -le $Runs; $r++) {
        Write-Host ''
        Write-Host "=== [Aggregate] 全 $($candidates.Count) NIC 同時 Run $r/$Runs （計 $aggConnections 接続） ===" -ForegroundColor Cyan

        $beforeSnap = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
        $before = $beforeSnap.Snapshot
        $outFile = Join-Path $OutputDir "transfer_aggregate_run$r.json"
        $cliArgs = @('transfer', '--host', $ServerIp, '--port', "$ServerPort",
            '--connections', "$aggConnections", '--bytes', "$BytesPerConnection",
            '--strategy', $Strategy, '--op-timeout', "$OpTimeoutSec", '--json')
        if ($IncludeWifi) { $cliArgs += '--include-wireless' }

        $res = Invoke-MultiLan -CliArguments $cliArgs -StdOutFile $outFile -StdErrFile "$outFile.err"
        $afterSnap = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
        $after = $afterSnap.Snapshot

        if ($res.ExitCode -ne 0) {
            $errPreview = ($res.StdErr -split "`n" | Select-Object -First 2) -join ' / '
            Write-Warning "multilan transfer 失敗 (exit $($res.ExitCode)): $errPreview"
            $runRows += New-RunRow -Mode 'Aggregate' -Scope 'ALL' -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $aggConnections -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
                -RealFailure $true `
                -Note "CLI 失敗 (exit $($res.ExitCode))"
            continue
        }

        try {
            $stats = ConvertFrom-TransferStats -Json $res.StdOut
        }
        catch {
            Write-Warning "transfer JSON の解析に失敗: $($_.Exception.Message)"
            $runRows += New-RunRow -Mode 'Aggregate' -Scope 'ALL' -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $aggConnections -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
                -RealFailure $true `
                -Note "JSON 解析失敗: $($_.Exception.Message)"
            continue
        }

        # VELO-20: NIC ごとの送出検証を PASS / FAIL / NOT_OBSERVABLE に分類する。
        # allVerified（厳密）= 全 NIC が PASS。anyRealFailure = 実失敗信号あり
        # （転送 0 = 分散未成立 / 送出検証 FAIL）。NOT_OBSERVABLE は RealFailure に
        # 含めない（「取得不能」と「未送出」の混同防止）。
        $allVerified = $true
        $allCarried = $true
        $anyRealFailure = $false
        $anyNotObservable = $false
        $worstSendCheck = 'PASS'
        foreach ($nic in $candidates) {
            $entry = @($stats.PerNic | Where-Object { $_.InterfaceIndex -eq $nic.IfIndex }) | Select-Object -First 1
            $appBytes = if ($entry) { $entry.BytesSent } else { [long]0 }

            $delta = $null
            $ver = $null
            $counterSource = $null
            $sendCheck = 'NOT_OBSERVABLE'
            $sendNote = ''
            $beforeEntry = if ($before.ContainsKey($nic.IfIndex)) { $before[$nic.IfIndex] } else { $null }
            $afterEntry = if ($after.ContainsKey($nic.IfIndex)) { $after[$nic.IfIndex] } else { $null }
            if ($null -eq $beforeEntry -or $null -eq $afterEntry) {
                $missSnap = if ($null -eq $beforeEntry) { $beforeSnap } else { $afterSnap }
                $sendNote = 'カウンタ取得成功なし: ' + (Get-SnapshotMissReason -Snap $missSnap -IfIndex $nic.IfIndex)
            }
            elseif ($beforeEntry.Source -ne $afterEntry.Source) {
                $sendNote = "カウンタ取得元が前後スナップショットで変更 ($($beforeEntry.Source) → $($afterEntry.Source)) — 増分を比較不能"
            }
            else {
                $delta = $afterEntry.SentBytes - $beforeEntry.SentBytes
                $counterSource = $afterEntry.Source
                $outcome = Get-SendVerificationOutcome -CounterDeltaBytes $delta -AppBytes $appBytes -MinRatio $MinSentRatio
                $sendCheck = $outcome.Outcome
                $ver = $outcome.Verification
                if ($sendCheck -ne 'PASS') { $sendNote = $outcome.Reason }
            }

            # 転送成立 = 完了接続（Established + Closed）> 0 かつ転送バイト > 0。
            # ConnectionsEstablished は時点値（完了後は 0）のため単体では使わない。
            $nicCompleted = $entry.ConnectionsEstablished + $entry.ConnectionsClosed
            $carried = ($null -ne $entry) -and ($nicCompleted -gt 0) -and ($appBytes -gt 0)
            $ok = ($sendCheck -eq 'PASS')
            if (-not $ok) { $allVerified = $false }
            if (-not $carried) { $allCarried = $false }
            if (-not $carried -or $sendCheck -eq 'FAIL') { $anyRealFailure = $true }
            if ($sendCheck -eq 'NOT_OBSERVABLE') { $anyNotObservable = $true }
            if ($sendCheck -eq 'FAIL') { $worstSendCheck = 'FAIL' }
            elseif ($sendCheck -eq 'NOT_OBSERVABLE' -and $worstSendCheck -eq 'PASS') { $worstSendCheck = 'NOT_OBSERVABLE' }

            $mark = switch ($sendCheck) {
                'PASS'  { if ($carried) { 'OK' } else { 'NG' } }
                'FAIL'  { 'NG' }
                default { 'N/O' }
            }
            $deltaText = if ($null -ne $delta) { '{0:N1} MB' -f ($delta / 1MB) } else { 'n/a' }
            Write-Host ("  送出検証 [$mark/$sendCheck] {0} (ifIndex {1}): アプリ {2:N1} MB / NIC カウンタ増分 {3} {4}" -f `
                $nic.Name, $nic.IfIndex, ($appBytes / 1MB), $deltaText,
                $(if ($ver) { "(比 $($ver.Ratio), 閾値 $MinSentRatio, ソース $counterSource)" } else { "($sendNote)" }))

            $perNicRows += [PSCustomObject]@{
                Timestamp      = (Get-Date).ToString('s')
                Mode           = 'Aggregate'
                Scope          = 'ALL'
                Run            = $r
                Nic            = $nic.Name
                IfIndex        = $nic.IfIndex
                AppMB          = [math]::Round($appBytes / 1MB, 2)
                CounterDeltaMB = $(if ($null -ne $delta) { [math]::Round($delta / 1MB, 2) } else { $null })
                Ratio          = $(if ($ver) { $ver.Ratio } else { $null })
                Ok             = $(if ($ver) { $ver.Ok } else { $null })
                SendCheck      = $sendCheck
                CounterSource  = $counterSource
                OthersQuietMB  = $null
                QuietThresholdMB = $null
                Verified       = ($ok -and $carried)
                Note           = $(if (-not $carried) { '転送 0（分散未成立の可能性）' } else { $sendNote })
            }
        }

        $gbps = if ($res.ElapsedSeconds -gt 0) { [math]::Round($stats.TotalBytesSent * 8 / $res.ElapsedSeconds / 1e9, 3) } else { 0 }
        $aggBps += $(if ($res.ElapsedSecondsUnrounded -gt 0) { $stats.TotalBytesSent * 8 / $res.ElapsedSecondsUnrounded } else { 0 })
        $aggCompleted = $stats.Established + $stats.Closed
        # 実失敗信号: 分散未成立 / 送出検証 FAIL / 完了接続 0 / 失敗接続
        $runRealFailure = $anyRealFailure -or ($aggCompleted -le 0) -or ($stats.Failed -gt 0)
        # Verified（厳密）: 全 NIC PASS + 全 NIC 転送成立 + 完了接続あり + 失敗 0
        $verified = $allVerified -and $allCarried -and ($aggCompleted -gt 0) -and ($stats.Failed -eq 0)
        $noteText = ''
        if (-not $allCarried) { $noteText = '転送 0 の NIC あり（分散未成立）' }
        if ($aggCompleted -le 0) { $noteText += ' 完了接続 0' }
        if ($stats.Failed -gt 0) { $noteText += " 失敗接続 $($stats.Failed)" }
        if (-not $runRealFailure -and $anyNotObservable) { $noteText += ' 送出検証が取得不能の NIC あり（NOT_OBSERVABLE — 実失敗ではない）' }

        $mark = if ($verified) { 'OK' } else { if ($runRealFailure) { 'NG' } else { 'N/O' } }
        Write-Host ("  合計 [$mark] {0:N2} Gbps（アプリ転送 {1:N1} MB / 経過 {2:N1} 秒）" -f $gbps, ($stats.TotalBytesSent / 1MB), $res.ElapsedSeconds)

        $runRows += New-RunRow -Mode 'Aggregate' -Scope 'ALL' -Run $r -ElapsedSeconds $res.ElapsedSeconds `
            -Connections $aggConnections -AppMB ([math]::Round($stats.TotalBytesSent / 1MB, 2)) -TotalGbps $gbps `
            -Established $stats.Established -Failed $stats.Failed -Verified $verified `
            -SendCheck $worstSendCheck -RealFailure $runRealFailure -Note $noteText.Trim()
    }
}

# ===========================================================================
# 統計と定量チェック
# ===========================================================================

Write-Host ''
Write-Host '=== 統計 ===' -ForegroundColor Cyan

$singleRuns = @($runRows | Where-Object { $_.Mode -eq 'Single' -and $_.Run -gt 0 })
$aggRuns = @($runRows | Where-Object { $_.Mode -eq 'Aggregate' -and $_.Run -gt 0 })
$blockedNics = @($candidates | Where-Object { $_.FilterAmbiguous })

# 統計系列には「CLI/JSON 失敗で転送 0 の run」を除外する（平均を歪めないため）。
# 失敗 run は runRows/CSV に残り、Verified 不合格として判定側に反映される。
$singleByNic = @{}
foreach ($nic in $unblockedNics) {
    $series = @($singleRuns |
        Where-Object { $_.Scope -eq $nic.Name -and $_.Note -notlike 'CLI 失敗*' -and $_.Note -notlike 'JSON 解析失敗*' } |
        ForEach-Object { [double]$_.TotalGbps })
    if ($series.Count -gt 0) {
        $summary = Get-StatisticsSummary -Values $series
        $singleByNic[$nic.Name] = $summary
        Write-Host ("  単独 {0}: 平均 {1} Gbps / 中央値 {2} / CoV {3} ({4} run)" -f `
            $nic.Name, $summary.Mean, $summary.Median, $(if ($null -eq $summary.CoV) { 'n/a' } else { $summary.CoV }), $summary.Count)
    }
}

$aggSeries = @($aggRuns |
    Where-Object { $_.Note -notlike 'CLI 失敗*' -and $_.Note -notlike 'JSON 解析失敗*' } |
    ForEach-Object { [double]$_.TotalGbps })
$aggSummary = Get-StatisticsSummary -Values $aggSeries
if ($aggSummary) {
    Write-Host ("  合算 ALL: 平均 {0} Gbps / 中央値 {1} / Min {2} / Max {3} / CoV {4} ({5} run)" -f `
        $aggSummary.Mean, $aggSummary.Median, $aggSummary.Min, $aggSummary.Max, $(if ($null -eq $aggSummary.CoV) { 'n/a' } else { $aggSummary.CoV }), $aggSummary.Count)
}

# 合算比（N1 と同じく最速単独 NIC 平均が基準。+BLOCKED NIC がある場合は情報のみ）
# VELO-141: 最速単独 NIC の選択・比・判定は未丸めの観測値で行う。$ratioBest は表示・保存用の丸め値。
# 最速単独 NIC の平均が 0 なら比は算出不能（$null）。
$ratioBestUnrounded = $null
$ratioBest = $null
$ratioText = $null
$ratioOk = $true   # 評価できない場合は比を理由に FAIL にしない（欠測・BLOCKED は別の条件で扱う）
$efficiency = $null
$bestNicName = $null
$sumSingleMean = $null
if ($singleByNic.Count -gt 0 -and $aggSummary) {
    $best = ($singleBpsByNic.GetEnumerator() |
        ForEach-Object { [PSCustomObject]@{ Nic = $_.Key; MeanBps = ($_.Value | Measure-Object -Average).Average } } |
        Sort-Object -Property MeanBps -Descending | Select-Object -First 1)
    $bestNicName = $best.Nic
    $bestMean = [math]::Round([double]$singleByNic[$bestNicName].Mean, 3)
    $sumSingleMean = [math]::Round(($singleByNic.Values | ForEach-Object { [double]$_.Mean } | Measure-Object -Sum).Sum, 3)
    if ($best.MeanBps -gt 0) {
        $ratioBestUnrounded = ($aggBps | Measure-Object -Average).Average / $best.MeanBps
        $ratioBest = [math]::Round($ratioBestUnrounded, 3)
        $ratioOk = ($ratioBestUnrounded -ge $MinAggregationRatio)
        # 丸め値としきい値の大小が判定と食い違って見える場合だけ、未丸めの値を併記する
        $ratioText = "$ratioBest x"
        if (($ratioBest -ge $MinAggregationRatio) -ne $ratioOk) {
            $ratioText += "（未丸め $($ratioBestUnrounded.ToString('R', [cultureinfo]::InvariantCulture))）"
        }
    }
    if ($sumSingleMean -gt 0) { $efficiency = [math]::Round($aggSummary.Mean / $sumSingleMean, 3) }
    if ($null -ne $ratioBest) {
        Write-Host ("  合算比: Aggregate 平均 / 最速単独 NIC($bestNicName) 平均 = {0} / {1} = {2}（しきい値 {3} x）" -f `
            $aggSummary.Mean, $bestMean, $ratioText, $MinAggregationRatio)
    }
    if ($null -ne $efficiency) {
        Write-Host ("  合算効率: Aggregate 平均 / Σ各 NIC 単独平均 = {0} / {1} = {2}" -f $aggSummary.Mean, $sumSingleMean, $efficiency)
    }
    if ($blockedNics.Count -gt 0) {
        Write-Host "  [注意] BLOCKED NIC ($($blockedNics.Count)) があるため、合算比は利用可能な単独 NIC のみによる部分比較です。" -ForegroundColor Yellow
    }
}

# ===========================================================================
# Tailscale 併存（H3）と停止後復元（H4）
# ===========================================================================

$tsAfter = $null
$tsStatusAfter = $null
$tsCheck = $null
if ($CheckTailscale) {
    $tsAfter = Get-TailscaleSnapshot
    $tsStatusAfter = Invoke-TailscaleStatus -OutFile (Join-Path $OutputDir "tailscale_status_after_$stamp.txt")

    $tsPass = $true
    $tsDetail = @()
    if ($tsBefore.AdapterCount -eq 0) { $tsPass = $false; $tsDetail += 'Tailscale アダプター未検出（要求済みだが検証不能）' }
    if (-not $tsBefore.AnyUp) { $tsPass = $false; $tsDetail += '測定開始時に Tailscale アダプターが Up でない' }
    if ($tsStatusBefore.Ran -and $tsStatusBefore.ExitCode -ne 0) { $tsPass = $false; $tsDetail += "tailscale status 失敗 (exit $($tsStatusBefore.ExitCode))" }
    if ($tsStatusAfter.Ran -and $tsStatusAfter.ExitCode -ne 0) { $tsPass = $false; $tsDetail += "測定後 tailscale status 失敗 (exit $($tsStatusAfter.ExitCode))" }

    $tsCheck = [PSCustomObject]@{
        Enabled        = $true
        Pass           = $tsPass
        Detail         = ($tsDetail -join '; ')
        Before         = $tsBefore
        After          = $tsAfter
        StatusBefore   = $tsStatusBefore
        StatusAfter    = $tsStatusAfter
    }
    $mark = if ($tsPass) { 'PASS' } else { 'FAIL' }
    Write-Host ''
    Write-Host "=== Tailscale 併存チェック (H3): [$mark] $($tsDetail -join '; ') ===" -ForegroundColor $(if ($tsPass) { 'Green' } else { 'Red' })
}

# 停止後復元: 既定ルート比較 + 受信側 TCP 再接続 + 任意 DNS
# （VELO-119: 既定経路は 不変 / 変化 / 判定不能 の 3 値。H4 の Pass は従来どおり TCP と DNS だけで決まる）
$routeSnapshotAfter = Get-DefaultRouteSnapshot
$ipv6SnapshotAfter = Get-DefaultRouteSnapshot -AddressFamily IPv6
$routeComparison = Compare-DefaultRouteSnapshot -Before $routeSnapshotBefore -After $routeSnapshotAfter
$ipv6Comparison = Compare-DefaultRouteSnapshot -Before $ipv6SnapshotBefore -After $ipv6SnapshotAfter
$routeText = 'IPv4 既定経路 ' + $routeComparison.Label + $(if ($routeComparison.Detail) { " [$($routeComparison.Detail)]" })
$ipv6Label = $ipv6Comparison.Label
if ($ipv6Comparison.Status -eq 'Unchanged' -and $ipv6SnapshotAfter.Routes.Count -eq 0) {
    $ipv6Label = '既定経路なし（前後とも）'
}
$routeText += ' / IPv6 既定経路 ' + $ipv6Label
if ($ipv6Comparison.Detail) { $routeText += " [$($ipv6Comparison.Detail)]" }
if ($ipv6Comparison.Status -ne 'Unchanged') {
    Write-Warning "IPv6 既定ルート (::/0) $ipv6Label [$($ipv6Comparison.Detail)]"
}
$restoreTcp = Test-RawTcpReceiver -Ip $ServerIp -Port $ServerPort
$dnsOk = $null
$dnsDetail = ''
if ($RestoreProbeDomain) {
    try {
        $addrs = @([System.Net.Dns]::GetHostAddresses($RestoreProbeDomain))
        $dnsOk = ($addrs.Count -gt 0)
        $dnsDetail = ($addrs | ForEach-Object { $_.IPAddressToString }) -join ', '
    }
    catch {
        $dnsOk = $false
        $dnsDetail = $_.Exception.Message
    }
}
$restorePass = $restoreTcp.Ok -and ($null -eq $dnsOk -or $dnsOk)
if ($routeComparison.Status -eq 'Changed') {
    Write-Warning '既定ルート (0.0.0.0/0) または IPv4 インターフェースメトリックが測定前後で異なっています。本スクリプトは設定変更しませんが、外部要因（Tailscale 再接続等）の可能性があります。内容を確認してください。'
}
elseif ($routeComparison.Status -eq 'Indeterminate') {
    Write-Warning '既定ルート (0.0.0.0/0) の前後比較に必要な値を取得できず、不変かどうかを判定できません。'
}
Write-Host ''
Write-Host ("=== 停止後復元チェック (H4): [{0}] TCP 再接続 {1} / {2} / DNS {3} ===" -f `
    $(if ($restorePass) { 'PASS' } else { 'FAIL' }),
    $(if ($restoreTcp.Ok) { 'OK' } else { "NG ($($restoreTcp.Detail))" }),
    $routeText,
    $(if ($null -eq $dnsOk) { 'スキップ' } elseif ($dnsOk) { 'OK' } else { "NG ($dnsDetail)" }))

$restoreCheck = [PSCustomObject]@{
    Pass           = $restorePass
    TcpReconnectOk = $restoreTcp.Ok
    TcpDetail      = $restoreTcp.Detail
    # VELO-119: 判定不能は null（true / false は比較できた場合だけ）。
    # RoutesBefore / RoutesAfter は従来の文字列形式で、取得失敗は null、0 件は空配列。
    RoutesUnchanged = $routeComparison.Unchanged
    RoutesBefore   = (ConvertTo-DefaultRouteStrings -Snapshot $routeSnapshotBefore)
    RoutesAfter    = (ConvertTo-DefaultRouteStrings -Snapshot $routeSnapshotAfter)
    RouteStatus    = $routeComparison.Status
    RouteDetail    = $routeComparison.Detail
    RouteSnapshotBefore = $routeSnapshotBefore
    RouteSnapshotAfter  = $routeSnapshotAfter
    IPv6RouteComparison = $ipv6Comparison
    IPv6RouteSnapshotBefore = $ipv6SnapshotBefore
    IPv6RouteSnapshotAfter  = $ipv6SnapshotAfter
    DnsProbed      = ($null -ne $dnsOk)
    DnsOk          = $dnsOk
    DnsDetail      = $dnsDetail
}

# ===========================================================================
# チェック一覧と総合判定
# ===========================================================================

# --- 判定材料 ---
# VELO-20: 「実失敗信号（RealFailure）」と「カウンタ取得不能（NOT_OBSERVABLE）」を
# 分離して数える。RealFailure = 混測 / 完了接続 0 / 失敗接続 / 送出検証 FAIL /
# 対象外 NIC 増分超過（単独）/ 分散未成立（合算）/ CLI・JSON 失敗。
# NOT_OBSERVABLE（取得不能 = 環境制限）は RealFailure に含めない。
# 単独: 測定済み run（BLOCKED 行 = Run 0 は除外）が 1 件以上あり、かつ実失敗信号なし
$singleFailRuns = @($singleRuns | Where-Object { $_.RealFailure })
$singleUnobservableRuns = @($singleRuns | Where-Object { (-not $_.RealFailure) -and ($_.SendCheck -ne 'PASS') })
$singleBaselineOk = ($singleRuns.Count -gt 0) -and ($singleFailRuns.Count -eq 0)
# 合算: 実行済みかつ実失敗信号なし（全 NIC 転送成立を含む）。
# チェックの Pass は「実失敗信号がない」のみを問う（VELO-20: 取得不能は
# 製品失敗ではない — NOT_OBSERVABLE は Detail に数として明示し、判定は
# PARTIAL 側へ反映する）。
$aggFailRuns = @($aggRuns | Where-Object { $_.RealFailure })
$aggUnobservableRuns = @($aggRuns | Where-Object { (-not $_.RealFailure) -and ($_.SendCheck -ne 'PASS') })
$aggNoRealFailure = ($aggRuns.Count -gt 0) -and ($aggFailRuns.Count -eq 0)
# 定量（合算比・CoV）: 評価可能なものは全て閾値内
$ratioEvaluable = ($null -ne $ratioBest)
$covEvaluable = ($aggSummary -and ($null -ne $aggSummary.CoV))
$covOk = (-not $covEvaluable) -or ($aggSummary.CoV -le $MaxCoV)
# Tailscale: 未要求なら OK。要求済みならチェック通過が必須（黙って成功にしない）
$tsOk = (-not $CheckTailscale) -or ($null -ne $tsCheck -and $tsCheck.Pass)

$checks = @()
$checks += [PSCustomObject]@{
    Item   = '製品候補 NIC の検出（multilan list: 物理候補 2 以上）'
    Pass   = ($candidates.Count -ge 2)
    Detail = "候補 $($candidates.Count) 件: $(($candidates | ForEach-Object { $_.Name }) -join ', ')"
}
$checks += [PSCustomObject]@{
    Item   = '単独 NIC ベースラインの送出検証（カウンタ増分 + 対象外 NIC 静寂）'
    Pass   = $singleBaselineOk
    Detail = "測定済み run $($singleRuns.Count) 件: PASS $($singleRuns.Count - $singleFailRuns.Count - $singleUnobservableRuns.Count) / 実失敗 $($singleFailRuns.Count) / 取得不能 $($singleUnobservableRuns.Count)（VELO-20: 取得不能は実失敗ではない）/ BLOCKED NIC $($blockedNics.Count) 件$(if ($blockedNics.Count -gt 0) { '（--nic 部分一致が曖昧: 既知の制限）' })"
}
if ($aggRan) {
    $checks += [PSCustomObject]@{
        Item   = '複数 NIC 同時の送出検証 + 全 NIC 転送成立（分散）'
        Pass   = $aggNoRealFailure
        Detail = "run $($aggRuns.Count) 件: PASS $($aggRuns.Count - $aggFailRuns.Count - $aggUnobservableRuns.Count) / 実失敗 $($aggFailRuns.Count) / 取得不能 $($aggUnobservableRuns.Count)（VELO-20: 取得不能は実失敗ではない）"
    }
    if ($ratioEvaluable) {
        $checks += [PSCustomObject]@{
            Item   = "Aggregate 平均 >= ${MinAggregationRatio} x 最速単独 NIC 平均"
            Pass   = $ratioOk
            Detail = "$ratioText（最速 '$bestNicName' / Aggregate $($aggSummary.Mean) Gbps）$(if ($blockedNics.Count -gt 0) { ' ※ BLOCKED NIC ありの部分比較' })"
        }
    }
    if ($covEvaluable) {
        $checks += [PSCustomObject]@{
            Item   = "Aggregate CoV <= $MaxCoV"
            Pass   = $covOk
            Detail = "CoV $($aggSummary.CoV)（$($aggSummary.Count) 回）"
        }
    }
}
if ($CheckTailscale) {
    $checks += [PSCustomObject]@{
        Item   = 'Tailscale 併存での非干渉（H3）'
        Pass   = $tsCheck.Pass
        Detail = $tsCheck.Detail
    }
}
$checks += [PSCustomObject]@{
    Item   = '停止後の正常復元（H4: TCP 再接続 + DNS。既定経路は記録のみ）'
    Pass   = $restorePass
    Detail = "TCP $($restoreTcp.Ok) / $routeText / DNS $(if ($null -eq $dnsOk) { 'n/a' } else { $dnsOk })"
}

Write-Host ''
Write-Host '=== チェック一覧 ===' -ForegroundColor Cyan
foreach ($chk in $checks) {
    $mark = if ($chk.Pass) { 'PASS' } else { 'FAIL' }
    Write-Host ("  [{0}] {1} — {2}" -f $mark, $chk.Item, $chk.Detail)
}

# --- 総合判定 ---
#   FAIL    — 実測された信号が基準を満たさない、または H3/H4 の失敗
#             （実失敗信号: 送出検証 FAIL・混測・完了接続 0・失敗接続・
#             対象外 NIC 増分超過・分散未成立・定量条件未達・Tailscale/復元失敗）
#   PARTIAL — 測定は完了したが検証が不完全（実失敗信号なし）:
#             単独ベースラインが未測定（候補 1 本のみ / 全て BLOCKED）、
#             候補 2 未満、NIC 指定が曖昧による BLOCKED NIC あり、または
#             送出検証が取得不能（NOT_OBSERVABLE — VELO-20: カウンタ取得不能は
#             環境制限であり「未送出」とは扱わない。成功でもない）
#   PASS    — 上記すべて充足
#   ※ BLOCKED / NOT_OBSERVABLE は「ツール・OS・環境の制限で測定不能」であり
#     製品失敗ではないため PARTIAL 扱う（報告で明示し、PARTIAL を成功扱いにしない）。
$verdict = 'PASS'
$verdictNotes = @()
if (-not $restorePass) {
    $verdict = 'FAIL'
    $verdictNotes += '停止後復元チェック (H4) 失敗'
}
elseif (-not $tsOk) {
    $verdict = 'FAIL'
    $verdictNotes += 'Tailscale 併存チェック (H3) 失敗'
}
elseif ($singleRuns.Count -eq 0) {
    $verdict = 'PARTIAL'
    $verdictNotes += '単独 NIC ベースラインが未測定（候補なしまたは全て BLOCKED）'
}
elseif ($singleFailRuns.Count -gt 0 -or ($aggRan -and $aggFailRuns.Count -gt 0)) {
    $verdict = 'FAIL'
    if ($singleFailRuns.Count -gt 0) { $verdictNotes += "単独 NIC ベースラインの送出検証に失敗（実失敗信号 $($singleFailRuns.Count) run）" }
    if ($aggRan -and $aggFailRuns.Count -gt 0) { $verdictNotes += "複数 NIC 同時の送出検証に失敗（実失敗信号 $($aggFailRuns.Count) run）" }
}
elseif (-not $ratioOk -or -not $covOk) {
    $verdict = 'FAIL'
    if (-not $ratioOk) { $verdictNotes += "合算比 $ratioText < ${MinAggregationRatio} x" }
    if (-not $covOk) { $verdictNotes += "CoV $($aggSummary.CoV) > $MaxCoV" }
}
elseif ($singleUnobservableRuns.Count -gt 0 -or ($aggRan -and $aggUnobservableRuns.Count -gt 0)) {
    $verdict = 'PARTIAL'
    $verdictNotes += "送出検証が取得不能（NOT_OBSERVABLE — 環境制限であり未送出ではない）: 単独 $($singleUnobservableRuns.Count) run / 合算 $($aggUnobservableRuns.Count) run。カウンタ取得方法の確認には scripts/diagnose-nic-statistics.ps1 を使用"
}
elseif ($candidates.Count -lt 2) {
    $verdict = 'PARTIAL'
    $verdictNotes += '候補 NIC が 2 未満のため合算比較不可'
}
elseif ($blockedNics.Count -gt 0) {
    $verdict = 'PARTIAL'
    $verdictNotes += if ($script:SupportsNicExact) {
        "--nic-exact の完全一致名前重複あり（単独ベースライン BLOCKED: $($blockedNics.Name -join ', ')）"
    }
    else {
        "--nic 部分一致が曖昧な NIC あり（単独ベースライン BLOCKED: $($blockedNics.Name -join ', ')）。--nic-exact 対応 CLI（VELO-12 以降）への更新を推奨"
    }
}

$verdictColor = switch ($verdict) { 'PASS' { 'Green' } 'PARTIAL' { 'Yellow' } default { 'Red' } }
Write-Host ''
Write-Host "=> 総合判定: $verdict $(if ($verdictNotes.Count -gt 0) { "（$($verdictNotes -join ' / ')）" })" -ForegroundColor $verdictColor
Write-Host '   注: この判定は製品 CLI の実機受入ゲート（アプリレベル転送 + NIC カウンタ検証）であり、' -ForegroundColor Yellow
Write-Host '   M1 ゲートの帯域合算定量基準は docs/VALIDATION_PLAN.md セクション 3.3（verify-bandwidth.ps1）が正本。' -ForegroundColor Yellow

# ===========================================================================
# 永続化（JSON / CSV）
# ===========================================================================

$jsonPath = Join-Path $OutputDir "acceptance_$stamp.json"
$runsCsvPath = Join-Path $OutputDir "acceptance_runs_$stamp.csv"
$perNicCsvPath = Join-Path $OutputDir "acceptance_pernic_$stamp.csv"

# --- VELO-20: NIC ごとの送出検証オブザーバビリティ サマリー ---
#   各 NIC の run 単位 PASS / FAIL / NOT_OBSERVABLE 件数と使用カウンタソースを
#   集計する（per-NIC CSV の行から Modes 別にグループ化）。
$sendVerification = [ordered]@{}
foreach ($mode in @('Single', 'Aggregate')) {
    $modeNames = @($perNicRows | Where-Object { $_.Mode -eq $mode } |
        ForEach-Object { $_.Nic } | Sort-Object -Unique)
    $modeMap = [ordered]@{}
    foreach ($n in $modeNames) {
        $nr = @($perNicRows | Where-Object { $_.Mode -eq $mode -and $_.Nic -eq $n })
        $modeMap[$n] = [PSCustomObject]@{
            IfIndex        = $nr[0].IfIndex
            Runs           = $nr.Count
            Pass           = @($nr | Where-Object { $_.SendCheck -eq 'PASS' }).Count
            Fail           = @($nr | Where-Object { $_.SendCheck -eq 'FAIL' }).Count
            NotObservable  = @($nr | Where-Object { $_.SendCheck -eq 'NOT_OBSERVABLE' }).Count
            CounterSources = @($nr | ForEach-Object { $_.CounterSource } |
                    Where-Object { -not [string]::IsNullOrEmpty($_) } | Sort-Object -Unique)
        }
    }
    $sendVerification[$mode] = $modeMap
}

$report = [PSCustomObject]@{
    GeneratedAt = (Get-Date).ToString('s')
    Verdict     = $verdict
    VerdictNotes = $verdictNotes
    Parameters  = [PSCustomObject]@{
        ServerIp             = $ServerIp
        ServerPort           = $ServerPort
        Strategy             = $Strategy
        ConnectionsPerNic    = $ConnectionsPerNic
        BytesPerConnection   = $BytesPerConnection
        Runs                 = $Runs
        IncludeWifi          = [bool]$IncludeWifi
        MinSentRatio         = $MinSentRatio
        QuietThresholdMB     = $QuietThresholdMB
        QuietRelativePercent = $QuietRelativePercent
        MinAggregationRatio  = $MinAggregationRatio
        MaxCoV               = $MaxCoV
        CheckTailscale       = [bool]$CheckTailscale
        RestoreProbeDomain   = $RestoreProbeDomain
        OpTimeoutSec         = $OpTimeoutSec
    }
    Cli         = [PSCustomObject]@{
        Exe              = $script:Cli.Exe
        Description      = $script:Cli.Description
        ListJson         = $listFile
        NicSelectionMode = $script:NicSelectionMode
    }
    # VELO-20: カウンタ取得の計画とフォールバックソースの状態（自己文書化）
    StatisticsSource = [PSCustomObject]@{
        PlanAvailable        = $script:StatisticsPlan.Available
        Selector             = $script:StatisticsPlan.Selector
        PlanReason           = $script:StatisticsPlan.Reason
        PerfFallbackAvailable = (($null -eq $script:PerfInstanceQueryError) -and ($script:PerfInstanceNames.Count -gt 0))
        PerfInstanceCount    = $script:PerfInstanceNames.Count
        PerfQueryError       = $script:PerfInstanceQueryError
    }
    Candidates  = @($candidates | ForEach-Object {
            [PSCustomObject]@{
                Name             = $_.Name
                IfIndex          = $_.IfIndex
                IPv4             = $_.IPv4
                LinkSpeedMbps    = $_.LinkSpeedMbps
                FilterAmbiguous  = $_.FilterAmbiguous
                FilterMatches    = $_.FilterMatches
            }
        })
    CrossCheck  = [PSCustomObject]@{
        ProductCandidates   = $productCandidateNames
        DiagnosticCandidates = $diagCandidates
        Differences         = @($crossCheckDiff | ForEach-Object {
                [PSCustomObject]@{ Side = $_.SideIndicator; Name = $_.InputObject }
            })
    }
    Statistics = [PSCustomObject]@{
        SinglePerNic = $singleByNic
        Aggregate    = $aggSummary
        Comparison   = [PSCustomObject]@{
            BestNic            = $bestNicName
            BestSingleMeanGbps = $(if ($singleByNic.Count -gt 0 -and $bestNicName) { [math]::Round([double]$singleByNic[$bestNicName].Mean, 3) } else { $null })
            SumSingleMeanGbps  = $sumSingleMean
            AggregateMeanGbps  = $(if ($aggSummary) { $aggSummary.Mean } else { $null })
            AggregationRatioVsBest = $ratioBest
            # VELO-141: 判定に使った未丸めの比
            AggregationRatioVsBestUnrounded = $ratioBestUnrounded
            AggregationEfficiency  = $efficiency
        }
    }
    Checks      = $checks
    SendVerification = $sendVerification
    Tailscale   = $tsCheck
    Restore     = $restoreCheck
    Runs        = $runRows
    Caveats     = @(
        'スループットはアプリレベル（CLI の書き込みバイト数）。実送出の主要根拠は NIC カウンタ検証。',
        '経過時間は CLI プロセス起動 + 接続確立を含むため、スループットは下限値。',
        'カウンタ増分には実行中の他トラフィック（Tailscale keepalive 等）のノイズが含まれ得る。',
        'iperf3 -s は multilan transfer と非互換（独自制御プロトコル）。受信側は生 TCP シンクであること。',
        'SendCheck=NOT_OBSERVABLE は「カウンタ取得不能」（環境制限 — 統計インスタンスなし かつ フォールバックソースなし/不一致）であり、「転送が発生しなかった」（FAIL）とは別の判定。送出検証が取得不能の run がある場合、総合判定は PASS ではなく PARTIAL（成功扱いしない）。',
        '統計インスタンスなしの NIC は Win32_PerfRawData_Tcpip_NetworkInterface の累積バイト（BytesSentPersec / BytesReceivedPersec — MURAKUMO 実測で Get-NetAdapterStatistics のカウンタと一致を確認）をフォールバックソースとして使用する（CounterSource 列）。前後スナップショットで取得元が変更された NIC は増分を比較不能（NOT_OBSERVABLE）として扱う。',
        $(if ($script:SupportsNicExact) {
            '単独ベースラインは transfer --nic-exact（完全一致・VELO-12）を使用。完全一致する名前が重複する NIC のみ単独ベースライン不能（BLOCKED）。'
        }
        else {
            'CLI が --nic-exact をサポートしない（--nic-exact 非対応の古いビルド）: 単独ベースラインは transfer --nic（部分一致）を使用するため、NIC 名が包含関係になる構成では単独ベースライン不能（BLOCKED）。'
        })
    )
}
$report | ConvertTo-Json -Depth 10 | Set-Content -Path $jsonPath -Encoding UTF8

$runRows | Export-Csv -Path $runsCsvPath -NoTypeInformation -Encoding UTF8
$perNicRows | Export-Csv -Path $perNicCsvPath -NoTypeInformation -Encoding UTF8

Write-Host ''
Write-Host "JSON: $jsonPath"
Write-Host "CSV (runs)   : $runsCsvPath"
Write-Host "CSV (per-NIC): $perNicCsvPath"
Write-Host "CLI 生 JSON  : $OutputDir\list_*.json / transfer_*.json"
Write-Host ''
Write-Host '完了。判定とチェック一覧、および per-NIC のカウンタ増分をレビューしてください。'

if ($verdict -eq 'FAIL') { exit 1 }
exit 0
