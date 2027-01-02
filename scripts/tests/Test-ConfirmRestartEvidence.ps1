<#
.SYNOPSIS
    VELOCIX — confirm-restart-evidence.ps1 の合成回帰テスト（VELO-321）

.DESCRIPTION
    一時ディレクトリの合成ファイルだけを使う。summary は採取スクリプトと同じ lib の関数で作る。
    サービス操作も通信も行わない。B3 の実機判定ではない。Test-LongRunRawThreshold.ps1 からも実行される
    （CI の pwsh 7 と Windows PowerShell 5.1 の両ステップで動かすため）。

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。PowerShell 5.1 以上。
    エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ("$Expected" -ceq "$Actual") { $script:Pass++ }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

$scripts = Split-Path -Parent $PSScriptRoot
$target = Join-Path $scripts 'confirm-restart-evidence.ps1'
. (Join-Path $scripts 'lib/VelocixLongRun.ps1')

$t0 = [DateTime]::new(2027, 1, 2, 0, 0, 0, [DateTimeKind]::Utc)
$utf8 = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-b3-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $root)
$script:caseNumber = 0

function ConvertTo-Stamp { param([double]$Sec) return (Format-LongRunUtc $t0.AddTicks([long][Math]::Round($Sec * 1e7))) }

# 1 回の観測を作り、照合結果を返す。時刻は観測開始からの秒。サンプル k（1 起点）は (k - 1) * 10 秒に始まる。
#   -Failed  IPC に失敗した seq / -EditSamples・-EditSummary・-EditRecovery  書き出す直前の変更
function Invoke-Case {
    param(
        [string]$Scenario = 'B3-a', [double]$Op = 181, $Elapsed = 12.5, [int[]]$Failed = @(20), [int]$Count = 60,
        [string]$IpcError = 'pipe broken', [int[]]$Resets, [string]$LastState = 'Running', [double]$Floor = 0,
        [scriptblock]$EditSamples, [scriptblock]$EditSummary, [scriptblock]$EditRecovery
    )
    $script:caseNumber++
    $dir = Join-Path $root $script:caseNumber
    [void](New-Item -ItemType Directory -Path $dir)
    $paths = @{
        Summary  = Join-Path $dir 'longrun_summary_20270102-090000.json'
        Samples  = Join-Path $dir 'longrun_samples_20270102-090000.jsonl'
        Recovery = Join-Path $dir "restart_recovery_${Scenario}_20270102-090312.json"
    }
    if (-not $Floor) { $Floor = if ($Scenario -eq 'B3-a') { 93 } else { 83 } }
    if (-not $PSBoundParameters.ContainsKey('Resets')) { $Resets = @([int][Math]::Ceiling(($Op + [double]$Elapsed) / 10) + 1) }

    $uptime = 1000
    $rows = @(foreach ($seq in 1..$Count) {
            $uptime += 10
            if ($seq -in $Resets) { $uptime = 1 }
            $ok = $seq -notin $Failed
            $alive = ($seq - 1) * 10 -lt $Op
            [PSCustomObject][ordered]@{
                seq = $seq; timestampUtc = ConvertTo-Stamp (($seq - 1) * 10); ipcOk = $ok
                ipcError = $(if (-not $ok) { $IpcError } else { $null }); processAlive = $alive
                status = $(if ($ok) { [PSCustomObject]@{ state = $(if ($seq -eq $Count) { $LastState } else { 'Running' }); uptimeSeconds = $uptime } } else { $null })
                statistics = $(if ($ok) { [PSCustomObject]@{ totalBytesSent = 0 } } else { $null }); nics = @()
                process = $(if ($alive) { [PSCustomObject]@{ pid = 4321; workingSetMB = 50.5 } } else { $null })
            }
        })
    $lines = @($rows | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 6 })
    $parsed = @($lines | ForEach-Object { ConvertFrom-LongRunSample -Json $_ })
    $summary = Get-LongRunSummary -Samples $parsed -Events @(Get-LongRunEvents -Samples $parsed -ExpectRestart)
    $report = [PSCustomObject]@{
        Verdict    = (Get-LongRunVerdict -Summary $summary -ExpectRestart -MinAvailabilityPercent $Floor -MinObservedDurationSec 480).Verdict
        Mode       = 'attach'
        Parameters = [PSCustomObject]@{
            DurationSec = [double]600; SampleIntervalSec = 10; PipeName = 'MultiLAN.Ipc.v1'; ExpectRestart = $true
            MinAvailabilityPercent = $Floor; ServicePid = 4321
        }
        Summary    = $summary
        Artifacts  = [PSCustomObject]@{ Samples = 'C:\other\' + (Split-Path -Leaf $paths.Samples); Summary = 'C:\other\' + (Split-Path -Leaf $paths.Summary) }
    }
    $judged = Get-RestartRecoveryVerdict -Scenario $Scenario -ElapsedSec $Elapsed
    $back = if ($null -ne $Elapsed) { ConvertTo-Stamp ($Op + $Elapsed) } else { $null }
    $recovery = [PSCustomObject]@{
        Scenario = $Scenario; Verdict = $judged.Verdict; ElapsedSec = $judged.ElapsedSec; LimitSec = $judged.LimitSec
        OperatedAtUtc = ConvertTo-Stamp $Op
        StoppedAtUtc = $(if ($Scenario -eq 'B3-a') { ConvertTo-Stamp ($Op + 2) } else { $null }); StartedAtUtc = $(if ($Scenario -eq 'B3-a') { ConvertTo-Stamp ($Op + 3) } else { $null })
        ScmRunningAtUtc = $(if ($null -ne $Elapsed) { ConvertTo-Stamp ($Op + $Elapsed - 0.5) } else { $null }); IpcRunningAtUtc = $back; RecoveredAtUtc = $back
        ScmChecked = $true; PreviousPid = 4321
    }
    if ($EditSamples) { $lines = @(& $EditSamples $lines) }
    if ($EditSummary) { & $EditSummary $report }
    if ($EditRecovery) { & $EditRecovery $recovery }
    [System.IO.File]::WriteAllLines($paths.Samples, [string[]]$lines, $utf8)
    [System.IO.File]::WriteAllText($paths.Summary, ($report | ConvertTo-Json -Depth 10), $utf8)
    [System.IO.File]::WriteAllText($paths.Recovery, ($recovery | ConvertTo-Json), $utf8)
    $script:lastPaths = $paths
    return (Invoke-Target $paths)
}
function Invoke-Target {
    param($Paths)
    $out = & $target -SummaryPath $Paths.Summary -SamplesPath $Paths.Samples -RecoveryPath $Paths.Recovery
    $out | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $out
}
# 状態、終了コード、理由コード（重複を除き記録順）を確かめる。
function Assert-Case {
    param($Result, [string]$Status, [string]$Codes, [string]$Name)
    Assert-Equal $Status $Result.Status "${Name}: Status"
    Assert-Equal @{ MATCHED = 0; INCONCLUSIVE = 2; FAIL = 3 }[$Status] $Result.ExitCode "${Name}: 終了コード"
    Assert-Equal $Codes (@($Result.Reasons | ForEach-Object { $_.Code } | Select-Object -Unique) -join ',') "${Name}: 理由"
    Assert-Equal 'NOT_EVALUATED' $Result.B3Verdict "${Name}: B3 の合否を出さない"
    Assert-Equal 'OPERATOR' $Result.Conditions[5].Result "${Name}: 条件 5 は担当者の確認"
}
function Get-Results { param($Result) return (@($Result.Conditions | ForEach-Object { $_.Result }) -join ',') }
function Get-Placements { param($Result) return (@($Result.FailedSamples | ForEach-Object { "$($_.Seq)=$($_.Placement)" }) -join ',') }

