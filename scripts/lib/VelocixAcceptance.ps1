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
      - Get-SendVerificationOutcome    : 送出検証を PASS / FAIL / NOT_OBSERVABLE に
                                         分類する（「取得不能」と「未送出」の混同防止・VELO-20）
      - Get-Median / Get-Cov / Get-StatisticsSummary : 統計（平均・中央値・CoV）
      - ConvertFrom-TransferStats      : multilan transfer --json の正規化パース
      - ConvertFrom-AdapterListJson    : multilan list --json の正規化パース
      - Get-NetAdapterStatisticsPlan   : Get-NetAdapterStatistics のサポートパラメーター
                                         からセレクターを計画する（純粋関数・VELO-18）
      - Resolve-AdapterPerfCounterInstance : アダプター説明 → "Network Interface"
                                         パフォーマンスカウンターオブジェクトのインスタンス名を
                                         解決する（厳密一致のみ・純粋関数・VELO-20）
      - Get-DirectionalCounterOutcome  : 前後スナップショットから方向別検証を三値判定（VELO-27）
      - Get-Iperf3AggregatePorts       : Aggregate の NIC 別 iperf3 ポート割り当て（VELO-27）
      - Get-M1GateVerdict              : M1 ゲート総合判定（PASS/PASS_WITH_NOTE/PARTIAL/FAIL・VELO-27）
      - Get-IterationStats             : 反復系列の統計（平均・標準偏差・CoV・試行数）+
                                         必要反復数充足判定（VELO-93）
      - Get-T2bDistributionStats       : T2b（MultiConn）同一宛先への接続単位分散統計（VELO-93）
      - Get-T2bVerdict                 : T2b 判定（PASS/FAIL/PARTIAL/NOT_EXECUTED・VELO-93）
      - Get-T7EvidenceOutcome          : T7（スリープ復帰後）証跡のスキーマ検証 + 判定（VELO-93）
      - Get-M1AcceptanceVerdict        : M1 受入総合判定（中核ゲート + 反復充足 + T2b + T7・VELO-93）
      - Get-AdapterStatisticsGetterText : Invoke-AdapterStatisticsSnapshot に注入する
                                         カウンタ取得ガッターの本文テキストを返す
                                         （Get-NetAdapterStatistics → 生パフォーマンス
                                         カウンタのフォールバック・VELO-20）
      - Invoke-AdapterStatisticsSnapshot : アダプター別カウンタ採取のランタイム
                                         （子ランスペース + タイムアウト。取得ロジックは
                                         注入式 — Windows 実機なしでモック検証可能・VELO-18。
                                         VELO-20: 取得元の Source と NoData 理由のパススルー）

    Invoke-AdapterStatisticsSnapshot については「純粋関数のみ」の例外としての
    位置づけ: Windows 固有情報（Get-NetAdapterStatistics 等）やネットワーク入力を
    直接行わない — 取得ロジックは呼び出し側がテキストで注入し、子ランスペース内で
    実行するだけ。そのため macOS / Linux の pwsh でも合成データ（モックガッター）で
    タイムアウト / 失敗の捕捉 / 正常取得の全パスを検証できる（scripts/tests/
    Test-NicInventoryStatistics.ps1）。

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8)
    修正: Qwen4-win (Windows/QA) / 2026-12-18 (VELO-20) —
      USB NIC（統計インスタンスなし）のカウンタ取得フォールバック
      （Win32_PerfRawData_Tcpip_NetworkInterface）と送出検証の
      PASS / FAIL / NOT_OBSERVABLE 分類を追加。
    修正: Qwen4-mac (Multica) / 2026-12-24 (VELO-93) —
      M1 受入の機械判定ヘルパーを追加（T2b / T7 / 反復充足）。
      正本基準は docs/VALIDATION_PLAN.md §3.2（テストマトリクス）/
      §3.3（9 条件）。Get-M1GateVerdict（中核 4 項目）は変更しない —
      新関数は「中核ゲート + T2b + T7 + 反復充足」を組み合わせる
      受入判定層であり、未実施を PASS にしないことが不変条件。
    修正: Qwen4-mac (Multica) / 2026-12-24 (VELO-93 再レビュー) —
      Get-T2bVerdict に MinSentRatio criteria（条件 7: >= 0.9 — 実行時
      -MinSentRatio の緩和で PASS 化しない）を追加。Get-T7EvidenceOutcome
      は NicsBefore の空配列を INVALID / 2 本未満を PARTIAL にする
      （T7 手順は 2 NIC × 4 接続 — runbook §4.2）。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-119)。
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
    Ok は (アプリ転送量 > 0) かつ (ratio >= MinRatio)。判定には丸め前の比を使う。
    戻り値の Ratio は表示用に小数 3 桁へ丸めた値で、判定には使わない（VELO-143:
    8996 / 10000 = 0.8996 が 0.9 に丸められ、閾値 0.9 を通過していた）。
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
    # VELO-140: 判定は未丸めの比で行う（Ratio は表示用の丸め値）
    $ratio = if ($AppBytes -gt 0) { $CounterDeltaBytes / $AppBytes } else { 0 }
    $ok = ($AppBytes -gt 0) -and ($ratio -ge $MinRatio)
    return [PSCustomObject]@{
        AppMB      = [math]::Round($appMB, 2)
        CounterMB  = [math]::Round($counterMB, 2)
        Ratio      = [math]::Round($ratio, 3)
        Ok         = $ok
    }
}

<#
.SYNOPSIS
    送出検証の結果を PASS / FAIL / NOT_OBSERVABLE に分類する（VELO-20）。
.DESCRIPTION
    「カウンタを取得できなかった」（環境制限 — NOT_OBSERVABLE）と
    「カウンタは取れたが増分がアプリ転送量に届かない」（実送出検証の失敗信号 —
    FAIL）を混同しないための分類関数。VELO-10 の受入 FAIL 切り分け
    （USB NIC に統計インスタンスなし → 検証不能）で導入。

    引数:
      CounterDeltaBytes : $null なら「カウンタ取得成功なし」（before/after
                          スナップショットの欠如・ソース不一致など）。
                          数値なら Test-CounterVerification に委譲する。
      AppBytes          : アプリレベルの転送量（bytes）。
      MinRatio          : 整合閾値（Test-CounterVerification と同じ）。

    戻り値:
      Outcome      : 'PASS' / 'FAIL' / 'NOT_OBSERVABLE'
      Verification : Test-CounterVerification の結果（NOT_OBSERVABLE 時は $null）
      Reason       : 人間可読な説明（PASS 時は空文字）

    純粋関数（Windows 呼び出しなし・合成データで検証可能）。
