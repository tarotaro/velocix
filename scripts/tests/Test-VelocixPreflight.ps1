<#
.SYNOPSIS
    VELOCIX — lib/VelocixPreflight.ps1 のロジック検証（クロスプラットフォーム・VELO-78）

.DESCRIPTION
    scripts/lib/VelocixPreflight.ps1 の純粋関数を合成データで検証する
    テストハーネス。Windows 固有情報を一切使わないため macOS / Linux の
    pwsh 7 でも実行でき、CI (.github/workflows/windows-ci.yml) にも組み込める。

    検証対象:
      - Get-PreflightScopeGates      : スコープ → ゲート一覧
      - Test-PreflightIPv4           : 測定先アドレスの構造検証
      - Get-PreflightPortPlan        : 測定モード別の iperf3 ポートと MultiConn シンクの衝突
      - Get-/Test-PreflightMember    : hashtable / PSCustomObject 両対応のメンバ取得
      - New-PreflightReport          : PASS / FAIL / BLOCKED 3 値判定と終了コード
        - 実行モード（MultiConn + -Reverse の併用不可）
        - 測定先アドレス（未指定 / 不正形式 → FAIL）
        - NIC 候補（2 本以上 / 1 本 / 0 本 / 未収集 / クエリ失敗）
        - 到達性 probe（到達 / 到達不能 / スキップ / 未実行 / 結果不明）
        - iperf3・multilan CLI の検出（3 値）
        - ポート計画の衝突（iperf3 とシンクの同一ポート）
        - G2 / B1〜B8 の Windows 固有条件（管理者・MSI・.NET・サービス・Tailscale）
        - 成果物ディレクトリ（存在・書き込み可能性・スコープ外は無視）
        - 終了コード（0 = 全 PASS / 1 = FAIL 優先 / 2 = BLOCKED のみ）

    注意（誠実な報告）:
      このテストは「preflight の判定ロジック」を検証するもので、Windows 実機での
      NIC 検出・到達性確認・ゲート実施そのものを検証するものではない。実機ゲート
      手順の正本は docs/ACCEPTANCE_RUNBOOK.md（preflight の位置づけは同 §11）。
      期待値はすべて合成データ由来（実測値ではない）。Windows では模擬 NIC と
      ループバックのリスナーで preflight-acceptance.ps1 の接続有無も確認する。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixPreflight.ps1
    pwsh -File scripts/tests/Test-VelocixPreflight.ps1 -Verbose

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-78)
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixPreflight.ps1')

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

# Item 部分一致でチェックを 1 件返す（存在しなければ $null）
function Find-Check {
    param($Report, [string]$ItemMatch)
    $hits = @($Report.Checks | Where-Object { $_.Item -like "*$ItemMatch*" })
    if ($hits.Count -eq 0) { return $null }
    return $hits[0]
}

# 完全な Windows 事実（全チェック PASS する合成データ）
function New-SyntheticWinFacts {
    return @{
        IsWindows         = $true
        IsAdmin           = $true
        NicCandidates     = @(
            @{ Name = 'Ethernet'; IfIndex = 12; IPv4 = '192.168.1.10'; LinkSpeedMbps = 10000 },
            @{ Name = 'Ethernet 2'; IfIndex = 13; IPv4 = '192.168.1.11'; LinkSpeedMbps = 10000 }
        )
        Iperf3Found       = $true
        Iperf3Path        = 'iperf3'
        CliFound          = $true
        CliPath           = 'multilan.exe'
        ServerIp          = '192.168.0.53'
        ServerPort        = 5201
        SinkPort          = 5301
        ReachabilityProbes = @(
            @{ Label = 'iperf3'; Host = '192.168.0.53'; Port = 5201; Ok = $true; Skipped = $false; Error = $null; Remediation = '' },
            @{ Label = 'sink'; Host = '192.168.0.53'; Port = 5301; Ok = $true; Skipped = $false; Error = $null; Remediation = '' },
            @{ Label = 'dl'; Host = '192.168.0.53'; Port = 5201; Ok = $true; Skipped = $false; Error = $null; Remediation = '' }
        )
        DotNet10Runtime   = $true
        MsiPaths          = @('C:\dist\VELOCIX-1.0.0-x64.msi')
        ServiceRegistered = $true
        ServiceStatus     = 'Running'
        TailscaleUp       = $true
        ArtifactDirs      = @(
            @{ Gate = 'M1-download'; Path = 'artifacts\m1-download'; Exists = $true; Writable = $true },
            @{ Gate = 'M1-iperf3'; Path = 'artifacts'; Exists = $true; Writable = $true },
            @{ Gate = 'G2'; Path = 'artifacts\g2'; Exists = $true; Writable = $true },
            @{ Gate = 'B1-B8'; Path = 'artifacts\longrun'; Exists = $true; Writable = $true }
        )
    }
}

Write-Host '=== lib/VelocixPreflight.ps1 ロジック検証（合成データ）===' -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# Get-PreflightScopeGates
# ---------------------------------------------------------------------------
Assert-Equal 4 @(Get-PreflightScopeGates -Scope 'All').Count 'All → 4 ゲート'
Assert-Equal 2 @(Get-PreflightScopeGates -Scope 'M1').Count 'M1 → 2 ゲート'
Assert-Equal 'M1-download' @(Get-PreflightScopeGates -Scope 'M1-download')[0] 'M1-download → 1 ゲート'
Assert-Equal 'G2' @(Get-PreflightScopeGates -Scope 'G2')[0] 'G2 → 1 ゲート'
Assert-Equal 'B1-B8' @(Get-PreflightScopeGates -Scope 'B')[0] 'B → B1-B8'

# ---------------------------------------------------------------------------
# Test-PreflightIPv4（構造検証のみ — 到達性は probe の役割）
# ---------------------------------------------------------------------------
Assert-True (Test-PreflightIPv4 -Value '192.168.0.53') 'IPv4 妥当 → true'
Assert-True (Test-PreflightIPv4 -Value '0.0.0.0') '0.0.0.0 → 構造としては妥当'
Assert-True (Test-PreflightIPv4 -Value '255.255.255.255') '255.255.255.255 → 妥当'
Assert-True (-not (Test-PreflightIPv4 -Value 'not-an-ip')) '非 IP → false'
Assert-True (-not (Test-PreflightIPv4 -Value '999.168.0.1')) 'オクトット 999 → false'
Assert-True (-not (Test-PreflightIPv4 -Value '192.168.0')) '3 オクトット → false'
Assert-True (-not (Test-PreflightIPv4 -Value '192.168.0.1.5')) '5 オクトット → false'
Assert-True (-not (Test-PreflightIPv4 -Value '')) '空文字 → false'
Assert-True (-not (Test-PreflightIPv4 -Value $null)) 'null → false'

