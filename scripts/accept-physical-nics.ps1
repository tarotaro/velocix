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
      4. 実送出 NIC 確認         — 各測定の前後で Get-NetAdapterStatistics を採取し、
                                   対象 NIC のカウンタ増分 >= MinSentRatio x アプリ転送量
                                   （既定 0.9）。単独測定では対象外 NIC の静寂も必須
      5. 合計スループット        — 平均・中央値・CoV（変動係数）+ 合算比
                                   （Aggregate 平均 / 最速単独 NIC 平均）と合算効率
      6. Tailscale 併存（H3）    — -CheckTailscale 時: アダプター/ルート状態と
                                   tailscale status（読み取り）を前後で記録
      7. 停止後復元（H4）        — 既定ルート (0.0.0.0/0) の前後比較 + 受信側への
                                   TCP 再接続 + （任意）DNS プローブ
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
    成果物の保存先（既定 .\artifacts\acceptance）。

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
    必要環境: Windows 11 x64 実機、物理 NIC 2 本以上（Up・IPv4 あり）、
      LAN 内受信側（multilan sink 等）、.NET 10 SDK またはビルド済み multilan。
      PowerShell 5.1 以上（7 推奨）。
    このスクリプトは macOS 環境で作成のため Windows 実機未実行（誠実な報告:
    未検証）。ロジック部分の静的検証は scripts/tests/Test-VelocixAcceptance.ps1、
    構文チェックは scripts/build.ps1（CI 含む）で実施。
    実機ゲート手順全体は docs/BUILD_GUIDE.md セクション 9。
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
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

if (-not (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue)) {
    throw 'Get-NetAdapter が見つかりません。NetAdapter モジュール（Windows 10/11 標準）が必要です。本スクリプトは Windows 専用です。'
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
        StdOut         = $stdout
        StdErr         = $stderr
    }
}

# 候補 NIC のカウンタ スナップショット（ifIndex -> Sent/Recv bytes）
function Get-CounterSnapshot {
    param([int[]]$IfIndexes)
    $snapshot = @{}
    foreach ($idx in $IfIndexes) {
        $s = Get-NetAdapterStatistics -InterfaceIndex $idx -ErrorAction SilentlyContinue
        if ($s) {
            $snapshot[$idx] = @{
                SentBytes     = [long]$s.SentBytes
                ReceivedBytes = [long]$s.ReceivedBytes
            }
        }
    }
    return $snapshot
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

# 既定ルート (0.0.0.0/0) の正規化スナップショット（比較用）
function Get-DefaultRouteSnapshot {
    return @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        ForEach-Object { '{0}|{1}|{2}|{3}' -f $_.DestinationPrefix, $_.NextHop, $_.InterfaceIndex, $_.RouteMetric } |
        Sort-Object)
}

# ===========================================================================
# 事前準備
# ===========================================================================

if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'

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
$routesBefore = @(Get-DefaultRouteSnapshot)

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

# ===========================================================================
# 測定
# ===========================================================================

