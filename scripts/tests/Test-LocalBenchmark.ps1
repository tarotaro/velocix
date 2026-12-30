#requires -Version 7.0
<#
.SYNOPSIS
    VELOCIX — test-local-benchmark.ps1 の NIC 指定の適用結果表示の回帰テスト（VELO-158）
    および IPv6 ローカルアドレス対応の検証（VELO-271）

.DESCRIPTION
    test-local-benchmark.ps1 から Test-Direction / Resolve-LocalAddress /
    Find-BindingAddress を取り出し、合成したベンチマーク JSON と合成アドレスを
    渡して、Upload / Download の出力とエラー、ローカルアドレス検証、
    バインディング選択を検証する。あわせて param ブロックの順序
    （位置引数の互換性）、スコープ ID 0 の拒否、listen ラインの
    ポート直後の実 CLI 区切りまでの照合（前方一致アドレスを
    benchmark 起動前に拒否する回帰）を検証する。
    CLI の起動は置き換える（ネットワーク通信・プロセス起動なし、OS 中立）。

    スクリプト全体の実行、Windows でのソケットへの NIC 指定、物理帯域の検証ではない。
    IPv6 の実機（同一ホスト）での実行は Windows でのみ可能。

.EXAMPLE
    pwsh -File scripts/tests/Test-LocalBenchmark.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ($Expected -ceq $Actual) {
        $script:Pass++
        Write-Host "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# --- 対象の関数だけを読み込む（本体は Windows 専用で exit するため実行しない）---
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot '../test-local-benchmark.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw "test-local-benchmark.ps1 の構文エラー: $($parseErrors[0].Message)" }
function Get-FunctionText([string]$Name) {
    $found = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name
        }, $false)
    if (!$found) { throw "$Name が見つかりません。" }
    return $found.Extent.Text
}
. ([scriptblock]::Create((Get-FunctionText 'Test-Direction')))
. ([scriptblock]::Create((Get-FunctionText 'Resolve-LocalAddress')))
. ([scriptblock]::Create((Get-FunctionText 'Find-BindingAddress')))

# --- CLI の置き換え -------------------------------------------------------
# ファミリー別の合成フィクスチャ（アドレスはドキュメント用レンジ: TEST-NET-1 / 2001:db8::/32）
$script:Families = @(
    [PSCustomObject]@{ Name = 'IPv4'; Family = 'InterNetwork'; Address = '192.0.2.10'; OtherAddress = '192.0.2.11'; IfIndex = 9001; OtherIfIndex = 9002; Display = '192.0.2.10' }
    [PSCustomObject]@{ Name = 'IPv6'; Family = 'InterNetworkV6'; Address = '2001:db8::10'; OtherAddress = '2001:db8::11'; IfIndex = 9002; OtherIfIndex = 9001; Display = '[2001:db8::10]' }
)
$ipv4 = @($script:Families | Where-Object { $_.Name -eq 'IPv4' })[0]
$ipv6 = @($script:Families | Where-Object { $_.Name -eq 'IPv6' })[0]

$script:LocalAddress = $null
$script:AddressFamily = $null
$nic = [PSCustomObject]@{ Id = '{synthetic}'; Name = 'Synthetic NIC'; IPv4InterfaceIndex = 9001; IPv6InterfaceIndex = 9002 }
$script:Json = ''
$script:Closed = 0
$script:CliCalls = [System.Collections.Generic.List[string[]]]::new()
$script:ListenLine = $null

