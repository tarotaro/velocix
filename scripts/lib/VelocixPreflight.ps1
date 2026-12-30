<#
.SYNOPSIS
    VELOCIX — 受入ゲート実行前 preflight の判定ロジック（VELO-78）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md の残存ゲート（M1 download / M1 iperf3 / G2 / B1〜B8）を
    実行する前に、必要条件を PASS / FAIL / BLOCKED で報告する preflight
    （scripts/preflight-acceptance.ps1）の判定部分。このファイルは
    「ドットソースして関数定義のみを使う」ことを前提としており、単独実行しても
    OS 情報収集・ネットワーク probing・ファイル書き込みを一切行わない。

    判定モデル（3 値 — 「未検証を成功と書かない」方針の preflight 版）:
      PASS    — 要件を確認でき、充足している
      FAIL    — 要件を確認できたが未充足（修正・解除条件を Remediation に記載）
      BLOCKED — この環境では評価手段がない（実機 Windows が必要・権限不足・
                probe 未実施など）。FAIL にも PASS にも読み替えない。
                Remediation に「解除条件」（何を確保すれば評価できるか）を記載。

    終了コード（New-PreflightReport の ExitCode）:
      0 = 全チェック PASS（スコープ内ゲート実行の準備が整っている）
      1 = FAIL が 1 件以上（ブロッカーを解消해야 — remediation 参照）
      2 = FAIL はないが BLOCKED が 1 件以上（この環境では完全評価不能）

    入力（-Facts ハッシュテーブル）は呼び出し側（実行スクリプトまたはテスト）が
    収集した「事実」のみ。Windows 固有情報の取得（Get-NetAdapter 等）は
    scripts/preflight-acceptance.ps1 の役割であり、このライブラリは
    書き込み検査以外は収集済みの事実を分類するため、macOS / Linux の pwsh でも
    合成データによるテストが可能（scripts/tests/Test-VelocixPreflight.ps1）。

    Facts のキー（すべて省略可 — 省略 = 未知 = 該当チェックは BLOCKED 側へ）:
      IsWindows          [bool]        — 対象プラットフォームが Windows か
      IsAdmin            [bool]|$null  — 管理者（UAC 昇格）セッションか
      NicCandidates      [array]|$null — 候補 NIC（@{Name; IfIndex; IPv4; LinkSpeedMbps}）。
                                         $null = 未収集/収集不可、空配列 = 0 件
      NicQueryError      [string]|$null — NIC クエリ失敗の理由
      Iperf3Found        [bool]|$null  — iperf3 実行ファイル解決成否
      Iperf3Path         [string]      — 解決された iperf3 のパス/コマンド名
      CliFound           [bool]|$null  — multilan CLI の存在
      CliPath            [string]      — CLI のパス
      ServerIp           [string]|$null— 測定先アドレス（IPv4 想定）
      ServerPort         [int]         — iperf3 / source 測定先ポート（既定 5201）
      SinkPort           [int]         — MultiConn 用シンクポート（既定 5301）
      ReachabilityProbes [array]|$null — 到達性 probe 結果。各要素:
                                         @{ Label; Host; Port; Ok=[bool];
                                            Skipped=[bool]; Error; Remediation }
      DotNet10Runtime    [bool]|$null  — .NET 10 ランタイムの存在
      MsiPaths           [array]|$null — 検出された VELOCIX-*-x64.msi のパス
      ServiceRegistered  [bool]|$null  — SCM サービス MultiLAN の登録
      ServiceStatus      [string]      — サービス状態（登録時のみ）
      TailscaleUp        [bool]|$null  — Tailscale アダプターが Up か
      ArtifactDirs       [array]       — 成果物ディレクトリ検査結果。各要素:
                                         @{ Gate; Path; Exists=[bool]; Writable=[bool]|$null }

    注意（誠実な報告）:
      このライブラリのテストは「判定ロジック」の検証であり、Windows 実機での
      NIC 検出・到達性・ゲート実施の検証ではない。実機ゲート手順の正本は
      docs/ACCEPTANCE_RUNBOOK.md（preflight の位置づけは同 §11）。

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    エンコーディング: UTF-8 (BOM あり) / LF — 日本語 Windows の PowerShell 5.1 は BOM なしを CP932 として読む。
#>

function Get-PreflightFact {
    param([AllowNull()][hashtable]$Facts, [Parameter(Mandatory = $true)][string]$Key)
    if ($null -eq $Facts) { return $null }
    if (-not $Facts.ContainsKey($Key)) { return $null }
    # NOTE: , でラップしてパイプラインの展開（unrolling）を防ぐ。さもないと
    # 空配列事実（例: NicCandidates = @() — 「0 本と確定」= FAIL 側）が
    # $null に展開され「未収集」= BLOCKED と混同される（VELO-78 の回帰）。
    return ,$Facts[$Key]
}

