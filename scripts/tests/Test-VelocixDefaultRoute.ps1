<#
.SYNOPSIS
    VELOCIX — H4 の IPv4 / IPv6 既定経路スナップショット・前後比較の検証（VELO-119）

.DESCRIPTION
    1. scripts/lib/VelocixDefaultRoute.ps1 を、Get-NetRoute / Get-NetIPInterface を
       置き換えた合成データで検証する。
    2. accept-physical-nics.ps1 の H4 部分を AST から取り出して実行し、コンソール・
       JSON・チェック一覧の整合と、Pass が TCP / DNS だけで決まることを検証する。
    3. Windows でのみ、実際の Get-NetRoute が返す「該当なし」エラーの識別と
       スナップショット採取を確認する（読み取りのみ）。

    ネットワーク設定の変更・トラフィックなし。2 台以上の物理 NIC を使う受入測定の
    代わりにはならない（実機ゲートは docs/BUILD_GUIDE.md セクション 9）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixDefaultRoute.ps1 -Verbose

.NOTES
    作成: Claude-mac / 2026-12-27 (VELO-119)
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-119)。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixDefaultRoute.ps1')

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
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or
        ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    Assert-True $eq "$Name (期待: '$Expected' / 実際: '$Actual')"
}

# ---------------------------------------------------------------------------
# 合成データ: 関数は同名コマンドレットより優先されるため、Windows でも実 API を呼ばない
# ---------------------------------------------------------------------------
$script:RouteData = @()
$script:InterfaceData = @()
$script:RouteError = $null       # $null / 'NotFound' / 'Denied'
$script:InterfaceError = $false

function Get-NetRoute {
    [CmdletBinding()]
    param([string]$DestinationPrefix)
    if ($DestinationPrefix -eq '::/0') {
        if ($script:IPv6Data.RouteError) { throw 'IPv6 route access denied' }
        return $script:IPv6Data.Routes
    }
    if ($DestinationPrefix -ne '0.0.0.0/0') { throw "Unexpected prefix $DestinationPrefix" }
    if ($script:RouteError -eq 'NotFound') {
        Write-Error -Message 'No MSFT_NetRoute objects found' -Category ObjectNotFound -ErrorId 'CmdletizationQuery_NotFound_DestinationPrefix'
        return
    }
    if ($script:RouteError) {
        Write-Error -Message 'route access denied' -Category PermissionDenied -ErrorId 'Windows System Error 5'
        return
    }
    $script:RouteData
}

function Get-NetIPInterface {
    [CmdletBinding()]
    param([string]$AddressFamily)
    if ($AddressFamily -eq 'IPv6') { return $script:IPv6Data.Interfaces }
    if ($AddressFamily -ne 'IPv4') { throw "IPv4 以外を照会: '$AddressFamily'" }
    if ($script:InterfaceError) {
        Write-Error -Message 'interface access denied' -Category PermissionDenied -ErrorId 'Windows System Error 5'
        return
    }
    $script:InterfaceData
}

function New-Route {
    param($NextHop, $IfIndex, $Metric)
    [PSCustomObject]@{ DestinationPrefix = '0.0.0.0/0'; NextHop = $NextHop; InterfaceIndex = $IfIndex; RouteMetric = $Metric }
}

function New-Interface {
    param($IfIndex, $Metric)
    [PSCustomObject]@{ InterfaceIndex = $IfIndex; InterfaceMetric = $Metric }
}

function Set-Scenario {
    param([object[]]$Routes = @(), [object[]]$Interfaces = @(), [string]$RouteError, [switch]$InterfaceError, [hashtable]$IPv6 = @{})
    $script:IPv6Data = $IPv6
    $script:RouteData = $Routes
    $script:InterfaceData = $Interfaces
    $script:RouteError = $RouteError
    $script:InterfaceError = [bool]$InterfaceError
}