# ---------------------------------------------------------------------------
# Get-PreflightPortPlan（Aggregate の NIC 別ポート + シンク衝突）
# ---------------------------------------------------------------------------
$plan1 = Get-PreflightPortPlan -ServerPort 5201 -SinkPort 5301 -NicCount 2 -Mode 'Both'
Assert-True $plan1.Valid '5201-5202 + sink 5301 → 衝突なし'
Assert-Equal 2 $plan1.Iperf3Ports.Count '2 NIC → iperf3 ポート 2 本'
$plan2 = Get-PreflightPortPlan -ServerPort 5201 -SinkPort 5202 -NicCount 2 -Mode 'Both'
Assert-True (-not $plan2.Valid) 'sink 5202 = NIC1 の iperf3 ポート → 衝突'
Assert-Equal 1 $plan2.SinkConflicts.Count '冲突 1 件'
$plan3 = Get-PreflightPortPlan -ServerPort 5201 -SinkPort 5301 -NicCount 0 -Mode 'Both'
Assert-Equal 1 $plan3.Iperf3Ports.Count 'NIC 0 本でもポート 1 本（下限）'

# 65535 の境界は実測側（Get-Iperf3AggregatePorts）の受理・拒否と一致する
. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')
foreach ($c in @(
        @{ Base = 65535; Count = 1; Valid = $true },
        @{ Base = 65534; Count = 2; Valid = $true },
        @{ Base = 65535; Count = 2; Valid = $false },
        @{ Base = 65533; Count = 3; Valid = $true },
        @{ Base = 65534; Count = 3; Valid = $false })) {
    $name = "Base $($c.Base)・$($c.Count) NIC"
    $boundary = Get-PreflightPortPlan -ServerPort $c.Base -SinkPort 5301 -NicCount $c.Count -Mode 'Aggregate'
    Assert-Equal $c.Valid $boundary.Valid "$name → Valid"
    Assert-Equal (-not $c.Valid) $boundary.RangeExceeded "$name → RangeExceeded"
    $measured = $null
    try { $measured = @(Get-Iperf3AggregatePorts -BasePort $c.Base -Count $c.Count) } catch { $measured = $null }
    Assert-Equal $c.Valid ($null -ne $measured) "$name → 実測側の受理・拒否"
    if ($c.Valid) { Assert-Equal ($measured -join ',') ($boundary.Iperf3Ports -join ',') "$name → 実測側と同じポート" }
}
Assert-True (Get-PreflightPortPlan -ServerPort 65535 -SinkPort 5301 -NicCount 0 -Mode 'Both').Valid '候補数不明・Base 65535 → 1 ポートで有効'

# 測定モード別: Single / MultiConn は NIC 数によらず 1 ポート（VELO-277）
foreach ($c in @(
        @{ Mode = 'Single'; Port = 65535; Sink = 5301; Ports = '65535'; Run = '65535'; Valid = $true },
        @{ Mode = 'MultiConn'; Port = 65535; Sink = 5301; Ports = '65535'; Run = '5301'; Valid = $true },
        @{ Mode = 'MultiConn'; Port = 5201; Sink = 65535; Ports = '5201'; Run = '65535'; Valid = $true },
        @{ Mode = 'Aggregate'; Port = 65535; Sink = 5301; Ports = '65535,65536'; Run = '65535,65536'; Valid = $false },
        @{ Mode = 'Both'; Port = 65535; Sink = 5301; Ports = '65535,65536'; Run = '65535,65536'; Valid = $false },
        # ServerPort + 1 のシンクは、連続ポートを使うモードでだけ衝突する
        @{ Mode = 'Single'; Port = 5201; Sink = 5202; Ports = '5201'; Run = '5201'; Valid = $true },
        @{ Mode = 'MultiConn'; Port = 5201; Sink = 5202; Ports = '5201'; Run = '5202'; Valid = $true },
        @{ Mode = 'Aggregate'; Port = 5201; Sink = 5202; Ports = '5201,5202'; Run = '5201,5202'; Valid = $false },
        @{ Mode = 'Both'; Port = 5201; Sink = 5202; Ports = '5201,5202'; Run = '5201,5202'; Valid = $false },
        # 同じポートは全モードで衝突（M1 全体では両方の受信側が必要）
        @{ Mode = 'Single'; Port = 5201; Sink = 5201; Ports = '5201'; Run = '5201'; Valid = $false },
        @{ Mode = 'MultiConn'; Port = 5201; Sink = 5201; Ports = '5201'; Run = '5201'; Valid = $false })) {
    $name = "$($c.Mode)・2 NIC・Base $($c.Port)・シンク $($c.Sink)"
    $modePlan = Get-PreflightPortPlan -ServerPort $c.Port -SinkPort $c.Sink -NicCount 2 -Mode $c.Mode
    Assert-Equal $c.Ports ($modePlan.Iperf3Ports -join ',') "$name → iperf3 ポート"
    Assert-Equal $c.Run ($modePlan.RunPorts -join ',') "$name → 実測で使うポート"
    Assert-Equal $c.Valid $modePlan.Valid "$name → Valid"
}

# ---------------------------------------------------------------------------
# Get-/Test-PreflightMember（hashtable / PSCustomObject 両対応 — 回帰テスト）
# NOTE: hashtable の要素は .PSObject.Properties に現れない。この取り違えは
#       probe（Ok=$true）を FAIL に誤分類させる実バグだった（VELO-78 実装時）。
# ---------------------------------------------------------------------------
$ht = @{ Ok = $true; Label = 'x' }
$po = [PSCustomObject]@{ Ok = $true; Label = 'x' }
Assert-True (Test-PreflightMemberExists -InputObject $ht -Name 'Ok') 'hashtable: メンバ存在 → true'
Assert-True (Test-PreflightMemberExists -InputObject $po -Name 'Ok') 'PSCustomObject: メンバ存在 → true'
Assert-True (-not (Test-PreflightMemberExists -InputObject $ht -Name 'Nope')) 'hashtable: 不在 → false'
Assert-True (-not (Test-PreflightMemberExists -InputObject $po -Name 'Nope')) 'PSCustomObject: 不在 → false'
Assert-True (Get-PreflightMember -InputObject $ht -Name 'Ok') 'hashtable: Ok 値取得'
Assert-True (Get-PreflightMember -InputObject $po -Name 'Ok') 'PSCustomObject: Ok 値取得'
Assert-Equal $null (Get-PreflightMember -InputObject $ht -Name 'Nope') 'hashtable: 不在 → null'
Assert-Equal $null (Get-PreflightMember -InputObject $null -Name 'Ok') 'null 入力 → null（クラッシュしない）'

