<#
.SYNOPSIS
    VELOCIX — 受入ゲート ツール共有ヘルパー（純粋関数のみ・VELO-8）

.DESCRIPTION
    nic-inventory.ps1 / accept-physical-nics.ps1 が共有する OS 中立の純粋関数集。
    このファイルは「ドットソースして関数定義のみを使う」ことを前提としており、
    単独実行しても main ロジック（計測・出力）は何も実行しない。

    Windows 固有情報（Get-NetAdapter 等）やネットワーク入力は一切行わないため、
    どの OS でも scripts/tests/Test-VelocixAcceptance.ps1 によるロジック検証
    （統計 / JSON・CSV 入出力 / NIC フィルター判定）が可能。

    含まれる関数:
      - Convert-LinkSpeedToMbps        : LinkSpeed（数値 bps / "2.5 Gbps" 文字列）→ Mbps
      - Get-AdapterExclusionReason     : アダプター除外判定（物理候補か、理由付き）
      - Test-NicFilterAmbiguity        : multilan transfer --nic の部分一致曖昧性検出
      - Test-NicExactNameAmbiguity     : multilan transfer --nic-exact の完全一致名前重複検出（VELO-12）
      - Get-EffectiveQuietThresholdMB  : 対象外 NIC 静寂閾値（固定 MB と転送量比の大きい方）
      - Test-CounterVerification       : NIC カウンタ増分 vs アプリ転送量の整合検証
      - Get-Median / Get-Cov / Get-StatisticsSummary : 統計（平均・中央値・CoV）
      - ConvertFrom-TransferStats      : multilan transfer --json の正規化パース
      - ConvertFrom-AdapterListJson    : multilan list --json の正規化パース
      - Get-NetAdapterStatisticsPlan   : Get-NetAdapterStatistics のサポートパラメーター
                                         からセレクターを計画する（純粋関数・VELO-18）
      - Invoke-AdapterStatisticsSnapshot : アダプター別カウンタ採取のランタイム
                                         （子ランスペース + タイムアウト。取得ロジックは
                                         注入式 — Windows 実機なしでモック検証可能・VELO-18）

    Invoke-AdapterStatisticsSnapshot については「純粋関数のみ」の例外としての
    位置づけ: Windows 固有情報（Get-NetAdapterStatistics 等）やネットワーク入力を
    直接行わない — 取得ロジックは呼び出し側がテキストで注入し、子ランスペース内で
    実行するだけ。そのため macOS / Linux の pwsh でも合成データ（モックガッター）で
    タイムアウト / 失敗の捕捉 / 正常取得の全パスを検証できる（scripts/tests/
    Test-NicInventoryStatistics.ps1）。

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8)
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
    除外パターンは verify-bandwidth.ps1 のリストを踏襲（PR #1 でレビュー済み）。
    プロジェクト側の AdapterFilter（C#）はこれより広いパターンリストを持つため、
    両者の判定差は「情報の相違」として報告され得る（accept-physical-nics.ps1 参照）。
#>

# ---------------------------------------------------------------------------
# 除外パターン: 仮想 / VPN / Tailscale / 疑似アダプター（verify-bandwidth.ps1 と同一）
# ---------------------------------------------------------------------------
$script:VelocixExcludePatterns = @(
    'Tailscale', 'TUN', 'Wintun', 'TAP', 'WireGuard', 'Hyper-V', 'WSL',
    'VMware', 'VirtualBox', 'Docker', 'Bluetooth', 'Loopback', 'WAN Miniport',
    'ZeroTier', 'Npcap', 'Solarize', 'Radmin', 'Hamachi'
)

<#
.SYNOPSIS
    LinkSpeed を Mbps（数値）へ変換する。
.DESCRIPTION
    Windows 11 の Get-NetAdapter は "2.5 Gbps" のような文字列を返する場合があり、
    古い API / multilan list の LinkSpeedBps はビット単位の数値を返す。両対応。
    変換不能な場合は 0 を返す（0 は「不明」であり「1Mbps 未満」とは扱わない）。