function Start-Cli([string[]]$Arguments) {
    $script:CliCalls.Add($Arguments)
    # [string] 型パラメーター経由で $null が '' に化っても、空文字は「上書きなし」と扱う
    if (-not [string]::IsNullOrEmpty($script:ListenLine)) {
        $line = $script:ListenLine
    }
    else {
        # 実 CLI と同じく、--bind に渡されたアドレスをそのまま listen ラインへ返す
        # （Test-Direction が正しいアドレスをバインドしていないと一致しない）
        $verb = if ($Arguments[0] -eq 'sink') { 'listening' } else { 'streaming' }
        $bind = if ($Arguments[1] -eq '--bind') { $Arguments[2] } else { '?' }
        # ポート直後の尾部も実 CLI の出力どおり（sink: '. Press...'、source: ' (download...'）
        $tail = if ($Arguments[0] -eq 'sink') { '. Press Ctrl+C to stop.' } else { " (download peer for 'benchmark --direction down'). Press Ctrl+C to stop." }
        $line = "TCP $($Arguments[0]) $verb on ${bind}:50000$tail"
    }
    $reader = [System.IO.StringReader]::new($line)
    [PSCustomObject]@{ StandardError = $reader; HasExited = $false }
}
function Close-Cli($Process) { $script:Closed++ }
function Invoke-CliJson([string[]]$Arguments) {
    $script:CliCalls.Add($Arguments)
    $script:Json | ConvertFrom-Json
}

function New-Report($Family, [string]$Direction) {
    $sent = if ($Direction -eq 'Upload') { 4096 } else { 0 }
    $received = 4096 - $sent
    $ifIndex = if ($Family.Family -eq 'InterNetworkV6') { $nic.IPv6InterfaceIndex } else { $nic.IPv4InterfaceIndex }
    [ordered]@{
        Host = $Family.Address; Port = 50000; Direction = $Direction
        Totals = [ordered]@{
            TotalBytesSent = $sent; TotalBytesReceived = $received; TotalTransferredBytes = 4096
            TotalMbitsPerSecond = 0.5; TotalConnectionsEstablished = 1
        }
        PerNic = @([ordered]@{
                NicName = $nic.Name; LocalAddress = $Family.Address; InterfaceIndex = $ifIndex
                ConnectionsPlanned = 1; ConnectionsEstablished = 1; UnicastInterfaceApplied = $true
                BytesSent = $sent; BytesReceived = $received; TransferredBytes = 4096
                Direction = $Direction; MbitsPerSecond = 0.5; Errors = @()
            })
    }
}

# Edit で合成レポートを変更し、出力行（失敗時は "ERROR: メッセージ"）を返す。
function Invoke-Case($Family, [string]$Direction, [scriptblock]$Edit, [string]$ListenLine) {
    $report = New-Report $Family $Direction
    & $Edit $report $report.PerNic[0]
    $script:Json = $report | ConvertTo-Json -Depth 5
    $script:Closed = 0
    $script:CliCalls.Clear()
    $script:ListenLine = $ListenLine
    $script:LocalAddress = $Family.Address
    $script:AddressFamily = $Family.Family
    $peer, $field = if ($Direction -eq 'Upload') { 'sink', 'BytesSent' } else { 'source', 'BytesReceived' }
    try { @(Test-Direction $Direction $peer $field) -join "`n" }
    catch { "ERROR: $($_.Exception.Message)" }
}

Write-Host '=== test-local-benchmark.ps1 NIC 指定の適用結果（合成レポート）===' -ForegroundColor Cyan