function Get-Scenario {
    param([hashtable]$Scenario)
    Set-Scenario @Scenario
    return Get-DefaultRouteSnapshot
}

$r1 = New-Route '192.0.2.1' 5 0
$r2 = New-Route '198.51.100.1' 7 10
$ifs = @((New-Interface 5 25), (New-Interface 7 35), (New-Interface 1 75))

$scBase = @{ Routes = @($r1, $r2); Interfaces = $ifs }
$scEmpty = @{ RouteError = 'NotFound' }
$scDenied = @{ RouteError = 'Denied' }
$scIfDenied = @{ Routes = @($r1, $r2); InterfaceError = $true }

# ---------------------------------------------------------------------------
# スナップショット
# ---------------------------------------------------------------------------
$base = Get-Scenario $scBase
Assert-Equal 'Ok' $base.Status '取得成功 → Ok'
Assert-Equal 2 $base.Routes.Count '取得成功 → 経路 2 件'
Assert-Equal 25 $base.Routes[0].InterfaceMetric '同じ ifIndex の InterfaceMetric を照合'
Assert-Equal '0.0.0.0/0|192.0.2.1|5|0,0.0.0.0/0|198.51.100.1|7|10' ((ConvertTo-DefaultRouteStrings $base) -join ',') '従来の文字列形式を維持'

$empty = Get-Scenario $scEmpty
Assert-Equal 'Ok' $empty.Status '該当なしエラー → 正常な空集合 (Ok)'
Assert-Equal 0 $empty.Routes.Count '正常な空集合 → 経路 0 件'
$empty2 = Get-Scenario @{}
Assert-Equal 'Ok' $empty2.Status 'エラーなしの 0 件 → Ok'

$denied = Get-Scenario $scDenied
Assert-Equal 'Failed' $denied.Status '取得エラー → Failed'
Assert-True ($denied.Detail -like '*route access denied*') '取得エラー → 理由を記録'

$ifDenied = Get-Scenario $scIfDenied
Assert-Equal 'Partial' $ifDenied.Status 'インターフェース取得失敗 → Partial'
Assert-True ($ifDenied.Detail -like '*interface access denied*') 'インターフェース取得失敗 → 理由を記録'

$ifMissing = Get-Scenario @{ Routes = @($r1, $r2); Interfaces = @((New-Interface 5 25)) }
Assert-Equal 'Partial' $ifMissing.Status '一部の InterfaceMetric 欠測 → Partial'
Assert-Equal $null $ifMissing.Routes[1].InterfaceMetric '欠測は 0 でなく null'
$ifAmbiguous = Get-Scenario @{ Routes = @($r1); Interfaces = @((New-Interface 5 25), (New-Interface 5 30)) }
Assert-Equal 'Partial' $ifAmbiguous.Status '同じ ifIndex で値が食い違う → Partial'
$metricMissing = Get-Scenario @{ Routes = @((New-Route '192.0.2.1' 5 $null), $r2); Interfaces = $ifs }
Assert-Equal 'Partial' $metricMissing.Status 'RouteMetric 欠測 → Partial'
$hopMissing = Get-Scenario @{ Routes = @((New-Route $null 5 0), $r2); Interfaces = $ifs }
Assert-Equal 'Partial' $hopMissing.Status 'NextHop 欠測 → Partial'

$noPrefix = [PSCustomObject]@{ DestinationPrefix = $null; NextHop = '192.0.2.1'; InterfaceIndex = 5; RouteMetric = 0 }
$prefixMissing = Get-Scenario @{ Routes = @($noPrefix); Interfaces = $ifs }
Assert-Equal 'Partial' $prefixMissing.Status 'DestinationPrefix 欠測 → Partial'
Assert-True ($prefixMissing.Detail -like '*DestinationPrefix*') 'DestinationPrefix 欠測 → 理由を記録'