# ---------------------------------------------------------------------------
# New-PreflightReport: 全 PASS シナリオ（hashtable 事実と PSCustomObject 事実）
# ---------------------------------------------------------------------------
$facts = New-SyntheticWinFacts
$rAll = New-PreflightReport -Scope 'All' -Facts $facts -Mode 'Both' -Reverse $false
Assert-Equal 0 $rAll.Counts.FAIL '全 PASS 事実: FAIL 0'
Assert-Equal 0 $rAll.Counts.BLOCKED '全 PASS 事実: BLOCKED 0'
Assert-Equal 0 $rAll.ExitCode '全 PASS → 終了コード 0'
Assert-Equal 'READY' $rAll.Verdict '全 PASS → READY'
$modeChk = Find-Check $rAll '実行モード（Mode'
Assert-Equal 'PASS' $modeChk.Result '実行モード検査が存在し PASS'

# PSCustomObject 版の probe / ディレクトリ（実行スクリプトの形状）でも同結果
$factsPo = New-SyntheticWinFacts
$factsPo['ReachabilityProbes'] = @(
    [PSCustomObject]@{ Label = 'iperf3'; Host = '192.168.0.53'; Port = 5201; Ok = $true; Skipped = $false },
    [PSCustomObject]@{ Label = 'sink'; Host = '192.168.0.53'; Port = 5301; Ok = $true; Skipped = $false }
)
$factsPo['ArtifactDirs'] = @(
    [PSCustomObject]@{ Gate = 'M1-download'; Path = 'a'; Exists = $true; Writable = $true },
    [PSCustomObject]@{ Gate = 'M1-iperf3'; Path = 'b'; Exists = $true; Writable = $true },
    [PSCustomObject]@{ Gate = 'G2'; Path = 'c'; Exists = $true; Writable = $true },
    [PSCustomObject]@{ Gate = 'B1-B8'; Path = 'd'; Exists = $true; Writable = $true }
)
$rPo = New-PreflightReport -Scope 'All' -Facts $factsPo -Mode 'Both' -Reverse $false
Assert-Equal 0 $rPo.Counts.FAIL 'PSCustomObject 事実: FAIL 0（hashtable と同判定）'
Assert-Equal 0 $rPo.ExitCode 'PSCustomObject 事実: 終了コード 0'

# ---------------------------------------------------------------------------
# 終了コードの優先順位: FAIL（1）が BLOCKED（2）より優先
# ---------------------------------------------------------------------------
$f1 = New-SyntheticWinFacts
$f1.Remove('ServerIp')            # → 測定先未指定 FAIL
$f1.Remove('ReachabilityProbes')  # → probe 未実行 BLOCKED（FAIL と同居させる）
$r1 = New-PreflightReport -Scope 'All' -Facts $f1 -Mode 'Both'
Assert-True ($r1.Counts.FAIL -ge 1) 'ServerIp 未指定 → FAIL あり'
Assert-True ($r1.Counts.BLOCKED -ge 1) '同時に BLOCKED も存在'
Assert-Equal 1 $r1.ExitCode 'FAIL + BLOCKED → 終了コード 1（FAIL 優先）'
Assert-Equal 'NOT_READY' $r1.Verdict 'FAIL → NOT_READY'

# BLOCKED のみ（FAIL なし）→ 終了コード 2
$f2 = New-SyntheticWinFacts
$f2.Remove('ReachabilityProbes')   # probe 未実行 → BLOCKED（FAIL にはしない）
$f2.Remove('NicCandidates')        # NIC 未収集 → BLOCKED
$r2 = New-PreflightReport -Scope 'All' -Facts $f2 -Mode 'Both'
Assert-Equal 0 $r2.Counts.FAIL 'BLOCKED のみシナリオ: FAIL 0'
Assert-True ($r2.Counts.BLOCKED -ge 2) 'BLOCKED 2 件以上'
Assert-Equal 2 $r2.ExitCode 'BLOCKED のみ → 終了コード 2'
Assert-Equal 'PARTIALLY_EVALUATED' $r2.Verdict 'BLOCKED のみ → PARTIALLY_EVALUATED'

# Round-trip producer reports through the same dispatcher and CLI as saved evidence.
. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
[void][IO.Directory]::CreateDirectory($root)
$inputFile = Join-Path $root 'renamed.json'
$outputFile = Join-Path $root 'validation.json'
try {
    $cases = [ordered]@{
        Ready = $rAll
        FailedAndBlocked = $r1
        Blocked = $r2
    }
    $mutations = [ordered]@{
        MissingChecks = { param($r) $r.PSObject.Properties.Remove('Checks') }
        EmptyChecks = { param($r) $r.Checks = @() }
        MissingCounts = { param($r) $r.PSObject.Properties.Remove('Counts') }
        WrongCount = { param($r) $r.Counts.PASS++ }
        StringCount = { param($r) $r.Counts.FAIL = '0' }
        MissingGate = { param($r) $r.Checks[0].PSObject.Properties.Remove('Gate') }
        InvalidResult = { param($r) $r.Checks[0].Result = 'READY' }
        WrongVerdict = { param($r) $r.Verdict = 'NOT_READY' }
        WrongExit = { param($r) $r.ExitCode = 2 }
    }
    foreach ($name in $mutations.Keys) {
        $copy = $rAll | ConvertTo-Json -Depth 8 | ConvertFrom-Json
        & $mutations[$name] $copy
        $cases[$name] = $copy
    }
    foreach ($name in $cases.Keys) {
        $jsonText = $cases[$name] | ConvertTo-Json -Depth 8
        $checked = Test-ArtifactText -FileName 'renamed.json' -Text $jsonText
        $expectedVerdict = if ($mutations.Contains($name)) { 'FAIL' } else { 'PASS' }
        Assert-Equal 'preflight' $checked.Kind "$name kind"
        Assert-Equal $expectedVerdict (Get-ArtifactVerdict $checked.Findings) "$name integrity"
        Set-Content -LiteralPath $inputFile -Value $jsonText -Encoding UTF8
        & (Join-Path $PSScriptRoot '../validate-artifacts.ps1') -Path $inputFile -ReportPath $outputFile 6>$null
        $expectedExit = [int]($expectedVerdict -eq 'FAIL')
        Assert-Equal $expectedExit $LASTEXITCODE "$name validator exit"
        $saved = Get-Content -LiteralPath $outputFile -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 'preflight' $saved.Results[0].Kind "$name CLI kind"
        Assert-Equal $expectedVerdict $saved.Results[0].Verdict "$name CLI integrity"
        Assert-True ($null -eq $saved.M1AcceptanceComposition) "$name excluded from M1 composition"
    }
    $unrelated = Test-ArtifactText -FileName 'preflight.json' -Text '{"Checks":[],"Verdict":"READY"}'
    Assert-Equal 'unknown' $unrelated.Kind 'Unrelated JSON with a familiar filename'
}
finally {
    Remove-Item -LiteralPath $inputFile,$outputFile -ErrorAction SilentlyContinue
    [IO.Directory]::Delete($root)
}

