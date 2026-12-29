<#
.SYNOPSIS
    VELOCIX — H4（停止後復元）用の IPv4 / IPv6 既定経路スナップショットと前後比較（VELO-119）

.DESCRIPTION
    accept-physical-nics.ps1 から dot-source して使用する。

      - Get-DefaultRouteSnapshot     : 指定系統の既定経路 と、その経路が使う
                                       インターフェースの InterfaceMetric を採取する
      - Compare-DefaultRouteSnapshot : 前後を 不変 / 変化 / 判定不能 の 3 値で比較する

    読み取り専用（ネットワーク設定の変更・トラフィックなし）。

.NOTES
    作成: Claude-mac / 2026-12-27 (VELO-119)
    テスト: scripts/tests/Test-VelocixDefaultRoute.ps1
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-119)。
#>

# 欠測（$null・空文字・数値でない値）を 0 と混同しないための変換
function ConvertTo-RouteNumberOrNull {
    param($Value)
    $n = 0L
    if ($null -ne $Value -and [long]::TryParse(([string]$Value).Trim(), [ref]$n) -and $n -ge 0) { return $n }
    return $null
}

<#
.SYNOPSIS
    Get-NetRoute のエラーが「該当する経路が 0 件」を意味するかを判定する。
.DESCRIPTION
    Get-NetRoute は該当 0 件でもエラー（CmdletizationQuery_NotFound_*）を返す。
    カテゴリ ObjectNotFound だけでは判定しない（コマンド自体が見つからない場合も
    同じカテゴリになり、取得失敗を正常な空集合と誤認するため）。
#>
function Test-IsRouteNotFoundError {
    param([Parameter(Mandatory = $true)][System.Management.Automation.ErrorRecord]$ErrorRecord)
    return ([string]$ErrorRecord.FullyQualifiedErrorId) -like 'CmdletizationQuery_NotFound*'
}

<#
.SYNOPSIS
    指定系統の既定経路のスナップショットを採取する（例外は投げない）。
.DESCRIPTION
    戻り値:
      Status : 'Ok'      — 必要な値をすべて取得（既定経路 0 件の正常な空集合を含む）
               'Partial' — 経路は取得できたが、一部の値が欠測
               'Failed'  — 経路の取得に失敗（Routes は空だが「0 件」を意味しない）
      Detail : 欠測・失敗の理由（Ok では空文字列）
      Routes : DestinationPrefix / NextHop / InterfaceIndex / RouteMetric /
               InterfaceMetric（欠測は $null）。識別項目 → RouteMetric の順に整列済み