foreach ($family in $script:Families) {
    foreach ($d in 'Upload', 'Download') {
        $transfer = "$d (Synthetic NIC, $($family.Display):50000): 1 connection, 4096 application bytes."
        $option = "$d NIC interface option (UnicastInterfaceApplied):"
        $format = "ERROR: Invalid $d report format: UnicastInterfaceApplied"
        $byteField = if ($d -eq 'Upload') { 'BytesSent' } else { 'BytesReceived' }

        $cases = @(
            @{ Name = 'true は適用済み'; Edit = { }; Expected = "$transfer`n$option applied." }
            @{ Name = 'false は転送成功のままアドレスバインドのみ'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false }
                Expected = "$transfer`n$option not applied (transfer used address binding only)." }
            @{ Name = '欠落は形式エラー'; Edit = { param($r, $n) $n.Remove('UnicastInterfaceApplied') }
                Expected = "$format is missing." }
            @{ Name = '文字列 "false" は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = 'false' }
                Expected = "$format must be a JSON boolean, got String." }
            @{ Name = 'null は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $null }
                Expected = "$format must be a JSON boolean, got null." }
            @{ Name = '数値 0 は形式エラー'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = 0 }
                Expected = "$format must be a JSON boolean, got Int64." }

            # 既存チェックは、適用結果が false でも従来どおり失敗にする
            @{ Name = '接続先の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $r.Port = 50001 }
                Expected = "ERROR: Unexpected endpoint, direction or NIC count in $d report." }
            @{ Name = 'Host の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $r.Host = $family.OtherAddress }
                Expected = "ERROR: Unexpected endpoint, direction or NIC count in $d report." }
            @{ Name = 'LocalAddress の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.LocalAddress = $family.OtherAddress }
                Expected = "ERROR: Unexpected NIC binding in $d report." }
            @{ Name = 'InterfaceIndex の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.InterfaceIndex = $family.OtherIfIndex }
                Expected = "ERROR: Unexpected NIC binding in $d report." }
            @{ Name = '接続失敗'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.ConnectionsEstablished = 0; $n.Errors = @('refused') }
                Expected = "ERROR: $d connection failed: refused" }
            @{ Name = '転送 0 バイト'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $n.$byteField = 0; $n.TransferredBytes = 0 }
                Expected = "ERROR: Invalid $d byte count." }
            @{ Name = '合計の不一致'; Edit = { param($r, $n) $n.UnicastInterfaceApplied = $false; $r.Totals.TotalTransferredBytes = 4097 }
                Expected = "ERROR: $d TransferredBytes total mismatch." }
        )
        foreach ($case in $cases) {
            Assert-Equal $case.Expected (Invoke-Case $family $d $case.Edit) "$($family.Name) $d`: $($case.Name)"
            Assert-Equal 1 $script:Closed "$($family.Name) $d`: $($case.Name) — 相手側プロセスを終了する"
        }
    }
}

Write-Host ''
Write-Host '=== VELO-271: IPv6 固有の検証（合成レポート）===' -ForegroundColor Cyan

# benchmark 呼び出しの引数に --ipv6 が含まれる（IPv6 のみ）
Invoke-Case $ipv6 'Upload' { } | Out-Null
$benchCall = @($script:CliCalls | Where-Object { $_[0] -eq 'benchmark' })[0]
Assert-Equal $true ($benchCall -contains '--ipv6') 'IPv6 Upload: benchmark 引数に --ipv6'
$sinkCall = @($script:CliCalls | Where-Object { $_[0] -eq 'sink' })[0]
Assert-Equal '2001:db8::10' $sinkCall[2] 'IPv6 Upload: sink --bind に正規化済みアドレス'

# IPv4 では --ipv6 を渡さない（回帰）
Invoke-Case $ipv4 'Upload' { } | Out-Null
$benchCall = @($script:CliCalls | Where-Object { $_[0] -eq 'benchmark' })[0]
Assert-Equal $false ($benchCall -contains '--ipv6') 'IPv4 Upload: benchmark 引数に --ipv6 なし'

# listen ラインのファミリー不一致・不正ライン・不正ポート
# （ポート直後の尾部は実 CLI の出力どおり — 照合はポート直後の実 CLI の区切りまで）
$wrongFamilyLine = 'TCP sink listening on 192.0.2.10:50000. Press Ctrl+C to stop.'
Assert-Equal "ERROR: Unexpected sink startup: $wrongFamilyLine" `
    (Invoke-Case $ipv6 'Upload' { } $wrongFamilyLine) 'IPv6 Upload: IPv4 の listen ラインは拒否'
$wrongFamilyLine = "TCP source streaming on 2001:db8::10:50000 (download peer for 'benchmark --direction down'). Press Ctrl+C to stop."
Assert-Equal "ERROR: Unexpected source startup: $wrongFamilyLine" `
    (Invoke-Case $ipv4 'Download' { } $wrongFamilyLine) 'IPv4 Download: IPv6 の listen ラインは拒否'