# コマンドが存在しない場合もカテゴリは ObjectNotFound になる。空集合と誤認しないこと
try { Get-VelocixNoSuchCommand } catch { $commandMissing = $_ }
Assert-Equal 'ObjectNotFound' ([string]$commandMissing.CategoryInfo.Category) '前提: コマンド不在も ObjectNotFound'
Assert-Equal $false (Test-IsRouteNotFoundError $commandMissing) 'コマンド不在 → 該当なしとは扱わない'

# ---------------------------------------------------------------------------
# 比較（前・後のシナリオ → 期待する Status / Unchanged）
# ---------------------------------------------------------------------------
$partialIf7 = @{ Routes = @($r1, $r2); Interfaces = @((New-Interface 5 25)) }
$scOne = @{ Routes = @($r1); Interfaces = $ifs }
$scNoHop = @{ Routes = @((New-Route $null 5 0)); Interfaces = $ifs }
$scNoPrefix = @{ Routes = @($noPrefix); Interfaces = $ifs }
$noHop5 = New-Route $null 5 0
$hop7 = New-Route '192.0.2.1' 7 0
$scPairBefore = @{ Routes = @($noHop5, $hop7); Interfaces = @((New-Interface 5 10), (New-Interface 7 20)) }
$cases = @(
    @{ Name = '欠測行あり + メトリックの入れ替わり'; B = $scPairBefore; A = @{ Routes = @($noHop5, $hop7); Interfaces = @((New-Interface 5 20), (New-Interface 7 10)) }; Status = 'Changed' }
    @{ Name = '欠測行の IF メトリックも欠測 + 識別済み経路のメトリック変更'; B = @{ Routes = @($noHop5, $hop7); Interfaces = @((New-Interface 7 20)) }; A = @{ Routes = @($noHop5, $hop7); Interfaces = @((New-Interface 7 10)) }; Status = 'Changed' }
    @{ Name = '欠測行あり + 他は同一・順序違い'; B = $scPairBefore; A = @{ Routes = @($hop7, $noHop5); Interfaces = @((New-Interface 7 20), (New-Interface 5 10)) }; Status = 'Indeterminate' }
    @{ Name = '欠測が前後で別の行'; B = @{ Routes = @((New-Route $null 5 0), $r2); Interfaces = $ifs }; A = @{ Routes = @($r1, (New-Route $null 7 10)); Interfaces = $ifs }; Status = 'Indeterminate' }
    @{ Name = '対応付けのやり直しが必要な欠測'; B = @{ Routes = @((New-Route '192.0.2.1' $null 0), (New-Route '192.0.2.1' 5 0)); Interfaces = $ifs }; A = @{ Routes = @((New-Route '192.0.2.1' 5 0), (New-Route '192.0.2.1' 7 0)); Interfaces = $ifs }; Status = 'Indeterminate' }
    @{ Name = '0 → 1 件 (NextHop 欠測)'; B = $scEmpty; A = $scNoHop; Status = 'Changed' }
    @{ Name = '1 → 0 件 (NextHop 欠測)'; B = $scNoHop; A = $scEmpty; Status = 'Changed' }
    @{ Name = '取得失敗と NextHop 欠測の 1 件'; B = $scDenied; A = $scNoHop; Status = 'Indeterminate' }
    @{ Name = '宛先が前後とも欠測'; B = $scNoPrefix; A = $scNoPrefix; Status = 'Indeterminate' }
    @{ Name = '宛先が測定前だけ欠測'; B = $scNoPrefix; A = $scOne; Status = 'Indeterminate' }
    @{ Name = '宛先が測定後だけ欠測'; B = $scOne; A = $scNoPrefix; Status = 'Indeterminate' }
    @{ Name = 'NextHop 欠測 + ifIndex の変化'; B = $scOne; A = @{ Routes = @((New-Route $null 7 0)); Interfaces = $ifs }; Status = 'Changed' }
    @{ Name = 'NextHop 欠測 + 順序違い'; B = @{ Routes = @((New-Route $null 5 0), $r2); Interfaces = $ifs }; A = @{ Routes = @($r2, (New-Route $null 5 0)); Interfaces = $ifs }; Status = 'Indeterminate' }
    @{ Name = '同一'; B = $scBase; A = $scBase; Status = 'Unchanged' }
    @{ Name = '順序違い'; B = $scBase; A = @{ Routes = @($r2, $r1); Interfaces = @($ifs[2], $ifs[1], $ifs[0]) }; Status = 'Unchanged' }
    @{ Name = '経路の追加'; B = @{ Routes = @($r1); Interfaces = $ifs }; A = $scBase; Status = 'Changed' }
    @{ Name = '経路の削除'; B = $scBase; A = @{ Routes = @($r1); Interfaces = $ifs }; Status = 'Changed' }
    @{ Name = '全経路の消失'; B = $scBase; A = $scEmpty; Status = 'Changed' }
    @{ Name = 'RouteMetric のみ変更'; B = $scBase; A = @{ Routes = @($r1, (New-Route '198.51.100.1' 7 11)); Interfaces = $ifs }; Status = 'Changed' }
    @{ Name = 'InterfaceMetric のみ変更'; B = $scBase; A = @{ Routes = @($r1, $r2); Interfaces = @((New-Interface 5 50), $ifs[1]) }; Status = 'Changed' }
    @{ Name = '既定経路のない IF のメトリック変更'; B = $scBase; A = @{ Routes = @($r1, $r2); Interfaces = @($ifs[0], $ifs[1], (New-Interface 1 99)) }; Status = 'Unchanged' }
    @{ Name = '両側とも正常な空集合'; B = $scEmpty; A = $scEmpty; Status = 'Unchanged' }
    @{ Name = '測定前のみ取得失敗'; B = $scDenied; A = $scBase; Status = 'Indeterminate' }
    @{ Name = '測定後のみ取得失敗'; B = $scBase; A = $scDenied; Status = 'Indeterminate' }
    @{ Name = '両側とも取得失敗'; B = $scDenied; A = $scDenied; Status = 'Indeterminate' }
    @{ Name = '空集合と取得失敗'; B = $scEmpty; A = $scDenied; Status = 'Indeterminate' }
    @{ Name = '片側のみ IF 取得失敗'; B = $scBase; A = $scIfDenied; Status = 'Indeterminate' }
    @{ Name = '両側とも同じ欠測'; B = $partialIf7; A = $partialIf7; Status = 'Indeterminate' }
    @{ Name = 'NextHop 欠測'; B = $scBase; A = @{ Routes = @((New-Route $null 5 0), $r2); Interfaces = $ifs }; Status = 'Indeterminate' }
    @{ Name = '一部欠測 + 経路の削除'; B = $scIfDenied; A = @{ Routes = @($r1); Interfaces = $ifs }; Status = 'Changed' }
    @{ Name = '一部欠測 + 取得済み IF メトリックの変更'; B = $scBase; A = @{ Routes = @($r1, $r2); Interfaces = @((New-Interface 5 50)) }; Status = 'Changed' }
)
$added = Compare-DefaultRouteSnapshot -Before (Get-Scenario $scOne) -After (Get-Scenario $scBase)
Assert-True ($added.Detail -like '*198.51.100.1*') '比較: 識別項目が揃った増減 → 理由に経路を記録'
$expectedUnchanged = @{ Unchanged = $true; Changed = $false; Indeterminate = $null }
foreach ($c in $cases) {
    $cmp = Compare-DefaultRouteSnapshot -Before (Get-Scenario $c.B) -After (Get-Scenario $c.A)
    Assert-Equal $c.Status $cmp.Status "比較: $($c.Name)"
    Assert-Equal $expectedUnchanged[$c.Status] $cmp.Unchanged "比較: $($c.Name) → Unchanged"
    Assert-Equal ($c.Status -ne 'Unchanged') (-not [string]::IsNullOrEmpty($cmp.Detail)) "比較: $($c.Name) → 不変以外は理由あり"
}

