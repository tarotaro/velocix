<#
.SYNOPSIS
    VELOCIX — nic-inventory の統計互換ロジック検証（クロスプラットフォーム・VELO-18）

.DESCRIPTION
    scripts/lib/VelocixAcceptance.ps1 の VELO-18 / VELO-20 追加関数を検証する
    テストハーネス:

      - Get-NetAdapterStatisticsPlan    : サポートパラメーターからのセレクター計画
                                          （InterfaceIndex > Name > InterfaceDescription、
                                           大小文字無視、非対応 / 空入力の診断）
      - Invoke-AdapterStatisticsSnapshot : 注入式ガッター（モック）による
                                           アダプター別カウンタ採取の
                                           正常 / 例外 / $null / ハング（タイムアウト）
                                           / プロパティ欠如 / 空入力 / セレクター受け渡し
                                           / Source パススルー / NoData + 理由（VELO-20）
      - Get-DefaultRouteRanking         : 既定経路の RouteMetric + InterfaceMetric 順位
                                          （順位逆転 / 同値 / 欠測 / 既定経路なし /
                                           アドレスファミリー照合 — VELO-118）

    検証方法: Invoke-AdapterStatisticsSnapshot の取得ロジックは注入式
    （外側波括弧なしの本文テキスト）なため、Windows 実機・NetAdapter モジュールなしで
    合成データ全パスを検証できる（macOS / Linux / Windows の pwsh 7 および
    Windows PowerShell 5.1 で実行可能）。タイムアウトパスは Start-Sleep 60 秒の
    ガッターを短い期限（5 秒）で打ち切り、後続アダプターの処理継続も確認する。
    ハングしないモックは別の呼び出しに分け、余裕のある期限（30 秒）を使う（VELO-304）。

    注意（誠実な報告）:
      このテストは「セレクター計画 / タイムアウト・失敗捕捉のロジック」を検証する
      もので、Windows 実機での Get-NetAdapterStatistics カウンタの正確さ・
      帯域計測・NIC フラップ・Tailscale 併存を検証するものではない
      （実機ゲートは docs/BUILD_GUIDE.md セクション 9 / VELO-10 の範囲）。
      期待値はすべて合成データ由来（実測値ではない）。

.EXAMPLE
    pwsh -File scripts/tests/Test-NicInventoryStatistics.ps1
    pwsh -File scripts/tests/Test-NicInventoryStatistics.ps1 -Verbose
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-NicInventoryStatistics.ps1

.NOTES
    作成: Qwen4-win (Windows/QA) / 2026-12-17 (VELO-18)
    実行: pwsh 7 / Windows PowerShell 5.1（windows-ci で両方を実行 — VELO-168）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — BOM なしでは日本語 Windows の 5.1 が
    CP932 として読み、構文エラーになる（VELO-168）。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')

$script:Pass = 0
$script:Fail = 0