#>
function Convert-LinkSpeedToMbps {
    param($LinkSpeed)
    if ($null -eq $LinkSpeed) { return 0 }
    if ($LinkSpeed -is [long] -or $LinkSpeed -is [int]) {
        return [math]::Round($LinkSpeed / 1e6)
    }
    $text = [string]$LinkSpeed
    if ($text -match '^\s*([\d\.]+)\s*([KMG])bps\s*$') {
        $value = [double]$Matches[1]
        switch ($Matches[2]) {
            'K' { return [math]::Round($value / 1e3) }
            'M' { return [math]::Round($value) }
            'G' { return [math]::Round($value * 1e3) }
        }
    }
    return 0
}

<#
.SYNOPSIS
    アダプターが物理候補になるかを判定し、除外なら理由を返す（候補なら $null）。
.DESCRIPTION
    判定順（理由表示の優先順）:
      1. Virtual=True（MSFT_NetAdapter.Virtual — 仮想/エミュレートアダプター）
      2. 名前/説明の仮想・VPN・Tailscale パターン一致
      3. 無線（PhysicalMediaType が 802.11）。-IncludeWifi で緩和
      4. Status が Up ではない
      5. 有効な IPv4 アドレスがない（169.254.* は無効）
    PhysicalMediaType は USB NIC で 802.3 を返さない個体があるため、有線判定は
    「802.11（無線）の除外」として行う（verify-bandwidth.ps1 の F5 と同じ方針）。
#>
function Get-AdapterExclusionReason {
    param(
        [AllowNull()][string]$Name,
        [AllowNull()][string]$Description,
        $Virtual,
        [AllowNull()][string]$PhysicalMediaType,
        [bool]$IncludeWifi = $false,
        [AllowNull()][string]$Status,
        [AllowNull()][string]$IPv4
    )

    if ($Virtual -eq $true) { return '仮想アダプター (Virtual=True)' }

    $text = "{0} {1}" -f $Name, $Description
    foreach ($p in $script:VelocixExcludePatterns) {
        if ($text -like "*$p*") { return '仮想/VPN/Tailscale 名パターン一致' }
    }

    if (-not $IncludeWifi -and $PhysicalMediaType -match '802\.11') {
        return "無線 (MediaType=$PhysicalMediaType)"
    }

    if ($Status -and $Status -ne 'Up') { return "Status=$Status（Up ではない）" }

    if ([string]::IsNullOrWhiteSpace($IPv4)) { return 'IPv4 アドレスなし' }

    return $null
}

<#
.SYNOPSIS
    multilan transfer --nic（部分一致・大文字小文字を区別しない）の曖昧性を検出する。
.DESCRIPTION
    CLI は NicName.Contains(filter, OrdinalIgnoreCase) でバインドを絞り込む。
    ターゲット名が他の候補名にも部分一致する場合（例: "Ethernet" と "Ethernet 2"）、
    単独 NIC 測定を一意に指定できない。この場合、その NIC の単独ベースラインは
    測定不能（BLOCKED）とし、混測された run を統計に混ぜない根拠とする。
    判定は CLI と同様に String.IndexOf(OrdinalIgnoreCase) を使う
    （-like のワイルドカードエスケープ問題 [ ] を避けるため）。
#>
function Test-NicFilterAmbiguity {
    param(
        [Parameter(Mandatory = $true)][string]$TargetName,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$AllNames
    )

    $matches = @($AllNames | Where-Object {
            $_.IndexOf($TargetName, [StringComparison]::OrdinalIgnoreCase) -ge 0
        })
    return [PSCustomObject]@{
        Ambiguous = ($matches.Count -gt 1)
        Matches   = $matches
    }
}

<#
.SYNOPSIS
    multilan transfer --nic-exact（完全一致・大文字小文字を区別しない）の名前重複を検出する（VELO-12）。
.DESCRIPTION
    CLI の --nic-exact はアダプター名 / アダプター Id / IPv4 ifIndex に「完全一致
    （部分一致なし・トリムなし・大文字小文字を区別しない OrdinalIgnoreCase）」で
    絞り込み、一致が 1 件でない場合は送信前に exit 2 で失敗する（曖昧な一致を
    推測で実行しない）。この事前チェックは、そのうち「完全一致する名前が複数
    アダプターに存在する」ケース（例: 同名の "Ethernet" が 2 本）を検出する。

    範囲（CLI との差分）: CLI は Id（GUID）と ifIndex にも一致させるが、Windows
    ではアダプター GUID と ifIndex はアダプターごとに一意なため、実運用で曖昧性を
    作り得るのは名前重複のみ。名前以外（Id / ifIndex とのクロスフィールド衝突など）
    の曖昧性は、CLI 自身の exit 2（送信前失敗）が受け皿になる。

    判定は CLI と同様に [string]::Equals(OrdinalIgnoreCase) を使う
    （-like のワイルドカードエスケープ問題を避けるため。Test-NicFilterAmbiguity と同じ方針）。