# ---------------------------------------------------------------------------
# accept-physical-nics.ps1 の H4 部分
# ---------------------------------------------------------------------------
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput(
    (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../accept-physical-nics.ps1') -Raw -Encoding UTF8),
    [ref]$null, [ref]$parseErrors)
Assert-Equal 0 @($parseErrors).Count 'accept-physical-nics.ps1: 構文エラーなし'

# BOM がないと、日本語 Windows の PowerShell 5.1 は CP932 として読み、構文エラーになる。
# 受入スクリプトと、それが読み込む lib をすべて対象にする
$acceptFile = Join-Path $PSScriptRoot '../accept-physical-nics.ps1'
$h4Files = @($acceptFile, $PSCommandPath)
$h4Files += @([regex]::Matches((Get-Content -LiteralPath $acceptFile -Raw -Encoding UTF8), '(?m)^\. \(Join-Path \$PSScriptRoot ''([^'']+)''\)') |
        ForEach-Object { Join-Path $PSScriptRoot "../$($_.Groups[1].Value)" })
Assert-Equal 4 $h4Files.Count '文字コード: 対象は受入スクリプト・本テスト・lib 2 本'
foreach ($f in $h4Files) {
    $head = [System.IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $f).ProviderPath)[0..2]
    Assert-Equal '239,187,191' ($head -join ',') "文字コード: $(Split-Path -Leaf $f) は UTF-8 BOM 付き"
}