#>
function Get-DefaultRouteSnapshot {
    [CmdletBinding()]
    param([ValidateSet('IPv4', 'IPv6')][string]$AddressFamily = 'IPv4')

    $prefix = if ($AddressFamily -eq 'IPv6') { '::/0' } else { '0.0.0.0/0' }

    try {
        $rawRoutes = @(Get-NetRoute -DestinationPrefix $prefix -ErrorAction Stop | Where-Object { $null -ne $_ })
    }
    catch {
        if (Test-IsRouteNotFoundError -ErrorRecord $_) {
            $rawRoutes = @()
        }
        else {
            return [PSCustomObject]@{
                Status = 'Failed'
                Detail = "既定経路の取得失敗: $($_.Exception.Message)"
                Routes = @()
            }
        }
    }

    $problems = @()
    $interfaces = @()
    if ($rawRoutes.Count -gt 0) {
        try {
            $interfaces = @(Get-NetIPInterface -AddressFamily $AddressFamily -ErrorAction Stop | Where-Object { $null -ne $_ })
        }
        catch {
            $problems += "$AddressFamily インターフェースの取得失敗: $($_.Exception.Message)"
        }
    }

    $routes = @()
    foreach ($r in $rawRoutes) {
        $ifIndex = ConvertTo-RouteNumberOrNull $r.InterfaceIndex
        $routeMetric = ConvertTo-RouteNumberOrNull $r.RouteMetric

        # 該当行がない・値が欠測・複数行で食い違う場合は、いずれも 1 つに決まらないため欠測とする
        $interfaceMetric = $null
        if ($null -ne $ifIndex) {
            $values = @($interfaces |
                Where-Object { (ConvertTo-RouteNumberOrNull $_.InterfaceIndex) -eq $ifIndex } |
                ForEach-Object { [string](ConvertTo-RouteNumberOrNull $_.InterfaceMetric) } |
                Sort-Object -Unique)
            if ($values.Count -eq 1) { $interfaceMetric = ConvertTo-RouteNumberOrNull $values[0] }
        }

        $missing = @()
        if ([string]::IsNullOrWhiteSpace([string]$r.DestinationPrefix)) { $missing += 'DestinationPrefix' }
        if ([string]::IsNullOrWhiteSpace([string]$r.NextHop)) { $missing += 'NextHop' }
        if ($null -eq $ifIndex) { $missing += 'InterfaceIndex' }
        if ($null -eq $routeMetric) { $missing += 'RouteMetric' }
        if ($null -eq $interfaceMetric) { $missing += 'InterfaceMetric' }
        if ($missing.Count -gt 0) { $problems += "ifIndex ${ifIndex}: $($missing -join ', ') が欠測" }

        $routes += [PSCustomObject]@{
            DestinationPrefix = [string]$r.DestinationPrefix
            NextHop           = [string]$r.NextHop
            InterfaceIndex    = $ifIndex
            RouteMetric       = $routeMetric
            InterfaceMetric   = $interfaceMetric
        }
    }

    return [PSCustomObject]@{
        Status = $(if ($problems.Count -gt 0) { 'Partial' } else { 'Ok' })
        Detail = ($problems -join '; ')
        Routes = @($routes | Sort-Object DestinationPrefix, NextHop, InterfaceIndex, RouteMetric)
    }
}

<#
.SYNOPSIS
    スナップショットを従来の文字列形式（宛先|NextHop|ifIndex|RouteMetric）で返す。
.DESCRIPTION
    成果物の RoutesBefore / RoutesAfter 用。取得失敗は $null とし、正常な空集合
    （空配列）と区別する。
#>
function ConvertTo-DefaultRouteStrings {
    param([Parameter(Mandatory = $true)]$Snapshot)
    if ($Snapshot.Status -eq 'Failed') { return $null }
    $lines = @($Snapshot.Routes | ForEach-Object {
            '{0}|{1}|{2}|{3}' -f $_.DestinationPrefix, $_.NextHop, $_.InterfaceIndex, $_.RouteMetric
        } | Sort-Object)
    return , $lines
}

<#
.SYNOPSIS
    欠測を「任意の値」とみなしたとき、前後の経路が同一であり得るかを返す。
.DESCRIPTION
    前後の行を、取得できた項目がすべて一致する相手と 1 対 1 で対応付けられれば $true
    （二部グラフの完全マッチング）。$false なら、欠測値が何であっても変化は確定している。
    項目を行単位で照合するため、経路とメトリックの対応や重複行の数も保たれる。
#>
function Test-DefaultRoutesCanMatch {
    param([object[]]$Before = @(), [object[]]$After = @())

    if ($Before.Count -ne $After.Count) { return $false }

    $fields = @('DestinationPrefix', 'NextHop', 'InterfaceIndex', 'RouteMetric', 'InterfaceMetric')
    $candidates = @{}
    for ($i = 0; $i -lt $Before.Count; $i++) {
        $candidates[$i] = @(for ($j = 0; $j -lt $After.Count; $j++) {
                $conflicts = @($fields | Where-Object {
                        $old = [string]$Before[$i].$_
                        $new = [string]$After[$j].$_
                        -not [string]::IsNullOrWhiteSpace($old) -and -not [string]::IsNullOrWhiteSpace($new) -and $old -ne $new
                    })
                if ($conflicts.Count -eq 0) { $j }
            })
    }

    # 空いている相手がなければ、既に対応付けた行を別の相手へ移せるか順に試す
    $matchedBefore = @{}
    function Find-RoutePartner {
        param([int]$Index, [hashtable]$Visited)
        foreach ($j in $candidates[$Index]) {
            if ($Visited.ContainsKey($j)) { continue }
            $Visited[$j] = $true
            if (-not $matchedBefore.ContainsKey($j) -or (Find-RoutePartner -Index $matchedBefore[$j] -Visited $Visited)) {
                $matchedBefore[$j] = $Index
                return $true
            }
        }
        return $false
    }
    for ($i = 0; $i -lt $Before.Count; $i++) {
        if (-not (Find-RoutePartner -Index $i -Visited @{})) { return $false }
    }
    return $true
}