# ---------------------------------------------------------------------------
# 非 Windows（macOS / Linux での診断完走 — BLOCKED 側へ落ちるだけ）
# ---------------------------------------------------------------------------
$rNonWin = New-PreflightReport -Scope 'All' -Facts @{ IsWindows = $false } -Mode 'Single'
$nicChk = Find-Check $rNonWin 'NIC 候補'
Assert-Equal 'BLOCKED' $nicChk.Result '非 Windows: NIC 候補 → BLOCKED（FAIL ではない）'
$ipChk = Find-Check $rNonWin '測定先アドレス'
Assert-Equal 'FAIL' $ipChk.Result '非 Windows でも ServerIp 未指定 → FAIL（評価可能項目）'
$g2Chk = Find-Check $rNonWin '管理者権限（UAC'
Assert-Equal 'BLOCKED' $g2Chk.Result '非 Windows: G2 管理者 → BLOCKED'
$bChk = Find-Check $rNonWin 'SCM 登録サービス'
Assert-Equal 'BLOCKED' $bChk.Result '非 Windows: サービス登録 → BLOCKED'
Assert-True ($rNonWin.Checks.Count -gt 5) '非 Windows でも診断は完走（チェック生成）'

# ---------------------------------------------------------------------------
# 実行モード（M1-iperf3: MultiConn + Reverse は併用不可）
# ---------------------------------------------------------------------------
$rMC = New-PreflightReport -Scope 'M1-iperf3' -Facts $facts -Mode 'MultiConn' -Reverse $true
$mcChk = Find-Check $rMC '実行モードの整合'
Assert-Equal 'FAIL' $mcChk.Result 'MultiConn + -Reverse → FAIL（upload のみ）'
Assert-True ($mcChk.Remediation.Length -gt 0) 'MultiConn 衝突は remediation 付き'
$rUp = New-PreflightReport -Scope 'M1-iperf3' -Facts $facts -Mode 'Both' -Reverse $false
$upChk = Find-Check $rUp '実行モード（Mode'
Assert-Equal 'PASS' $upChk.Result 'Mode=Both upload → PASS'
Assert-True ($upChk.Detail -match 'Upload') 'Detail に方向（Upload）を表示'
$rDl = New-PreflightReport -Scope 'M1-iperf3' -Facts $facts -Mode 'Single' -Reverse $true
$dlChk = Find-Check $rDl '実行モード（Mode'
Assert-Equal 'PASS' $dlChk.Result 'Single -Reverse → PASS（Single は download 可）'
Assert-True ($dlChk.Detail -match 'Download') 'Detail に方向（Download）を表示'

# ---------------------------------------------------------------------------
# 測定先アドレス
# ---------------------------------------------------------------------------
$fBad = New-SyntheticWinFacts
$fBad['ServerIp'] = '192.168.0.999'
$rBad = New-PreflightReport -Scope 'M1' -Facts $fBad -Mode 'Both'
$badIp = Find-Check $rBad '測定先アドレス'
Assert-Equal 'FAIL' $badIp.Result '不正 IPv4 → FAIL'
$fNone = New-SyntheticWinFacts
$fNone['ServerIp'] = ''
$rNone = New-PreflightReport -Scope 'M1' -Facts $fNone -Mode 'Both'
$noneIp = Find-Check $rNone '測定先アドレス'
Assert-Equal 'FAIL' $noneIp.Result '空文字 ServerIp → FAIL'

# ---------------------------------------------------------------------------
# NIC 候補（2 本以上が M1 の条件）
# ---------------------------------------------------------------------------
$nic2 = Find-Check (New-PreflightReport -Scope 'M1' -Facts $facts -Mode 'Both') 'NIC 候補'
Assert-Equal 'PASS' $nic2.Result '候補 2 本 → PASS'
$fNic1 = New-SyntheticWinFacts
$fNic1['NicCandidates'] = @(@{ Name = 'Ethernet'; IfIndex = 12; IPv4 = '192.168.1.10' })
$nic1 = Find-Check (New-PreflightReport -Scope 'M1' -Facts $fNic1 -Mode 'Both') 'NIC 候補'
Assert-Equal 'FAIL' $nic1.Result '候補 1 本 → FAIL'
$fNic0 = New-SyntheticWinFacts
$fNic0['NicCandidates'] = @()
$nic0 = Find-Check (New-PreflightReport -Scope 'M1' -Facts $fNic0 -Mode 'Both') 'NIC 候補'
Assert-Equal 'FAIL' $nic0.Result '候補 0 本 → FAIL'
$fNicN = New-SyntheticWinFacts
$fNicN['NicCandidates'] = @(
    @{ Name = 'A'; IfIndex = 1; IPv4 = '10.0.0.1' },
    @{ Name = 'B'; IfIndex = 2; IPv4 = '10.0.0.2' },
    @{ Name = 'C'; IfIndex = 3; IPv4 = '10.0.0.3' }
)
$nic3 = Find-Check (New-PreflightReport -Scope 'M1' -Facts $fNicN -Mode 'Both') 'NIC 候補'
Assert-Equal 'PASS' $nic3.Result '候補 3 本 → PASS（2 本以上）'
$fNicErr = New-SyntheticWinFacts
$fNicErr['NicCandidates'] = $null
$fNicErr['NicQueryError'] = 'Get-NetAdapter が見つからない'
$nicErr = Find-Check (New-PreflightReport -Scope 'M1' -Facts $fNicErr -Mode 'Both') 'NIC 候補'
Assert-Equal 'BLOCKED' $nicErr.Result 'NIC クエリ失敗 → BLOCKED'