$statements = @($ast.EndBlock.Statements)
function Find-Statement {
    param([string]$Pattern)
    $hits = @(0..($statements.Count - 1) | Where-Object { $statements[$_].Extent.Text -like $Pattern })
    Assert-Equal 1 $hits.Count "H4: '$Pattern' の文を 1 件特定"
    return $hits[0]
}
$beforeAt = Find-Statement '$routeSnapshotBefore = *'
$ipv6BeforeAt = Find-Statement '$ipv6SnapshotBefore = *'
$first = Find-Statement '$routeSnapshotAfter = *'
$last = Find-Statement '$restoreCheck = *'
$checkAt = Find-Statement '$checks += *H4*'
Assert-True ($beforeAt -lt $first) 'H4: 測定前の採取が測定後より先'

$h4 = [scriptblock]::Create(
    'param($ServerIp, $ServerPort, $RestoreProbeDomain, $Before, $After) $checks = @(); ' +
    'Set-Scenario @Before; ' + $statements[$beforeAt].Extent.Text + '; ' +
    $statements[$ipv6BeforeAt].Extent.Text + '; Set-Scenario @After; ' +
    ((@($first..$last) + $checkAt | ForEach-Object { $statements[$_].Extent.Text }) -join "`n") +
    "`n" + '[PSCustomObject]@{ Restore = $restoreCheck; Check = $checks[0] }')

$script:TcpOk = $true
function Test-RawTcpReceiver { param($Ip, $Port) [PSCustomObject]@{ Ok = $script:TcpOk; Detail = 'stub' } }

function Invoke-H4 {
    param([hashtable]$Before, [hashtable]$After, [bool]$TcpOk = $true, [string]$Domain = '')
    $script:TcpOk = $TcpOk
    $all = @(& $h4 '192.0.2.10' 5201 $Domain $Before $After 3>&1 6>&1)
    $result = $all | Where-Object { $_.PSObject.Properties['Restore'] } | Select-Object -First 1
    return [PSCustomObject]@{
        Json    = ($result.Restore | ConvertTo-Json -Depth 10 | ConvertFrom-Json)
        Check   = $result.Check
        Console = (@($all | Where-Object { -not $_.PSObject.Properties['Restore'] }) | ForEach-Object { [string]$_ }) -join "`n"
    }
}