# probe / ディレクトリ事実のメンバ値取得 — hashtable と PSCustomObject の両対応。
# NOTE: hashtable の要素は .PSObject.Properties に現れない（CLR プロパティのみ）ため
# IDictionary で分岐する。実行スクリプトの PSCustomObject と、テスト・合成データの
# hashtable（このファイルのヘッダー契約 @{...}）を同じ経路で扱う。
function Test-PreflightMemberExists {
    param($InputObject, [Parameter(Mandatory = $true)][string]$Name)
    if ($null -eq $InputObject) { return $false }
    if ($InputObject -is [System.Collections.IDictionary]) { return $InputObject.Contains($Name) }
    $ps = $InputObject.PSObject
    if ($null -eq $ps) { return $false }
    return ($ps.Properties.Name -contains $Name)
}

function Get-PreflightMember {
    param($InputObject, [Parameter(Mandatory = $true)][string]$Name)
    if (-not (Test-PreflightMemberExists -InputObject $InputObject -Name $Name)) { return $null }
    if ($InputObject -is [System.Collections.IDictionary]) { return $InputObject[$Name] }
    return $InputObject.PSObject.Properties[$Name].Value
}

function Get-PreflightScopeGates {
    param([ValidateSet('All', 'M1', 'M1-download', 'M1-iperf3', 'G2', 'B')]
        [string]$Scope = 'All')

    switch ($Scope) {
        'All' { return @('M1-download', 'M1-iperf3', 'G2', 'B1-B8') }
        'M1' { return @('M1-download', 'M1-iperf3') }
        'M1-download' { return @('M1-download') }
        'M1-iperf3' { return @('M1-iperf3') }
        'G2' { return @('G2') }
        'B' { return @('B1-B8') }
    }
}

function New-PreflightCheck {
    param(
        [Parameter(Mandatory = $true)][string]$Gate,
        [Parameter(Mandatory = $true)][string]$Item,
        [Parameter(Mandatory = $true)]
        [ValidateSet('PASS', 'FAIL', 'BLOCKED')]
        [string]$Result,
        [AllowEmptyString()][string]$Detail = '',
        [AllowEmptyString()][string]$Remediation = ''
    )
    return [PSCustomObject]@{
        Gate        = $Gate
        Item        = $Item
        Result      = $Result
        Detail      = $Detail
        Remediation = $Remediation
    }
}