#>
function Test-NicExactNameAmbiguity {
    param(
        [Parameter(Mandatory = $true)][string]$TargetName,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$AllNames
    )

    $matches = @($AllNames | Where-Object {
            [string]::Equals($_, $TargetName, [StringComparison]::OrdinalIgnoreCase)
        })
    return [PSCustomObject]@{
        Ambiguous = ($matches.Count -gt 1)
        Matches   = $matches
    }
}

<#
.SYNOPSIS
    対象外 NIC の静寂閾値（MB）を返す: max(固定 MB, アプリ転送量 MB x 相対%)。
.DESCRIPTION
    固定 MB 閾値はマルチ Gbps 下の Tailscale keepalive / テレメトリ / ARP ノイズで
    誤 NG を招き得るため、転送量の相対値も採用する（verify-bandwidth.ps1 N3 と同じ）。
#>
function Get-EffectiveQuietThresholdMB {
    param(
        [long]$AppBytes,
        [double]$FixedMB = 1.0,
        [double]$RelativePercent = 0.5
    )
    $appMB = $AppBytes / 1MB
    $relativeMB = $appMB * ($RelativePercent / 100)
    return [math]::Max($FixedMB, $relativeMB)
}

<#
.SYNOPSIS
    NIC カウンタ増分とアプリ転送量の整合を検証する（実送出 NIC 確認の中核）。
.DESCRIPTION
    ratio = カウンタ増分 (bytes) / アプリ転送量 (bytes)。
    Ok は (アプリ転送量 > 0) かつ (ratio >= MinRatio)。
    アプリ転送量 0・カウンタ増分負（カウンターリセット等）はすべて Ok=$false。
    ※ カウンタ増分には実行中の他トラフィック（Tailscale 等）のノイズが含まれ得る
      ため、しきい値 1.0 ではなく 0.9 等のマージンを既定にする。
#>
function Test-CounterVerification {
    param(
        [long]$AppBytes,
        [long]$CounterDeltaBytes,
        [double]$MinRatio = 0.9
    )
    $appMB = $AppBytes / 1MB
    $counterMB = $CounterDeltaBytes / 1MB
    $ratio = if ($AppBytes -gt 0) { [math]::Round($CounterDeltaBytes / $AppBytes, 3) } else { 0 }
    $ok = ($AppBytes -gt 0) -and ($ratio -ge $MinRatio)
    return [PSCustomObject]@{
        AppMB      = [math]::Round($appMB, 2)
        CounterMB  = [math]::Round($counterMB, 2)
        Ratio      = $ratio
        Ok         = $ok
    }
}

<#
.SYNOPSIS
    中央値（要素数 0 のとき 0）。
#>
function Get-Median {
    param([double[]]$Values)
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    if ($n -eq 0) { return 0 }
    if ($n % 2 -eq 1) { return $sorted[[int](($n - 1) / 2)] }
    return ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2
}

<#
.SYNOPSIS
    変動係数 CoV（サンプル標準偏差 / 平均）。
.DESCRIPTION
      要素数 < 2   → 0（1 標本では変動を定義できない。ゲート側でRuns要件と併用）
      平均 <= 0    → $null（定義上意味をなさない。JSON 永続化も $null として安全）
    それ以外 → sqrt(分散) / 平均（分散は不偏: n-1）
#>
function Get-Cov {
    param([double[]]$Values)
    $v = @($Values)
    if ($v.Count -lt 2) { return 0 }
    $mean = ($v | Measure-Object -Average).Average
    if ($mean -le 0) { return $null }
    $var = (($v | ForEach-Object { ($_ - $mean) * ($_ - $mean) } | Measure-Object -Sum).Sum) / ($v.Count - 1)
    return [math]::Sqrt($var) / $mean
}