# ---------------------------------------------------------------------------
# 到達性 probe（3 値 + 結果不明の扱い）
# ---------------------------------------------------------------------------
$fProbeFail = New-SyntheticWinFacts
$fProbeFail['ReachabilityProbes'] = @(
    @{ Label = 'iperf3'; Host = '192.168.0.53'; Port = 5201; Ok = $false; Skipped = $false; Error = 'タイムアウト（3 秒）'; Remediation = 'サーバー側で iperf3 -s を起動' }
)
$rPF = New-PreflightReport -Scope 'M1-iperf3' -Facts $fProbeFail -Mode 'Single'
$pf = Find-Check $rPF '到達性 — iperf3'
Assert-Equal 'FAIL' $pf.Result 'probe 到達不能 → FAIL'
Assert-True ($pf.Detail -match '5201') 'FAIL detail にポートを含む'
Assert-True ($pf.Remediation -match 'iperf3 -s') 'FAIL remediation は probe 由来'
$fProbeSkip = New-SyntheticWinFacts
$fProbeSkip['ReachabilityProbes'] = @(
    @{ Label = 'sink'; Host = '192.168.0.53'; Port = 5301; Ok = $false; Skipped = $true; Error = $null; Remediation = '' }
)
$rPS = New-PreflightReport -Scope 'M1-iperf3' -Facts $fProbeSkip -Mode 'Single'
$psk = Find-Check $rPS '到達性 — sink'
Assert-Equal 'BLOCKED' $psk.Result 'probe スキップ → BLOCKED（FAIL ではない）'
$fProbeUnknown = New-SyntheticWinFacts
$fProbeUnknown['ReachabilityProbes'] = @(
    @{ Label = 'x'; Host = '10.0.0.1'; Port = 1 }   # Ok / Skipped とも不在
)
$rPU = New-PreflightReport -Scope 'M1-iperf3' -Facts $fProbeUnknown -Mode 'Single'
$pu = Find-Check $rPU '到達性 — x'
Assert-Equal 'BLOCKED' $pu.Result 'probe 結果不明（Ok 不在）→ BLOCKED（PASS/FAIL にしない）'

# ---------------------------------------------------------------------------
# iperf3 / multilan CLI 検出（3 値）
# ---------------------------------------------------------------------------
$fIp = New-SyntheticWinFacts
$fIp['Iperf3Found'] = $false
$fIp['Iperf3Path'] = 'iperf3'
$ipChk2 = Find-Check (New-PreflightReport -Scope 'M1-iperf3' -Facts $fIp -Mode 'Single') 'iperf3 実行ファイル'
Assert-Equal 'FAIL' $ipChk2.Result 'iperf3 未検出 → FAIL'
$fIpU = New-SyntheticWinFacts
$fIpU.Remove('Iperf3Found')
$ipChk3 = Find-Check (New-PreflightReport -Scope 'M1-iperf3' -Facts $fIpU -Mode 'Single') 'iperf3 実行ファイル'
Assert-Equal 'BLOCKED' $ipChk3.Result 'iperf3 未収集 → BLOCKED'
$fCli = New-SyntheticWinFacts
$fCli['CliFound'] = $false
$cliChk = Find-Check (New-PreflightReport -Scope 'M1-download' -Facts $fCli -Mode 'Single') 'multilan CLI'
Assert-Equal 'FAIL' $cliChk.Result 'CLI 未検出 → FAIL'

# ---------------------------------------------------------------------------
# ポート計画の衝突（iperf3 と MultiConn シンク）
# ---------------------------------------------------------------------------
$fPort = New-SyntheticWinFacts
$fPort['SinkPort'] = 5202   # NIC1 の Aggregate ポートと衝突
$rPort = New-PreflightReport -Scope 'M1-iperf3' -Facts $fPort -Mode 'Aggregate'
$portChk = Find-Check $rPort 'ポート計画'
Assert-Equal 'FAIL' $portChk.Result 'シンクポート衝突 → FAIL'
foreach ($m in 'Single', 'MultiConn') {
    $chk = Find-Check (New-PreflightReport -Scope 'M1-iperf3' -Facts $fPort -Mode $m) 'ポート計画'
    Assert-Equal 'PASS' $chk.Result "${m}: 使わない連続ポートとは衝突しない"
}
$fPort['SinkPort'] = 5201
foreach ($m in 'Single', 'MultiConn') {
    $chk = Find-Check (New-PreflightReport -Scope 'M1-iperf3' -Facts $fPort -Mode $m) 'ポート計画'
    Assert-Equal 'FAIL' $chk.Result "${m}: iperf3 とシンクが同じポート → FAIL"
}
$fPortU = New-SyntheticWinFacts
$fPortU.Remove('ServerPort')
$rPortU = New-PreflightReport -Scope 'M1-iperf3' -Facts $fPortU -Mode 'Single'
$portU = Find-Check $rPortU 'ポート計画'
Assert-Equal 'BLOCKED' $portU.Result 'ポート入力揃わず → BLOCKED'