try {
    # --- 正常 ---
    $r = Invoke-Case
    Assert-Case $r MATCHED '' 'B3-a 正常'
    Assert-Equal 'OK,OK,OK,OK,OK,OPERATOR' (Get-Results $r) 'B3-a 正常: 条件'
    Assert-Equal '20=InWindow' (Get-Placements $r) 'B3-a 正常: 失敗の位置'
    Assert-Equal 181 $r.OperationOffsetSec 'B3-a 正常: 操作までの秒数'
    Assert-Equal 1 @($r.OperatorChecks -match 'WIN32_EXIT_CODE').Count 'B3-a: 終了コードの確認を表示'
    Assert-Equal 0 @($r.OperatorChecks -match '^B3-b').Count 'B3-a: B3-b だけの確認は表示しない'
    Assert-Equal 4 @($r.Limitations).Count '限界を表示'
    Assert-Equal 3 @($r.Files | Where-Object { $_.Sha256.Length -eq 64 }).Count '3 ファイルのハッシュを表示'
    $again = Invoke-Target $script:lastPaths
    Assert-Equal ($r | ConvertTo-Json -Depth 5) ($again | ConvertTo-Json -Depth 5) '同じ入力では同じ結果'

    $r = Invoke-Case -Scenario B3-b -Elapsed 75 -Failed (20..26)
    Assert-Case $r MATCHED '' 'B3-b 正常'
    Assert-Equal 1 @($r.OperatorChecks -match '手動で開始せず').Count 'B3-b: 手動操作の確認を表示'
    Assert-Equal 0 @($r.OperatorChecks -match '^B3-a').Count 'B3-b: B3-a だけの確認は表示しない'
    Assert-Case (Invoke-Case -Failed @()) MATCHED '' 'IPC 失敗 0 件'
    Assert-Case (Invoke-Case -Count 61 -Elapsed 30 -Failed (20..22)) MATCHED '' '61 サンプル・期限ちょうど'

    # --- 可用性の下限（区間内の失敗だけで下限を割ることは期限内では起きないため、期限超過か区間外も伴う）---
    Assert-Case (Invoke-Case -Scenario B3-b -Elapsed 90 -Failed (20..28)) MATCHED '' 'B3-b 期限ちょうど・失敗 9 件'
    Assert-Case (Invoke-Case -Elapsed 41 -Failed (20..24)) FAIL 'RecoveryDeadlineExceeded,HarnessFailed,RecheckFailed,FailureOutsideWindow' '可用性 55/60'
    Assert-Case (Invoke-Case -Elapsed 41 -Failed (20..23)) FAIL 'RecoveryDeadlineExceeded' '可用性 56/60 でも期限超過'

    # --- 復帰期限 ---
    $r = Invoke-Case -Elapsed 30.0004 -Failed (20..22)
    Assert-Case $r FAIL 'RecoveryDeadlineExceeded' 'B3-a 30.0004 秒（保存値は 30）'
    Assert-Equal 'OK,OK,FAIL,OK,OK,OPERATOR' (Get-Results $r) 'B3-a 期限超過: 条件'
    Assert-Case (Invoke-Case -Scenario B3-b -Elapsed 90.001 -Failed (20..28)) FAIL 'RecoveryDeadlineExceeded' 'B3-b 期限超過'
    $r = Invoke-Case -Elapsed $null -Resets 23
    Assert-Case $r FAIL 'RecoveryNotConfirmed,FailurePlacementUnknown' '復帰未確認'
    Assert-Equal 'OK,OK,FAIL,OK,INCONCLUSIVE,OPERATOR' (Get-Results $r) '復帰未確認: 条件'
    Assert-Equal $true (($r | ConvertTo-Json -Depth 5) -match '"RecoveredAtUtc":\s+null') '復帰未確認: 復帰時刻は null'
    Assert-Equal INCONCLUSIVE (Invoke-Case -Elapsed $null -Resets 23 -Failed @()).Conditions[4].Result '復帰未確認: 失敗 0 件でも条件 4 は OK にしない'
    foreach ($name in 'IpcRunningAtUtc', 'ScmRunningAtUtc') {
        $at = ConvertTo-Stamp 190   # クロージャの中からはこのスクリプトの関数が見えない
        $edit = { param($x) $x.$name = $at }.GetNewClosure()
        Assert-Case (Invoke-Case -Elapsed $null -Resets 23 -EditRecovery $edit) FAIL 'RecoveryNotConfirmed,FailurePlacementUnknown' "復帰未確認（$name だけ確認）"
    }
    Assert-Case (Invoke-Case -EditRecovery { param($x) $x.ScmChecked = $false; $x.ScmRunningAtUtc = $null }) INCONCLUSIVE 'ScmNotChecked' 'SCM 未確認'
    Assert-Case (Invoke-Case -Scenario B3-b -Elapsed 75 -EditRecovery { param($x) $x.StartedAtUtc = ConvertTo-Stamp 200 }) INCONCLUSIVE 'UnexpectedOperation' 'B3-b に開始要求の記録'

    # --- 区間外の IPC 失敗 ---
    $r = Invoke-Case -Failed 20, 40
    Assert-Case $r FAIL 'FailureOutsideWindow' '復帰後の IPC 失敗'
    Assert-Equal '20=InWindow,40=After' (Get-Placements $r) '復帰後の IPC 失敗: 位置'
    Assert-Equal 'OK,OK,OK,OK,FAIL,OPERATOR' (Get-Results $r) '復帰後の IPC 失敗: 条件'
    $r = Invoke-Case -Failed 5, 20
    Assert-Case $r FAIL 'FailureOutsideWindow' '操作前の IPC 失敗'
    Assert-Equal '5=Before,20=InWindow' (Get-Placements $r) '操作前の IPC 失敗: 位置'

    # --- 境界と、操作時に採取中だったサンプル（サンプル 19 は 180 秒、20 は 190 秒に始まる）---
    Assert-Equal '20=InWindow' (Get-Placements (Invoke-Case -Op 190)) '操作と同時刻は区間内'
    Assert-Equal '21=InWindow' (Get-Placements (Invoke-Case -Op 190 -Elapsed 10 -Failed 21)) '復帰と同時刻は区間内'
    Assert-Case (Invoke-Case -Op 190 -Elapsed 9.999 -Failed 21 -Resets 22) FAIL 'FailureOutsideWindow' '復帰の 1 ミリ秒後'
    $r = Invoke-Case -Failed 19
    Assert-Case $r INCONCLUSIVE 'FailureTimingAmbiguous' '操作直前・採取の長さが不明'
    Assert-Equal '19=Ambiguous' (Get-Placements $r) '操作直前: 位置'
    Assert-Equal '19=Ambiguous' (Get-Placements (Invoke-Case -Op 190 -Failed 19)) '次のサンプルが操作と同時刻なら決められない'
    Assert-Equal '19=Before' (Get-Placements (Invoke-Case -Op 190.001 -Failed 19)) '次のサンプルが操作の 1 ミリ秒前なら操作前'
    $timeout = "MultiLAN.Ipc.v1 'status' レスポンスヘッダ: 5000 ms 以内に応答がありませんでした（必要 4 バイト中 0 バイト読み取り済み）。"
    $r = Invoke-Case -Op 184.9 -Failed 19 -IpcError $timeout
    Assert-Case $r MATCHED '' '採取中と確かめられる'
    Assert-Equal '19=InFlight' (Get-Placements $r) '採取中と確かめられる: 位置'
    Assert-Equal '19=Ambiguous' (Get-Placements (Invoke-Case -Op 184.901 -Failed 19 -IpcError $timeout)) '待ち時間の余裕が足りない'
    Assert-Equal '18=Before,19=InFlight' (Get-Placements (Invoke-Case -Op 184 -Failed 18, 19 -IpcError $timeout)) '例外は 1 件だけ'
    # クライアントの関数を、応答しないストリームで実際に時間切れにし、その文言で判定する（文言が変われば失敗する）。
    . (Join-Path $scripts 'lib/VelocixIpc.ps1')
    if (-not ('Velo321.StalledStream' -as [type])) {
        Add-Type -TypeDefinition @'
namespace Velo321 {
    using System; using System.IO; using System.Threading; using System.Threading.Tasks;
    public class StalledStream : Stream {
        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override async Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken t) { await Task.Delay(-1, t); return 0; }
        public override async Task WriteAsync(byte[] b, int o, int c, CancellationToken t) { await Task.Delay(-1, t); }
    }
}
'@
    }
    $ipcSource = [System.IO.File]::ReadAllText((Join-Path $scripts 'lib/VelocixIpc.ps1'))
    $stalled = New-Object Velo321.StalledStream
    foreach ($part in 'リクエストヘッダ', 'リクエストボディ', 'レスポンスヘッダ', 'レスポンスボディ') {
        Assert-Equal $true $ipcSource.Contains("-Context `"`$PipeName '`$m' $part`"") "${part}: クライアントが渡す名前"
        $message = $null
        try {
            if ($part -like 'リクエスト*') { Write-ExactStreamBytes -Stream $stalled -Buffer ([byte[]](1, 2)) -TimeoutMs 200 -Context "MultiLAN.Ipc.v1 'nics' $part" }
            else { [void](Read-ExactStreamBytes -Stream $stalled -Count 4 -TimeoutMs 200 -Context "MultiLAN.Ipc.v1 'nics' $part") }
        }
        catch { $message = $_.Exception.Message }
        Assert-Equal '19=InFlight' (Get-Placements (Invoke-Case -Op 180.1 -Failed 19 -IpcError $message)) "${part}: 実際の時間切れ"
        Assert-Equal '19=Ambiguous' (Get-Placements (Invoke-Case -Op 180.101 -Failed 19 -IpcError $message)) "${part}: 実際の時間切れ・余裕不足"
    }
    # 同じ文言を含んでいても、クライアントの時間切れの形式でなければ待った証拠にしない。
    foreach ($other in 'IPC エラー (status): 5000 ms 以内に応答がありませんでした', "IPC エラー (status): $timeout", "x $timeout",
        "MultiLAN.Ipc.v1 'status' レスポンスヘッダ: 5000 ms 以内に応答がありませんでした", ($timeout -replace "'status'", "'other'"),
        ($timeout -replace 'Ipc.v1', 'Ipc_v1'), ($timeout -replace '読み取り済み', '書き込み済み')) {
        $r = Invoke-Case -Op 184 -Failed 19 -IpcError $other
        Assert-Case $r INCONCLUSIVE 'FailureTimingAmbiguous' "時間切れの形式ではない: $other"
        Assert-Equal '19=Ambiguous' (Get-Placements $r) "時間切れの形式ではない（位置）: $other"
    }
    $long = $timeout -replace '5000', '15000'
    $r = Invoke-Case -Op 184 -Failed 19 -IpcError $long
    Assert-Case $r INCONCLUSIVE 'SampleTimingContradiction,RecheckImpossible,FailurePlacementUnknown' '待ち時間が次のサンプルの開始と矛盾'
    Assert-Equal '19=Unknown' (Get-Placements $r) '待ち時間の矛盾: 位置'
    Assert-Case (Invoke-Case -Op 191 -Failed 19 -IpcError $long) INCONCLUSIVE 'SampleTimingContradiction,RecheckImpossible,FailurePlacementUnknown' '矛盾する待ち時間では操作前とも決めない'
    Assert-Equal '19=InFlight' (Get-Placements (Invoke-Case -Op 184 -Failed 19 -IpcError ($timeout -replace '5000', '10100'))) '待ち時間の終わりが次の開始と同時刻'
    Assert-Equal '19=Unknown' (Get-Placements (Invoke-Case -Op 184 -Failed 19 -IpcError ($timeout -replace '5000', '10101'))) '待ち時間の終わりが次の開始の 1 ミリ秒後'

    # --- 再起動回数と最終状態 ---
    Assert-Case (Invoke-Case -Resets 21, 40) FAIL 'RestartCountMismatch' '再起動 2 回'
    Assert-Case (Invoke-Case -Resets @()) FAIL 'RestartNotObserved,HarnessFailed,RecheckFailed,RestartCountMismatch,FailurePlacementUnknown' '再起動 0 回'
    Assert-Case (Invoke-Case -LastState Stopped) FAIL 'FinalStateMismatch' '最終状態 Stopped'
    Assert-Case (Invoke-Case -LastState Error) FAIL 'HarnessFailed,RecheckFailed,FinalStateMismatch' '最終状態 Error'

    # --- パラメーター ---
    Assert-Case (Invoke-Case -Floor 83) FAIL 'ParameterMismatch' 'B3-a を下限 83 で観測'
    Assert-Case (Invoke-Case -Floor 99) FAIL 'HarnessFailed,ParameterMismatch' '既定の下限 99'
    foreach ($edit in @(
            @('DurationSec', { param($x) $x.Parameters.DurationSec = 900 }), @('SampleIntervalSec', { param($x) $x.Parameters.SampleIntervalSec = 5 }),
            @('ExpectRestart', { param($x) $x.Parameters.ExpectRestart = $false }), @('Mode', { param($x) $x.Mode = 'managed' }))) {
        Assert-Case (Invoke-Case -EditSummary $edit[1]) FAIL 'ParameterMismatch' "$($edit[0]) の不一致"
    }
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Parameters.ExpectRestart = 'true' }) INCONCLUSIVE 'ParameterInvalid' '文字列の ExpectRestart'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Parameters.MinAvailabilityPercent = $null }) INCONCLUSIVE 'ParameterInvalid' '下限の欠測'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Parameters.PipeName = 'other' }) INCONCLUSIVE 'PipeNotDefault,FailurePlacementUnknown' '別のパイプ'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Verdict = $null }) INCONCLUSIVE 'HarnessVerdictInvalid' 'Verdict の欠測'

    # --- 別の観測の混在（違反が見えても FAIL と確定しない）---
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Artifacts.Samples = 'C:\x\longrun_samples_20270102-090000_2.jsonl' }) INCONCLUSIVE 'ArtifactNameMismatch,FailurePlacementUnknown' '別の回の samples 名'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Summary.OkSampleCount = 58 }) INCONCLUSIVE 'SummarySamplesMismatch,FailurePlacementUnknown' '件数の不一致'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x[0..29] }) INCONCLUSIVE 'SummarySamplesMismatch,RecheckFailed,FailurePlacementUnknown' '末尾が欠けた samples'
    Assert-Case (Invoke-Case -EditRecovery { param($x) $x.PreviousPid = 999 }) INCONCLUSIVE 'RecoveryPidMismatch,FailurePlacementUnknown' '別の pid の復帰レポート'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Parameters.ServicePid = 999 } -EditRecovery { param($x) $x.PreviousPid = 999 }) INCONCLUSIVE 'SamplePidMismatch,FailurePlacementUnknown' 'samples だけ別の pid'
    Assert-Case (Invoke-Case -Op 700 -Failed @() -Resets 21) INCONCLUSIVE 'OperationOutsideObservation,RestartOutsideWindow' '観測の範囲外の操作'
    Assert-Case (Invoke-Case -Failed @() -Resets 40) INCONCLUSIVE 'RestartOutsideWindow' '区間と重ならない再起動（後）'
    Assert-Case (Invoke-Case -Failed 40 -Resets 10) INCONCLUSIVE 'RestartOutsideWindow,FailurePlacementUnknown' '区間と重ならない再起動（前）'
    Assert-Case (Invoke-Case -Failed @() -Resets 19) MATCHED '' '操作前に始まったサンプルが再起動後の応答を得た'

    foreach ($edit in @(
            @('PipeNotDefault', { param($x) $x.Parameters.PipeName = 'OtherPipe' }), @('ServicePidMissing', { param($x) $x.Parameters.ServicePid = $null }),
            @('ArtifactNameMissing', { param($x) $x.Artifacts = $null }), @('SummaryIncomplete', { param($x) $x.Summary = $null }))) {
        $r = Invoke-Case -Failed 40 -EditSummary $edit[1]
        Assert-Case $r INCONCLUSIVE "$($edit[0]),FailurePlacementUnknown" "対応付けできない証跡の区間外障害（$($edit[0])）"
        Assert-Equal '40=Unknown' (Get-Placements $r) "$($edit[0]): 位置"
    }
    Assert-Case (Invoke-Case -Elapsed 41 -Failed @() -EditSummary { param($x) $x.Parameters.PipeName = 'OtherPipe' }) INCONCLUSIVE 'RecoveryDeadlineExceeded,PipeNotDefault' '別のパイプの期限超過'
    $r = Invoke-Case -Failed 50 -Resets 10, 40
    Assert-Case $r INCONCLUSIVE 'RestartOutsideWindow,RestartCountMismatch,FailurePlacementUnknown' '2 回の再起動がどちらも区間と重ならない'
    Assert-Equal '50=Unknown' (Get-Placements $r) '2 回とも重ならない: 位置'
    Assert-Case (Invoke-Case -Failed 50 -Resets 21, 40) FAIL 'RestartCountMismatch,FailureOutsideWindow' '2 回のうち 1 回が区間と重なる'

    # --- 欠測・不正値・時刻の曖昧さ ---
    $r = Invoke-Case -Count 62 -Failed 62
    Assert-Case $r INCONCLUSIVE 'ClockAmbiguous,RecheckImpossible,FailurePlacementUnknown' '時計の進みと最後の IPC 失敗'
    Assert-Equal '62=Unknown' (Get-Placements $r) '時計の進み: 位置'
    # seq 40 以降の時刻だけを 5 秒戻す（間隔 5 秒なので逆行にはならない）。
    $shift = { param($x) foreach ($line in $x) {
            $seq = [int]($line -replace '^\{"seq":(\d+),.*$', '$1')
            if ($seq -ge 40) { $line -replace '"timestampUtc":"[^"]*"', ('"timestampUtc":"' + (ConvertTo-Stamp (($seq - 1) * 10 - 5)) + '"') } else { $line } } }
    Assert-Case (Invoke-Case -Failed 50 -EditSamples $shift -EditSummary { param($x) $x.Summary.LastObservedUtc = ConvertTo-Stamp 585 }) `
        INCONCLUSIVE 'ClockAmbiguous,RecheckImpossible,FailurePlacementUnknown' '逆行にならない時計の戻り'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x[9] = '{broken'; $x }) INCONCLUSIVE 'SampleInvalid,SummarySamplesMismatch,RecheckImpossible,FailurePlacementUnknown' '読めない行'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x[9] = $x[9] -replace '"ipcOk":true', '"ipcOk":"true"'; $x }) INCONCLUSIVE 'SampleInvalid,RecheckImpossible,FailurePlacementUnknown' '文字列の ipcOk'
    # 解釈される時刻は PC のタイムゾーンで変わるため、ほかの理由は比べない。
    $r = Invoke-Case -EditSamples { param($x) $x[9] = $x[9] -replace '000Z"', '000"'; $x }
    Assert-Equal 'INCONCLUSIVE,SampleInvalid' "$($r.Status),$($r.Reasons[0].Code)" 'UTC と分からない時刻'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x[9] = $x[9] -replace '"seq":10,', '"seq":11,'; $x }) INCONCLUSIVE 'SampleSequenceGap,RecheckImpossible,FailurePlacementUnknown' 'seq の重複'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x[9], $x[10] = ($x[9] -replace 'T00:01:30', 'T00:01:45'), $x[10]; $x } -EditSummary { param($x) $x.Summary.TimestampRegressionCount = 1 }) `
        INCONCLUSIVE 'ClockAmbiguous,RecheckImpossible,FailurePlacementUnknown' 'サンプル時刻の逆行'
    Assert-Case (Invoke-Case -Count 62) INCONCLUSIVE 'ClockAmbiguous,RecheckImpossible,FailurePlacementUnknown' '観測時間を超える時刻の差'
    Assert-Case (Invoke-Case -EditSamples { param($x) @() }) INCONCLUSIVE 'NoSamples,SamplePidMissing,RecheckImpossible' 'samples が空'
    Assert-Case (Invoke-Case -EditSamples { param($x) $x -replace '"process":\{[^}]*\}', '"process":null' }) INCONCLUSIVE 'SamplePidMissing,FailurePlacementUnknown' 'pid のない samples'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Parameters.ServicePid = $null }) INCONCLUSIVE 'ServicePidMissing,FailurePlacementUnknown' 'ServicePid の欠測'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Artifacts = $null }) INCONCLUSIVE 'ArtifactNameMissing,FailurePlacementUnknown' 'Artifacts の欠測'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Summary.PSObject.Properties.Remove('RestartCount') }) INCONCLUSIVE 'SummaryIncomplete,RestartCountInvalid' 'RestartCount の欠測'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Summary.FinalState = $null }) INCONCLUSIVE 'SummaryIncomplete,FinalStateInvalid' 'FinalState の欠測'
    Assert-Case (Invoke-Case -EditSummary { param($x) $x.Summary = $null }) INCONCLUSIVE 'SummaryIncomplete,FailurePlacementUnknown' 'Summary の欠測'
    foreach ($edit in @(
            @('OperatedAtUtc の欠測', { param($x) $x.OperatedAtUtc = $null }), @('UTC と分からない操作時刻', { param($x) $x.OperatedAtUtc = '2027-01-02T00:03:01.000' }),
            @('オフセット付きの操作時刻', { param($x) $x.OperatedAtUtc = '2027-01-02T09:03:01.000+09:00' }), @('期限の違い', { param($x) $x.LimitSec = 90 }),
            @('超過した PASS', { param($x) $x.ElapsedSec = 31 }), @('期限内の FAIL', { param($x) $x.Verdict = 'FAIL' }),
            @('時刻の差と合わない復帰時間', { param($x) $x.ElapsedSec = 12.498 }), @('復帰時刻のない PASS', { param($x) $x.RecoveredAtUtc = $null }),
            @('SCM の時刻のない ScmChecked', { param($x) $x.ScmRunningAtUtc = $null }), @('文字列の ScmChecked', { param($x) $x.ScmChecked = 'true' }),
            @('確認がそろった復帰未確認', { param($x) $x.RecoveredAtUtc = $null; $x.ElapsedSec = $null; $x.Verdict = 'FAIL' }),
            @('IPC だけで足りる測定の復帰未確認', { param($x) $x.RecoveredAtUtc = $null; $x.ElapsedSec = $null; $x.Verdict = 'FAIL'; $x.ScmChecked = $false; $x.ScmRunningAtUtc = $null }),
            @('SCM を調べない測定の SCM 確認時刻', { param($x) $x.ScmChecked = $false }),
            @('操作前の SCM 確認', { param($x) $x.ScmRunningAtUtc = ConvertTo-Stamp 100 }),
            @('開始要求前の SCM 確認', { param($x) $x.ScmRunningAtUtc = ConvertTo-Stamp 183.999 }),
            @('停止と開始の逆転', { param($x) $x.StartedAtUtc = ConvertTo-Stamp 182 }), @('PreviousPid の欠測', { param($x) $x.PSObject.Properties.Remove('PreviousPid') }))) {
        $r = Invoke-Case -EditRecovery $edit[1]
        Assert-Case $r INCONCLUSIVE 'RecoveryInconsistent,FailurePlacementUnknown' $edit[0]
        Assert-Equal INCONCLUSIVE $r.Conditions[2].Result "$($edit[0]): 条件 2"
    }
    Assert-Case (Invoke-Case -EditRecovery { param($x) $x.Scenario = 'B3-c' }) INCONCLUSIVE 'ScenarioUnknown,FailurePlacementUnknown' '未知のシナリオ'

    # --- 読めないファイル ---
    foreach ($case in @(@('Summary', 'SummaryUnreadable,FailurePlacementUnknown'), @('Samples', 'NoSamples,SamplePidMissing,RecheckImpossible'), @('Recovery', 'RecoveryUnreadable,FailurePlacementUnknown'))) {
        [void](Invoke-Case)
        [System.IO.File]::WriteAllText($script:lastPaths[$case[0]], '')
        Assert-Case (Invoke-Target $script:lastPaths) INCONCLUSIVE $case[1] "0 バイトの $($case[0])"
    }
    $thrown = $false
    try { [void](& $target -SummaryPath (Join-Path $root 'none.json') -SamplesPath $script:lastPaths.Samples -RecoveryPath $script:lastPaths.Recovery) }
    catch { $thrown = $true }
    Assert-Equal $true $thrown 'ファイルがなければ実行しない'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