<#
.SYNOPSIS
    スループット系列（Gbps）の要約: Count / Mean / Median / Min / Max / CoV。
.DESCRIPTION
    丸め: Mean・Median・Min・Max は小数 3 桁、CoV は小数 4 桁。
    空系列のときは $null。
#>
function Get-StatisticsSummary {
    param([double[]]$Values)
    $v = @($Values)
    if ($v.Count -eq 0) { return $null }
    $mean = ($v | Measure-Object -Average).Average
    $cov = Get-Cov $v
    $covRounded = if ($null -eq $cov) { $null } else { [math]::Round($cov, 4) }
    return [PSCustomObject]@{
        Count  = $v.Count
        Mean   = [math]::Round($mean, 3)
        Median = [math]::Round((Get-Median $v), 3)
        Min    = [math]::Round(($v | Measure-Object -Minimum).Minimum, 3)
        Max    = [math]::Round(($v | Measure-Object -Maximum).Maximum, 3)
        CoV    = $covRounded
    }
}

<#
.SYNOPSIS
    multilan transfer --json の出力を正規化してパースする。
.DESCRIPTION
    MultiLAN.Core の OutputFormatter.EngineStatsToJson が出力するスキーマ
    （Totals / PerNic / Failures）を検証しながら読み取る。必須フィールド
    （Totals.TotalBytesSent / Totals.Established / Totals.Failed /
    PerNic[].NicName / PerNic[].InterfaceIndex / PerNic[].BytesSent）
    が欠けている場合は例外を投げる（部分データで判定しない）。
       ※ Established / Closed / Failed はスナップショット時点の状態別数。
      接続は正常完了すると Established → Closed へ遷移するため、
      実行終了時の成功 run では Established=0・Closed=N・Failed=0 となり
      得る。成否判定は (Established + Closed) > 0 かつ Failed = 0 を使うこと。

    戻り値:
      TotalBytesSent / Established / Closed / Failed / Cancelled /
      AverageConnectLatencyMs / PerNic[]（NicName, InterfaceIndex,
      BytesSent, ConnectionsEstablished, ConnectionsFailed）/ Failures[] / Raw
#>
function ConvertFrom-TransferStats {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyString()]$Json
    )

    if ([string]::IsNullOrWhiteSpace($Json)) {
        throw 'multilan transfer の JSON が空です（CLI の実行失敗を疑ってください）。'
    }

    $obj = $null
    try { $obj = $Json | ConvertFrom-Json -ErrorAction Stop }
    catch { throw "multilan transfer JSON のパースに失敗: $($_.Exception.Message)" }

    foreach ($required in @('Totals', 'PerNic')) {
        if (-not $obj.PSObject.Properties[$required]) {
            throw "multilan transfer JSON に必須プロパティ '$required' がありません。"
        }
    }
    foreach ($required in @('TotalBytesSent', 'Established', 'Failed')) {
        if (-not $obj.Totals.PSObject.Properties[$required]) {
            throw "multilan transfer JSON の Totals に必須プロパティ '$required' がありません。"
        }
    }

    $perNic = @()
    foreach ($n in @($obj.PerNic)) {
        foreach ($required in @('NicName', 'InterfaceIndex', 'BytesSent')) {
            if (-not $n.PSObject.Properties[$required]) {
                throw "multilan transfer JSON の PerNic エントリに必須プロパティ '$required' がありません。"
            }
        }
        $perNic += [PSCustomObject]@{
            NicName                = [string]$n.NicName
            InterfaceIndex         = [int]$n.InterfaceIndex
            BytesSent              = [long]$n.BytesSent
            ConnectionsEstablished = if ($n.PSObject.Properties['ConnectionsEstablished']) { [int]$n.ConnectionsEstablished } else { 0 }
            ConnectionsClosed      = if ($n.PSObject.Properties['ConnectionsClosed']) { [int]$n.ConnectionsClosed } else { 0 }
            ConnectionsFailed      = if ($n.PSObject.Properties['ConnectionsFailed']) { [int]$n.ConnectionsFailed } else { 0 }
        }
    }

    $failures = @()
    if ($obj.PSObject.Properties['Failures'] -and $obj.Failures) {
        foreach ($f in @($obj.Failures)) {
            $failures += [PSCustomObject]@{
                ConnectionId = if ($f.PSObject.Properties['ConnectionId']) { [int]$f.ConnectionId } else { 0 }
                NicName      = if ($f.PSObject.Properties['NicName']) { [string]$f.NicName } else { '' }
                Reason       = if ($f.PSObject.Properties['Reason']) { [string]$f.Reason } else { '' }
            }
        }
    }

    return [PSCustomObject]@{
        TotalBytesSent         = [long]$obj.Totals.TotalBytesSent
        Established            = [int]$obj.Totals.Established
        Closed                 = if ($obj.Totals.PSObject.Properties['Closed']) { [int]$obj.Totals.Closed } else { 0 }
        Failed                 = [int]$obj.Totals.Failed
        Cancelled              = if ($obj.Totals.PSObject.Properties['Cancelled']) { [int]$obj.Totals.Cancelled } else { 0 }
        AverageConnectLatencyMs = if ($obj.Totals.PSObject.Properties['AverageConnectLatencyMs']) { $obj.Totals.AverageConnectLatencyMs } else { $null }
        PerNic                 = $perNic
        Failures               = $failures
        Raw                    = $obj
    }
}