function Assert-True {
    param([bool]$Condition, [string]$Name)
    if ($Condition) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name" -ForegroundColor Red
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

function Assert-Throws {
    param([scriptblock]$Block, [string]$Name)
    try {
        & $Block | Out-Null
        $script:Fail++
        Write-Host "FAIL: $Name (例外が投げられませんでした)" -ForegroundColor Red
    }
    catch {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
}

Write-Host '=== VELO-18 / VELO-118: nic-inventory 統計互換・既定経路順位ロジック検証（合成データ）===' -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# Get-NetAdapterStatisticsPlan（純粋関数 — セレクター計画）
# ---------------------------------------------------------------------------
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('InterfaceIndex', 'Name', 'InterfaceDescription')
Assert-True $plan.Available 'InterfaceIndex サポート → Available'
Assert-Equal 'InterfaceIndex' $plan.Selector 'InterfaceIndex が最優先（Name より優先）'
Assert-True (-not [string]::IsNullOrWhiteSpace($plan.Reason)) 'Reason が空でない'

$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('Name', 'IncludeHidden', 'CimSession', 'ThrottleLimit')
Assert-True $plan.Available 'InterfaceIndex 非対応・Name サポート → Available'
Assert-Equal 'Name' $plan.Selector 'InterfaceIndex 非対応 → Name フォールバック'

$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('InterfaceDescription', 'IncludeHidden', 'CimSession')
Assert-True $plan.Available 'InterfaceIndex / Name 非対応・InterfaceDescription サポート → Available'
Assert-Equal 'InterfaceDescription' $plan.Selector 'InterfaceDescription フォールバック'

# 実測した NetAdapter 2.0.0.0 のパラメーター集合（ByName: Name 系 / ByInstanceID:
# InterfaceDescription 系。-InterfaceIndex は存在しない）
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @(
    'Name', 'IncludeHidden', 'CimSession', 'ThrottleLimit', 'AsJob', 'InterfaceDescription')
Assert-Equal 'Name' $plan.Selector 'NetAdapter 2.0.0.0 形状（実機）→ Name セレクター'

# 大小文字を無視する（PowerShell のパラメーター名は大小文字を区別しない）
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('interfaceindex')
Assert-Equal 'InterfaceIndex' $plan.Selector '大小文字無視: interfaceindex → InterfaceIndex'
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('NAME')
Assert-Equal 'Name' $plan.Selector '大小文字無視: NAME → Name'

# 非対応 / 空入力 → Available=$false（カウンタ取得全体をスキップすべき）
$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @('CimSession', 'ThrottleLimit', 'AsJob')
Assert-True (-not $plan.Available) 'いずれのセレクターも非対応 → Available=$false'
Assert-Equal '' $plan.Selector 'Selector は空文字'
Assert-True (-not [string]::IsNullOrWhiteSpace($plan.Reason)) '非対応時の Reason が空でない（診断に使用）'

$plan = Get-NetAdapterStatisticsPlan -SupportedParameters $null
Assert-True (-not $plan.Available) 'SupportedParameters=$null → Available=$false'
Assert-True (-not [string]::IsNullOrWhiteSpace($plan.Reason)) '$null 時の Reason が空でない'

$plan = Get-NetAdapterStatisticsPlan -SupportedParameters @()
Assert-True (-not $plan.Available) 'SupportedParameters=空配列 → Available=$false'

# ---------------------------------------------------------------------------
# Invoke-AdapterStatisticsSnapshot（注入式ガッター = モック）
# ---------------------------------------------------------------------------
# モックガッター: アダプター名で分岐。外側波括弧なしの本文テキスト
# （[scriptblock]::Create の契約 — 波括弧で包むとリテラル式としてパースされる）。
# VELO-20: Source（取得元）と NoData + Reason（取得不能の理由）のパススルーも検証する。
$mockGetter = @'
param($adapter, $selector)
switch ($adapter.Name) {
    'OkNic'          { [PSCustomObject]@{ SentBytes = 100; ReceivedBytes = 200 } }
    'BadNic'         { Write-Error 'Mock statistics command unavailable' -ErrorId 'VelocixTest-NoSuchCmdlet' -Category ObjectNotFound -ErrorAction Stop }
    'NullNic'        { $null }
    'HangNic'        { Start-Sleep -Seconds 60 }
    'NoPropNic'      { [PSCustomObject]@{ Foo = 1 } }
    'SourceNic'      { [PSCustomObject]@{ SentBytes = 1; ReceivedBytes = 2; Source = 'PerfCounterRaw' } }
    'NoDataReasonNic'{ [PSCustomObject]@{ NoData = $true; Reason = '統計インスタンスなし かつ フォールバック不可' } }
    'NoDataBareNic'  { [PSCustomObject]@{ NoData = $true } }
    default          { $null }
}
'@

$adapters = @(
    [PSCustomObject]@{ Name = 'OkNic';          ifIndex = 11 },
    [PSCustomObject]@{ Name = 'BadNic';         ifIndex = 13 },
    [PSCustomObject]@{ Name = 'NullNic';        ifIndex = 14 },
    [PSCustomObject]@{ Name = 'NoPropNic';      ifIndex = 15 },
    [PSCustomObject]@{ Name = 'SourceNic';      ifIndex = 16 },
    [PSCustomObject]@{ Name = 'NoDataReasonNic'; ifIndex = 17 },
    [PSCustomObject]@{ Name = 'NoDataBareNic';  ifIndex = 18 }
)

# VELO-304: TimeoutSec は 1 回の呼び出しの全アダプターに適用されるため、ハングしないモックと
# ハング試験を別の呼び出しに分ける。プロセスで最初のランスペース起動は遅くなることがあり、
# CI の 5.1 では 2 秒の期限を超えた。ハングしないモックの期限は、起動が遅れても超えない
# 安全上限で、通常は待たない。
$normalTimeoutSec = 30
# ハング試験は必ず期限いっぱい待つので短くする。先に通常の呼び出しを済ませ、初回起動の遅れを
# 後続アダプターの処理時間に含めない。
$hangTimeoutSec = 5

$records = @(Invoke-AdapterStatisticsSnapshot -Adapters $adapters `
        -StatisticsGetterText $mockGetter -SelectorName 'Name' -TimeoutSec $normalTimeoutSec)

Assert-Equal 7 $records.Count '7 アダプター → 7 記録'
Assert-Equal '11,13,14,15,16,17,18' (@($records | ForEach-Object { $_.IfIndex }) -join ',') '記録は入力順を保持'

# 記録スキーマ（全必須プロパティの存在。VELO-20: Source 追加）
$schemaOk = $true
foreach ($required in @('IfIndex', 'Name', 'Ok', 'SentBytes', 'ReceivedBytes', 'Source', 'Failure', 'Detail', 'ErrorId', 'ErrorCategory')) {
    if (-not $records[0].PSObject.Properties[$required]) { $schemaOk = $false }
}
Assert-True $schemaOk '記録スキーマ: 必須プロパティが揃っている（Source 含む）'

# 正常取得
Assert-True $records[0].Ok 'OkNic → Ok'
Assert-Equal 100 $records[0].SentBytes 'OkNic → SentBytes = 100'
Assert-Equal 200 $records[0].ReceivedBytes 'OkNic → ReceivedBytes = 200'
Assert-Equal $null $records[0].Failure 'OkNic → Failure = null'
Assert-Equal $null $records[0].Source 'OkNic（Source 非対応のガッター）→ Source = $null（後方互換）'

# 例外 → Error（FQID / カテゴリ / メッセージの捕捉）
Assert-Equal 'Error' $records[1].Failure 'BadNic（模擬の終了エラー）→ Failure = Error'
Assert-Equal 'VelocixTest-NoSuchCmdlet' $records[1].ErrorId "ErrorId を捕捉（実際: '$($records[1].ErrorId)'）"
Assert-True (-not [string]::IsNullOrWhiteSpace($records[1].Detail)) 'Error 時の Detail が空でない'

# $null 戻り → NoData
Assert-Equal 'NoData' $records[2].Failure 'NullNic（$null 戻り）→ Failure = NoData'

# SentBytes / ReceivedBytes 欠如 → NoData（防御的分岐）
Assert-Equal 'NoData' $records[3].Failure 'NoPropNic（カウンタプロパティ欠如）→ Failure = NoData'

# VELO-20: Source パススルー（ガッターが取得元を返した場合）
Assert-True $records[4].Ok 'SourceNic → Ok'
Assert-Equal 1 $records[4].SentBytes 'SourceNic → SentBytes = 1'
Assert-Equal 'PerfCounterRaw' $records[4].Source 'SourceNic → Source = PerfCounterRaw（パススルー）'

# VELO-20: NoData + 理由（取得不能の診断情報を呼び出し側へ渡す）
Assert-Equal 'NoData' $records[5].Failure 'NoDataReasonNic → Failure = NoData'
Assert-True ($records[5].Detail -like '*統計インスタンスなし*') "NoDataReasonNic → Detail = ガッターの Reason（実際: '$($records[5].Detail)'）"

# VELO-20: NoData（理由指定なし）→ 汎用文言
Assert-Equal 'NoData' $records[6].Failure 'NoDataBareNic（理由なし）→ Failure = NoData'
Assert-True (-not [string]::IsNullOrWhiteSpace($records[6].Detail)) 'NoDataBareNic → Detail に汎用文言（空でない）'

# ハング → タイムアウト。後続のアダプターは Error も正常取得も通常どおり処理される
$hangAdapters = @(
    [PSCustomObject]@{ Name = 'HangNic'; ifIndex = 12 },
    [PSCustomObject]@{ Name = 'BadNic';  ifIndex = 13 },
    [PSCustomObject]@{ Name = 'OkNic';   ifIndex = 11 }
)
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$hangRecords = @(Invoke-AdapterStatisticsSnapshot -Adapters $hangAdapters `
        -StatisticsGetterText $mockGetter -SelectorName 'Name' -TimeoutSec $hangTimeoutSec)
$sw.Stop()
Assert-Equal '12,13,11' (@($hangRecords | ForEach-Object { $_.IfIndex }) -join ',') 'ハング後も全アダプターを入力順に記録'
Assert-Equal 'Timeout' $hangRecords[0].Failure 'HangNic（Start-Sleep 60）→ Failure = Timeout'
Assert-True (-not [string]::IsNullOrWhiteSpace($hangRecords[0].Detail)) 'Timeout 時の Detail が空でない'
Assert-True ($sw.Elapsed.TotalSeconds -lt 30) "ハング試験の elapsed < 30 秒（60 秒のハングを打ち切り、実際: $([math]::Round($sw.Elapsed.TotalSeconds, 1)) 秒）"
Assert-Equal 'Error' $hangRecords[1].Failure 'タイムアウト直後のアダプターも処理が継続（BadNic → Error）'
Assert-Equal 'VelocixTest-NoSuchCmdlet' $hangRecords[1].ErrorId 'タイムアウト直後の BadNic も ErrorId を捕捉'
Assert-True $hangRecords[2].Ok 'タイムアウトと Error の後も正常取得できる（OkNic → Ok）'
Assert-Equal 100 $hangRecords[2].SentBytes 'タイムアウトと Error の後の OkNic → SentBytes = 100'

# セレクターがガッターへ渡される（第 2 引数）
$selectorGetter = @'
param($adapter, $selector)
if ($selector -eq 'InterfaceDescription') {
    [PSCustomObject]@{ SentBytes = 1; ReceivedBytes = 2 }
}
else {
    [PSCustomObject]@{ SentBytes = 9; ReceivedBytes = 9 }
}
'@
$one = @([PSCustomObject]@{ Name = 'X'; ifIndex = 21 })
$r = @(Invoke-AdapterStatisticsSnapshot -Adapters $one -StatisticsGetterText $selectorGetter -SelectorName 'InterfaceDescription' -TimeoutSec $normalTimeoutSec)
Assert-True $r[0].Ok 'セレクター渡し: InterfaceDescription → 分岐 1'
Assert-Equal 1 $r[0].SentBytes 'セレクター渡し: SentBytes = 1（InterfaceDescription 分岐）'
$r = @(Invoke-AdapterStatisticsSnapshot -Adapters $one -StatisticsGetterText $selectorGetter -SelectorName 'Name' -TimeoutSec $normalTimeoutSec)
Assert-Equal 9 $r[0].SentBytes 'セレクター渡し: Name → SentBytes = 9（else 分岐）'

# 空アダプター入力 → 空記録・例外なし
$empty = @(Invoke-AdapterStatisticsSnapshot -Adapters @() -StatisticsGetterText $mockGetter -SelectorName 'Name' -TimeoutSec 1)
Assert-Equal 0 $empty.Count '空アダプター入力 → 記録 0 件（例外なし）'

# 不正なガッターテキスト（構文エラー）→ 全記録が Error（クラッシュしない）
$broken = @(Invoke-AdapterStatisticsSnapshot -Adapters $one -StatisticsGetterText 'this is not (valid' -SelectorName 'Name' -TimeoutSec $normalTimeoutSec)
Assert-Equal 1 $broken.Count '不正ガッターテキスト → 記録 1 件'
Assert-Equal 'Error' $broken[0].Failure '不正ガッターテキスト → Failure = Error（クラッシュせず捕捉）'

# ---------------------------------------------------------------------------
# Get-DefaultRouteRanking（VELO-118 — RouteMetric + InterfaceMetric による既定経路の順位）
# ---------------------------------------------------------------------------
function New-TestRoute {
    param([int]$If, $RouteMetric, [string]$Family = 'IPv4', [string]$Prefix = '0.0.0.0/0', [string]$NextHop = '192.0.2.1')
    [PSCustomObject]@{ DestinationPrefix = $Prefix; NextHop = $NextHop; InterfaceIndex = $If
        InterfaceAlias = "If$If"; AddressFamily = $Family; RouteMetric = $RouteMetric }
}
function New-TestIpIf {
    param([int]$If, $Metric, [string]$Family = 'IPv4')
    [PSCustomObject]@{ InterfaceIndex = $If; AddressFamily = $Family; InterfaceMetric = $Metric }
}

# 順位逆転: RouteMetric だけなら If10（0）が先頭だが、合計では If20（10 + 5 = 15 < 0 + 50）
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 0), (New-TestRoute 20 10)) `
    -Interfaces @((New-TestIpIf 10 50), (New-TestIpIf 20 5))
Assert-Equal 'Unique' $rk.Best.Status '順位逆転: Status = Unique'
Assert-Equal 1 @($rk.Best.InterfaceIndexes).Count '順位逆転: 最有力 IF は 1 つ'
Assert-Equal 20 @($rk.Best.InterfaceIndexes)[0] '順位逆転: 最有力 = If20（RouteMetric 最小の If10 ではない）'
Assert-Equal 15 $rk.Best.TotalMetric '順位逆転: 合計メトリック = 15'
Assert-Equal 20 $rk.Routes[0].InterfaceIndex '順位逆転: Routes[0] = If20（合計昇順）'
Assert-Equal 50 $rk.Routes[1].TotalMetric '順位逆転: Routes[1].TotalMetric = 50'
Assert-Equal 5 $rk.Routes[0].InterfaceMetric '順位逆転: InterfaceMetric を同 IF から照合'
Assert-Equal 'Ok' $rk.Routes[0].MetricStatus '順位逆転: MetricStatus = Ok'

# 同値: 実機（2 NIC が同じゲートウェイ・RouteMetric 0 + InterfaceMetric 20）と同形
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 26 0), (New-TestRoute 18 0), (New-TestRoute 20 1)) `
    -Interfaces @((New-TestIpIf 18 20), (New-TestIpIf 26 20), (New-TestIpIf 20 35))