#>
function Get-SendVerificationOutcome {
    param(
        [AllowNull()]$CounterDeltaBytes,
        [long]$AppBytes = 0,
        [double]$MinRatio = 0.9
    )

    if ($null -eq $CounterDeltaBytes) {
        return [PSCustomObject]@{
            Outcome      = 'NOT_OBSERVABLE'
            Verification = $null
            Reason       = 'NIC カウンタを取得できなかった（取得不能 — 未送出とは扱わない）'
        }
    }

    $ver = Test-CounterVerification -AppBytes $AppBytes -CounterDeltaBytes ([long]$CounterDeltaBytes) -MinRatio $MinRatio
    $outcome = if ($ver.Ok) { 'PASS' } else { 'FAIL' }
    $reason = if ($ver.Ok) { '' } else {
        '送出検証失敗: カウンタ増分 {0:N2} MB / アプリ転送 {1:N2} MB（比 {2} < 閾値 {3}）' -f `
            $ver.CounterMB, $ver.AppMB, $ver.Ratio, $MinRatio
    }
    return [PSCustomObject]@{
        Outcome      = $outcome
        Verification = $ver
        Reason       = $reason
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
    アダプター説明から "Network Interface" パフォーマンスカウンターオブジェクト
    （Win32_PerfRawData_Tcpip_NetworkInterface）のインスタンス名を解決する（VELO-20）。
.DESCRIPTION
    "Network Interface" パフォーマンスカウンターオブジェクトのインスタンス名は
    アダプターの InterfaceDescription に由来するが、一部文字が置換された形になる
    （実測: MURAKUMO Windows 11 / NetAdapter 2.0.0.0 —
    'Killer(R) ... (210NGW) #2' → 'Killer[R] ... [210NGW] _2'、
    すなわち ( → [ / ) → ] / # → _。英数字・空白・ピリオド・ハイフンはそのまま）。

    照合規則（厳密 — 推測で他のインスタンスに寄せつけない）:
      1. 説明とインスタンス名の完全一致（大文字小文字を無視）が 1 件
      2. 上記置換を適用した説明とインスタンス名の完全一致（大文字小文字を無視）が 1 件
    いずれも一意に決まらない場合（一致 0 件 / 複数件）は Matched=$false のみ返し、
    呼び出し側は「パフォーマンスカウンターソース利用不可」として扱う
    （Get-NetAdapterStatistics のみ → だめなら NOT_OBSERVABLE）。

    置換規則は実測で確認できた 3 文字のみ。これ以外の置換が個体差として存在しても、
    不一致は NOT_OBSERVABLE に落ちるだけであり（誤ったインスタンスへのバインドは
    起らない）、新しい規則の確認後はここに追加する。

    純粋関数（Windows 呼び出しなし・合成データで検証可能）。
#>
function Resolve-AdapterPerfCounterInstance {
    param(
        [AllowNull()][string]$Description,
        [AllowNull()][AllowEmptyCollection()][string[]]$InstanceNames
    )

    if ([string]::IsNullOrWhiteSpace($Description)) {
        return [PSCustomObject]@{ Matched = $false; InstanceName = $null; Reason = 'アダプター説明が空' }
    }
    if ($null -eq $InstanceNames -or $InstanceNames.Count -eq 0) {
        return [PSCustomObject]@{ Matched = $false; InstanceName = $null; Reason = 'パフォーマンスカウンターインスタンス一覧が空' }
    }

    $sanitize = {
        param($text)
        # 実測された置換のみ: ( → [ / ) → ] / # → _（MURAKUMO Windows 11 実測）
        return ($text -replace '\(', '[' -replace '\)', ']' -replace '#', '_')
    }

    $exact = @($InstanceNames | Where-Object {
            [string]::Equals($_, $Description, [StringComparison]::OrdinalIgnoreCase)
        })
    if ($exact.Count -eq 1) {
        return [PSCustomObject]@{ Matched = $true; InstanceName = [string]$exact[0]; Reason = '説明とインスタンス名の完全一致' }
    }

    $sanitized = & $sanitize $Description
    $bySanitized = @($InstanceNames | Where-Object {
            [string]::Equals($_, $sanitized, [StringComparison]::OrdinalIgnoreCase)
        })
    if ($bySanitized.Count -eq 1) {
        return [PSCustomObject]@{ Matched = $true; InstanceName = [string]$bySanitized[0]; Reason = '置換規則 (( → [ / ) → ] / # → _) 適用後の完全一致' }
    }

    $total = $exact.Count + $bySanitized.Count
    $reason = if ($total -eq 0) {
        '一致するインスタンスなし（完全一致・置換後一致のいずれも 0 件）'
    }
    else {
        '一致が複数件（完全一致 {0} 件 + 置換後一致 {1} 件）— 曖昧なため不採用' -f $exact.Count, $bySanitized.Count
    }
    return [PSCustomObject]@{ Matched = $false; InstanceName = $null; Reason = $reason }
}

<#
.SYNOPSIS
    Invoke-AdapterStatisticsSnapshot に注入するカウンタ取得ガッターの本文テキストを返す（VELO-20）。
.DESCRIPTION
    nic-inventory.ps1 / accept-physical-nics.ps1 / diagnose-nic-statistics.ps1 が共有する
    ガッター。外側波括弧なしの本文テキストを返す（[scriptblock]::Create 用 —
    Invoke-AdapterStatisticsSnapshot の注釈参照。波括弧で包むとリテラル式として
    パースされ実行されない）。

    取得順序:
      1. Get-NetAdapterStatistics（-$selector: InterfaceIndex / Name /
         InterfaceDescription — Get-NetAdapterStatisticsPlan の計画どおり）。
         成功時: SentBytes / ReceivedBytes / Source='NetAdapterStatistics'。
      2. 統計インスタンスなし（CmdletizationQuery_NotFound* / 0 件）の場合、
         フォールバックとして Win32_PerfRawData_Tcpip_NetworkInterface の
         BytesSentPersec / BytesReceivedPersec（累積バイト — MURAKUMO 実測で
         Get-NetAdapterStatistics の SentBytes / ReceivedBytes と cross-check
         一致を確認）を使用。インスタンス名は呼び出し側が
         Resolve-AdapterPerfCounterInstance で事前解決し、アダプターオブジェクトの
         PerfInstanceName プロパティとして注入する（ガッター内では CIM 一覧から
         再照合しない — 呼び出し側の厳密一致規則を単一化するため）。
         成功時: Source='PerfCounterRaw'。
      3. どちらも取得不能: NoData（理由付き）。

    予期しないエラー（NotFound 以外の FQID）は再スローする — Invoke-AdapterStatisticsSnapshot の
    Error 記録（FQID / カテゴリ付き）に乗り、本物のエラーを飲み込まない
    （VELO-18 の方針を継承）。

    注: この関数が返すのは「テキスト」であり、Windows 呼び出しを一切実行しない
    （lib の「純粋関数のみ」原則を維持 — 実行は呼び出し側の子ランスペース内のみ）。
#>
function Get-AdapterStatisticsGetterText {
    return @'
param($adapter, $selector)
$ErrorActionPreference = 'Stop'

# --- 1. Get-NetAdapterStatistics（VELO-18 セレクター計画）---
$params = @{}
switch ($selector) {
    'InterfaceIndex'       { $params['InterfaceIndex'] = [int]$adapter.ifIndex }
    'Name'                 { $params['Name'] = [string]$adapter.Name }
    'InterfaceDescription' { $params['InterfaceDescription'] = [string]$adapter.InterfaceDescription }
    default { throw "Unknown selector: $selector" }
}
# -ErrorAction Stop は明示する: $ErrorActionPreference='Stop' だけでは
# 「子ランスペース内の [scriptblock]::Create 済みスクリプトブロック」の文脈で
# 終了時昇格が効かず、NotFound エラーが黙って 0 結果になる個所がある（実測済み）。
$nasResult = $null
try {
    $results = @(Get-NetAdapterStatistics @params -ErrorAction Stop)
    if ($results.Count -eq 1) {
        $nasResult = $results[0]
    }
    elseif ($results.Count -gt 1) {
        # -InterfaceDescription は同一説明のアダプターで複数結果になり得る:
        # アダプター名で一意絞り込みする（一意にならない場合は推測せずフォールバックへ）
        $results = @($results | Where-Object { [string]$_.Name -eq [string]$adapter.Name })
        if ($results.Count -eq 1) { $nasResult = $results[0] }
    }
}
catch {
    # 「統計インスタンスなし」（CmdletizationQuery_NotFound*）は一部の
    # アダプタータイプ（USB NIC・仮想アダプター等）で正常的な状態 —
    # フォールバックへ続行する。それ以外のエラーは再スロー（Error 記録に載せる）。
    $fqid = [string]$_.FullyQualifiedErrorId
    if ($fqid -notlike 'CmdletizationQuery_NotFound*') { throw }
}
if ($null -ne $nasResult) {
    return [PSCustomObject]@{
        SentBytes     = [long]$nasResult.SentBytes
        ReceivedBytes = [long]$nasResult.ReceivedBytes
        Source        = 'NetAdapterStatistics'
    }
}

# --- 2. フォールバック: Win32_PerfRawData_Tcpip_NetworkInterface（VELO-20）---
# 統計インスタンスがないアダプター（実測: USB Ethernet）でも送受信累積バイトを
# 取得できる読み取り専用ソース。BytesSentPersec / BytesReceivedPersec は
# 累積バイト数（MURAKUMO 実測: Get-NetAdapterStatistics の SentBytes /
# ReceivedBytes と cross-check 一致 + 背景トラフィックに対し単調増加を確認）。
$perfProp = $adapter.PSObject.Properties['PerfInstanceName']
if ($null -eq $perfProp -or [string]::IsNullOrWhiteSpace([string]$perfProp.Value)) {
    return [PSCustomObject]@{
        NoData = $true
        Reason = '統計インスタンスなし かつ パフォーマンスカウンターインスタンス名未解決（Resolve-AdapterPerfCounterInstance の結果なし）'
    }
}
$perfAll = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop)
$perf = @($perfAll | Where-Object { [string]$_.Name -eq [string]$perfProp.Value })
if ($perf.Count -eq 0) {
    return [PSCustomObject]@{
        NoData = $true
        Reason = '統計インスタンスなし かつ インスタンス ''{0}'' が Win32_PerfRawData_Tcpip_NetworkInterface に見つからない' -f [string]$perfProp.Value
    }
}
if ($perf.Count -gt 1) {
    return [PSCustomObject]@{
        NoData = $true
        Reason = '統計インスタンスなし かつ インスタンス ''{0}'' が複数件（曖昧）' -f [string]$perfProp.Value
    }
}
return [PSCustomObject]@{
    SentBytes     = [long]$perf[0].BytesSentPersec
    ReceivedBytes = [long]$perf[0].BytesReceivedPersec
    Source        = 'PerfCounterRaw'
}
'@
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
      Source                : Ok 時の取得元（ガッターの戻り値の Source プロパティ。
                              未提供なら $null。VELO-20: 'NetAdapterStatistics' /
                              'PerfCounterRaw' 等 — 呼び出し側が Before/After の
                              ソース不一致を検出するために使う）
      Failure               : 'Timeout' / 'Error' / 'NoData' / $null（Ok 時）
      Detail                : 人間可読な診断（Timeout / Error / NoData 時）。
                              NoData 時: ガッターが { NoData = $true; Reason = '...' }
                              を返した場合はその Reason、それ以外は汎用文言（VELO-20）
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
            Source        = $null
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
            elseif ($null -ne $out.Result -and
                $out.Result.PSObject.Properties['NoData'] -and $out.Result.NoData) {
                # ガッターが「データなし + 理由」を明示したケース（VELO-20）
                $record.Failure = 'NoData'
                $record.Detail = if ($out.Result.PSObject.Properties['Reason'] -and
                        -not [string]::IsNullOrWhiteSpace([string]$out.Result.Reason)) {
                    [string]$out.Result.Reason
                }
                else {
                    'ガッターがデータなしを返しました（理由の指定なし）。'
                }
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
                $record.Source = if ($out.Result.PSObject.Properties['Source']) { [string]$out.Result.Source } else { $null }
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

<#
.SYNOPSIS
    前後カウンタスナップショットから、方向別の送出/受信検証を三値で判定する（VELO-27）。
.DESCRIPTION
    verify-bandwidth.ps1（iperf3 正本）用。Before / After は
    @{ SentBytes; ReceivedBytes; Source } 形式（Get-CounterSnapshot の要素）または $null。

    - どちらかが $null                → NOT_OBSERVABLE（取得不能。未送出 FAIL と混同しない）
    - 前後で Source が異なる          → NOT_OBSERVABLE（取得元が違うカウンタの差分は比較不能）
    - それ以外                        → Get-SendVerificationOutcome に委譲（PASS / FAIL）

    Direction が 'Download' のとき受信バイト（ReceivedBytes）の増分、それ以外は
    送信バイト（SentBytes）の増分を検証対象とする。
    両方向の増分は常に（取得できれば）記録する。

    純粋関数（Windows 呼び出しなし）。
#>
function Get-DirectionalCounterOutcome {
    param(
        [AllowNull()]$Before,
        [AllowNull()]$After,
        [ValidateSet('Upload', 'Download')][string]$Direction = 'Upload',
        [long]$AppBytes = 0,
        [double]$MinRatio = 0.9
    )

    $result = [PSCustomObject]@{
        Outcome            = 'NOT_OBSERVABLE'
        CounterSource      = $null
        SentDeltaBytes     = $null
        ReceivedDeltaBytes = $null
        Verification       = $null
        Reason             = ''
    }

    if ($null -eq $Before -or $null -eq $After) {
        $missing = @()
        if ($null -eq $Before) { $missing += '測定前' }
        if ($null -eq $After) { $missing += '測定後' }
        $result.Reason = "NIC カウンタを取得できなかった（$($missing -join '・') スナップショットなし — 未送出とは扱わない）"
        return $result
    }

    $beforeSource = [string]$Before.Source
    $afterSource = [string]$After.Source
    if ($beforeSource -ne $afterSource) {
        $result.Reason = "カウンタ取得元が前後スナップショットで変更 ($beforeSource → $afterSource) — 増分を比較不能"
        return $result
    }

    $sentDelta = [long]$After.SentBytes - [long]$Before.SentBytes
    $recvDelta = [long]$After.ReceivedBytes - [long]$Before.ReceivedBytes
    $result.CounterSource = $afterSource
    $result.SentDeltaBytes = $sentDelta
    $result.ReceivedDeltaBytes = $recvDelta

    $target = if ($Direction -eq 'Download') { $recvDelta } else { $sentDelta }
    $out = Get-SendVerificationOutcome -CounterDeltaBytes $target -AppBytes $AppBytes -MinRatio $MinRatio
    $result.Outcome = $out.Outcome
    $result.Verification = $out.Verification
    $result.Reason = $out.Reason
    return $result
}

<#
.SYNOPSIS
    Aggregate モードで NIC ごとに使う iperf3 サーバーポートを割り当てる（VELO-27）。
.DESCRIPTION
    標準の iperf3 サーバー（iperf3 -s）は 1 プロセスで同時に 1 テストしか受け付けない
    （2 本目は "the server is busy running a test"）。全 NIC を同一ポートへ同時に
    向けると片方が失敗し、Aggregate 合計が過小になる。NIC i（0 起点）には
    BasePort + i を割り当て、サーバー側では NIC 数ぶん iperf3 -s -p <port> を起動する。

    純粋関数。
#>
function Get-Iperf3AggregatePorts {
    param(
        [ValidateRange(1, 65535)][int]$BasePort = 5201,
        [ValidateRange(1, 64)][int]$Count = 2
    )
    if ($BasePort + $Count - 1 -gt 65535) {
        throw "ポート範囲が 65535 を超えます: $BasePort + $Count"
    }
    return @(0..($Count - 1) | ForEach-Object { $BasePort + $_ })
}

<#
.SYNOPSIS
    M1 帯域合算ゲートの総合判定（PASS / PASS_WITH_NOTE / PARTIAL / FAIL）を決める（VELO-27）。
.DESCRIPTION
    verify-bandwidth.ps1 用。送出検証の三値（VELO-20）をゲートに反映する:
      - 数値チェック（RatioOk / CovOk / AllRunsComplete）のどれかが偽、
        または送出検証に FAIL が 1 つでもある              → FAIL
      - 実失敗はないが NOT_OBSERVABLE が 1 つでもある       → PARTIAL（成功扱いしない）
      - すべて満たし候補 NIC が 2 枚                       → PASS
      - すべて満たし候補 NIC が 2 枚以外                   → PASS_WITH_NOTE
        （1.8x は 2 NIC 基準。3 NIC 以上は ideal ratio ~N で別途評価）
      - SendOutcomes が空                                   → PARTIAL（検証材料なし）

    純粋関数。
#>
function Get-M1GateVerdict {
    param(
        [bool]$RatioOk,
        [bool]$CovOk,
        [bool]$AllRunsComplete = $true,
        [AllowEmptyCollection()][string[]]$SendOutcomes = @(),
        [int]$CandidateCount = 2
    )
    $outcomes = @($SendOutcomes)
    $failCount = @($outcomes | Where-Object { $_ -eq 'FAIL' }).Count
    $unobservableCount = @($outcomes | Where-Object { $_ -eq 'NOT_OBSERVABLE' }).Count

    if (-not $RatioOk -or -not $CovOk -or -not $AllRunsComplete -or $failCount -gt 0) { return 'FAIL' }
    if ($outcomes.Count -eq 0 -or $unobservableCount -gt 0) { return 'PARTIAL' }
    if ($CandidateCount -eq 2) { return 'PASS' }
    return 'PASS_WITH_NOTE'
}

# ---------------------------------------------------------------------------
# VELO-93: M1 受入の機械判定ヘルパー（T2b / T7 / 反復充足）
# 正本基準: docs/VALIDATION_PLAN.md §3.2（テストマトリクス）/ §3.3（9 条件）。
# ゲート条件 4 = T2b、条件 6 = 5 回反復の CoV <= 0.10、条件 7 = 送出検証。
# いずれの関数も「未実施 / 不足を PASS にしない」ことが不変条件。
# すべて純粋関数 — OS 情報・ネットワーク・ファイルシステムへのアクセスなし。
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    反復系列の統計（平均・標準偏差・CoV・試行数）+ 必要反復数充足判定。
.DESCRIPTION
    verify-bandwidth.ps1 の Acceptance.Iterations と回帰テスト用（VELO-93）。
    保存項目は issue VELO-93 の要件どおり 平均 / 標準偏差 / CoV / 試行数
    （+ 中央値 / Min / Max / 必要反復数 / 充足フラグ）。
      - Count < 2            → StdDev / CoV は $null（変動は定義できない）。
        Get-Cov の契約（要素数 < 2 → 0）は「ゲート側で Runs 要件と併用する」
        設計だが、この関数では $null で「評価不能」を明示する（0 と誤読防止）。
      - 平均 <= 0（Count>=2） → CoV は $null（Get-Cov 契約）。
      - RunsSufficient = Count >= RequiredCount
        （VALIDATION_PLAN §3.2: T1/T2/T1d/T2d は 5 回反復 — 条件 6）。
    丸め: Mean/Median/Min/Max/StdDev は小数 3 桁、CoV は小数 4 桁
    （Get-StatisticsSummary と同じ規約）。CoVUnrounded は判定用の未丸め値（VELO-140）。
    純粋関数。
#>
function Get-IterationStats {
    param(
        [double[]]$Values,
        [int]$RequiredCount = 5
    )
    $v = @($Values)
    if ($v.Count -eq 0) {
        return [PSCustomObject]@{
            Count = 0; Mean = $null; Median = $null; StdDev = $null; Min = $null; Max = $null; CoV = $null; CoVUnrounded = $null
            RequiredCount = $RequiredCount; RunsSufficient = $false
        }
    }
    $mean = ($v | Measure-Object -Average).Average
    $stdDev = $null
    $cov = $null
    if ($v.Count -ge 2) {
        $var = (($v | ForEach-Object { ($_ - $mean) * ($_ - $mean) } | Measure-Object -Sum).Sum) / ($v.Count - 1)
        $stdDev = [math]::Round([math]::Sqrt($var), 3)
        $cov = Get-Cov $v   # 平均 <= 0 → $null（Get-Cov 契約）
    }
    return [PSCustomObject]@{
        Count  = $v.Count
        Mean   = [math]::Round($mean, 3)
        Median = [math]::Round((Get-Median $v), 3)
        StdDev = $stdDev
        Min    = [math]::Round(($v | Measure-Object -Minimum).Minimum, 3)
        Max    = [math]::Round(($v | Measure-Object -Maximum).Maximum, 3)
        CoV    = $(if ($null -ne $cov) { [math]::Round($cov, 4) } else { $null })
        CoVUnrounded = $cov
        RequiredCount   = $RequiredCount
        RunsSufficient  = ($v.Count -ge $RequiredCount)
    }
}

<#
.SYNOPSIS
    T2b（MultiConn）の接続単位分散統計 + 正転送充足（同一宛先への分散証跡）。
.DESCRIPTION
    入力は同一宛先 server:port への各接続の転送量（BytesWritten または Gbps）。
    「同一宛先への複数接続が NIC ごとに分散され、全 NIC で実転送が確認できる」
    （H2b / M1 ゲート条件 4）を機械検査可能な証跡にする:
      - AllPositive    : 全接続 > 0（待機接続なし = 分散が成立）
      - ImbalanceRatio : Max / Min（Min > 0 の場合のみ。それ以外は $null）。
        参考情報でありしきい値ではない — VALIDATION_PLAN はバランス閾値を
        定義していないため閾値を勝手に追加しない（記録し、独立レビュー
        §7.5 で評価する）。
      - Count < 2      → StdDev / CoV は $null（Get-IterationStats と同じ規約）
    純粋関数。
#>
function Get-T2bDistributionStats {
    param([double[]]$Values)
    $v = @($Values)
    if ($v.Count -eq 0) {
        return [PSCustomObject]@{
            Count = 0; Mean = $null; Median = $null; StdDev = $null; Min = $null; Max = $null; CoV = $null
            ImbalanceRatio = $null; AllPositive = $false
        }
    }
    $mean = ($v | Measure-Object -Average).Average
    $min = ($v | Measure-Object -Minimum).Minimum
    $max = ($v | Measure-Object -Maximum).Maximum
    $stdDev = $null
    $cov = $null
    if ($v.Count -ge 2) {
        $var = (($v | ForEach-Object { ($_ - $mean) * ($_ - $mean) } | Measure-Object -Sum).Sum) / ($v.Count - 1)
        $stdDev = [math]::Round([math]::Sqrt($var), 3)
        $cov = Get-Cov $v
        if ($null -ne $cov) { $cov = [math]::Round($cov, 4) }
    }
    return [PSCustomObject]@{
        Count  = $v.Count
        Mean   = [math]::Round($mean, 3)
        Median = [math]::Round((Get-Median $v), 3)
        StdDev = $stdDev
        Min    = [math]::Round($min, 3)
        Max    = [math]::Round($max, 3)
        CoV    = $cov
        ImbalanceRatio = $(if ($min -gt 0) { [math]::Round($max / $min, 3) } else { $null })
        AllPositive    = (@($v | Where-Object { $_ -le 0 }).Count -eq 0)
    }
}

<#
.SYNOPSIS
    T2b（MultiConn）の判定: PASS / FAIL / PARTIAL / NOT_EXECUTED（VELO-93）。
.DESCRIPTION
    M1 ゲート条件 4（VALIDATION_PLAN §3.3）: 「同一宛先への複数接続が NIC ごとに
    分散され、全 NIC のカウンタで実送受信が確認できる（H2b）」。
    T2b マトリクスパラメータ（§3.2）: ConnectionsPerNic=4/NIC・30 秒・3 回以上。
    判定順序（実測失敗が不足より優先 — 三値哲学: 未実施≠失敗≠成功）:
      - 未実行                                   → NOT_EXECUTED（PASS にしない）
      - NIC 未転送 / 接続エラー / 待機接続 /
        送出検証 FAIL                            → FAIL
      - criteria 未充足（NIC 数 < RequiredNicCount /
        接続数/NIC < RequiredConnectionsPerNic /
        継続時間 < RequiredDurationSec /
        MinSentRatio < RequiredMinSentRatio）   → PARTIAL
      - 反復 < RequiredRuns（既定 3）            → PARTIAL（反復不足）
      - 送出検証 NOT_OBSERVABLE or 検証材料なし  → PARTIAL（成功扱いしない）
      - すべて満たす                             → PASS
    VELO-93 レビュー修正: criteria（NicCount / ConnectionsPerNic / DurationSec /
    MinSentRatio）を判定に組み込んだ。既定値 0 は「未提示 = 未充足」として
    扱う — 通常実行（-DurationSec 5 / -ConnectionsPerNic 1 / 候補 NIC 1 本 /
    -MinSentRatio 0.1 の緩和）での偽 PASS を防ぐ。呼び出し側は実行時
    パラメータで緩めない固定値を渡すこと。
    純粋関数。
#>
function Get-T2bVerdict {
    param(
        [bool]$Executed,
        [int]$Runs = 0,
        [int]$RequiredRuns = 3,
        [bool]$AllNicsCarried = $true,
        [bool]$AllConnectionsCarried = $true,
        [AllowEmptyCollection()][string[]]$SendOutcomes = @(),
        # VELO-93 レビュー修正: T2b criteria（VALIDATION_PLAN §3.2 / §3.3 条件 4）。
        # 既定 0 = 未提示 → 未充足（PASS にならない）。Required* は固定値で渡す。
        [int]$NicCount = 0,
        [int]$RequiredNicCount = 2,
        [int]$ConnectionsPerNic = 0,
        [int]$RequiredConnectionsPerNic = 4,
        [double]$DurationSec = 0,
        [double]$RequiredDurationSec = 30,
        # VELO-93 再レビュー修正（Claude-mac）: 送出検証のしきい値（条件 7:
        # >= 0.9）。実行時 -MinSentRatio を緩めた実行では SendCheck 自体が
        # 甘くなるため、固定基準未満なら PASS にしない。既定 0 = 未提示 →
        # 未充足（安全側 — 他 criteria と同じ規約）。Required* は固定値で渡す。
        [double]$MinSentRatio = 0,
        [double]$RequiredMinSentRatio = 0.9
    )
    if (-not $Executed) { return 'NOT_EXECUTED' }
    $outcomes = @($SendOutcomes)
    $failCount = @($outcomes | Where-Object { $_ -eq 'FAIL' }).Count
    $unobservableCount = @($outcomes | Where-Object { $_ -eq 'NOT_OBSERVABLE' }).Count
    if (-not $AllNicsCarried -or -not $AllConnectionsCarried -or $failCount -gt 0) { return 'FAIL' }
    # criteria 未充足 → PARTIAL（測定は行われたが M1 基準未達 — PASS にしない）
    if ($NicCount -lt $RequiredNicCount -or
        $ConnectionsPerNic -lt $RequiredConnectionsPerNic -or
        $DurationSec -lt $RequiredDurationSec -or
        $MinSentRatio -lt $RequiredMinSentRatio) { return 'PARTIAL' }
    if ($Runs -lt $RequiredRuns) { return 'PARTIAL' }
    if ($outcomes.Count -eq 0 -or $unobservableCount -gt 0) { return 'PARTIAL' }
    return 'PASS'
}

<#
.SYNOPSIS
    値を数値として解釈する（数値型はそのまま・文字列は不変カルチャで解析）。
    解釈不能なら $null（VELO-93 レビュー修正 — [double] キャストの例外と
    カルチャ依存を避けて構文検証で拒否できるにする）。純粋関数。
#>
function Get-VelocixNumericOrNull {
    param($Value)
    if ($Value -is [double] -or $Value -is [single] -or $Value -is [long] -or
        $Value -is [int] -or $Value -is [decimal] -or $Value -is [byte]) {
        return [double]$Value
    }
    if ($null -eq $Value) { return $null }
    $s = [string]$Value
    if ([string]::IsNullOrWhiteSpace($s)) { return $null }
    $d = 0.0
    if ([double]::TryParse($s, [System.Globalization.NumberStyles]::Float,
            [System.Globalization.CultureInfo]::InvariantCulture, [ref]$d)) {
        return $d
    }
    return $null
}

<#
.SYNOPSIS
    iperf3 -J の end 集計から再送回数・損失率を欠測を保って取り出す（VELO-116）。
.DESCRIPTION
    iperf3 は観測できない指標のキーを出力しない（TCP の損失率、TCP_INFO を
    取得できない送信側の再送回数）。[long]$null は 0 になるため直接変換せず、
    実測 0 は 0、欠測（キー欠落 / null）は $null として返す。
    数値以外・範囲外（負値、100% 超）の値も観測値として扱わない。
    損失率は iperf3 の報告値のみを使い、他の値から推計しない。純粋関数。
#>
function Get-Iperf3TransportMetrics {
    param([AllowNull()]$End)

    $toNumber = {
        param($Value)
        if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
            if ($Value -ge 0) { return $Value }
        }
        return $null
    }
    $retransmits = & $toNumber $End.sum_sent.retransmits
    # Double rounds Int64.MaxValue up to 2^63. Use an exclusive bound for that type.
    if ($retransmits -is [double]) {
        if ($retransmits -ge 9223372036854775808.0 -or [math]::Truncate($retransmits) -ne $retransmits) {
            $retransmits = $null
        }
    }
    elseif ($retransmits -is [decimal]) {
        if ($retransmits -gt [long]::MaxValue -or [decimal]::Truncate($retransmits) -ne $retransmits) {
            $retransmits = $null
        }
    }
    $lostPercent = & $toNumber $End.sum_received.lost_percent
    return [PSCustomObject]@{
        Retransmits = $(if ($null -ne $retransmits) { [long]$retransmits } else { $null })
        LostPercent = $(if ($null -ne $lostPercent -and $lostPercent -le 100) { [double]$lostPercent } else { $null })
    }
}

<#
.SYNOPSIS
    T7（スリープ復帰後）証跡 JSON の構造 + 意味検証（VELO-93）。
.DESCRIPTION
    T7（VALIDATION_PLAN §3.2: 8 接続 / 60 秒 / 1 回）は物理的なスリープ→復帰
    操作を要するため verify-bandwidth.ps1 本体では実施しない。運用者が
    runbook §10 / §4.2 の手順で証跡 JSON を作成し -T7EvidenceFile で添付する。
    期待スキーマ（SchemaVersion 1）:
      { Executed, ResumedAt, SleepStartedAt?,
        Redetect { Ok, NicsBefore[], NicsAfter[], Missing[] },
        Resend   { Ok, ServerIp, Mode, Connections, DurationSec,
                   BytesWritten, Gbps, SendCheck },
        Notes? }
    戻り値 [PSCustomObject]@{ Valid; Verdict; Errors[]; SpecMatch }:
      - INVALID : 構造不足（Executed が bool の true でない / ResumedAt 欠落・
                  解析不能 / Redetect・Resend 欠落 / NicsBefore・NicsAfter・
                  Missing 欠落 / NicsBefore が空（復帰前の NIC 記録なし） /
                  Ok が bool でない / SendCheck 不正 enum /
                  Connections・DurationSec < 1 / 数値フィールドの解釈不能）
                  — 証跡として使えない
      - FAIL    : 構造は正しいが実測失敗（Redetect.Ok=false / Missing 非空 /
                  NicsAfter に NicsBefore からの NIC 消失 / NicsAfter 空 /
                  Resend.Ok=false / SendCheck=FAIL / 転送量ゼロ）
      - PARTIAL : SendCheck=NOT_OBSERVABLE or SpecMatch=false or
                  NicsBefore が 2 本未満（T7 手順は 2 NIC × 4 接続 —
                  runbook §4.2。1 本でも PASS にしない — 再レビュー修正）
                  （T7 マトリクスパラメータ 8 接続 / 60 秒 未達）
      - PASS    : すべて満たす
    Valid = (Verdict -ne 'INVALID')。SpecMatch は構造判定から独立して報告する。
    未実行（Evidence なし）は本関数の対象外 — 呼び出し側が NOT_EXECUTED を
    記録する（PASS にしないことが不変条件）。
    VELO-93 レビュー修正（偽 PASS 防止）:
      - Executed / Redetect.Ok / Resend.Ok は厳密な [bool] 型を要求する
        （[bool] キャストは文字列 "false" を $true に化けさせる — 拒否する）。
      - ResumedAt は不変カルチャで解析する（CurrentCulture 依存のparse
        失敗・誤parseをなくす。'Z' サフィックスは datetimeoffset で補完）。
      - NicsBefore / NicsAfter / Missing は必須フィールド（欠落は INVALID —
        旧実装は @($null).Count = 1 の trap で NicsAfter 欠落を見逃した）。
      - NicsBefore → NicsAfter の NIC 消失を Missing が空でも FAIL にする
        （2 本 → 1 本 + Missing:[] の偽 PASS をふさぐ）。
      - 数値フィールドは Get-VelocixNumericOrNull で解釈する（例外ではなく
        INVALID として報告）。
    純粋関数。
#>
function Get-T7EvidenceOutcome {
    param([AllowNull()][object]$Evidence)

    if ($null -eq $Evidence) {
        return [PSCustomObject]@{ Valid = $false; Verdict = 'INVALID'; Errors = @('evidence is null'); SpecMatch = $false }
    }

    # --- 構造検証（INVALID 対象） ---
    $errors = [System.Collections.Generic.List[string]]::new()
    # 厳密 bool: [bool] キャストは "false" 文字列を $true に化けさせるため不可
    if (-not ($Evidence.PSObject.Properties['Executed'] -and $Evidence.Executed -is [bool] -and $Evidence.Executed)) {
        $errors.Add('Executed が厳密な bool の true でない（未指定 / 非 bool / false）')
    }
    if ([string]::IsNullOrWhiteSpace([string]$Evidence.ResumedAt)) {
        $errors.Add('ResumedAt が未指定')
    }
    else {
        # 不変カルチャで解析（CurrentCulture 依存をなくす — VELO-93 レビュー修正）
        $resumedAt = [datetime]::MinValue
        $parsed = [datetime]::TryParse([string]$Evidence.ResumedAt, [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::None, [ref]$resumedAt)
        if (-not $parsed) {
            # 'Z' / offset 付きは datetimeoffset で補完（ISO 8601）
            $dto = [datetimeoffset]::MinValue
            $parsed = [datetimeoffset]::TryParse([string]$Evidence.ResumedAt, [System.Globalization.CultureInfo]::InvariantCulture,
                [System.Globalization.DateTimeStyles]::None, [ref]$dto)
            if ($parsed) { $resumedAt = $dto.UtcDateTime }
        }
        if (-not $parsed) {
            $errors.Add("ResumedAt を日付として解析できない: '$($Evidence.ResumedAt)'")
        }
    }
    $rd = $Evidence.Redetect
    if ($null -eq $rd) { $errors.Add('Redetect が未指定') }
    else {
        if (-not ($rd.PSObject.Properties['Ok'] -and $rd.Ok -is [bool])) {
            $errors.Add('Redetect.Ok が厳密な bool 型ではない（未指定 / 非 bool）')
        }
        foreach ($f in @('NicsBefore', 'NicsAfter', 'Missing')) {
            if (-not $rd.PSObject.Properties[$f]) { $errors.Add("Redetect.$f が未指定（必須フィールド）") }
        }
        # VELO-93 再レビュー修正（Claude-mac）: NicsBefore が空 = 復帰前の NIC
        # 記録なし → 再検出を確認できない → INVALID（手書き JSON の記入漏れで
        # 起こり得る。フィールドの「欠落」とは別に「空配列 / null」も拒否する）。
        $nbForStruct = $rd.NicsBefore
        if ($rd.PSObject.Properties['NicsBefore'] -and
            $(if ($null -eq $nbForStruct) { 0 } else { @($nbForStruct).Count }) -eq 0) {
            $errors.Add('Redetect.NicsBefore が空（復帰前の NIC 記録なし — 再検出を確認できない）')
        }
    }
    $rs = $Evidence.Resend
    if ($null -eq $rs) {
        $errors.Add('Resend が未指定')
    }
    else {
        if (-not ($rs.PSObject.Properties['Ok'] -and $rs.Ok -is [bool])) {
            $errors.Add('Resend.Ok が厳密な bool 型ではない（未指定 / 非 bool）')
        }
        if ([string]::IsNullOrWhiteSpace([string]$rs.SendCheck)) { $errors.Add('Resend.SendCheck が未指定') }
        elseif (@('PASS', 'FAIL', 'NOT_OBSERVABLE') -notcontains [string]$rs.SendCheck) {
            $errors.Add("Resend.SendCheck が不正な値: '$($rs.SendCheck)'")
        }
        foreach ($f in @('Connections', 'DurationSec', 'BytesWritten', 'Gbps')) {
            if ($null -eq (Get-VelocixNumericOrNull -Value $rs.$f)) {
                $errors.Add("Resend.$f が数値として解釈できない: '$($rs.$f)'")
            }
        }
        $connNum = Get-VelocixNumericOrNull -Value $rs.Connections
        $durNum = Get-VelocixNumericOrNull -Value $rs.DurationSec
        if ($null -ne $connNum -and $connNum -lt 1) { $errors.Add('Resend.Connections が 1 未満') }
        if ($null -ne $durNum -and $durNum -lt 1) { $errors.Add('Resend.DurationSec が 1 未満') }
    }
    if ($errors.Count -gt 0) {
        return [PSCustomObject]@{ Valid = $false; Verdict = 'INVALID'; Errors = @($errors); SpecMatch = $false }
    }

    # --- 意味判定（FAIL > PARTIAL > PASS） ---
    $connVal = Get-VelocixNumericOrNull -Value $rs.Connections
    $durVal = Get-VelocixNumericOrNull -Value $rs.DurationSec
    $specMatch = ($connVal -ge 8) -and ($durVal -ge 60)

    $failReasons = [System.Collections.Generic.List[string]]::new()
    if (-not $rd.Ok) { $failReasons.Add('Redetect.Ok が true ではない（復帰後の再検出失敗）') }
    $missingNics = @($rd.Missing | ForEach-Object { [string]$_ })
    if ($missingNics.Count -gt 0) { $failReasons.Add("復帰後の NIC 欠落: $($missingNics -join ', ')") }
    $nicsBefore = @($rd.NicsBefore | ForEach-Object { [string]$_ })
    $nicsAfter = @($rd.NicsAfter | ForEach-Object { [string]$_ })
    if ($nicsAfter.Count -eq 0) { $failReasons.Add('Redetect.NicsAfter が空') }
    # NIC 消失（Missing が空でも検出 — NicsBefore にあって NicsAfter にないもの）
    $lostNics = @($nicsBefore | Where-Object { $nicsAfter -notcontains $_ })
    if ($lostNics.Count -gt 0) { $failReasons.Add("復帰後に NIC が消滅: $($lostNics -join ', ')（NicsBefore $($nicsBefore.Count) 本 → NicsAfter $($nicsAfter.Count) 本）") }
    if (-not $rs.Ok) { $failReasons.Add('Resend.Ok が true ではない（再送出失敗）') }
    $bytesVal = Get-VelocixNumericOrNull -Value $rs.BytesWritten
    $gbpsVal = Get-VelocixNumericOrNull -Value $rs.Gbps
    if ($bytesVal -le 0 -and $gbpsVal -le 0) { $failReasons.Add('再送出の転送量がない（BytesWritten/Gbps）') }
    if ([string]$rs.SendCheck -eq 'FAIL') { $failReasons.Add('Resend.SendCheck=FAIL（再送出検証失敗）') }
    if ($failReasons.Count -gt 0) {
        return [PSCustomObject]@{ Valid = $true; Verdict = 'FAIL'; Errors = @($failReasons); SpecMatch = $specMatch }
    }

    $partialReasons = [System.Collections.Generic.List[string]]::new()
    if ([string]$rs.SendCheck -eq 'NOT_OBSERVABLE') { $partialReasons.Add('Resend.SendCheck=NOT_OBSERVABLE（成功扱いしない）') }
    if (-not $specMatch) { $partialReasons.Add('T7 マトリクスパラメータ（8 接続 / 60 秒）未達') }
    # VELO-93 再レビュー修正（Claude-mac）: NicsBefore が 1 本でも PASS にしない
    # （T7 手順は 2 NIC × 4 接続 — runbook §4.2。空は構造段で INVALID のため
    # ここでは 1 本の場合のみ到来するが、< 2 で判定する）。
    if ($nicsBefore.Count -lt 2) {
        $partialReasons.Add("Redetect.NicsBefore が $($nicsBefore.Count) 本のみ（< 2 — T7 手順は 2 NIC × 4 接続、runbook §4.2）")
    }
    if ($partialReasons.Count -gt 0) {
        return [PSCustomObject]@{ Valid = $true; Verdict = 'PARTIAL'; Errors = @($partialReasons); SpecMatch = $specMatch }
    }
    return [PSCustomObject]@{ Valid = $true; Verdict = 'PASS'; Errors = @(); SpecMatch = $specMatch }
}

<#
.SYNOPSIS
    M1 受入総合判定（VELO-93）: 中核ゲート + 反復充足 + T2b + T7 の組み合わせ。
.DESCRIPTION
    戻り値 [PSCustomObject]@{ Verdict; Reasons[] }。
    Verdict ∈ PASS / PARTIAL / FAIL / NOT_EVALUATED。
    範囲: verify-bandwidth.ps1 の「単一成果物（1 実行）で判定できる範囲」。
    M1 9 条件の完全充足は upload / download / MultiConn / T7 の成果物一式から
    構成される（runbook §4.4 / 付録F.2・Get-M1AcceptanceComposition）—
    この関数はその構成は行わない。
    判定順序（実測失敗 > 未実施・不足 > 充足 — 未実施を PASS にしない）:
      1. FAIL: CoreVerdict=FAIL / T2b=FAIL / T7=FAIL /
         いずれかの反復群で CoV > MaxCoV（Count>=2）/
         CoV 未定義（Count>=2 かつ平均<=0 等）
      2. PARTIAL: 中核が NOT_EVALUATED / PASS_WITH_NOTE / PARTIAL、
         T2b / T7 が PASS 以外（NOT_EXECUTED / PARTIAL / INVALID / 不正・空・
         未指定の値 — whitelist 方式: 'PASS' 以外のすべてを不足として扱う）、
         Iterations が空（反復データなし — 充足の証跡がない）、
         いずれかの反復群で RunsSufficient=false または DurationSufficient=false
      3. PASS: すべて満たす（Reasons は空）
    Iterations の各要素は Get-IterationStats 出力 + Group / DurationSufficient
    を持つオブジェクト（Group / Count / CoV / RunsSufficient / DurationSufficient /
    RequiredCount を防御的に読む）。
    VELO-93 レビュー修正: T2b / T7 の判定値は blacklist（NOT_EXECUTED /
    PARTIAL / INVALID のみ不足扱い）ではなく whitelist（'PASS' のみ充足）で
    評価する。空文字列・null・unknown 値の PASS 化を防ぐ。Iterations 空も
    不足として扱う（旧実装はループが回らず PASS になり得た）。
    純粋関数。
#>
function Get-M1AcceptanceVerdict {
    param(
        [string]$CoreVerdict = 'NOT_EVALUATED',
        [object[]]$Iterations = @(),
        [string]$T2bVerdict = 'NOT_EXECUTED',
        [string]$T7Verdict = 'NOT_EXECUTED',
        [double]$MaxCoV = 0.10,
        [AllowEmptyCollection()][string[]]$ExtraReasons = @()
    )
    $reasons = [System.Collections.Generic.List[string]]::new()
    foreach ($r in @($ExtraReasons)) {
        if (-not [string]::IsNullOrWhiteSpace([string]$r)) { $reasons.Add([string]$r) }
    }

    $groupLabel = {
        param($g)
        if ($g.PSObject.Properties['Group']) { [string]$g.Group } else { '反復' }
    }

    # 1) 実測失敗 → FAIL
    $measuredFail = $false
    if ($CoreVerdict -eq 'FAIL') { $reasons.Add('定量中核ゲート FAIL'); $measuredFail = $true }
    if ($T2bVerdict -eq 'FAIL') { $reasons.Add('T2b（MultiConn）FAIL'); $measuredFail = $true }
    if ($T7Verdict -eq 'FAIL') { $reasons.Add('T7（スリープ復帰後）FAIL'); $measuredFail = $true }
    foreach ($g in @($Iterations)) {
        $label = & $groupLabel $g
        $count = 0
        if ($g.PSObject.Properties['Count']) { $count = [int]$g.Count }
        if ($count -ge 2) {
            # VELO-140: 未丸めの CoV があればそれで判定する（旧形式の入力は CoV のみ）
            $covProp = $g.PSObject.Properties['CoVUnrounded']
            if ($null -eq $covProp) { $covProp = $g.PSObject.Properties['CoV'] }
            if ($null -eq $covProp -or $null -eq $covProp.Value) {
                $reasons.Add("${label}: CoV 未定義（平均<=0 またはデータ欠損）— 成功扱いしない")
                $measuredFail = $true
            }
            elseif ([double]$covProp.Value -gt $MaxCoV) {
                $reasons.Add("${label}: CoV $([math]::Round([double]$covProp.Value, 6)) > $MaxCoV")
                $measuredFail = $true
            }
        }
    }
    if ($measuredFail) {
        return [PSCustomObject]@{ Verdict = 'FAIL'; Reasons = @($reasons) }
    }

    # 2) 未実施 / 不足 → PARTIAL（PASS にしない）
    $incomplete = $false
    switch ($CoreVerdict) {
        'NOT_EVALUATED' { $reasons.Add('定量中核ゲート未評価（Single+Aggregate がこの実行に揃わない）'); $incomplete = $true }
        'PASS_WITH_NOTE' { $reasons.Add('定量中核ゲート PASS_WITH_NOTE（候補 NIC が 2 本以外 — 1.8x は 2 NIC 基準）'); $incomplete = $true }
        'PARTIAL' { $reasons.Add('定量中核ゲート PARTIAL（送出検証 NOT_OBSERVABLE 等）'); $incomplete = $true }
        default {
            if ($CoreVerdict -ne 'PASS' -and $CoreVerdict -ne 'FAIL') {
                $reasons.Add("定量中核ゲート verdict が不正: $CoreVerdict")
                $incomplete = $true
            }
        }
    }
    # T2b / T7 は whitelist 方式（'PASS' 以外 — 空・unknown 含む — を不足扱い。
    # VELO-93 レビュー修正: blacklist だと不正値・空値が見逃されて PASS になり得た）
    if ($T2bVerdict -eq 'NOT_EXECUTED') {
        $reasons.Add('T2b 未実施（M1 ゲート条件 4 に必須 — -Mode MultiConn で実行）'); $incomplete = $true
    }
    elseif ($T2bVerdict -eq 'PARTIAL' -or $T2bVerdict -eq 'INVALID') {
        $reasons.Add("T2b $T2bVerdict（反復不足または未確認）"); $incomplete = $true
    }
    elseif ($T2bVerdict -ne 'PASS') {
        $reasons.Add("T2b verdict が不正・空・未指定: '$T2bVerdict' — 充足扱いしない"); $incomplete = $true
    }
    if ($T7Verdict -eq 'NOT_EXECUTED') {
        $reasons.Add('T7 未実施（スリープ復帰証跡なし — runbook §10 の手順で証跡を作成し -T7EvidenceFile で添付）'); $incomplete = $true
    }
    elseif ($T7Verdict -eq 'PARTIAL' -or $T7Verdict -eq 'INVALID') {
        $reasons.Add("T7 $T7Verdict（NOT_OBSERVABLE / マトリクスパラメータ未達 / 証跡欠損）"); $incomplete = $true
    }
    elseif ($T7Verdict -ne 'PASS') {
        $reasons.Add("T7 verdict が不正・空・未指定: '$T7Verdict' — 充足扱いしない"); $incomplete = $true
    }
    # 反復データなしは充足の証跡がない（VELO-93 レビュー修正 — 旧実装はループが
    # 回らずに PASS になり得た）
    if (@($Iterations).Count -eq 0) {
        $reasons.Add('反復データなし（Iterations 空）— 充足の証跡がない'); $incomplete = $true
    }
    foreach ($g in @($Iterations)) {
        $label = & $groupLabel $g
        if ($g.PSObject.Properties['RunsSufficient'] -and -not [bool]$g.RunsSufficient) {
            $req = 0
            if ($g.PSObject.Properties['RequiredCount']) { $req = [int]$g.RequiredCount }
            $cnt = 0
            if ($g.PSObject.Properties['Count']) { $cnt = [int]$g.Count }
            $reasons.Add("${label}: 反復不足（$cnt < $req 回）"); $incomplete = $true
        }
        if ($g.PSObject.Properties['DurationSufficient'] -and -not [bool]$g.DurationSufficient) {
            $reasons.Add("${label}: 測定時間不足（マトリクスパラメータ未達）"); $incomplete = $true
        }
    }
    if ($incomplete) {
        return [PSCustomObject]@{ Verdict = 'PARTIAL'; Reasons = @($reasons) }
    }

    # 3) すべて満たす → PASS（中核が PASS のこと）
    if ($CoreVerdict -ne 'PASS') {
        return [PSCustomObject]@{ Verdict = 'PARTIAL'; Reasons = @($reasons) }
    }
    return [PSCustomObject]@{ Verdict = 'PASS'; Reasons = @($reasons) }
}

<#
.SYNOPSIS
    既定経路を Windows の有効メトリック（RouteMetric + InterfaceMetric）で順位付けし、
    最有力の既定経路インターフェースを断定できるかを判定する（VELO-118）。
.DESCRIPTION
    Windows は経路選択に「経路のメトリック（RouteMetric）+ インターフェースの
    メトリック（同じアドレスファミリーの InterfaceMetric）」の合計を使う。RouteMetric
    だけで並べると、インターフェースのメトリックが異なる場合に順位が逆転する
    （例: Route 0 + Interface 50 = 50 は Route 10 + Interface 5 = 15 より劣後する）。

    入力:
      Routes     : DestinationPrefix / NextHop / InterfaceIndex / InterfaceAlias /
                   AddressFamily / RouteMetric を持つオブジェクト（Get-NetRoute 相当）。
                   AddressFamily を省略した経路は DestinationPrefix から推定する
                   （'0.0.0.0/0' → IPv4、'::/0' → IPv6）。
      Interfaces : InterfaceIndex / AddressFamily / InterfaceMetric を持つオブジェクト
                   （Get-NetIPInterface 相当）。経路と「同じ InterfaceIndex かつ同じ
                   AddressFamily」の行だけを照合する。該当なし・該当が複数でメトリックが
                   食い違う場合は InterfaceMetric を欠測（null）とする。
      AddressFamily : 'IPv4'（既定）/ 'IPv6'。これ以外のアドレスファミリーの経路は無視する。

    戻り値:
      Routes : 合計メトリック昇順（欠測は末尾、同値は InterfaceIndex 昇順）の経路一覧。
               各行に InterfaceMetric / TotalMetric / MetricStatus
               （'Ok' / 'RouteMetricMissing' / 'InterfaceMetricMissing' /
               'InterfaceMetricAmbiguous'）を付与する。
      Best   : 判定結果。Status は次のいずれか:
                 'Unique'         — 合計メトリック最小のインターフェースが 1 つに決まる
                 'Tie'            — 最小値を複数のインターフェースが共有（断定しない）
                 'Indeterminate'  — いずれかの経路のメトリックが欠測（断定しない）
                 'NoDefaultRoute' — 対象アドレスファミリーの既定経路なし
               InterfaceIndexes（最小値を持つ IF。Indeterminate では既知の最小値の IF、
               参考扱い）/ TotalMetric / Reason（日本語）。

    純粋関数（Windows 呼び出しなし・合成データで検証可能）。
#>
function Get-DefaultRouteRanking {
    param(
        [AllowNull()][object[]]$Routes,
        [AllowNull()][object[]]$Interfaces,
        [ValidateSet('IPv4', 'IPv6')][string]$AddressFamily = 'IPv4'
    )

    function ConvertTo-MetricOrNull {
        param($Value)
        if ($null -eq $Value) { return $null }
        $s = [string]$Value
        if ([string]::IsNullOrWhiteSpace($s)) { return $null }
        $n = 0L
        if ([long]::TryParse($s.Trim(), [ref]$n) -and $n -ge 0) { return $n }
        return $null
    }

    function Get-RouteFamily {
        param($Route)
        if ($Route.PSObject.Properties['AddressFamily'] -and $null -ne $Route.AddressFamily -and
            -not [string]::IsNullOrWhiteSpace([string]$Route.AddressFamily)) {
            return [string]$Route.AddressFamily
        }
        $prefix = [string]$Route.DestinationPrefix
        if ($prefix -eq '0.0.0.0/0') { return 'IPv4' }
        if ($prefix -eq '::/0') { return 'IPv6' }
        return ''
    }

    $ranked = @()
    foreach ($r in @($Routes)) {
        if ($null -eq $r) { continue }
        if ((Get-RouteFamily $r) -ne $AddressFamily) { continue }

        $ifIndex = [int]$r.InterfaceIndex
        $routeMetric = ConvertTo-MetricOrNull $r.RouteMetric

        $ifMatches = @(@($Interfaces) | Where-Object {
                $null -ne $_ -and [int]$_.InterfaceIndex -eq $ifIndex -and
                [string]$_.AddressFamily -eq $AddressFamily
            })
        $ifMetrics = @($ifMatches | ForEach-Object { ConvertTo-MetricOrNull $_.InterfaceMetric } |
            Where-Object { $null -ne $_ } | Sort-Object -Unique)

        $interfaceMetric = $null
        $status = 'Ok'
        if ($null -eq $routeMetric) {
            $status = 'RouteMetricMissing'
        }
        if ($ifMetrics.Count -eq 1 -and $ifMatches.Count -ge 1 -and
            @($ifMatches | Where-Object { $null -eq (ConvertTo-MetricOrNull $_.InterfaceMetric) }).Count -eq 0) {
            $interfaceMetric = [long]$ifMetrics[0]
        }
        elseif ($ifMetrics.Count -gt 1) {
            if ($status -eq 'Ok') { $status = 'InterfaceMetricAmbiguous' }
        }
        else {
            if ($status -eq 'Ok') { $status = 'InterfaceMetricMissing' }
        }

        $total = $null
        if ($null -ne $routeMetric -and $null -ne $interfaceMetric) { $total = $routeMetric + $interfaceMetric }

        $ranked += [PSCustomObject]@{
            DestinationPrefix = [string]$r.DestinationPrefix
            NextHop           = [string]$r.NextHop
            InterfaceIndex    = $ifIndex
            InterfaceAlias    = [string]$r.InterfaceAlias
            AddressFamily     = $AddressFamily
            RouteMetric       = $routeMetric
            InterfaceMetric   = $interfaceMetric
            TotalMetric       = $total
            MetricStatus      = $status
        }
    }

    $ranked = @($ranked | Sort-Object -Property `
            @{ Expression = { if ($null -eq $_.TotalMetric) { 1 } else { 0 } } },
            @{ Expression = { if ($null -eq $_.TotalMetric) { [long]::MaxValue } else { $_.TotalMetric } } },
            @{ Expression = { $_.InterfaceIndex } })

    if ($ranked.Count -eq 0) {
        return [PSCustomObject]@{
            Routes = @()
            Best   = [PSCustomObject]@{
                Status           = 'NoDefaultRoute'
                InterfaceIndexes = @()
                TotalMetric      = $null
                Reason           = "$AddressFamily の既定経路がありません。"
            }
        }
    }

    $known = @($ranked | Where-Object { $null -ne $_.TotalMetric })
    $missing = @($ranked | Where-Object { $null -eq $_.TotalMetric })
    $minTotal = $null
    $minIfs = @()
    if ($known.Count -gt 0) {
        $minTotal = $known[0].TotalMetric
        $minIfs = @($known | Where-Object { $_.TotalMetric -eq $minTotal } |
            ForEach-Object { $_.InterfaceIndex } | Sort-Object -Unique)
    }

    if ($missing.Count -gt 0) {
        $missingDesc = ($missing | ForEach-Object { "ifIndex $($_.InterfaceIndex): $($_.MetricStatus)" }) -join ', '
        $status = 'Indeterminate'
        $reason = "メトリックを取得できない既定経路があるため最有力を断定できません（$missingDesc）。"
    }
    elseif ($minIfs.Count -gt 1) {
        $status = 'Tie'
        $reason = "合計メトリック $minTotal を複数のインターフェース（ifIndex $($minIfs -join ', ')）が共有しており、一意の最有力ではありません。"
    }
    else {
        $status = 'Unique'
        $reason = "合計メトリック（RouteMetric + InterfaceMetric）最小 = $minTotal。"
    }

    return [PSCustomObject]@{
        Routes = $ranked
        Best   = [PSCustomObject]@{
            Status           = $status
            InterfaceIndexes = @($minIfs)
            TotalMetric      = $minTotal
            Reason           = $reason
        }
    }
}