<#
.SYNOPSIS
    multilan list --json の出力を正規化してパースする。
.DESCRIPTION
    OutputFormatter.AdaptersToJson のスキーマ（Name / IPv4InterfaceIndex /
    LinkSpeedBps / IsCandidate / IsVirtual / ExclusionReason /
    UnicastAddresses[]）を検証しながら読み取る。
    各行: Name, IfIndex（IPv4InterfaceIndex）, LinkSpeedMbps, IPv4
    （最初の有効な IPv4・169.254.* を除外）, IsCandidate, IsVirtual,
    ExclusionReason。必須プロパティ欠如は例外。
#>
function ConvertFrom-AdapterListJson {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyString()]$Json
    )

    if ([string]::IsNullOrWhiteSpace($Json)) {
        throw 'multilan list の JSON が空です。'
    }

    $parsed = $null
    try { $parsed = $Json | ConvertFrom-Json -ErrorAction Stop }
    catch { throw "multilan list JSON のパースに失敗: $($_.Exception.Message)" }

    # 要素 1 件の JSON 配列でも配列として扱う（@() でラップ）
    $rows = @($parsed)
    $result = @()
    foreach ($a in $rows) {
        foreach ($required in @('Name', 'IsCandidate')) {
            if (-not $a.PSObject.Properties[$required]) {
                throw "multilan list JSON のエントリに必須プロパティ '$required' がありません。"
            }
        }

        $ipv4 = $null
        if ($a.PSObject.Properties['UnicastAddresses'] -and $a.UnicastAddresses) {
            foreach ($u in @($a.UnicastAddresses)) {
                $addr = [string]$u.Address
                if ($addr -match '^\d{1,3}(\.\d{1,3}){3}$' -and $addr -notlike '169.254.*') {
                    $ipv4 = $addr
                    break
                }
            }
        }

        $result += [PSCustomObject]@{
            Name           = [string]$a.Name
            IfIndex        = if ($a.PSObject.Properties['IPv4InterfaceIndex']) { [int]$a.IPv4InterfaceIndex } else { 0 }
            LinkSpeedMbps  = if ($a.PSObject.Properties['LinkSpeedBps']) { Convert-LinkSpeedToMbps ([long]$a.LinkSpeedBps) } else { 0 }
            IPv4           = $ipv4
            IsCandidate    = [bool]$a.IsCandidate
            IsVirtual      = if ($a.PSObject.Properties['IsVirtual']) { [bool]$a.IsVirtual } else { $false }
            ExclusionReason = if ($a.PSObject.Properties['ExclusionReason']) { [string]$a.ExclusionReason } else { '' }
        }
    }
    return $result
}

<#
.SYNOPSIS
    Get-NetAdapterStatistics のサポートパラメーターからアダプター指定セレクターを計画する（VELO-18）。