Assert-Equal 'Tie' $rk.Best.Status '同値: Status = Tie（一意の最有力として断定しない）'
Assert-Equal '18,26' (@($rk.Best.InterfaceIndexes) -join ',') '同値: 同値の IF = 18, 26'
Assert-Equal 20 $rk.Best.TotalMetric '同値: 合計メトリック = 20'
Assert-Equal 18 $rk.Routes[0].InterfaceIndex '同値: 同値内は InterfaceIndex 昇順（決定的な表示順）'
Assert-Equal 20 $rk.Routes[2].InterfaceIndex '同値: 合計 36 の If20 は末尾'

# 同じ IF に同値の既定経路が 2 本（異なる NextHop）→ インターフェースは一意
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 0 -NextHop '192.0.2.1'), (New-TestRoute 10 0 -NextHop '192.0.2.254'), (New-TestRoute 11 5)) `
    -Interfaces @((New-TestIpIf 10 20), (New-TestIpIf 11 20))
Assert-Equal 'Unique' $rk.Best.Status '同一 IF の同値経路 2 本 → Unique（IF 単位で判定）'
Assert-Equal 3 $rk.Routes.Count '同一 IF の同値経路 2 本 → 経路は 3 本とも保持'

# 欠測: InterfaceMetric 不明の経路が残る → 既知の最小値があっても断定しない
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 0), (New-TestRoute 20 0)) `
    -Interfaces @((New-TestIpIf 10 25))