# 範囲超過: 設定エラーの FAIL と、接続していないことの BLOCKED
$fRange = New-SyntheticWinFacts
$fRange['ServerPort'] = 65535
$fRange.Remove('ReachabilityProbes')
$rRange = New-PreflightReport -Scope 'M1-iperf3' -Facts $fRange -Mode 'Aggregate'
$rangeChk = Find-Check $rRange 'iperf3 のポート範囲'
Assert-Equal 'FAIL' $rangeChk.Result '65535-65536 → FAIL'
Assert-True ($rangeChk.Detail -match '設定エラー.*65535-65536') '範囲超過の Detail に範囲を含む'
Assert-True ($rangeChk.Remediation -match '65534 以下') '範囲超過の Remediation に上限を含む'
Assert-Equal 'BLOCKED' (Find-Check $rRange '到達性 — iperf3').Result '範囲超過: 到達性は BLOCKED'
Assert-True ($null -eq (Find-Check $rRange 'TCP probe')) '範囲超過: -SkipReachability の案内を出さない'
Assert-True ($null -eq (Find-Check $rRange 'シンクの分離')) '範囲超過: シンク分離を PASS と表示しない'
Assert-Equal 1 $rRange.ExitCode '範囲超過 → 終了コード 1'
foreach ($m in 'Single', 'MultiConn') {
    $rOne = New-PreflightReport -Scope 'M1-iperf3' -Facts $fRange -Mode $m
    Assert-True ($null -eq (Find-Check $rOne 'iperf3 のポート範囲')) "$m・Base 65535 → 範囲エラーなし"
    $chk = Find-Check $rOne 'シンクの分離'
    Assert-Equal 'PASS' $chk.Result "$m・Base 65535 → ポート計画 PASS"
    $used = if ($m -eq 'MultiConn') { 5301 } else { 65535 }
    Assert-True ($chk.Detail -match "Mode=$m の実測で使うポート: $used（") "$m → 実測で使うポートを表示"
    Assert-True ($null -ne (Find-Check $rOne 'TCP probe')) "$m・Base 65535 → probe 未実行は通常の BLOCKED"
}
$fRange['SinkPort'] = 65535
$rRangeSink = New-PreflightReport -Scope 'M1-iperf3' -Facts $fRange -Mode 'Both'
Assert-Equal 'FAIL' (Find-Check $rRangeSink 'iperf3 のポート範囲').Result '範囲超過 + シンク重複: 範囲 FAIL'
Assert-Equal 'FAIL' (Find-Check $rRangeSink 'シンクの分離').Result '範囲超過 + シンク重複: 重複 FAIL'
$fRange.Remove('NicCandidates')
$fRange['SinkPort'] = 5301
$rRangeUnknown = New-PreflightReport -Scope 'M1-iperf3' -Facts $fRange -Mode 'Both'
Assert-Equal 'PASS' (Find-Check $rRangeUnknown 'シンクの分離').Result '候補数不明・Base 65535 → 従来どおり PASS'

# ---------------------------------------------------------------------------
# preflight-acceptance.ps1 の接続（模擬 NIC 2 本 + ループバックのリスナー）
# ---------------------------------------------------------------------------
if ($env:OS -eq 'Windows_NT') {
    function global:Get-NetAdapter {
        foreach ($i in 1, 2) {
            [PSCustomObject]@{
                Name = "Ethernet $i"; InterfaceDescription = "Test Controller $i"; Status = 'Up'; ifIndex = $i
                Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'
            }
        }
    }
    function global:Get-NetIPAddress {
        param($InterfaceIndex, $AddressFamily)
        [PSCustomObject]@{ IPAddress = "192.0.2.$InterfaceIndex" }
    }
    $loopback = [System.Net.IPAddress]::Loopback
    $sinkListener = [System.Net.Sockets.TcpListener]::new($loopback, 0)
    $iperfListeners = @()
    $e2eReport = Join-Path ([IO.Path]::GetTempPath()) ("preflight-{0}.json" -f [guid]::NewGuid().ToString('N'))
    try {
        $sinkListener.Start()
        $sink = $sinkListener.LocalEndpoint.Port
        # 連続する 2 ポートを確保する
        for ($try = 0; $try -lt 50 -and $iperfListeners.Count -lt 2; $try++) {
            $first = [System.Net.Sockets.TcpListener]::new($loopback, 0)
            $first.Start()
            $second = $null
            try {
                $second = [System.Net.Sockets.TcpListener]::new($loopback, $first.LocalEndpoint.Port + 1)
                $second.Start()
                $iperfListeners = @($first, $second)
            }
            catch {
                $first.Stop()
                if ($second) { $second.Stop() }
            }
        }
        Assert-Equal 2 $iperfListeners.Count '連続する 2 ポートのリスナーを確保'
        $base = $iperfListeners[0].LocalEndpoint.Port
        $run = @{
            ServerIp = '127.0.0.1'; SinkPort = $sink; Iperf3Path = 'iperf3'; SkipWriteProbe = $true; ReportPath = $e2eReport
        }
        $script = Join-Path $PSScriptRoot '../preflight-acceptance.ps1'

        # 有効な範囲: NIC 別の 2 ポートとシンクへ接続する
        & $script @run -Scope 'M1-iperf3' -ServerPort $base 6>$null
        $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 'PASS' (Find-Check $e2e 'NIC 候補').Result '実行: 模擬 NIC 2 本を候補として収集'
        $reach = @($e2e.Checks | Where-Object { $_.Item -like '測定先到達性*' })
        Assert-Equal 3 $reach.Count '実行: 有効な範囲 → probe 3 件'
        Assert-Equal 3 @($reach | Where-Object { $_.Result -eq 'PASS' }).Count '実行: 有効な範囲 → 全 probe 到達'
        Assert-True $sinkListener.Pending() '実行: 有効な範囲 → シンクへ接続'
        while ($sinkListener.Pending()) { $sinkListener.AcceptTcpClient().Close() }

        # 範囲超過: シンクが待ち受けていても接続しない
        & $script @run -Scope 'M1-iperf3' -ServerPort 65535 6>$null
        Assert-Equal 1 $LASTEXITCODE '実行: 範囲超過 → 終了コード 1'
        $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 'FAIL' (Find-Check $e2e 'iperf3 のポート範囲').Result '実行: 範囲超過 → FAIL'
        $reach = @($e2e.Checks | Where-Object { $_.Item -like '測定先到達性*' })
        Assert-Equal 1 $reach.Count '実行: 範囲超過 → probe 結果なし（BLOCKED 1 件のみ）'
        Assert-Equal 'BLOCKED' $reach[0].Result '実行: 範囲超過 → 到達性 BLOCKED'
        Assert-True (-not $sinkListener.Pending()) '実行: 範囲超過 → シンクへ接続しない'

        & $script @run -Scope 'M1-iperf3' -Mode 'Aggregate' -ServerPort 65535 6>$null
        $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 'FAIL' (Find-Check $e2e 'iperf3 のポート範囲').Result '実行: Aggregate の範囲超過 → FAIL'
        Assert-True (-not $sinkListener.Pending()) '実行: Aggregate の範囲超過 → シンクへ接続しない'

        # Single / MultiConn: 末尾ポートでも iperf3 1 本とシンクだけを確認する
        foreach ($l in $iperfListeners) { while ($l.Pending()) { $l.AcceptTcpClient().Close() } }
        foreach ($m in 'Single', 'MultiConn') {
            & $script @run -Scope 'M1-iperf3' -Mode $m -ServerPort 65535 -ProbeTimeoutSec 1 6>$null
            $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert-Equal 'PASS' (Find-Check $e2e 'ポート計画').Result "実行: $m・Base 65535 → ポート計画 PASS"
            $reach = @($e2e.Checks | Where-Object { $_.Item -like '測定先到達性*' })
            Assert-Equal 2 $reach.Count "実行: $m・Base 65535 → probe 2 件"
            Assert-True ($null -ne (Find-Check $e2e 'iperf3 サーバー (ポート 65535)')) "実行: $m・Base 65535 → iperf3 は 65535 のみ"
            Assert-True $sinkListener.Pending() "実行: $m・Base 65535 → シンクへ接続"
            while ($sinkListener.Pending()) { $sinkListener.AcceptTcpClient().Close() }

            & $script @run -Scope 'M1-iperf3' -Mode $m -ServerPort $base 6>$null
            Assert-True $iperfListeners[0].Pending() "実行: $m → ServerPort へ接続"
            Assert-True (-not $iperfListeners[1].Pending()) "実行: $m → ServerPort + 1 へ接続しない"
            foreach ($l in @($sinkListener, $iperfListeners[0])) { while ($l.Pending()) { $l.AcceptTcpClient().Close() } }

            & $script @run -Scope 'M1' -Mode $m -ServerPort 65535 -SkipReachability 6>$null
            $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
            $reach = @($e2e.Checks | Where-Object { $_.Item -like '測定先到達性*' })
            Assert-Equal 3 $reach.Count "実行: $m・M1・SkipReachability → iperf3 / シンク / download"
            Assert-Equal 3 @($reach | Where-Object { $_.Result -eq 'BLOCKED' }).Count "実行: $m・SkipReachability → すべて BLOCKED"
            Assert-True (-not $sinkListener.Pending()) "実行: $m・SkipReachability → 接続しない"
            $checked = Test-ArtifactText -FileName 'preflight.json' -Text (Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8)
            Assert-Equal 'PASS' (Get-ArtifactVerdict $checked.Findings) "実行: $m → 成果物検査で整合"
        }

        # download は ServerPort 1 本だけを使うため、iperf3 の範囲超過とは独立に確認する
        & $script @run -Scope 'M1' -ServerPort 65535 -ProbeTimeoutSec 1 6>$null
        $e2e = Get-Content -LiteralPath $e2eReport -Raw -Encoding UTF8 | ConvertFrom-Json
        $reach = @($e2e.Checks | Where-Object { $_.Item -like '測定先到達性*' })
        Assert-Equal 2 $reach.Count '実行: M1 の範囲超過 → iperf3 BLOCKED + download probe'
        Assert-True ($null -ne (Find-Check $e2e 'download 測定先')) '実行: M1 の範囲超過 → download probe は維持'
        Assert-True (-not $sinkListener.Pending()) '実行: M1 の範囲超過 → シンクへ接続しない'
    }
    finally {
        $sinkListener.Stop()
        foreach ($l in $iperfListeners) { $l.Stop() }
        Remove-Item -LiteralPath $e2eReport -ErrorAction SilentlyContinue
        Remove-Item -Path Function:\Get-NetAdapter, Function:\Get-NetIPAddress -ErrorAction SilentlyContinue
    }
}