<#
.SYNOPSIS
    測定前後の既定経路を比較する。
.DESCRIPTION
    戻り値:
      Status    : 'Unchanged' / 'Changed' / 'Indeterminate'
      Unchanged : $true / $false / $null（判定不能）
      Label     : コンソールとチェック一覧で共用する表示
      Detail    : 変化の内容、または判定不能の理由

    一部が欠測でも、取得できた値だけで変化が確定する場合は Changed とする。
    「不変」は、前後とも Ok で全項目が一致した場合だけ返す。
#>
function Compare-DefaultRouteSnapshot {
    param(
        [Parameter(Mandatory = $true)]$Before,
        [Parameter(Mandatory = $true)]$After
    )

    $gaps = @()
    if ($Before.Status -ne 'Ok') { $gaps += "測定前: $($Before.Detail)" }
    if ($After.Status -ne 'Ok') { $gaps += "測定後: $($After.Detail)" }

    $changes = @()
    $b = @($Before.Routes)
    $a = @($After.Routes)
    # 片側でも取得に失敗していれば、件数も含めて比較できない
    if ($Before.Status -ne 'Failed' -and $After.Status -ne 'Failed' -and
        -not (Test-DefaultRoutesCanMatch -Before $b -After $a)) {
        # 変化は確定。以下は理由の表示だけを組み立てる
        $bKeys = @($b | ForEach-Object { "$($_.DestinationPrefix) via $($_.NextHop) ifIndex $($_.InterfaceIndex)" })
        $aKeys = @($a | ForEach-Object { "$($_.DestinationPrefix) via $($_.NextHop) ifIndex $($_.InterfaceIndex)" })
        if (($bKeys -join "`n") -eq ($aKeys -join "`n")) {
            for ($i = 0; $i -lt $b.Count; $i++) {
                foreach ($metric in @('RouteMetric', 'InterfaceMetric')) {
                    $old = $b[$i].$metric
                    $new = $a[$i].$metric
                    if ($null -ne $old -and $null -ne $new -and $old -ne $new) {
                        $changes += "$($bKeys[$i]) の $metric $old → $new"
                    }
                }
            }
        }
        if ($changes.Count -eq 0) {
            $describe = { "$($_.DestinationPrefix) via $($_.NextHop) ifIndex $($_.InterfaceIndex) metric $($_.RouteMetric)+$($_.InterfaceMetric)" }
            $changes += "経路 [$(($b | ForEach-Object $describe) -join ', ')] → [$(($a | ForEach-Object $describe) -join ', ')]"
        }
    }

    if ($changes.Count -gt 0) {
        return [PSCustomObject]@{
            Status = 'Changed'; Unchanged = $false; Label = '変化あり（要確認）'
            Detail = (@($changes) + @($gaps)) -join '; '
        }
    }
    if ($gaps.Count -gt 0) {
        return [PSCustomObject]@{
            Status = 'Indeterminate'; Unchanged = $null; Label = '判定不能'
            Detail = $gaps -join '; '
        }
    }
    return [PSCustomObject]@{ Status = 'Unchanged'; Unchanged = $true; Label = '不変'; Detail = '' }
}