Assert-Equal 'ERROR: Unexpected sink startup: garbage' `
    (Invoke-Case $ipv6 'Upload' { } 'garbage') 'IPv6 Upload: 不正な listen ラインは拒否'
Assert-Equal 'ERROR: Invalid port 99999.' `
    (Invoke-Case $ipv6 'Upload' { } 'TCP sink listening on 2001:db8::10:99999. Press Ctrl+C to stop.') `
    'IPv6 Upload: ポート範囲外は拒否'

# 回帰（VELO-271 レビュー指摘）: アドレスが指定アドレスの前方一致になる listen ライン
# （2001:db8::10 に対する 2001:db8::10:5000:50000）は、ポート直後の区切り
# （sink: '.'、source: ' ('）まで照合して benchmark 起動前に拒否する。
# 旧実装はポート直後の \b が ':' にも境界として一致したため、このラインの
# ポートを 5000 と誤読し、レポートの Port を書き換えると誤って成功扱いだった。
$prefixLine = 'TCP sink listening on 2001:db8::10:5000:50000. Press Ctrl+C to stop.'
Assert-Equal "ERROR: Unexpected sink startup: $prefixLine" `
    (Invoke-Case $ipv6 'Upload' { } $prefixLine) 'IPv6 Upload: 前方一致アドレスの listen ラインは拒否'
Assert-Equal 0 @(@($script:CliCalls | Where-Object { $_[0] -eq 'benchmark' })).Count `
    'IPv6 Upload: 前方一致アドレスで benchmark を起動しない'
Assert-Equal "ERROR: Unexpected sink startup: $prefixLine" `
    (Invoke-Case $ipv6 'Upload' { param($r, $n) $r.Port = 5000 } $prefixLine) `
    'IPv6 Upload: レポートの Port を誤読値にしても前方一致アドレスは拒否'
Assert-Equal 0 @(@($script:CliCalls | Where-Object { $_[0] -eq 'benchmark' })).Count `
    'IPv6 Upload: レポートの Port を書き換えても benchmark を起動しない'
$prefixSourceLine = "TCP source streaming on 2001:db8::10:5000:50000 (download peer for 'benchmark --direction down'). Press Ctrl+C to stop."
Assert-Equal "ERROR: Unexpected source startup: $prefixSourceLine" `
    (Invoke-Case $ipv6 'Download' { } $prefixSourceLine) 'IPv6 Download: 前方一致アドレスの listen ラインは拒否'
Assert-Equal 0 @(@($script:CliCalls | Where-Object { $_[0] -eq 'benchmark' })).Count `
    'IPv6 Download: 前方一致アドレスで benchmark を起動しない'

# レポートの Host が別ファミリー（IPv4 アドレス）のときは拒否
Assert-Equal 'ERROR: Unexpected endpoint, direction or NIC count in Upload report.' `
    (Invoke-Case $ipv6 'Upload' { param($r, $n) $r.Host = '192.0.2.10' }) `
    'IPv6 Upload: Host が IPv4 アドレスのレポートは拒否'

Write-Host ''
Write-Host '=== VELO-271: ローカルアドレス検証（Resolve-LocalAddress）===' -ForegroundColor Cyan

$ipv6Error = 'ERROR: Specify a local unicast IPv6 address (not link-local, IPv4-mapped, scoped, or ::).'
function Resolve-Case($CaseArgs) {
    try {
        $r = Resolve-LocalAddress @CaseArgs
        return "$($r.FamilyName)|$($r.Address)"
    }
    catch { "ERROR: $($_.Exception.Message)" }
}