# ---------------------------------------------------------------------------
# G2（Windows 実機ゲート）: 管理者 / MSI / .NET の 3 値
# ---------------------------------------------------------------------------
$fG2 = New-SyntheticWinFacts
$rG2 = New-PreflightReport -Scope 'G2' -Facts $fG2
Assert-Equal 'PASS' (Find-Check $rG2 '管理者権限（UAC').Result 'G2: 管理者 → PASS'
Assert-Equal 'PASS' (Find-Check $rG2 'MSI').Result 'G2: MSI 検出 → PASS'
Assert-Equal 'PASS' (Find-Check $rG2 '.NET 10').Result 'G2: .NET 10 → PASS'
$fG2b = New-SyntheticWinFacts
$fG2b['IsAdmin'] = $false
$fG2b['MsiPaths'] = @()
$fG2b['DotNet10Runtime'] = $false
$rG2b = New-PreflightReport -Scope 'G2' -Facts $fG2b
Assert-Equal 'BLOCKED' (Find-Check $rG2b '管理者権限（UAC').Result 'G2: 非管理者 → BLOCKED（実施手段が環境にない）'
Assert-Equal 'FAIL' (Find-Check $rG2b 'MSI').Result 'G2: MSI なし → FAIL'
Assert-Equal 'FAIL' (Find-Check $rG2b '.NET 10').Result 'G2: .NET なし → FAIL'
$fG2c = New-SyntheticWinFacts
$fG2c['IsAdmin'] = $null
$fG2c['MsiPaths'] = $null
$fG2c['DotNet10Runtime'] = $null
$rG2c = New-PreflightReport -Scope 'G2' -Facts $fG2c
Assert-Equal 'BLOCKED' (Find-Check $rG2c '管理者権限（UAC').Result 'G2: 管理者不明 → BLOCKED'
Assert-Equal 'BLOCKED' (Find-Check $rG2c 'MSI').Result 'G2: MSI 未探索 → BLOCKED'
Assert-Equal 'BLOCKED' (Find-Check $rG2c '.NET 10').Result 'G2: .NET 未検出 → BLOCKED'

# ---------------------------------------------------------------------------
# B1〜B8: サービス登録 / 管理者（B3/B5）/ .NET / Tailscale（B4）
# ---------------------------------------------------------------------------
$fB = New-SyntheticWinFacts
$rB = New-PreflightReport -Scope 'B' -Facts $fB
Assert-Equal 'PASS' (Find-Check $rB 'SCM 登録サービス').Result 'B: サービス登録 → PASS'
Assert-Equal 'PASS' (Find-Check $rB 'Tailscale').Result 'B: Tailscale Up → PASS'
$fBb = New-SyntheticWinFacts
$fBb['ServiceRegistered'] = $false
$fBb['TailscaleUp'] = $false
$fBb['IsAdmin'] = $false
$rBb = New-PreflightReport -Scope 'B' -Facts $fBb
Assert-Equal 'FAIL' (Find-Check $rBb 'SCM 登録サービス').Result 'B: サービス未登録 → FAIL'
Assert-True ((Find-Check $rBb 'SCM 登録サービス').Remediation -match 'B2/B4/B6/B8') 'B: 未登録の remediation にコンソールモード範囲'
Assert-Equal 'FAIL' (Find-Check $rBb 'Tailscale').Result 'B: Tailscale Down → FAIL（B4 条件未充足）'
Assert-Equal 'BLOCKED' (Find-Check $rBb '管理者権限（B3/B5').Result 'B: 非管理者 → BLOCKED（B3/B5 のみ必須）'