# ---------------------------------------------------------------------------
# アダプター別 DNS サーバー（VELO-165）
#   Get-DnsClientServerAddress は (InterfaceIndex, AddressFamily) ごとに 1 件を返し、
#   ServerAddresses の並びが問い合わせの優先順になる（並べ替え・重複除去をしない）。
# ---------------------------------------------------------------------------

<#
.SYNOPSIS
    全インターフェースの DNS サーバー設定を読み取る（読み取り専用・DNS 問い合わせなし）。

.OUTPUTS
    Entries = 取得できた行 / QueryError = 失敗の内容（成功時は $null）。
    途中で失敗した場合は、それまでに取得できた行も返す。
#>
function Get-DnsServerSnapshot {
    $entries = [System.Collections.Generic.List[object]]::new()
    $queryErrors = @()
    $queryError = $null
    try {
        # -AddressFamily で絞り込まない: 該当なしがエラーになり、取得失敗と区別できなくなる
        Get-DnsClientServerAddress -ErrorAction SilentlyContinue -ErrorVariable queryErrors |
            ForEach-Object { $entries.Add($_) }
        if (@($queryErrors).Count -gt 0) {
            $queryError = (@($queryErrors) | ForEach-Object { [string]$_ }) -join ' / '
        }
    }
    catch {
        $queryError = $_.Exception.Message
    }
    return [PSCustomObject]@{ Entries = $entries.ToArray(); QueryError = $queryError }
}