$runRows = @()      # run 単位（CSV/JSON）
$perNicRows = @()   # NIC 単位（CSV/JSON）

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

        $before = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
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
        $after = Get-CounterSnapshot -IfIndexes $candidateIfIndexes

        if ($res.ExitCode -ne 0) {
            $errPreview = ($res.StdErr -split "`n" | Select-Object -First 2) -join ' / '
            Write-Warning "multilan transfer 失敗 (exit $($res.ExitCode)): $errPreview"
            $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $ConnectionsPerNic -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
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
                -Note "JSON 解析失敗: $($_.Exception.Message)"
            continue
        }

        # 混測ガード: PerNic にターゲット以外の NIC が含まれたらその run は無効
        $foreign = @($stats.PerNic | Where-Object { $_.InterfaceIndex -ne $nic.IfIndex })
        $targetEntry = @($stats.PerNic | Where-Object { $_.InterfaceIndex -eq $nic.IfIndex }) | Select-Object -First 1
        $appBytes = if ($targetEntry) { $targetEntry.BytesSent } else { [long]0 }

        # 実送出 NIC 検証（対象 NIC のカウンタ増分）
        $ver = $null
        $counterDelta = 0
        $verNote = ''
        if (-not $before.ContainsKey($nic.IfIndex) -or -not $after.ContainsKey($nic.IfIndex)) {
            $verNote = 'カウンタ取得成功なし'
        }
        else {
            $counterDelta = $after[$nic.IfIndex].SentBytes - $before[$nic.IfIndex].SentBytes
            $ver = Test-CounterVerification -AppBytes $appBytes -CounterDeltaBytes $counterDelta -MinRatio $MinSentRatio
        }

        # 対象外 NIC の静寂確認
        $quietThresholdMB = Get-EffectiveQuietThresholdMB -AppBytes $appBytes -FixedMB $QuietThresholdMB -RelativePercent $QuietRelativePercent
        $otherMaxMB = 0.0
        $othersQuiet = $true
        foreach ($other in $candidates) {
            if ($other.IfIndex -eq $nic.IfIndex) { continue }
            if (-not $before.ContainsKey($other.IfIndex) -or -not $after.ContainsKey($other.IfIndex)) { continue }
            $d = $after[$other.IfIndex].SentBytes - $before[$other.IfIndex].SentBytes
            $maxMB = [math]::Max([math]::Abs($d), 0) / 1MB
            if ($maxMB -gt $otherMaxMB) { $otherMaxMB = $maxMB }
            if ($maxMB -gt $quietThresholdMB) { $othersQuiet = $false }
        }

        $gbps = if ($res.ElapsedSeconds -gt 0) { [math]::Round($appBytes * 8 / $res.ElapsedSeconds / 1e9, 3) } else { 0 }
        # 成否はスナップショット時点の状態別数ではなく「完了接続」で判定する:
        # 接続は正常完了すると Established → Closed へ遷移するため、実行終了時の
        # 成功 run は Established=0・Closed=N・Failed=0 となり得る。
        $completedConnections = $stats.Established + $stats.Closed
        $verified = ($null -ne $ver) -and $ver.Ok -and $othersQuiet -and ($foreign.Count -eq 0) -and
            ($completedConnections -gt 0) -and ($stats.Failed -eq 0)

        $noteParts = @()
        if ($foreign.Count -gt 0) { $noteParts += "混測: 対象外 NIC の PerNic エントリ $($foreign.Count) 件" }
        if ($completedConnections -le 0) { $noteParts += '完了接続 0' }
        if ($stats.Failed -gt 0) { $noteParts += "失敗接続 $($stats.Failed)" }
        if ($verNote) { $noteParts += $verNote }
        if (-not $othersQuiet) { $noteParts += "対象外 NIC 増分 $([math]::Round($otherMaxMB, 2)) MB > 閾値 $([math]::Round($quietThresholdMB, 2)) MB" }

        $mark = if ($verified) { 'OK' } else { 'NG' }
        if ($ver) {
            Write-Host ("  送出検証 [$mark] NIC カウンタ増分 {0:N1} MB / アプリ転送 {1:N1} MB (比 {2}, 閾値 {3}) / 対象外 NIC 最大 {4:N2} MB (閾値 {5:N1} MB)" -f `
                $ver.CounterMB, $ver.AppMB, $ver.Ratio, $MinSentRatio, $otherMaxMB, $quietThresholdMB)
        }
        else {
            Write-Host "  送出検証 [$mark] $($noteParts -join '; ')"
        }
        Write-Host ("  {0:N2} Gbps（アプリ転送 {1:N1} MB / 経過 {2:N1} 秒・CLI 起動+接続確立を含む）" -f $gbps, ($appBytes / 1MB), $res.ElapsedSeconds)

        $runRows += New-RunRow -Mode 'Single' -Scope $nic.Name -Run $r -ElapsedSeconds $res.ElapsedSeconds `
            -Connections $ConnectionsPerNic -AppMB ([math]::Round($appBytes / 1MB, 2)) -TotalGbps $gbps `
            -Established $stats.Established -Failed $stats.Failed -Verified $verified -Note ($noteParts -join '; ')

        $perNicRows += [PSCustomObject]@{
            Timestamp     = (Get-Date).ToString('s')
            Mode          = 'Single'
            Scope         = $nic.Name
            Run           = $r
            Nic           = $nic.Name
            IfIndex       = $nic.IfIndex
            AppMB         = [math]::Round($appBytes / 1MB, 2)
            CounterDeltaMB = [math]::Round($counterDelta / 1MB, 2)
            Ratio         = $(if ($ver) { $ver.Ratio } else { $null })
            Ok            = $(if ($ver) { $ver.Ok } else { $false })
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

        $before = Get-CounterSnapshot -IfIndexes $candidateIfIndexes
        $outFile = Join-Path $OutputDir "transfer_aggregate_run$r.json"
        $cliArgs = @('transfer', '--host', $ServerIp, '--port', "$ServerPort",
            '--connections', "$aggConnections", '--bytes', "$BytesPerConnection",
            '--strategy', $Strategy, '--op-timeout', "$OpTimeoutSec", '--json')
        if ($IncludeWifi) { $cliArgs += '--include-wireless' }

        $res = Invoke-MultiLan -CliArguments $cliArgs -StdOutFile $outFile -StdErrFile "$outFile.err"
        $after = Get-CounterSnapshot -IfIndexes $candidateIfIndexes

        if ($res.ExitCode -ne 0) {
            $errPreview = ($res.StdErr -split "`n" | Select-Object -First 2) -join ' / '
            Write-Warning "multilan transfer 失敗 (exit $($res.ExitCode)): $errPreview"
            $runRows += New-RunRow -Mode 'Aggregate' -Scope 'ALL' -Run $r -ElapsedSeconds $res.ElapsedSeconds `
                -Connections $aggConnections -AppMB 0 -TotalGbps 0 -Established 0 -Failed 0 -Verified $false `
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
                -Note "JSON 解析失敗: $($_.Exception.Message)"
            continue
        }

        $allVerified = $true
        $allCarried = $true
        foreach ($nic in $candidates) {
            $entry = @($stats.PerNic | Where-Object { $_.InterfaceIndex -eq $nic.IfIndex }) | Select-Object -First 1
            $appBytes = if ($entry) { $entry.BytesSent } else { [long]0 }

            $delta = $null
            $ver = $null
            if ($before.ContainsKey($nic.IfIndex) -and $after.ContainsKey($nic.IfIndex)) {
                $delta = $after[$nic.IfIndex].SentBytes - $before[$nic.IfIndex].SentBytes
                $ver = Test-CounterVerification -AppBytes $appBytes -CounterDeltaBytes $delta -MinRatio $MinSentRatio
            }

            # 転送成立 = 完了接続（Established + Closed）> 0 かつ転送バイト > 0。
            # ConnectionsEstablished は時点値（完了後は 0）のため単体では使わない。
            $nicCompleted = $entry.ConnectionsEstablished + $entry.ConnectionsClosed
            $carried = ($null -ne $entry) -and ($nicCompleted -gt 0) -and ($appBytes -gt 0)
            $ok = ($null -ne $ver) -and $ver.Ok
            if (-not $ok) { $allVerified = $false }
            if (-not $carried) { $allCarried = $false }

            $mark = if ($ok -and $carried) { 'OK' } else { 'NG' }
            $deltaText = if ($null -ne $delta) { '{0:N1} MB' -f ($delta / 1MB) } else { 'n/a' }
            Write-Host ("  送出検証 [$mark] {0} (ifIndex {1}): アプリ {2:N1} MB / NIC カウンタ増分 {3} {4}" -f `
                $nic.Name, $nic.IfIndex, ($appBytes / 1MB), $deltaText,
                $(if ($ver) { "(比 $($ver.Ratio), 閾値 $MinSentRatio)" } else { '(カウンタ取得成功なし)' }))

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
                Ok             = $ok
                OthersQuietMB  = $null
                QuietThresholdMB = $null
                Verified       = ($ok -and $carried)
                Note           = $(if (-not $carried) { '転送 0（分散未成立の可能性）' } else { '' })
            }
        }

        $gbps = if ($res.ElapsedSeconds -gt 0) { [math]::Round($stats.TotalBytesSent * 8 / $res.ElapsedSeconds / 1e9, 3) } else { 0 }
        $aggCompleted = $stats.Established + $stats.Closed
        $verified = $allVerified -and $allCarried -and ($aggCompleted -gt 0) -and ($stats.Failed -eq 0)
        $noteText = ''
        if (-not $allCarried) { $noteText = '転送 0 の NIC あり（分散未成立）' }
        if ($aggCompleted -le 0) { $noteText += ' 完了接続 0' }
        if ($stats.Failed -gt 0) { $noteText += " 失敗接続 $($stats.Failed)" }

        $mark = if ($verified) { 'OK' } else { 'NG' }
        Write-Host ("  合計 [$mark] {0:N2} Gbps（アプリ転送 {1:N1} MB / 経過 {2:N1} 秒）" -f $gbps, ($stats.TotalBytesSent / 1MB), $res.ElapsedSeconds)

        $runRows += New-RunRow -Mode 'Aggregate' -Scope 'ALL' -Run $r -ElapsedSeconds $res.ElapsedSeconds `
            -Connections $aggConnections -AppMB ([math]::Round($stats.TotalBytesSent / 1MB, 2)) -TotalGbps $gbps `
            -Established $stats.Established -Failed $stats.Failed -Verified $verified -Note $noteText.Trim()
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
$ratioBest = $null
$efficiency = $null
$bestNicName = $null
$sumSingleMean = $null
if ($singleByNic.Count -gt 0 -and $aggSummary) {
    $best = ($singleByNic.GetEnumerator() | Sort-Object -Property { $_.Value.Mean } -Descending | Select-Object -First 1)
    $bestNicName = $best.Key
    $bestMean = [math]::Round([double]$best.Value.Mean, 3)
    $sumSingleMean = [math]::Round(($singleByNic.Values | ForEach-Object { [double]$_.Mean } | Measure-Object -Sum).Sum, 3)
    if ($bestMean -gt 0) { $ratioBest = [math]::Round($aggSummary.Mean / $bestMean, 3) }
    if ($sumSingleMean -gt 0) { $efficiency = [math]::Round($aggSummary.Mean / $sumSingleMean, 3) }
    if ($null -ne $ratioBest) {
        Write-Host ("  合算比: Aggregate 平均 / 最速単独 NIC($bestNicName) 平均 = {0} / {1} = {2} x（しきい値 {3} x）" -f `
            $aggSummary.Mean, $bestMean, $ratioBest, $MinAggregationRatio)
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
$routesAfter = @(Get-DefaultRouteSnapshot)
$routesChanged = (($routesBefore -join ',') -ne ($routesAfter -join ','))
$restoreTcp = Test-RawTcpReceiver -Ip $ServerIp -Port $ServerPort
$dnsOk = $null
$dnsDetail = ''
if ($RestoreProbeDomain) {
    try {
        $addrs = @([System.Net.Dns]::GetHostAddresses($RestoreProbeDomain))
        $dnsOk = ($addrs.Count -gt 0)
        $dnsDetail = ($addrs | ForEach-Object { $_.IPToString }) -join ', '
    }
    catch {
        $dnsOk = $false
        $dnsDetail = $_.Exception.Message
    }
}
$restorePass = $restoreTcp.Ok -and ($null -eq $dnsOk -or $dnsOk)
if ($routesChanged) {
    Write-Warning '既定ルート (0.0.0.0/0) が測定前後で異なっています。本スクリプトは設定変更しませんが、外部要因（Tailscale 再接続等）の可能性があります。内容を確認してください。'
}
Write-Host ''
Write-Host ("=== 停止後復元チェック (H4): [{0}] TCP 再接続 {1} / ルート変化 {2} / DNS {3} ===" -f `
    $(if ($restorePass) { 'PASS' } else { 'FAIL' }),
    $(if ($restoreTcp.Ok) { 'OK' } else { "NG ($($restoreTcp.Detail))" }),
    $(if ($routesChanged) { 'あり（要確認）' } else { 'なし' }),
    $(if ($null -eq $dnsOk) { 'スキップ' } elseif ($dnsOk) { 'OK' } else { "NG ($dnsDetail)" }))

$restoreCheck = [PSCustomObject]@{
    Pass           = $restorePass
    TcpReconnectOk = $restoreTcp.Ok
    TcpDetail      = $restoreTcp.Detail
    RoutesUnchanged = (-not $routesChanged)
    RoutesBefore   = $routesBefore
    RoutesAfter    = $routesAfter
    DnsProbed      = ($null -ne $dnsOk)
    DnsOk          = $dnsOk
    DnsDetail      = $dnsDetail
}

# ===========================================================================
# チェック一覧と総合判定
# ===========================================================================

# --- 判定材料 ---
# 単独: 測定済み run（BLOCKED 行 = Run 0 は除外）が 1 件以上あり、かつ全 run が検証合格
$singleFailures = @($singleRuns | Where-Object { -not $_.Verified })
$singleBaselineOk = ($singleRuns.Count -gt 0) -and ($singleFailures.Count -eq 0)
# 合算: 実行済みかつ全 run が検証合格（全 NIC 転送成立を含む）
$aggVerifiedAll = ($aggRuns.Count -gt 0) -and (@($aggRuns | Where-Object { -not $_.Verified }).Count -eq 0)
# 定量（合算比・CoV）: 評価可能なものは全て閾値内
$ratioEvaluable = ($null -ne $ratioBest)
$ratioOk = (-not $ratioEvaluable) -or ($ratioBest -ge $MinAggregationRatio)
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
    Detail = "測定済み run $($singleRuns.Count) 件（不合格 $($singleFailures.Count)）/ BLOCKED NIC $($blockedNics.Count) 件$(if ($blockedNics.Count -gt 0) { '（--nic 部分一致が曖昧: 既知の制限）' })"
}
if ($aggRan) {
    $checks += [PSCustomObject]@{
        Item   = '複数 NIC 同時の送出検証 + 全 NIC 転送成立（分散）'
        Pass   = $aggVerifiedAll
        Detail = "run $($aggRuns.Count) 件 / 全 run 検証合格: $aggVerifiedAll"
    }
    if ($ratioEvaluable) {
        $checks += [PSCustomObject]@{
            Item   = "Aggregate 平均 >= ${MinAggregationRatio} x 最速単独 NIC 平均"
            Pass   = $ratioOk
            Detail = "$ratioBest x（最速 '$bestNicName' / Aggregate $($aggSummary.Mean) Gbps）$(if ($blockedNics.Count -gt 0) { ' ※ BLOCKED NIC ありの部分比較' })"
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
    Item   = '停止後の正常復元（H4: TCP 再接続 + ルート不変 + DNS）'
    Pass   = $restorePass
    Detail = "TCP $($restoreTcp.Ok) / ルート不変 $(-not $routesChanged) / DNS $(if ($null -eq $dnsOk) { 'n/a' } else { $dnsOk })"
}

Write-Host ''
Write-Host '=== チェック一覧 ===' -ForegroundColor Cyan
foreach ($chk in $checks) {
    $mark = if ($chk.Pass) { 'PASS' } else { 'FAIL' }
    Write-Host ("  [{0}] {1} — {2}" -f $mark, $chk.Item, $chk.Detail)
}

# --- 総合判定 ---
#   FAIL    — 実測された信号が基準を満たさない、または H3/H4 の失敗
#             （送出検証失敗・定量条件未達・Tailscale/復元チェック失敗）
#   PARTIAL — 測定は完了したが比較が不完全:
#             単独ベースラインが未測定（候補 1 本のみ / 全て BLOCKED）、
#             候補 2 未満、または NIC 指定が曖昧（--nic-exact 名前重複 /
#             旧 CLI の --nic 部分一致曖昧）による BLOCKED NIC あり
#   PASS    — 上記すべて充足
#   ※ BLOCKED は「ツール/CLI の制限で測定不能」であり製品失敗ではないため
#     PARTIAL 扱う（報告で明示し、PARTIAL を成功扱いにしない）。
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
elseif (-not $singleBaselineOk) {
    $verdict = 'FAIL'
    $verdictNotes += '単独 NIC ベースラインの送出検証に失敗'
}
elseif ($aggRan -and -not $aggVerifiedAll) {
    $verdict = 'FAIL'
    $verdictNotes += '複数 NIC 同時の送出検証に失敗'
}
elseif (-not $ratioOk -or -not $covOk) {
    $verdict = 'FAIL'
    if (-not $ratioOk) { $verdictNotes += "合算比 ${ratioBest} x < ${MinAggregationRatio} x" }
    if (-not $covOk) { $verdictNotes += "CoV $($aggSummary.CoV) > $MaxCoV" }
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
            AggregationEfficiency  = $efficiency
        }
    }
    Checks      = $checks
    Tailscale   = $tsCheck
    Restore     = $restoreCheck
    Runs        = $runRows
    Caveats     = @(
        'スループットはアプリレベル（CLI の書き込みバイト数）。実送出の主要根拠は NIC カウンタ検証。',
        '経過時間は CLI プロセス起動 + 接続確立を含むため、スループットは下限値。',
        'カウンタ増分には実行中の他トラフィック（Tailscale keepalive 等）のノイズが含まれ得る。',
        'iperf3 -s は multilan transfer と非互換（独自制御プロトコル）。受信側は生 TCP シンクであること。',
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