$resolveCases = @(
    @{ Name = '有効な IPv4 はそのまま通す'; Args = @($true, $false, '192.0.2.10', $null); Expected = 'IPv4|192.0.2.10' }
    @{ Name = 'IPv6 は正規化して通す'; Args = @($false, $true, $null, '2001:0DB8::0010'); Expected = 'IPv6|2001:db8::10' }
    @{ Name = '正規済みの IPv6 はそのまま通す'; Args = @($false, $true, $null, 'fd00::10'); Expected = 'IPv6|fd00::10' }
    @{ Name = '両方指定は拒否'; Args = @($true, $true, '192.0.2.10', '2001:db8::10'); Expected = 'ERROR: Specify either -LocalIPv4 or -LocalIPv6, not both.' }
    @{ Name = 'どちらも未指定は拒否'; Args = @($false, $false, $null, $null); Expected = 'ERROR: Specify -LocalIPv4 or -LocalIPv6.' }
    @{ Name = 'IPv4 の 0.0.0.0 は拒否'; Args = @($true, $false, '0.0.0.0', $null); Expected = 'ERROR: Specify a local unicast IPv4 in dotted decimal.' }
    @{ Name = 'IPv4 の非正規表記は拒否'; Args = @($true, $false, '192.000.002.010', $null); Expected = 'ERROR: Specify a local unicast IPv4 in dotted decimal.' }
    @{ Name = 'IPv6 引数の IPv4 は拒否'; Args = @($false, $true, $null, '192.0.2.10'); Expected = $ipv6Error }
    @{ Name = 'IPv6 のリンクローカルは拒否'; Args = @($false, $true, $null, 'fe80::1'); Expected = $ipv6Error }
    @{ Name = 'IPv6 の IPv4 マップは拒否'; Args = @($false, $true, $null, '::ffff:192.0.2.10'); Expected = $ipv6Error }
    @{ Name = 'IPv6 のスコープ付きは拒否'; Args = @($false, $true, $null, 'fe80::1%12'); Expected = $ipv6Error }
    # レビュー修正の回帰: %0 は [ipaddress]::Parse がスコープ ID 0 として受け付け
    # ToString() が黙って除去するため、パース前の '%' 拒否が必要。
    @{ Name = 'IPv6 のスコープ ID 0 (%0) は正規化前に拒否'; Args = @($false, $true, $null, '2001:db8::10%0'); Expected = $ipv6Error }
    @{ Name = 'IPv6 のスコープ ID 1 (%1) は非リンクローカルでも拒否'; Args = @($false, $true, $null, 'fd00::11%1'); Expected = $ipv6Error }
    @{ Name = 'IPv6 の :: は拒否'; Args = @($false, $true, $null, '::'); Expected = $ipv6Error }
)
foreach ($case in $resolveCases) {
    Assert-Equal $case.Expected (Resolve-Case $case.Args) "Resolve-LocalAddress: $($case.Name)"
}

Write-Host ''
Write-Host '=== VELO-271: バインディング選択（Find-BindingAddress）===' -ForegroundColor Cyan

$bindingCases = @(
    @{ Name = 'IPv4 は最初の非 APIPA を選ぶ'; Family = 'InterNetwork'
        Addresses = @('169.254.10.5', '192.0.2.10', '192.0.2.11'); Expected = '192.0.2.10' }
    @{ Name = 'IPv4 がなければ null'; Family = 'InterNetwork'
        Addresses = @('169.254.10.5'); Expected = $null }
    @{ Name = 'IPv6 はマップ・リンクローカル・:: を飛ばして最初 usable を選ぶ'
        Family = 'InterNetworkV6'
        Addresses = @('::ffff:192.0.2.10', 'fe80::1', '::', '2001:db8::10', '2001:db8::11'); Expected = '2001:db8::10' }
    @{ Name = 'IPv6 がなければ null'; Family = 'InterNetworkV6'
        Addresses = @('fe80::1'); Expected = $null }
)
foreach ($case in $bindingCases) {
    $list = @($case.Addresses | ForEach-Object { [PSCustomObject]@{ Address = $_ } })
    $binding = Find-BindingAddress $list $case.Family
    $actual = if ($null -eq $binding) { $null } else { $binding.Address }
    Assert-Equal $case.Expected $actual "Find-BindingAddress: $($case.Name)"
}