<#
.SYNOPSIS
    1 つの (InterfaceIndex, AddressFamily) の DNS サーバーと取得状態を返す。

.OUTPUTS
    Servers = アドレスの配列（取得順）。Status は次のいずれか:
      Configured    — 1 つ以上のサーバーを取得
      NotConfigured — 行はあるがサーバーが空（未設定）
      QueryFailed   — 行がなく、取得がエラーになった（または行にアドレス欄がない）
      NotReported   — 取得は成功したが、該当する行がない（プロトコル無効など）
      Ambiguous     — 同じ組に内容の異なる行が複数ある（どれも採用しない）
#>
function Resolve-AdapterDnsServers {
    param(
        [Parameter(Mandatory)][int]$InterfaceIndex,
        [Parameter(Mandatory)][ValidateSet('IPv4', 'IPv6')][string]$AddressFamily,
        [Parameter(Mandatory)]$Snapshot
    )

    # AddressFamily は CIM の数値（2 / 23）で返る環境と名前で返る環境がある
    $familyValues = if ($AddressFamily -eq 'IPv4') { @('IPv4', '2') } else { @('IPv6', '23') }
    $entries = @($Snapshot.Entries | Where-Object {
            $null -ne $_ -and [string]$_.InterfaceIndex -eq [string]$InterfaceIndex -and
            $familyValues -contains [string]$_.AddressFamily
        })

    [string[]]$servers = @()
    if ($entries.Count -eq 0) {
        $status = if ($null -ne $Snapshot.QueryError) { 'QueryFailed' } else { 'NotReported' }
    }
    elseif (@($entries | Where-Object { -not $_.PSObject.Properties['ServerAddresses'] }).Count -gt 0) {
        $status = 'QueryFailed'
    }
    else {
        $lists = @($entries | ForEach-Object {
                (@($_.ServerAddresses) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join ', '
            } | Select-Object -Unique)
        if ($lists.Count -gt 1) {
            $status = 'Ambiguous'
        }
        else {
            $servers = @(@($entries[0].ServerAddresses) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
            $status = if ($servers.Count -gt 0) { 'Configured' } else { 'NotConfigured' }
        }
    }
    return [PSCustomObject]@{ Servers = $servers; Status = $status }
}