# IPv4 の簡潔な構造検証（ dotted-decimal 4 オクトット・各 0-255）。
# 名前解決や到達性は判定しない（それは probe の役割）。
function Test-PreflightIPv4 {
    param([AllowNull()][string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    $parts = $Value.Split('.')
    if ($parts.Count -ne 4) { return $false }
    foreach ($p in $parts) {
        if ($p -notmatch '^\d{1,3}$') { return $false }
        $n = 0
        if (-not [int]::TryParse($p, [ref]$n)) { return $false }
        if ($n -lt 0 -or $n -gt 255) { return $false }
    }
    return $true
}

# M1 iperf3 のポート計画: Aggregate / Both は NIC i が ServerPort + i へ接続する
# （verify-bandwidth.ps1 / Get-Iperf3AggregatePorts と同じ規則）。
# Single / MultiConn は連続ポートを使わないため、iperf3 は ServerPort の 1 ポートだけを計画する。
# MultiConn の実測が使うのは SinkPort、その他の Mode は iperf3 ポート（RunPorts）。
# M1 全体では両方の受信側が必要なので、使わない側も準備項目として確認する。
# MultiConn 用シンクは iperf3 とは別ポートが必要（同一ポート共有は 2 本目が
# 失敗する — VELO-27 で実機確認済み）。
# RangeExceeded: 末尾ポートが 65535 を超える計画（Aggregate / Both のみ起こり得る）。
# 実測側も拒否するため、iperf3 / シンクへは接続しない。
function Get-PreflightPortPlan {
    param(
        [Parameter(Mandatory = $true)][int]$ServerPort,
        [Parameter(Mandatory = $true)][int]$SinkPort,
        [Parameter(Mandatory = $true)][ValidateRange(0, 64)][int]$NicCount,
        [Parameter(Mandatory = $true)]
        [ValidateSet('Single', 'Aggregate', 'MultiConn', 'Both')]
        [string]$Mode
    )
    $count = if ($Mode -in @('Aggregate', 'Both')) { [math]::Max($NicCount, 1) } else { 1 }
    $iperf3Ports = @($ServerPort..($ServerPort + $count - 1))
    $sinkConflicts = @($iperf3Ports | Where-Object { $_ -eq $SinkPort })
    $rangeExceeded = ($iperf3Ports[-1] -gt 65535)
    return [PSCustomObject]@{
        ServerPort    = $ServerPort
        SinkPort      = $SinkPort
        Iperf3Ports   = $iperf3Ports
        RunPorts      = @(if ($Mode -eq 'MultiConn') { $SinkPort } else { $iperf3Ports })
        SinkConflicts = $sinkConflicts
        RangeExceeded = $rangeExceeded
        Valid         = ($sinkConflicts.Count -eq 0 -and -not $rangeExceeded)
    }
}

function New-PreflightReport {
    <#
    .SYNOPSIS
        収集済みの事実（-Facts）からスコープ内ゲートの preflight チェック一覧を生成する。
    .DESCRIPTION
        純粋関数 — OS 情報・ネットワーク・ファイルシステムへのアクセスを行わない。
        戻り値: [PSCustomObject]@{ Scope; Mode; Reverse; GeneratedAt; Checks; Counts; ExitCode; Verdict }
    #>
    param(
        [ValidateSet('All', 'M1', 'M1-download', 'M1-iperf3', 'G2', 'B')]
        [string]$Scope = 'All',

        [AllowNull()][hashtable]$Facts = @{},

        # verify-bandwidth.ps1 の実行計画（M1-iperf3 スコープの「実行モード」検査用）
        [ValidateSet('Single', 'Aggregate', 'MultiConn', 'Both')]
        [string]$Mode = 'Both',

        [bool]$Reverse = $false
    )

    $gates = @(Get-PreflightScopeGates -Scope $Scope)
    $checks = [System.Collections.Generic.List[object]]::new()

    $isWinPlatform = Get-PreflightFact -Facts $Facts -Key 'IsWindows'
    $isM1 = ($gates -contains 'M1-download') -or ($gates -contains 'M1-iperf3')
    $isM1Dl = $gates -contains 'M1-download'
    $isM1Ip = $gates -contains 'M1-iperf3'
    $isG2 = $gates -contains 'G2'
    $isB = $gates -contains 'B1-B8'

    # --- 実行モード（M1-iperf3: verify-bandwidth.ps1 の計画） -----------------
    if ($isM1Ip) {
        if ($Mode -eq 'MultiConn' -and $Reverse) {
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item '実行モードの整合（Mode / Reverse）' `
                    -Result 'FAIL' `
                    -Detail 'MultiConn は upload のみ対応。-Reverse（download）とは併用不可 — verify-bandwidth.ps1 は警告して無視する' `
                    -Remediation 'download 方向は -Mode Both -Reverse（Single/Aggregate）で別途実行する（runbook §3.3/§4.2）'))
        }
        else {
            $dirText = if ($Reverse) { 'Download (-R)' } else { 'Upload' }
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item '実行モード（Mode / Reverse）' `
                    -Result 'PASS' -Detail "Mode=$Mode Direction=$dirText（MultiConn は upload のみ）"))
        }
    }

    # --- 測定先アドレス（M1 共通） --------------------------------------------
    if ($isM1) {
        $serverIp = Get-PreflightFact -Facts $Facts -Key 'ServerIp'
        if ([string]::IsNullOrWhiteSpace($serverIp)) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '測定先アドレス（-ServerIp）' `
                    -Result 'FAIL' `
                    -Detail '測定先が指定されていない' `
                    -Remediation 'LAN 内 10GbE サーバー（許可済み）の IP を -ServerIp で指定する（runbook §4.1 / VALIDATION_PLAN §0）'))
        }
        elseif (-not (Test-PreflightIPv4 -Value $serverIp)) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '測定先アドレス（-ServerIp）' `
                    -Result 'FAIL' `
                    -Detail "測定先が IPv4 ドット記法ではない: '$serverIp'" `
                    -Remediation '受信側マシン（10GbE）の IPv4 アドレスを指定する'))
        }
        else {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '測定先アドレス（-ServerIp）' `
                    -Result 'PASS' -Detail "測定先: $serverIp（IPv4）"))
        }
    }

    # --- 対象 NIC 候補（M1 共通・Windows のみ評価可能） -----------------------
    if ($isM1) {
        $nicQueryError = Get-PreflightFact -Facts $Facts -Key 'NicQueryError'
        $nicCandidates = Get-PreflightFact -Facts $Facts -Key 'NicCandidates'
        if (-not $isWinPlatform) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '対象 NIC 候補（2 本以上・Up・IPv4）' `
                    -Result 'BLOCKED' `
                    -Detail 'NIC 検出（Get-NetAdapter）は Windows 実機でのみ評価可能 — この環境では未評価' `
                    -Remediation 'Windows 11 実機（物理 NIC 2 本以上・Up・IPv4）で本 preflight を再実行する'))
        }
        elseif ($nicQueryError) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '対象 NIC 候補（2 本以上・Up・IPv4）' `
                    -Result 'BLOCKED' `
                    -Detail "NIC クエリが失敗した: $nicQueryError" `
                    -Remediation 'NetAdapter モジュールの状態で再実行する（Get-NetAdapter が手動で動くことを確認）'))
        }
        elseif ($null -eq $nicCandidates) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '対象 NIC 候補（2 本以上・Up・IPv4）' `
                    -Result 'BLOCKED' `
                    -Detail 'NIC インベントリが収集されていない' `
                    -Remediation 'Windows 実機で再実行する（または verify-bandwidth.ps1 -ListOnly / nic-inventory.ps1 で確認）'))
        }
        else {
            $cands = @($nicCandidates)
            if ($cands.Count -ge 2) {
                $names = ($cands | ForEach-Object {
                        # 直接メンバアクセス — hashtable のキーと PSCustomObject の
                        # プロパティの両方に対し、不在時は $null を返す（安全）。
                        $ipText = if ($_.IPv4) { " ($($_.IPv4))" } else { '' }
                        "$($_.Name)$ipText"
                    }) -join ', '
                $checks.Add((New-PreflightCheck -Gate 'M1' -Item '対象 NIC 候補（2 本以上・Up・IPv4）' `
                        -Result 'PASS' -Detail "候補 NIC $($cands.Count) 本: $names"))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'M1' -Item '対象 NIC 候補（2 本以上・Up・IPv4）' `
                        -Result 'FAIL' `
                        -Detail "候補 NIC が $($cands.Count) 本のみ（M1 ゲートは 2 本以上が必要）" `
                        -Remediation 'アダプター状態を確認する（Up / IPv4 / 除外パターン）: scripts/nic-inventory.ps1 または verify-bandwidth.ps1 -ListOnly（runbook §4.2 step 0）'))
            }
        }
    }

    # --- ポート計画（M1 iperf3 — 到達性とポート計画の両チェックで使う） --------
    $plan = $null
    if ($isM1Ip) {
        $serverPort = Get-PreflightFact -Facts $Facts -Key 'ServerPort'
        $sinkPort = Get-PreflightFact -Facts $Facts -Key 'SinkPort'
        $nicCandidates = Get-PreflightFact -Facts $Facts -Key 'NicCandidates'
        if ($null -ne $serverPort -and $null -ne $sinkPort) {
            $nicCount = 0
            if ($null -ne $nicCandidates) { $nicCount = @($nicCandidates).Count }
            $plan = Get-PreflightPortPlan -ServerPort ([int]$serverPort) -SinkPort ([int]$sinkPort) -NicCount $nicCount -Mode $Mode
        }
    }
    $rangeExceeded = ($null -ne $plan -and $plan.RangeExceeded)

    # --- 到達性 probe（M1 共通・実行スクリプトが収集した結果を分類） ----------
    if ($isM1) {
        $probes = Get-PreflightFact -Facts $Facts -Key 'ReachabilityProbes'
        if ($rangeExceeded) {
            $checks.Add((New-PreflightCheck -Gate 'M1' -Item '測定先到達性 — iperf3 サーバー / MultiConn シンク' `
                    -Result 'BLOCKED' `
                    -Detail 'ポート計画が無効なため接続していない' `
                    -Remediation 'ポート計画の FAIL を解消して再実行する'))
        }
        if ($null -eq $probes) {
            # iperf3 のみのスコープでは、上の BLOCKED が probe 未実行の理由を示している
            if (-not $rangeExceeded -or $isM1Dl) {
                $checks.Add((New-PreflightCheck -Gate 'M1' -Item '測定先到達性（TCP probe）' `
                        -Result 'BLOCKED' `
                        -Detail '到達性 probe が実行されていない' `
                        -Remediation 'preflight を probe 有効で再実行する（-SkipReachability を外す）。明示指定した測定先への単一 TCP 接続のみ（トラフィック生成なし）'))
            }
        }
        else {
            foreach ($probe in @($probes)) {
                $labelVal = Get-PreflightMember -InputObject $probe -Name 'Label'
                $label = if ($labelVal) { [string]$labelVal } else { 'probe' }
                $target = '{0}:{1}' -f (Get-PreflightMember -InputObject $probe -Name 'Host'),
                    (Get-PreflightMember -InputObject $probe -Name 'Port')
                $skipped = Get-PreflightMember -InputObject $probe -Name 'Skipped'
                $ok = Get-PreflightMember -InputObject $probe -Name 'Ok'
                if ($skipped) {
                    $checks.Add((New-PreflightCheck -Gate 'M1' -Item "測定先到達性 — $label" `
                            -Result 'BLOCKED' `
                            -Detail "probe 未実施（スキップ）: $target" `
                            -Remediation '到達性を確認してからゲートを実施する（手動 Test-NetConnection でも可）'))
                }
                elseif ($null -eq $ok) {
                    # Ok が記録されていない = probe 結果不明。FAIL にも PASS にもしない。
                    $checks.Add((New-PreflightCheck -Gate 'M1' -Item "測定先到達性 — $label" `
                            -Result 'BLOCKED' `
                            -Detail "probe 結果が記録されていない: $target" `
                            -Remediation 'preflight を probe 有効で再実行する'))
                }
                elseif ($ok) {
                    $checks.Add((New-PreflightCheck -Gate 'M1' -Item "測定先到達性 — $label" `
                            -Result 'PASS' -Detail "到達: $target"))
                }
                else {
                    $errVal = Get-PreflightMember -InputObject $probe -Name 'Error'
                    $remVal = Get-PreflightMember -InputObject $probe -Name 'Remediation'
                    $errText = if ($errVal) { " ($errVal)" } else { '' }
                    $rem = if ($remVal) { [string]$remVal } else { '受信側でリスナーを起動しファイアウォール例外を確認する' }
                    $checks.Add((New-PreflightCheck -Gate 'M1' -Item "測定先到達性 — $label" `
                            -Result 'FAIL' `
                            -Detail "到達不能: $target$errText" `
                            -Remediation $rem))
                }
            }
        }
    }

    # --- M1 iperf3 固有条件 ----------------------------------------------------
    if ($isM1Ip) {
        # iperf3 実行ファイル
        $iperf3Found = Get-PreflightFact -Facts $Facts -Key 'Iperf3Found'
        $iperf3Path = Get-PreflightFact -Facts $Facts -Key 'Iperf3Path'
        if ($null -eq $iperf3Found) {
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'iperf3 実行ファイル' `
                    -Result 'BLOCKED' `
                    -Detail 'iperf3 の検出が実施されていない' `
                    -Remediation 'preflight を再実行する（PATH 上または -Iperf3Path でフルパス指定）'))
        }
        elseif ($iperf3Found) {
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'iperf3 実行ファイル' `
                    -Result 'PASS' -Detail "iperf3: $iperf3Path"))
        }
        else {
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'iperf3 実行ファイル' `
                    -Result 'FAIL' `
                    -Detail "iperf3 が見つからない: '$iperf3Path'" `
                    -Remediation 'iperf3 をインストールする（または存在するパスを -Iperf3Path で指定する — runbook §4.1）'))
        }

        # ポート計画（Aggregate / Both の NIC 別ポート範囲 + MultiConn シンクの衝突）
        if ($null -ne $plan) {
            if ($plan.RangeExceeded) {
                $portCount = $plan.Iperf3Ports.Count
                $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'ポート計画（iperf3 のポート範囲）' `
                        -Result 'FAIL' `
                        -Detail "設定エラー: iperf3 ポート範囲 $serverPort-$($plan.Iperf3Ports[-1])（NIC $portCount 本）が 65535 を超える" `
                        -Remediation "-ServerPort を $(65536 - $portCount) 以下にする（NIC i は ServerPort + i へ接続 — runbook §4.1）"))
            }
            if ($plan.SinkConflicts.Count -gt 0) {
                $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'ポート計画（iperf3 とシンクの分離）' `
                        -Result 'FAIL' `
                        -Detail "MultiConn シンクポート $sinkPort が iperf3 ポート ($($plan.Iperf3Ports -join ',')) と冲突" `
                        -Remediation 'シンクは iperf3 とは別ポートで起動する（同一ポート共有は 2 本目が失敗 — VELO-27 実機確認）。-SinkPort で別ポートを指定（runbook §4.1）'))
            }
            elseif ($plan.Valid) {
                $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'ポート計画（iperf3 とシンクの分離）' `
                        -Result 'PASS' -Detail "iperf3: $($plan.Iperf3Ports -join ', ') / MultiConn シンク: $sinkPort（衝突なし）。Mode=$Mode の実測で使うポート: $($plan.RunPorts -join ', ')（その他は M1 全体の準備項目）"))
            }
        }
        else {
            $checks.Add((New-PreflightCheck -Gate 'M1-iperf3' -Item 'ポート計画（iperf3 とシンクの分離）' `
                    -Result 'BLOCKED' `
                    -Detail 'ポート計画の入力（ServerPort / SinkPort）が揃っていない' `
                    -Remediation '-ServerPort / -SinkPort を指定して再実行する'))
        }
    }

    # --- M1 download 固有条件（CLI 経路） --------------------------------------
    if ($isM1Dl) {
        $cliFound = Get-PreflightFact -Facts $Facts -Key 'CliFound'
        $cliPath = Get-PreflightFact -Facts $Facts -Key 'CliPath'
        if ($null -eq $cliFound) {
            $checks.Add((New-PreflightCheck -Gate 'M1-download' -Item 'multilan CLI（benchmark --direction down 用）' `
                    -Result 'BLOCKED' `
                    -Detail 'CLI の検出が実施されていない' `
                    -Remediation 'preflight を再実行する（既定パスまたは -CliPath で指定）'))
        }
        elseif ($cliFound) {
            $checks.Add((New-PreflightCheck -Gate 'M1-download' -Item 'multilan CLI（benchmark --direction down 用）' `
                    -Result 'PASS' -Detail "CLI: $cliPath"))
        }
        else {
            $checks.Add((New-PreflightCheck -Gate 'M1-download' -Item 'multilan CLI（benchmark --direction down 用）' `
                    -Result 'FAIL' `
                    -Detail "multilan CLI が見つからない: '$cliPath'" `
                    -Remediation 'scripts/build.ps1 でビルドする（src/MultiLAN.Cli/bin/Release/net10.0/multilan[.exe]）または -CliPath で指定（runbook §3.2）'))
        }
    }

    # --- G2（実機インストール / サービス登録） ---------------------------------
    if ($isG2) {
        $isAdmin = Get-PreflightFact -Facts $Facts -Key 'IsAdmin'
        if (-not $isWinPlatform) {
            foreach ($item in @(
                    @{ K = '管理者権限（UAC 昇格セッション）'; R = 'Windows 11 実機の管理者セッションで再実行する' }
                    @{ K = '未署名 MSI（VELOCIX-<version>-x64.msi）の入手'; R = 'CI 成果物 velocix-msi-unsigned または scripts/build-release.ps1 -BuildMsi（runbook §2.1）' }
                    @{ K = '.NET 10 ランタイム（MSI ペイロードが framework-dependent）'; R = 'ターゲットマシンに .NET 10 Runtime + Windows Desktop Runtime のインストール' })) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item $item.K `
                        -Result 'BLOCKED' `
                        -Detail 'G2 は Windows 実機ゲート — この環境では評価できない' `
                        -Remediation $item.R))
            }
        }
        else {
            if ($null -eq $isAdmin) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '管理者権限（UAC 昇格セッション）' `
                        -Result 'BLOCKED' `
                        -Detail '管理者権限を検出できない' `
                        -Remediation '管理者（UAC 昇格）セッションで再実行する'))
            }
            elseif ($isAdmin) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '管理者権限（UAC 昇格セッション）' `
                        -Result 'PASS' -Detail '管理者セッションで実行中'))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '管理者権限（UAC 昇格セッション）' `
                        -Result 'BLOCKED' `
                        -Detail '現在のセッションは非管理者 — G2（MSI インストール・SCM・イベントログ）には管理者が必要' `
                        -Remediation '管理者の時間帯を確保する（runbook §1.3 / §9.6 — コンソールモードは SCM セマンティクスを免除しない）'))
            }

            $msiPaths = Get-PreflightFact -Facts $Facts -Key 'MsiPaths'
            if ($null -eq $msiPaths) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '未署名 MSI（VELOCIX-<version>-x64.msi）の入手' `
                        -Result 'BLOCKED' `
                        -Detail 'MSI の探索が実施されていない' `
                        -Remediation 'MSI 格納ディレクトリを -MsiSearchRoot で指定して再実行する'))
            }
            elseif (@($msiPaths).Count -gt 0) {
                $list = (@($msiPaths) | ForEach-Object { [System.IO.Path]::GetFileName([string]$_) }) -join ', '
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '未署名 MSI（VELOCIX-<version>-x64.msi）の入手' `
                        -Result 'PASS' -Detail "検出: $list（未署名 — G1 未実施の成果物であり署名済みインストーラーの検証ではない）"))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '未署名 MSI（VELOCIX-<version>-x64.msi）の入手' `
                        -Result 'FAIL' `
                        -Detail 'VELOCIX-*-x64.msi が見つからない' `
                        -Remediation 'CI package-msi ジョブの成果物 velocix-msi-unsigned を入手する、または pwsh -File scripts/build-release.ps1 -BuildMsi でビルドする（runbook §2.1）'))
            }

            $dotNet = Get-PreflightFact -Facts $Facts -Key 'DotNet10Runtime'
            if ($null -eq $dotNet) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '.NET 10 ランタイム（framework-dependent）' `
                        -Result 'BLOCKED' `
                        -Detail '.NET ランタイムを検出できない（dotnet CLI がないかクエリ失敗）' `
                        -Remediation 'dotnet --list-runtimes の出力を確認する。G2 では .NET 10 Runtime + Windows Desktop Runtime の実物確認が対象（runbook §2.1）'))
            }
            elseif ($dotNet) {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '.NET 10 ランタイム（framework-dependent）' `
                        -Result 'PASS' -Detail '.NET 10 ランタイムを検出（静的検査でありインストール済み証明ではない — G2 で実物確認）'))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'G2' -Item '.NET 10 ランタイム（framework-dependent）' `
                        -Result 'FAIL' `
                        -Detail '.NET 10 ランタイムが見つからない' `
                        -Remediation '.NET 10 Runtime + Windows Desktop Runtime をインストールする（MSI ペイロードは framework-dependent — runbook §2.1）'))
            }
        }
    }

    # --- B1〜B8（長時間運転ゲート） --------------------------------------------
    if ($isB) {
        if (-not $isWinPlatform) {
            foreach ($item in @(
                    @{ K = 'SCM 登録サービス MultiLAN（B1/B3/B5/B7 前提）'; R = 'Windows 11 実機で G2（runbook §2）または BUILD_GUIDE §7.2 の手動登録を実施する。B2/B4/B6/B8 の観測はコンソールモード可（SCM 固有用語は免除されない — runbook §9.1）' }
                    @{ K = '.NET 10 ランタイム（サービスバイナリ）'; R = 'Windows 実機で .NET 10 ランタイムをインストールする' }
                    @{ K = 'Tailscale Up（B4 併存検証）'; R = 'Windows 実機で Tailscale を Up にする' })) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item $item.K `
                        -Result 'BLOCKED' `
                        -Detail 'B ゲートは Windows 実機ゲート — この環境では評価できない' `
                        -Remediation $item.R))
            }
        }
        else {
            $serviceRegistered = Get-PreflightFact -Facts $Facts -Key 'ServiceRegistered'
            $serviceStatus = Get-PreflightFact -Facts $Facts -Key 'ServiceStatus'
            if ($null -eq $serviceRegistered) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'SCM 登録サービス MultiLAN（B1/B3/B5/B7 前提）' `
                        -Result 'BLOCKED' `
                        -Detail 'サービスの登録状態を検出できない' `
                        -Remediation 'Get-Service MultiLAN で確認できる環境で再実行する'))
            }
            elseif ($serviceRegistered) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'SCM 登録サービス MultiLAN（B1/B3/B5/B7 前提）' `
                        -Result 'PASS' -Detail "サービス登録済み（Status=$serviceStatus）"))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'SCM 登録サービス MultiLAN（B1/B3/B5/B7 前提）' `
                        -Result 'FAIL' `
                        -Detail 'サービス MultiLAN が未登録' `
                        -Remediation 'G2（runbook §2）または BUILD_GUIDE §7.2 で登録する。B2/B4/B6/B8 の観測部分のみコンソールモード（§9.1）で実施可能 — SCM 固有用語は免除されない'))
            }

            $isAdmin = Get-PreflightFact -Facts $Facts -Key 'IsAdmin'
            if ($null -eq $isAdmin) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '管理者権限（B3/B5 のみ必須）' `
                        -Result 'BLOCKED' `
                        -Detail '管理者権限を検出できない' `
                        -Remediation '管理者セッションで再実行する（B3/B5 の評価に必要）'))
            }
            elseif ($isAdmin) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '管理者権限（B3/B5 のみ必須）' `
                        -Result 'PASS' -Detail '管理者セッションで実行中（B3/B5 の sc 操作・強制終了が可能）'))
            }
            else {
                # 非管理者 = 「権限不足でこのセッションでは評価できない」→ BLOCKED
                # （G2 の管理者検査と同じ 3 値モデル。FAIL = 環境 state の修正対象
                # ではない — 解除条件は「管理者の時間帯を確保する」）。
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '管理者権限（B3/B5 のみ必須）' `
                        -Result 'BLOCKED' `
                        -Detail '現在のセッションは非管理者 — B3（sc stop/start・強制終了 + SCM 復旧）と B5（サービス削除後の復元）はこのセッションでは評価できない' `
                        -Remediation 'B3/B5 は管理者の時間帯を確保する。B1/B2/B4/B6/B8 の観測部分は非管理者でも実施可能（runbook §1.3 / §9.6）'))
            }

            $dotNet = Get-PreflightFact -Facts $Facts -Key 'DotNet10Runtime'
            if ($null -eq $dotNet) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '.NET 10 ランタイム（サービスバイナリ）' `
                        -Result 'BLOCKED' `
                        -Detail '.NET ランタイムを検出できない' `
                        -Remediation 'dotnet --list-runtimes の出力を確認する'))
            }
            elseif ($dotNet) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '.NET 10 ランタイム（サービスバイナリ）' `
                        -Result 'PASS' -Detail '.NET 10 ランタイムを検出'))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item '.NET 10 ランタイム（サービスバイナリ）' `
                        -Result 'FAIL' `
                        -Detail '.NET 10 ランタイムが見つからない（サービス/CLI の実行に必要）' `
                        -Remediation '.NET 10 Runtime をインストールする'))
            }

            $tailscaleUp = Get-PreflightFact -Facts $Facts -Key 'TailscaleUp'
            if ($null -eq $tailscaleUp) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'Tailscale Up（B4 併存検証）' `
                        -Result 'BLOCKED' `
                        -Detail 'Tailscale の状態を検出できない' `
                        -Remediation 'tailscale status / Tailscale アダプター状態を確認できる環境で再実行する'))
            }
            elseif ($tailscaleUp) {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'Tailscale Up（B4 併存検証）' `
                        -Result 'PASS' -Detail 'Tailscale アダプターが Up（B4 の併存観測を実施可能）'))
            }
            else {
                $checks.Add((New-PreflightCheck -Gate 'B1-B8' -Item 'Tailscale Up（B4 併存検証）' `
                        -Result 'FAIL' `
                        -Detail 'Tailscale が Up ではない — B4（Tailscale 併存）の検証条件を満たさない' `
                        -Remediation 'Tailscale を起動して Up にする（B4 以外のゲートは Tailscale 状態に依存しない）'))
            }
        }
    }

    # --- 成果物ディレクトリ（スコープ内ゲートのみ・読み取り検査） --------------
    $artifactDirs = Get-PreflightFact -Facts $Facts -Key 'ArtifactDirs'
    foreach ($dir in @($artifactDirs)) {
        $gateTag = [string]$dir.Gate
        if ($gates -notcontains $gateTag) { continue }
        $pathText = [string]$dir.Path
        $exists = [bool]$dir.Exists
        # Writable が未指定（$null）= 書き込み可能性の検査をスキップした（BLOCKED 側）。
        # hashtable / PSCustomObject 両対応の Get-PreflightMember 経由で取得する。
        $writable = Get-PreflightMember -InputObject $dir -Name 'Writable'
        if (-not $exists) {
            $checks.Add((New-PreflightCheck -Gate $gateTag -Item "成果物ディレクトリ — $pathText" `
                    -Result 'FAIL' `
                    -Detail '存在しない' `
                    -Remediation "New-Item -ItemType Directory -Force '$pathText' を作成する（gitignore 済み・runbook §7.1）"))
        }
        elseif ($null -eq $writable) {
            $checks.Add((New-PreflightCheck -Gate $gateTag -Item "成果物ディレクトリ — $pathText" `
                    -Result 'BLOCKED' `
                    -Detail '書き込み可能性の検査をスキップした' `
                    -Remediation '書き込み可能であることを確認する（preflight の probe は一時ファイルの作成と削除のみ）'))
        }
        elseif ($writable) {
            $checks.Add((New-PreflightCheck -Gate $gateTag -Item "成果物ディレクトリ — $pathText" `
                    -Result 'PASS' -Detail '存在し、書き込み可能'))
        }
        else {
            $checks.Add((New-PreflightCheck -Gate $gateTag -Item "成果物ディレクトリ — $pathText" `
                    -Result 'FAIL' `
                    -Detail '書き込み不能（権限を確認）' `
                    -Remediation 'ディレクトリの ACL を確認する、または -ArtifactRoot で別の出力先を指定する'))
        }
    }

    # --- サマリーと終了コード ---------------------------------------------------
    $checkArray = @($checks)
    $passCount = @($checkArray | Where-Object { $_.Result -eq 'PASS' }).Count
    $failCount = @($checkArray | Where-Object { $_.Result -eq 'FAIL' }).Count
    $blockedCount = @($checkArray | Where-Object { $_.Result -eq 'BLOCKED' }).Count

    if ($failCount -gt 0) { $exitCode = 1; $verdict = 'NOT_READY' }
    elseif ($blockedCount -gt 0) { $exitCode = 2; $verdict = 'PARTIALLY_EVALUATED' }
    else { $exitCode = 0; $verdict = 'READY' }

    return [PSCustomObject]@{
        Scope       = $Scope
        Mode        = $Mode
        Reverse     = [bool]$Reverse
        GeneratedAt = (Get-Date).ToString('s')
        Checks      = $checkArray
        Counts      = [PSCustomObject]@{ PASS = $passCount; FAIL = $failCount; BLOCKED = $blockedCount }
        ExitCode    = $exitCode
        Verdict     = $verdict
    }
}


# 成果物ディレクトリの作成・書き込み・削除を検査する。
function Test-PreflightDirectoryWrite {
    param([string]$Path, [switch]$SkipWriteProbe)

    if ($SkipWriteProbe) { return $null }
    try {
        $directory = (Get-Item -LiteralPath $Path -Force -ErrorAction Stop).FullName
        $probePath = [IO.Path]::Combine($directory, [IO.Path]::GetRandomFileName())
        $stream = [IO.FileStream]::new($probePath, [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
        try {
            $stream.WriteByte(1)
            $stream.Flush()
        }
        finally { $stream.Dispose() }
        return $true
    }
    catch { return $false }
}