Write-Host ''
Write-Host '=== VELO-271 レビュー修正: パラメーター順序と位置引数の回帰 ===' -ForegroundColor Cyan

# 元の（VELO-158）パラメーター順は NicName(0), LocalIPv4(1), CliPath(2)。
# -LocalIPv6 を CliPath より前に入れると、レガシーな位置引数呼び出し
# test-local-benchmark.ps1 'Ethernet 2' '192.0.2.10' 'missing-cli.exe' の
# 第 3 引数が -LocalIPv6 にバインドされるため、LocalIPv6 は必ず CliPath の後。
$paramBlock = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.ParamBlockAst]
    }, $false)
if (!$paramBlock) { throw 'test-local-benchmark.ps1 に param ブロックがありません。' }
$order = @($paramBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
Assert-Equal 'NicName,LocalIPv4,CliPath,LocalIPv6' ($order -join ',') 'param の順序: NicName, LocalIPv4, CliPath, LocalIPv6'
$byName = @{}
foreach ($p in $paramBlock.Parameters) { $byName[$p.Name.VariablePath.UserPath] = $p }
Assert-Equal $true ($byName['NicName'].Extent.Text -cmatch '\[Parameter\(Mandatory\)\]') 'NicName は Mandatory のまま'
Assert-Equal $true ($byName['CliPath'].Extent.Text -cmatch '\$CliPath\s*=') 'CliPath はデフォルト値を保持'

# 挙動: 実スクリプトの param ブロックそのものを scriptblock 化して呼び出し、
# レガシーな位置引数 3 個呼び出しで第 3 引数が CliPath にバインドされることを確認する。
# 順序が退行すると第 3 引数が LocalIPv6 にバインドされ、これらのアサーションが失敗する。
$bindTemplate = @'
__PARAMS__
[pscustomobject]@{
    NicName = $NicName
    LocalIPv4 = $LocalIPv4
    LocalIPv6 = $LocalIPv6
    CliPath = $CliPath
    HasIPv4 = $PSBoundParameters.ContainsKey('LocalIPv4')
    HasIPv6 = $PSBoundParameters.ContainsKey('LocalIPv6')
}
'@
$bindScript = [scriptblock]::Create($bindTemplate.Replace('__PARAMS__', $paramBlock.Extent.Text))

$bound = & $bindScript 'Ethernet 2' '192.0.2.10' 'missing-cli.exe'
Assert-Equal 'missing-cli.exe' $bound.CliPath 'レガシーの位置引数 3 個呼び出し: 第 3 引数は CliPath にバインド'
Assert-Equal $false $bound.HasIPv6 'レガシーの位置引数 3 個呼び出し: LocalIPv6 は未設定のまま'
Assert-Equal 'IPv4|192.0.2.10' (Resolve-Case @($bound.HasIPv4, $bound.HasIPv6, $bound.LocalIPv4, $bound.LocalIPv6)) `
    'レガシーの位置引数 3 個呼び出し: IPv4 経路で解決される'

$bound = & $bindScript -NicName 'Ethernet 2' -LocalIPv6 '2001:db8::10'
Assert-Equal '2001:db8::10' $bound.LocalIPv6 '名前付き -LocalIPv6 呼び出し: LocalIPv6 にバインド'
Assert-Equal $false $bound.HasIPv4 '名前付き -LocalIPv6 呼び出し: LocalIPv4 は未設定のまま'

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