$h4Cases = @(
    @{ Name = '不変'; B = $scBase; A = $scBase; Status = 'Unchanged'; Label = '不変' }
    @{ Name = '空集合'; B = $scEmpty; A = $scEmpty; Status = 'Unchanged'; Label = '不変' }
    @{ Name = 'IF メトリック変更'; B = $scBase; A = @{ Routes = @($r1, $r2); Interfaces = @((New-Interface 5 50), $ifs[1]) }; Status = 'Changed'; Label = '変化あり（要確認）' }
    @{ Name = '測定後の取得失敗'; B = $scBase; A = $scDenied; Status = 'Indeterminate'; Label = '判定不能' }
    @{ Name = '両側の取得失敗'; B = $scDenied; A = $scDenied; Status = 'Indeterminate'; Label = '判定不能' }
)
foreach ($c in $h4Cases) {
    $o = Invoke-H4 $c.B $c.A
    Assert-Equal $c.Status $o.Json.RouteStatus "H4 $($c.Name): JSON RouteStatus"
    Assert-Equal $expectedUnchanged[$c.Status] $o.Json.RoutesUnchanged "H4 $($c.Name): JSON RoutesUnchanged"
    Assert-True ($o.Console.Contains("既定経路 $($c.Label)")) "H4 $($c.Name): コンソール表示"
    Assert-True ($o.Check.Detail.Contains("既定経路 $($c.Label)")) "H4 $($c.Name): チェック一覧の表示"
    Assert-Equal ($c.Status -ne 'Unchanged') ($o.Console -like '*既定ルート (0.0.0.0/0)*') "H4 $($c.Name): 警告は不変以外だけ"
    # 既存契約: 経路の結果は Pass に影響しない
    Assert-Equal $true $o.Json.Pass "H4 $($c.Name): TCP OK → Pass"
    Assert-Equal $true $o.Check.Pass "H4 $($c.Name): TCP OK → チェック一覧も Pass"
}

$v6a = [pscustomobject]@{ DestinationPrefix = '::/0'; NextHop = 'fe80::1'; InterfaceIndex = 5; RouteMetric = 1 }
$v6b = [pscustomobject]@{ DestinationPrefix = '::/0'; NextHop = 'fe80::2'; InterfaceIndex = 7; RouteMetric = 2 }
$v6ifs = @((New-Interface 5 81), (New-Interface 7 82))
$v6 = @{ Routes = @($v6a, $v6b); Interfaces = $v6ifs }
$v6Denied = @{ RouteError = 'Denied' }
$v6RouteChanged = $v6a.PSObject.Copy()
$v6RouteChanged.RouteMetric = 9
foreach ($c in @(
    @{ B = @{}; A = @{}; Status = 'Unchanged'; Label = '既定経路なし' }
    @{ B = $v6; A = @{ Routes = @($v6b, $v6a); Interfaces = @($v6ifs[1], $v6ifs[0]) }; Status = 'Unchanged'; Label = '不変' }
    @{ B = @{}; A = $v6; Status = 'Changed'; Label = '変化あり' }
    @{ B = $v6; A = @{}; Status = 'Changed'; Label = '変化あり' }
    @{ B = $v6; A = @{ Routes = @($v6RouteChanged, $v6b); Interfaces = $v6ifs }; Status = 'Changed'; Label = '変化あり' }
    @{ B = $v6; A = @{ Routes = $v6.Routes; Interfaces = @((New-Interface 5 21), $v6ifs[1]) }; Status = 'Changed'; Label = '変化あり' }
    @{ B = $v6; A = @{ Routes = $v6.Routes }; Status = 'Indeterminate'; Label = '判定不能' }
    @{ B = $v6Denied; A = @{}; Status = 'Indeterminate'; Label = '判定不能' }
    @{ B = $v6; A = $v6Denied; Status = 'Indeterminate'; Label = '判定不能' }
)) {
    $o = Invoke-H4 ($scBase + @{ IPv6 = $c.B }) ($scBase + @{ IPv6 = $c.A })
    Assert-Equal $c.Status $o.Json.IPv6RouteComparison.Status 'H4 IPv6: JSON 判定'
    Assert-Equal 'Unchanged' $o.Json.RouteStatus 'H4 IPv6: IPv4 判定を保持'
    Assert-True ($o.Console.Contains("IPv6 既定経路 $($c.Label)")) 'H4 IPv6: コンソール表示'
    Assert-True ($o.Check.Detail.Contains("IPv6 既定経路 $($c.Label)")) 'H4 IPv6: チェック一覧'
    Assert-Equal $true $o.Json.Pass 'H4 IPv6: TCP OK'
}
Assert-Equal 81 $o.Json.IPv6RouteSnapshotBefore.Routes[0].InterfaceMetric 'H4: IPv6 専用 IF メトリック'
Assert-Equal 'Failed' $o.Json.IPv6RouteSnapshotAfter.Status 'H4: IPv6 の取得失敗を記録'