Assert-Equal 'Indeterminate' $rk.Best.Status '欠測（InterfaceMetric 照合なし）: Status = Indeterminate'
Assert-Equal 10 $rk.Routes[0].InterfaceIndex '欠測: 既知の合計を持つ経路が先頭'
Assert-Equal 'InterfaceMetricMissing' $rk.Routes[1].MetricStatus '欠測: MetricStatus = InterfaceMetricMissing'
Assert-Equal $null $rk.Routes[1].TotalMetric '欠測: TotalMetric = null（0 扱いしない）'
Assert-True ($rk.Best.Reason -like '*ifIndex 20*') "欠測: Reason に欠測 IF を記載（実際: '$($rk.Best.Reason)'）"

# 欠測: RouteMetric が null / 空 / 非数値
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 $null), (New-TestRoute 20 'n/a'), (New-TestRoute 30 5)) `
    -Interfaces @((New-TestIpIf 10 1), (New-TestIpIf 20 1), (New-TestIpIf 30 50))
Assert-Equal 'Indeterminate' $rk.Best.Status 'RouteMetric 欠測: Status = Indeterminate（If10 / If20 が最小の可能性）'
Assert-Equal 'RouteMetricMissing' (@($rk.Routes | Where-Object { $_.InterfaceIndex -eq 10 })[0].MetricStatus) 'RouteMetric=null → RouteMetricMissing'
Assert-Equal 'RouteMetricMissing' (@($rk.Routes | Where-Object { $_.InterfaceIndex -eq 20 })[0].MetricStatus) "RouteMetric='n/a' → RouteMetricMissing"
Assert-Equal 30 $rk.Routes[0].InterfaceIndex 'RouteMetric 欠測: 既知の経路（If30）が先頭、欠測は末尾'

# 欠測: InterfaceMetric が null の IP インターフェース行
$rk = Get-DefaultRouteRanking -Routes @((New-TestRoute 10 0)) -Interfaces @((New-TestIpIf 10 $null))
Assert-Equal 'Indeterminate' $rk.Best.Status 'InterfaceMetric=null → Indeterminate'

# 照合: アドレスファミリーが異なる IP インターフェース行は使わない（IPv6 の 5 を IPv4 経路に使わない）
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 0), (New-TestRoute 20 0)) `
    -Interfaces @((New-TestIpIf 10 30), (New-TestIpIf 20 5 -Family 'IPv6'), (New-TestIpIf 20 40))