.DESCRIPTION
    Get-NetAdapterStatistics のパラメーターセットは Windows のバージョン / NetAdapter
    モジュールの個体により異なる（実測: NetAdapter 2.0.0.0 には -InterfaceIndex が
    存在せず、-Name と -InterfaceDescription のみ。この場合 -InterfaceIndex を渡すと
    ParameterBindingException — -ErrorAction では抑止できない終了時エラー — となる）。
    呼び出し側が (Get-Command Get-NetAdapterStatistics).Parameters.Keys を渡すと、
    優先順 InterfaceIndex > Name > InterfaceDescription で使うセレクターと理由を返す。
    比較は大文字小文字を無視する（PowerShell のパラメーター名は大小文字を区別しないため）。

    戻り値:
      Available : $false のときカウンタ採取全体をスキップすべき（理由を Reason に入る）
      Selector  : 'InterfaceIndex' / 'Name' / 'InterfaceDescription' / ''（未指定時）
      Reason    : 診断用の人間可読な説明（日本語）

    純粋関数（Windows 呼び出しなし・合成データで検証可能）。
#>
function Get-NetAdapterStatisticsPlan {
    param(
        [AllowNull()][string[]]$SupportedParameters
    )

    if ($null -eq $SupportedParameters -or $SupportedParameters.Count -eq 0) {
        return [PSCustomObject]@{
            Available = $false
            Selector  = ''
            Reason    = 'Get-NetAdapterStatistics が利用不可（NetAdapter モジュール未検出またはパラメーター情報なし）'
        }
    }

    $has = {
        param($name)
        foreach ($p in $SupportedParameters) {
            if ([string]::Equals([string]$p, $name, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
        return $false
    }

    if (& $has 'InterfaceIndex') {
        return [PSCustomObject]@{
            Available = $true
            Selector  = 'InterfaceIndex'
            Reason    = '-InterfaceIndex がサポートされています（ifIndex による正確一致）'
        }
    }
    if (& $has 'Name') {
        return [PSCustomObject]@{
            Available = $true
            Selector  = 'Name'
            Reason    = '-InterfaceIndex がサポートされていないため -Name にフォールバック（アダプター名は一意）'
        }
    }
    if (& $has 'InterfaceDescription') {
        return [PSCustomObject]@{
            Available = $true
            Selector  = 'InterfaceDescription'
            Reason    = '-InterfaceIndex / -Name がサポートされていないため -InterfaceDescription にフォールバック（同一説明のアダプターでは曖昧になるため名前でもう一段絞り込む）'
        }
    }

    return [PSCustomObject]@{
        Available = $false
        Selector  = ''
        Reason    = '-InterfaceIndex / -Name / -InterfaceDescription のいずれもサポートされていません'
    }
}

<#
.SYNOPSIS
    アダプターごとの NIC カウンタを子ランスペース + タイムアウト付きで採取する（VELO-18）。
.DESCRIPTION
    Get-NetAdapterStatistics 系は WMI/CIM 応答スタールで無期限にハングし得る個体がある
    （報告: Windows 11 ホスト差分で nic-inventory.ps1 が停止しない）。本関数は各
    アダプターの取得を別ランスペースで実行し、TimeoutSec 以内に完了しなければ
    そのアダプターを Timeout 記録として打ち切る（メインスレッドは継続し、プロセスも
    正常終了する — 打ち切ったランスペースは Dispose のみで開放し、Stop は呼ばない:
    ストールしたアンマネージド呼び出しで Stop がブロックされるリスクを避けるため）。

    取得ロジックは呼び出し側が「外側波括弧なしの本文テキスト」で注入する
    （param($adapter, $selector) を取り、SentBytes / ReceivedBytes を持つオブジェクト
    または $null を返す。例外を投げてよい）。子ランスペース内で
    [scriptblock]::Create で再パースして実行するため、注入テキストは
    '{ ... }' のように波括弧で包んではならない（包むと ScriptBlock リテラル式として
    パースされ、呼び出し時に内側の ScriptBlock が返ってしまい実行されない — 実測済み）。
    注入式により Windows 実機なしでモック検証できる（ハング / 例外 / $null / 正常）。

    各アダプターの記録（配列要素・入力順を保持）:
      IfIndex / Name        : アダプター識別
      Ok                    : カウンタを取得できたか
      SentBytes / ReceivedBytes : Ok のときのみ
      Failure               : 'Timeout' / 'Error' / 'NoData' / $null（Ok 時）
      Detail                : 人間可読な診断（Timeout / Error / NoData 時）
      ErrorId / ErrorCategory : 捕捉した FQID / カテゴリ（Error 時のみ）。
                                FQID が 'CmdletizationQuery_NotFound*' のものは
                                「統計インスタンスなし（このアダプタータイプでは正常な
                                状態）」を示す locale 非依存のキー（呼び出し側が
                                警告ではなくサマリーに回すための情報）

    注: カウンタの「意味」の検証（増分 vs アプリ転送量）は Test-CounterVerification の
    役割。本関数は採取と失敗の記録のみを行う。
#>
function Invoke-AdapterStatisticsSnapshot {
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Adapters,

        [Parameter(Mandatory)][string]$StatisticsGetterText,

        [Parameter(Mandatory)][string]$SelectorName,

        [ValidateRange(1, 3600)]
        [int]$TimeoutSec = 10
    )

    # 子ランスペースで実行されるラッパー（リテラル ScriptBlock — AddScript で渡す）。
    # 注入ガッターは本文テキストのまま渡され、ランスペース内で Create される。
    $wrapperScript = {
        param($getterText, $adapter, $selector)
        try {
            $sb = [scriptblock]::Create($getterText)
            $result = & $sb $adapter $selector
            [PSCustomObject]@{
                Threw         = $false
                Result        = $result
                ErrorId       = ''
                ErrorCategory = ''
                Message       = ''
            }
        }
        catch {
            [PSCustomObject]@{
                Threw         = $true
                Result        = $null
                ErrorId       = [string]$_.FullyQualifiedErrorId
                ErrorCategory = [string]$_.CategoryInfo.Category
                Message       = [string]$_.Exception.Message
            }
        }
    }

    $records = @()
    foreach ($a in $Adapters) {
        $record = [PSCustomObject]@{
            IfIndex       = [int]$a.ifIndex
            Name          = [string]$a.Name
            Ok            = $false
            SentBytes     = $null
            ReceivedBytes = $null
            Failure       = $null
            Detail        = $null
            ErrorId       = $null
            ErrorCategory = $null
        }

        $ps = $null
        try {
            $ps = [powershell]::Create()
            $null = $ps.AddScript($wrapperScript).AddArgument($StatisticsGetterText).AddArgument($a).AddArgument($SelectorName)
            $handle = $ps.BeginInvoke()
            if (-not $handle.AsyncWaitHandle.WaitOne($TimeoutSec * 1000)) {
                $record.Failure = 'Timeout'
                $record.Detail = "${TimeoutSec} 秒以内にカウンタ取得が完了しませんでした（WMI/CIM 応答スタールの疑い）。このアダプターのカウンタは null として扱います。"
                $records += $record
                continue
            }
            $out = $ps.EndInvoke($handle)
            if ($out.Threw) {
                $record.Failure = 'Error'
                $record.ErrorId = $out.ErrorId
                $record.ErrorCategory = $out.ErrorCategory
                $record.Detail = '{0} / {1}: {2}' -f $out.ErrorId, $out.ErrorCategory, $out.Message
            }
            elseif ($null -eq $out.Result -or
                -not $out.Result.PSObject.Properties['SentBytes'] -or
                -not $out.Result.PSObject.Properties['ReceivedBytes']) {
                $record.Failure = 'NoData'
                $record.Detail = 'カウンタ結果が取得できなかったか SentBytes / ReceivedBytes を含みませんでした。'
            }
            else {
                $record.Ok = $true
                $record.SentBytes = [long]$out.Result.SentBytes
                $record.ReceivedBytes = [long]$out.Result.ReceivedBytes
            }
        }
        catch {
            $record.Failure = 'Error'
            $record.ErrorCategory = [string]$_.CategoryInfo.Category
            $record.Detail = "スナップショット処理中の例外: $($_.Exception.Message)"
        }
        finally {
            # タイムアウトで打ち切ったランスペースも含め必ず開放する。
            # ハングしたガッター（Start-Sleep 等）でも Dispose は即座に戻ることを実測済み。
            if ($null -ne $ps) { $ps.Dispose() }
        }
        $records += $record
    }
    return $records
}