# ---------------------------------------------------------------------------
# 成果物ディレクトリ（存在・書き込み可能性・スコープ外は無視）
# ---------------------------------------------------------------------------
$fDir = New-SyntheticWinFacts
$fDir['ArtifactDirs'] = @(
    @{ Gate = 'M1-iperf3'; Path = 'artifacts'; Exists = $false; Writable = $null },
    @{ Gate = 'G2'; Path = 'artifacts\g2'; Exists = $true; Writable = $false },
    @{ Gate = 'B1-B8'; Path = 'artifacts\longrun'; Exists = $true; Writable = $null }
)
$rDir = New-PreflightReport -Scope 'All' -Facts $fDir -Mode 'Single'
$dirMissing = Find-Check $rDir '成果物ディレクトリ — artifacts$'
if ($null -eq $dirMissing) { $dirMissing = Find-Check $rDir '成果物ディレクトリ — artifacts' }
Assert-Equal 'FAIL' $dirMissing.Result 'ディレクトリ存在しない → FAIL'
$dirRo = Find-Check $rDir 'artifacts\\g2'
if ($null -eq $dirRo) { $dirRo = Find-Check $rDir 'g2' }
Assert-Equal 'FAIL' $dirRo.Result '書き込み不能 → FAIL'
$dirBlocked = Find-Check $rDir 'longrun'
Assert-Equal 'BLOCKED' $dirBlocked.Result '書き込み検査スキップ（Writable null）→ BLOCKED'
# スコープ外ゲートのディレクトリは検査しない（Gate タグで filter する —
# Item 部分一致だと G2 自身の 'artifacts\g2' に誤マッチするため）
$rDirG2 = New-PreflightReport -Scope 'G2' -Facts $fDir -Mode 'Single'
$outside = @($rDirG2.Checks | Where-Object { $_.Gate -ne 'G2' -and $_.Item -like '*成果物ディレクトリ*' })
Assert-Equal 0 $outside.Count 'スコープ外（B/M1）のディレクトリ検査は出力しない'
$g2Dir = @($rDirG2.Checks | Where-Object { $_.Item -like '*成果物ディレクトリ*' })
Assert-Equal 1 $g2Dir.Count 'スコープ内（G2）のディレクトリ検査は 1 件'

# 固定名に既存成果物があってもバイト列を保持し、検査ファイルを残さない。
$probeDir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDir | Out-Null
try {
    $sentinel = Join-Path $probeDir '.velocix-preflight-probe.tmp'
    $bytes = [byte[]](0, 255, 128, 13, 10)
    [IO.File]::WriteAllBytes($sentinel, $bytes)
    foreach ($skip in @($false, $true)) {
        $result = Test-PreflightDirectoryWrite -Path $probeDir -SkipWriteProbe:$skip
        if ($skip) { Assert-True ($null -eq $result) 'スキップ時は Writable が null' }
        else { Assert-True ($true -eq $result) '作成・書き込み・削除が成功すると Writable が true' }
        Assert-Equal ([Convert]::ToBase64String($bytes)) ([Convert]::ToBase64String([IO.File]::ReadAllBytes($sentinel))) '既存ファイルの全バイトを保持'
        Assert-Equal 1 ([IO.Directory]::GetFileSystemEntries($probeDir).Length) '検査用ファイルの残留なし'
    }
    Assert-True ($false -eq (Test-PreflightDirectoryWrite -Path $sentinel)) '作成に失敗すると Writable が false'
    Assert-True ($null -eq (Test-PreflightDirectoryWrite -Path $sentinel -SkipWriteProbe)) 'スキップ時は作成できない場所も未評価'
}
finally { Remove-Item -LiteralPath $probeDir -Recurse -Force }

# ---------------------------------------------------------------------------
# スコープ filter: G2 スコープでは M1 チェックを生成しない
# ---------------------------------------------------------------------------
$rScopeG2 = New-PreflightReport -Scope 'G2' -Facts $facts -Mode 'Both'
$m1Checks = @($rScopeG2.Checks | Where-Object { $_.Gate -eq 'M1' -or $_.Gate -eq 'M1-iperf3' -or $_.Gate -eq 'M1-download' })
Assert-Equal 0 $m1Checks.Count 'Scope=G2 → M1 チェックなし'
$bChecks = @($rScopeG2.Checks | Where-Object { $_.Gate -eq 'B1-B8' })
Assert-Equal 0 $bChecks.Count 'Scope=G2 → B チェックなし'
$rScopeB = New-PreflightReport -Scope 'B' -Facts $facts
$m1InB = @($rScopeB.Checks | Where-Object { $_.Gate -like 'M1*' })
Assert-Equal 0 $m1InB.Count 'Scope=B → M1 チェックなし'

# ---------------------------------------------------------------------------
# 空事実（最悪入力）でもクラッシュしない — 診断は完走し FAIL/BLOCKED に落ちる
# ---------------------------------------------------------------------------
$rEmpty = New-PreflightReport -Scope 'All' -Facts @{} -Mode 'Both'
Assert-True ($rEmpty.Checks.Count -gt 0) '空事実: チェックは生成される（クラッシュしない）'
Assert-Equal 1 $rEmpty.ExitCode '空事実: ServerIp 未指定 FAIL → 終了コード 1'
$rEmptyWin = New-PreflightReport -Scope 'All' -Facts @{ IsWindows = $true; ServerIp = '10.0.0.1'; ServerPort = 5201; SinkPort = 5301 } -Mode 'Both'
Assert-True ($rEmptyWin.Counts.BLOCKED -gt 0) '事実部分指定: 不明項目は BLOCKED'
Assert-True ($rEmptyWin.Counts.FAIL -eq 0) '事実部分指定: 確認不能項目を FAIL にしない'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
Write-Host '注: このテストは合成データによるロジック検証です。Windows 実機での NIC 検出・'
Write-Host '    到達性・ゲート実施の検証ではなく、実機手順の正本は docs/ACCEPTANCE_RUNBOOK.md §11。'

if ($script:Fail -gt 0) { exit 1 }
exit 0