Assert-Equal 'Unique' $rk.Best.Status 'アドレスファミリー照合: Status = Unique'
Assert-Equal 10 @($rk.Best.InterfaceIndexes)[0] 'アドレスファミリー照合: IPv6 の InterfaceMetric を使わず If10（30 < 40）'

# 照合: 同じ (IF, AF) に食い違うメトリックが複数 → 曖昧 = 欠測扱い
$rk = Get-DefaultRouteRanking -Routes @((New-TestRoute 10 0)) `
    -Interfaces @((New-TestIpIf 10 5), (New-TestIpIf 10 50))
Assert-Equal 'InterfaceMetricAmbiguous' $rk.Routes[0].MetricStatus '同 (IF, AF) の食い違い → InterfaceMetricAmbiguous'
Assert-Equal 'Indeterminate' $rk.Best.Status '同 (IF, AF) の食い違い → Indeterminate'

# 対象外のアドレスファミリーの既定経路は無視する（IPv4 判定に ::/0 を混ぜない）
$rk = Get-DefaultRouteRanking `
    -Routes @((New-TestRoute 10 256 -Family 'IPv6' -Prefix '::/0'), (New-TestRoute 20 0)) `
    -Interfaces @((New-TestIpIf 10 1 -Family 'IPv6'), (New-TestIpIf 20 25))
Assert-Equal 1 $rk.Routes.Count 'IPv6 既定経路は IPv4 判定から除外'
Assert-Equal 20 @($rk.Best.InterfaceIndexes)[0] 'IPv6 除外後の最有力 = If20'

# AddressFamily 未指定の経路は DestinationPrefix から推定
$noFamily = [PSCustomObject]@{ DestinationPrefix = '0.0.0.0/0'; NextHop = '192.0.2.1'; InterfaceIndex = 7; InterfaceAlias = 'If7'; RouteMetric = 3 }
$rk = Get-DefaultRouteRanking -Routes @($noFamily) -Interfaces @((New-TestIpIf 7 4))
Assert-Equal 7 $rk.Best.TotalMetric 'AddressFamily 未指定 → 0.0.0.0/0 から IPv4 と推定（3 + 4 = 7）'

# 既定経路なし
foreach ($emptyRoutes in @($null, @())) {
    $rk = Get-DefaultRouteRanking -Routes $emptyRoutes -Interfaces @((New-TestIpIf 10 25))
    Assert-Equal 'NoDefaultRoute' $rk.Best.Status "既定経路なし（$(if ($null -eq $emptyRoutes) { 'null' } else { '空配列' })）→ NoDefaultRoute"
    Assert-Equal 0 @($rk.Routes).Count '既定経路なし → Routes 0 件'
    Assert-Equal 0 @($rk.Best.InterfaceIndexes).Count '既定経路なし → InterfaceIndexes 0 件'
}
$rk = Get-DefaultRouteRanking -Routes @((New-TestRoute 10 0)) -Interfaces $null
Assert-Equal 'Indeterminate' $rk.Best.Status 'Interfaces=null → Indeterminate（例外なし）'

# JSON 往復で判定が保持される（nic-inventory の Summary.DefaultRouteChoice）
$rk = Get-DefaultRouteRanking -Routes @((New-TestRoute 10 0), (New-TestRoute 20 10)) `
    -Interfaces @((New-TestIpIf 10 50), (New-TestIpIf 20 5))
$rt = $rk.Best | ConvertTo-Json -Depth 5 | ConvertFrom-Json
Assert-Equal 'Unique' $rt.Status 'JSON 往復: Status 保持'
Assert-Equal 20 @($rt.InterfaceIndexes)[0] 'JSON 往復: InterfaceIndexes は配列のまま保持'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
Write-Host '注: このテストは合成データによるロジック検証です。Windows 実機での'
Write-Host '    NIC カウンタの正確さ・帯域計測は docs/BUILD_GUIDE.md セクション 9'
Write-Host '    のゲート手順（VELO-10 の範囲）が正本。'

if ($script:Fail -gt 0) { exit 1 }
exit 0