$o = Invoke-H4 $scEmpty $scDenied
Assert-True ($null -ne $o.Json.RoutesBefore -and @($o.Json.RoutesBefore).Count -eq 0) 'H4: 正常な空集合 → JSON は空配列'
Assert-Equal $null $o.Json.RoutesAfter 'H4: 取得失敗 → JSON は null'
$o = Invoke-H4 @{ Routes = @($r1); Interfaces = $ifs } $scBase
Assert-True ($o.Json.RoutesBefore -is [array]) 'H4: 経路 1 件でも JSON は配列'
Assert-Equal 25 $o.Json.RouteSnapshotBefore.Routes[0].InterfaceMetric 'H4: JSON に InterfaceMetric を記録'

Assert-Equal $false (Invoke-H4 $scBase $scBase -TcpOk $false).Json.Pass 'H4: 経路不変でも TCP NG → FAIL'
Assert-Equal $true (Invoke-H4 $scBase $scDenied -Domain '192.0.2.1').Json.Pass 'H4: 判定不能でも TCP・DNS OK → Pass'
Assert-Equal $false (Invoke-H4 $scBase $scBase -Domain ('a' * 300)).Json.Pass 'H4: 経路不変でも DNS NG → FAIL'

# ---------------------------------------------------------------------------
# 実コマンドレット（Windows のみ・読み取りのみ）
# ---------------------------------------------------------------------------
Remove-Item -Path Function:Get-NetRoute, Function:Get-NetIPInterface
if (Get-Command Get-NetRoute -ErrorAction SilentlyContinue) {
    $realError = $null
    # 文書用アドレス (RFC 5737) の経路は通常存在しない
    try { Get-NetRoute -DestinationPrefix '203.0.113.77/32' -ErrorAction Stop | Out-Null } catch { $realError = $_ }
    Assert-True ($null -ne $realError) '実 API: 該当なし → エラー'
    if ($realError) {
        Assert-True (Test-IsRouteNotFoundError $realError) "実 API: 該当なしを識別 ($($realError.FullyQualifiedErrorId))"
    }
    $real6 = Get-DefaultRouteSnapshot -AddressFamily IPv6
    Assert-Equal 'Ok' $real6.Status "実 API: IPv6 ($($real6.Detail))"
    Write-Host "実 API の確認: IPv6 既定経路 $($real6.Routes.Count) 件"
    $real = Get-DefaultRouteSnapshot
    Assert-Equal 'Ok' $real.Status "実 API: スナップショット採取 ($($real.Detail))"
    Write-Host "実 API の確認: 実施（既定経路 $($real.Routes.Count) 件）"
}
else {
    Write-Host '実 API の確認: スキップ（Get-NetRoute なし — Windows 以外）'
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })

if ($script:Fail -gt 0) { exit 1 }
exit 0
