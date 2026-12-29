<#
.SYNOPSIS
    VELOCIX — lib/VelocixIpc.ps1 の IPC クライアント ロジック検証（クロスプラットフォーム・VELO-74）

.DESCRIPTION
    scripts/lib/VelocixIpc.ps1（observe-longrun.ps1 から VELO-74 に抽出した
    IPC クライアント）を合成パイプで検証するテストハーネス。

    検証対象:
      - Read-ExactStreamBytes       : 正確なフレーム再集約（単一/分割読み・
                                      決定論的な chunked ストリーム含む）
                                      + 途中閉じの明示エラー
                                      + **有限タイムアウト**（VELO-72 所見 F4:
                                        無期限ハングの防止 — 期限到達時に
                                        「パイプ名・メソッド・バイト数内訳」付きの
                                        診断メッセージで IOException になる）
      - Write-ExactStreamBytes      : **書き込みの有限バウンド**（2 回目レビュー
                                      VELO-75・Qwen4-win probe1/probe3 実測:
                                      Windows では相手 accept/読み取りなしの同期
                                      Write が無期限ブロック → 読み取りと同じ
                                      二重バウンドで bounded 失敗）
      - Invoke-VelocixIpcMethods    : IpcProtocol フレームの往復（リクエスト
                                      {id, method, protocol} / レスポンス ok フラグ）
                                      + 既存の判定（IPC エラー / 無効な長さ /
                                      上限超過）の維持 + 1 接続複数メソッド
                                      + F4 回帰 2 形状（ケース A: accept → 読み取り
                                        → 沈黙の真の読み取りタイムアウト経路 /
                                        ケース B: accept されないパイプの
                                        書き込み/読み取り bounded 失敗）

    実装方式: .NET の名前パイプは macOS/Linux では Unix ドメインソケット上で
    動作するため（MultiLAN.Service.Tests と同じ前提）、サーバー側は
    [PowerShell]::Create() の別ランスペースで NamedPipeServerStream を
    動かし、クライアント側は lib の関数を直接呼ぶ。取り消しを honored する
    経路（ReadAsync + CancellationToken）は Add-Type の合成ストリームでも
    決定論的に検証する。すべて合成データ・決定論的（実サービス・実 Windows・
    SCM・パイプ ACL は検証しない — それらは docs/BUILD_GUIDE.md セクション 11
    の実機ゲートが正本）。

    サーバー側フィクスチャの書き込み（VELO-75 レビュー修正）: Windows の名前
    パイプでは同一スレッドの同期 Write がクライアント側 read を待って
    ブロックし得る（パイプの背圧 — レビュー実機 run でハーネス自体のハングを
    観測）。New-ConnectedPipePair のフィクスチャ書き込みはすべて WriteAsync
    で送出し（呼び出しスレッドはブロックしない）、完了は read 後に
    Wait-FixtureWrite の bounded Wait で観察する。ランスペースベースの
    サーバーは元々別スレッドで動作するため変更なし。

    タイムアウトの二重バウンド（lib 側の設計・読み書き両方向）:
      1. CancelAfter(TimeoutMs) — 取り消しを honored するランタイムでは
         ReadAsync/WriteAsync が ~TimeoutMs に cancelled 状態へ遷移し、
         タイムアウトメッセージの IOException に変換される。Windows の
         名前パイプでもこの経路を実機 probe で確認済み（Qwen4-win・
         VELO-75: 600 ms 上限 → 646 ms で診断完全な IOException）。
      2. Wait(TimeoutMs + 2000ms) — 取り消しを honored しないランタイムでも
         有限時間内に失敗する（構造的バックアップ）。
    テストは「有限時間内に diagnostic 付きの例外になる」ことをアサートする
    （無期限ハング then FAIL — テスト自体がハングしない上限付き）。

    F4 回帰の 2 形状（2 回目レビュー VELO-75・Qwen4-win probe 実測に基づく）:
      ケース A（真の F4 形状・probe4）: サーバーが accept して要求を読み切り、
        その後は応答しない（runspace サーバー・沈黙はアサート窓より長く —
        パイプを閉じると「閉じ」エラーになり「タイムアウト」ではなくなる）。
        クライアントの書き込みは完了し、レスポンス読みが有限タイムアウト経路
        に到達する（全プラットフォームで検証）。
      ケース B（書き込みパスのバウンド・probe1 形状）: パイプインスタンスは
        存在するが accept されない（VELO-72 の「稀なパイプ再生成ウィンドウ」の
        合成再現 — 本セクションの元の形状）。Windows では同期 Write が無期限
        ブロックしていた（修正前にハーネスがここでハングし有限読み取りに
        到達しなかった）→ bounded 書き込みで有限失敗になる。macOS/Linux では
        未 accept パイプへの書き込みがランタイムでバッファされ読み取り
        タイムアウト経路に到達する — いずれの経路でもアサートは
        「有限時間内の診断可能失敗」（ハーネスは無期限ハングしない）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixIpc.ps1
    pwsh -File scripts/tests/Test-VelocixIpc.ps1 -Verbose

.NOTES
    作成: Qwen4-mac (Multica) / 2026-12-21 (VELO-74)
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — VELO-123: 日本語 Windows PowerShell 5.1 は BOM なしファイルを ANSI (CP932) として解析し構文エラーになるため BOM 必須（scripts/tests/Test-LongRunPs51Compat.ps1 で検査）。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixIpc.ps1')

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

function Assert-Contains {
    param([AllowNull()][string]$Haystack, [string]$Needle, [string]$Name)
    if ($null -ne $Haystack -and $Haystack.Contains($Needle)) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name ('$Needle' が '$Haystack' に見つかりません)" -ForegroundColor Red
    }
}

# ---------------------------------------------------------------------------
# 合成パイプ / 合成ストリーム ヘルパー（テスト内専用 — lib には持たせない）
# ---------------------------------------------------------------------------

function New-TestPipeName {
    "MultiLAN.Ipc.TestIpc.$([Guid]::NewGuid().ToString('N'))"
}

function New-FramedBytes {
    <# IpcProtocol フレーム（4 バイト LittleEndian 長さ前置 + UTF-8 JSON）を
       1 配列として作る（クライアント側アサート用の応答合成）。 #>
    param([Parameter(Mandatory)][string]$Json)
    $body = [System.Text.Encoding]::UTF8.GetBytes($Json)
    $len = $body.Length
    $hdr = [byte[]](($len -band 0xFF), (($len -shr 8) -band 0xFF), (($len -shr 16) -band 0xFF), (($len -shr 24) -band 0xFF))
    $frame = New-Object byte[] (4 + $body.Length)
    [Array]::Copy($hdr, 0, $frame, 0, 4)
    [Array]::Copy($body, 0, $frame, 4, $body.Length)
    return ,$frame
}

function New-ConnectedPipePair {
    <# 同一プロセス内の server⇄client ペア（WaitForConnection / ConnectAsync で
       接続を確立してから返す）。 #>
    param([Parameter(Mandatory)][string]$PipeName)
    # VELO-123: サーバー側は PipeOptions.Asynchronous で開く。.NET Framework
    # （Windows PowerShell 5.1）では非同期オプションなしの PipeStream の
    # WriteAsync が BeginWrite 経由で直列化セマフォを同期 Wait するため、
    # 先行書き込みがクライアントの read 待ちの間に 2 件目の WriteAsync が
    # 呼び出しスレッドをブロックし、ハーネスがデッドロックする（5.1 実機で
    # 分割チャンク検証の 2 件目で再現）。overlapped I/O ならセマフォを経由せず
    # 即時に戻る。クライアント側は lib（PipeOptions.None）と同じ既定のまま。
    $server = New-Object System.IO.Pipes.NamedPipeServerStream(
        $PipeName, [System.IO.Pipes.PipeDirection]::InOut, 4,
        [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
    $client = New-Object System.IO.Pipes.NamedPipeClientStream(
        '.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
    $connectTask = $client.ConnectAsync(10000)
    $server.WaitForConnection()
    if (-not $connectTask.Wait(10000)) { throw 'クライアント接続がタイムアウトしました' }
    return @{ Server = $server; Client = $client }
}

function Wait-FixtureWrite {
    <# フィクスチャ WriteAsync の完了を bounded に観察する（VELO-75）。
       クライアント側 read が成功済みなら書き込みは完了している（read が全
       バイトを消費するため）— ここでの Wait は未観察例外を残さないための
       hedge であり、アサート項目は増やさない。10 秒上限によりテスト自体が
       無期限ハングすることはない。 #>
    param([Parameter(Mandatory)][object]$Task)
    try {
        if (-not $Task.Wait(10000)) {
            Write-Host 'WARN: フィクスチャ書き込みが 10 秒以内に完了しませんでした'
        }
    }
    catch {
        Write-Host "WARN: フィクスチャ書き込みの例外: $($_.Exception.Message)"
    }
}

function Add-TestStreamTypes {
    <# 決定論的な合成ストリーム（Add-Type・C# 5 準拠 — PS 5.1 の
       .NET Framework csc でもpwsh 7 の Roslyn でもコンパイルable）:
         VelocixTestChunkedStream — ReadAsync が最大 N バイトだけ返す
           （multi-iteration 再集約の決定論的検証用）。
         VelocixTestSilentStream  — 取り消しされるまで完了しない ReadAsync
           （「取り消しを honored する」タイムアウト経路の決定論的検証用）。 #>
    if ('VelocixTestChunkedStream' -as [type]) { return }
    Add-Type -TypeDefinition @'
public class VelocixTestChunkedStream : System.IO.Stream
{
    private readonly byte[] _data;
    private readonly int _maxChunk;
    private int _position;
    public VelocixTestChunkedStream(byte[] data, int maxChunk)
    {
        _data = data;
        _maxChunk = maxChunk;
    }
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return false; } }
    public override long Length { get { return _data.Length; } }
    public override long Position
    {
        get { return _position; }
        set { }
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer, offset, count, System.Threading.CancellationToken.None)
            .GetAwaiter().GetResult();
    }
    public override System.Threading.Tasks.Task<int> ReadAsync(
        byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
    {
        int n = System.Math.Min(_maxChunk, System.Math.Min(count, _data.Length - _position));
        if (n <= 0) return System.Threading.Tasks.Task.FromResult(0);
        System.Array.Copy(_data, _position, buffer, offset, n);
        _position += n;
        return System.Threading.Tasks.Task.FromResult(n);
    }
    public override void Flush() { }
    public override long Seek(long offset, System.IO.SeekOrigin origin)
    {
        throw new System.NotSupportedException();
    }
    public override void SetLength(long value) { throw new System.NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new System.NotSupportedException();
    }
}

public class VelocixTestSilentStream : System.IO.Stream
{
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return false; } }
    public override long Length { get { throw new System.NotSupportedException(); } }
    public override long Position
    {
        get { throw new System.NotSupportedException(); }
        set { throw new System.NotSupportedException(); }
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer, offset, count, System.Threading.CancellationToken.None)
            .GetAwaiter().GetResult();
    }
    public override System.Threading.Tasks.Task<int> ReadAsync(
        byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
    {
        // 取り消されるまで完了しない Task（サーバー無応答の決定論的合成）。
        var tcs = new System.Threading.Tasks.TaskCompletionSource<int>();
        cancellationToken.Register(() => { tcs.TrySetCanceled(); });
        return tcs.Task;
    }
    public override void Flush() { }
    public override long Seek(long offset, System.IO.SeekOrigin origin)
    {
        throw new System.NotSupportedException();
    }
    public override void SetLength(long value) { throw new System.NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new System.NotSupportedException();
    }
}
'@
}

# --- runspace サーバー（クライアントのブロック中に応答するために並行実行） -----

function New-ServerScriptText {
    <# 完全なサーバー スクリプト文字列（ひな形 + シナリオ本文）を組み立てる
       （param($PipeName) が最初の文 — AddScript の制約）。$Body は
       $server を参照する文（single-quoted で渡し、展開させない）。 #>
    param([Parameter(Mandatory)][string]$Body)
    $pre = @(
        'param($PipeName)'
        '$server = New-Object System.IO.Pipes.NamedPipeServerStream($PipeName, [System.IO.Pipes.PipeDirection]::InOut, 4)'
        'try {'
        '    $server.WaitForConnection()'
    ) -join "`n"
    # 本文（$server を参照）をそのまま差し込む。
    $post = @(
        '}'
        'finally {'
        '    $server.Dispose()'
        '}'
    ) -join "`n"
    return $pre + "`n" + $Body + "`n" + $post
}

$script:ReadRequestFragment = @'
$hdr = New-Object byte[] 4
$offset = 0
while ($offset -lt 4) {
    $read = $server.Read($hdr, $offset, 4 - $offset)
    if ($read -le 0) { throw 'server: client closed before request' }
    $offset += $read
}
$len = [int]$hdr[0] + ([int]$hdr[1] * 256) + ([int]$hdr[2] * 65536) + ([int]$hdr[3] * 16777216)
if ($len -le 0 -or $len -gt 1048576) { throw "server: invalid request length: $len" }
$reqBuf = New-Object byte[] $len
$offset = 0
while ($offset -lt $len) {
    $read = $server.Read($reqBuf, $offset, $len - $offset)
    if ($read -le 0) { throw 'server: client closed mid-request' }
    $offset += $read
}
$requestJson = [System.Text.Encoding]::UTF8.GetString($reqBuf)
$request = $requestJson | ConvertFrom-Json
'@

function Start-TestIpcServer {
    <# 別ランスペースでサーバー スクリプトを起動する。Async を
       WaitOne(上限付き) で待ち、EndInvoke で戻り値/例外を受け取る —
       テスト自体が無期限ハングしない。 #>
    param(
        [Parameter(Mandatory)][string]$ScriptText,
        [Parameter(Mandatory)][string]$PipeName
    )
    $ps = [PowerShell]::Create()
    $null = $ps.AddScript($ScriptText).AddArgument($PipeName)
    return @{ PowerShell = $ps; Async = $ps.BeginInvoke() }
}

function Wait-TestIpcServer {
    param($Server, [int]$TimeoutMs = 20000)
    $finished = $Server.Async.AsyncWaitHandle.WaitOne($TimeoutMs)
    if (-not $finished) {
        return @{ Finished = $false; Result = $null; Error = 'サーバー側が上限時間内に完了しませんでした' }
    }
    try {
        $result = $Server.PowerShell.EndInvoke($Server.Async)
        return @{ Finished = $true; Result = $result; Error = $null }
    }
    catch {
        return @{ Finished = $true; Result = $null; Error = $_.Exception.Message }
    }
    finally {
        $Server.PowerShell.Dispose()
    }
}

# ---------------------------------------------------------------------------
. (Join-Path $PSScriptRoot '../lib/VelocixLongRun.ps1')
$accepted = @()
$index = 0
foreach ($literal in @('-1e-400', '"-1e-400"', '0', '1.5', '" +2 "')) {
    $index++
    $pipeName = New-TestPipeName
    $frame = New-FramedBytes ('{"ok":true,"result":{"state":"Running","uptimeSeconds":' + $literal + '}}')
    $serverBody = $script:ReadRequestFragment + "`n" +
        ('$frame = [Convert]::FromBase64String(''{0}'')' -f [Convert]::ToBase64String($frame)) +
        "`n" + '$server.Write($frame, 0, $frame.Length)'
    $server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $serverBody)
    try {
        $status = (Invoke-VelocixIpcMethods -PipeName $pipeName -Methods status -ConnectTimeoutMs 5000 -PreserveStatusUptimeText).status
        $running = Test-RestartedInstanceRunning -State $status.state -UptimeSeconds $status.uptimeSeconds -SecondsSinceOperation 2
        if ($running) { $accepted += $index }
        Write-Host "B3 response $index uptime=$literal accepted=$running"
    }
    finally {
        $done = Wait-TestIpcServer $server
        Assert-True ($done.Finished -and !$done.Error) "Recovery status fixture $index"
    }
}
Assert-Equal '3,4,5' ($accepted -join ',') 'First valid B3 status is response 3'

# Read-ExactStreamBytes: 正常系（フレーム再集約 — パイプ + 決定論的 chunk）
# ---------------------------------------------------------------------------

# VELO-75 レビュー修正: サーバー側フィクスチャの書き込みは WriteAsync（非
# ブロッキング）で送出する — Windows の名前パイプでは同期 Write がクライアント
# 側 read を待って同一スレッドをブロックし得るため（ハーネス自体の無期限
# ハング）。WriteAsync は即時戻り、下の bounded read がパイプを並行して drained
# する。書き込み完了は read 後に Wait-FixtureWrite（bounded）で観察する。
$pipeName = New-TestPipeName
$pair = New-ConnectedPipePair -PipeName $pipeName
$frame = New-FramedBytes -Json '{"ok":true,"result":{"state":"Running"}}'
$writeTask = $pair.Server.WriteAsync($frame, 0, $frame.Length)

$got = Read-ExactStreamBytes -Stream $pair.Client -Count $frame.Length -TimeoutMs 5000 -Context 'テスト: フレーム丸ごと'
Assert-Equal $frame.Length $got.Length 'Read: フレーム長一致'
Assert-Equal $true (@(Compare-Object -ReferenceObject $frame -DifferenceObject $got -SyncWindow 0).Count -eq 0) 'Read: バイト内容一致'

Wait-FixtureWrite -Task $writeTask
$pair.Client.Dispose()
$pair.Server.Dispose()

# 分割チャンク（1/2/37 バイトを間隔を置いて送信 — 実パイプ上での再集約）
# （VELO-75: WriteAsync — フレーム丸ごと同上。3 件は同一スレッドから順に送出
#  するため送出順に ordering が保たれる。万一パイプ層で順が乱されても下の
#  内容比較が FAIL する（誤合格なし・ハングなし）。Flush は命名パイプでは
#  no-op のため削除 — 保留中の非同期書き込みを待つ同期 Flush は避ける。）
$pipeName = New-TestPipeName
$pair = New-ConnectedPipePair -PipeName $pipeName
$chunkSource = New-Object byte[] 40
[Random]::new(12345).NextBytes($chunkSource)
$chunkTasks = @()
$chunkTasks += $pair.Server.WriteAsync($chunkSource, 0, 1)
Start-Sleep -Milliseconds 30
$chunkTasks += $pair.Server.WriteAsync($chunkSource, 1, 2)
Start-Sleep -Milliseconds 30
$chunkTasks += $pair.Server.WriteAsync($chunkSource, 3, 37)

$got = Read-ExactStreamBytes -Stream $pair.Client -Count 40 -TimeoutMs 5000 -Context 'テスト: 分割チャンク'
Assert-Equal 40 $got.Length 'Read: 分割チャンク再集約長'
Assert-Equal $true (@(Compare-Object -ReferenceObject $chunkSource -DifferenceObject $got -SyncWindow 0).Count -eq 0) 'Read: 分割チャンク内容一致'

foreach ($t in $chunkTasks) { Wait-FixtureWrite -Task $t }
$pair.Client.Dispose()
$pair.Server.Dispose()

# 決定論的 chunked ストリーム（ReadAsync が最大 3 バイトずつ — multi-iteration
# をタイミングに依存せず検証。40 バイト → 14 回の ReadAsync 反復）
Add-TestStreamTypes
$chunkedSource = New-Object byte[] 40
[Random]::new(54321).NextBytes($chunkedSource)
$chunkedStream = [VelocixTestChunkedStream]::new($chunkedSource, 3)
$got = Read-ExactStreamBytes -Stream $chunkedStream -Count 40 -TimeoutMs 5000 -Context 'テスト: chunked stream'
Assert-Equal 40 $got.Length 'Read: chunked stream 再集約長'
Assert-Equal $true (@(Compare-Object -ReferenceObject $chunkedSource -DifferenceObject $got -SyncWindow 0).Count -eq 0) 'Read: chunked stream 内容一致'

# ---------------------------------------------------------------------------
# Read-ExactStreamBytes: 異常系（途中閉じ / 有限タイムアウト — F4）
# ---------------------------------------------------------------------------

# 途中閉じ: 4 バイト中 2 バイトだけ書いてサーバーを閉じる → 明示エラー
# （VELO-75: WriteAsync + bounded 事前待ち。通常のランタイムでは書き込みが
#  直ちにパイプバッファへ着地し（元の同期動作と同じ — 2 バイト + 閉じ）、
#  背圧ランタイムでは bounded 待ち後に Dispose が未着地書き込みを
#  キャンセルする — クライアントはいずれも「途中閉じ」を観測する（アサートは
#  閉じ理由を見ておりバイト数を見ていない）。テスト自体は無期限ハングしない。）
$pipeName = New-TestPipeName
$pair = New-ConnectedPipePair -PipeName $pipeName
$writeTask = $pair.Server.WriteAsync([byte[]](1, 2), 0, 2)
if (-not $writeTask.Wait(500)) {
    Write-Host 'INFO: フィクスチャ書き込みが 500 ms 以内に完了せず（背圧ランタイム）— Dispose がキャンセルします'
}
$pair.Server.Dispose()
Wait-FixtureWrite -Task $writeTask

$midCloseMsg = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $null = Read-ExactStreamBytes -Stream $pair.Client -Count 4 -TimeoutMs 3000 -Context 'テスト: 途中閉じ'
}
catch { $midCloseMsg = $_.Exception.Message }
$sw.Stop()
Assert-True ($null -ne $midCloseMsg) 'Read: 途中閉じで例外'
Assert-True ($midCloseMsg -match '閉じられました|closed|broken') "Read: 途中閉じの理由（実際: $midCloseMsg）"
Assert-True ($sw.ElapsedMilliseconds -lt 8000) "Read: 途中閉じは即時（$([int]$sw.ElapsedMilliseconds) ms）"
$pair.Client.Dispose()

# 有限タイムアウト（F4 の本体・パイプ版）: サーバーは接続するが一切応答しない
$pipeName = New-TestPipeName
$pair = New-ConnectedPipePair -PipeName $pipeName
$timeoutMsg = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $null = Read-ExactStreamBytes -Stream $pair.Client -Count 4 -TimeoutMs 500 -Context "$pipeName 'status' レスポンスヘッダ"
}
catch { $timeoutMsg = $_.Exception.Message }
$sw.Stop()
Assert-True ($null -ne $timeoutMsg) 'Read: 無応答で例外（無期限ハングではない）'
Assert-Contains $timeoutMsg '応答がありませんでした' 'Read: タイムアウト理由'
Assert-Contains $timeoutMsg '500 ms' 'Read: タイムアウト値 diagnostics'
Assert-Contains $timeoutMsg $pipeName 'Read: パイプ名 diagnostics（Context 経由）'
Assert-Contains $timeoutMsg '4 バイト中 0 バイト' 'Read: バイト数内訳 diagnostics'
Assert-True ($sw.ElapsedMilliseconds -lt 8000) "Read: タイムアウトは有限時間（$([int]$sw.ElapsedMilliseconds) ms < 8000）"
$pair.Client.Dispose()
$pair.Server.Dispose()

# 決定論的 silent ストリーム版（取り消しを honored する経路の検証 —
# Windows の名前パイプで取り消しが honored されない場合でも lib は
# Wait deadline 経路で bounded に失敗するが、この経路は常に実行される）
$silentStream = [VelocixTestSilentStream]::new()
$silentMsg = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $null = Read-ExactStreamBytes -Stream $silentStream -Count 4 -TimeoutMs 400 -Context 'テスト: silent stream'
}
catch { $silentMsg = $_.Exception.Message }
$sw.Stop()
Assert-True ($null -ne $silentMsg) 'Read: silent stream で例外（取り消し経路）'
Assert-Contains $silentMsg '応答がありませんでした' 'Read: silent stream タイムアウト理由'
Assert-True ($sw.ElapsedMilliseconds -lt 5000) "Read: silent stream は有限時間（$([int]$sw.ElapsedMilliseconds) ms < 5000）"

# ---------------------------------------------------------------------------
# Invoke-VelocixIpcMethods: 正常な往復（フレーム + JSON + ok 判定・1 接続 2 メソッド）
# ---------------------------------------------------------------------------

$pipeName = New-TestPipeName
# 1 接続 2 メソッドの検証: クライアントは status → statistics の 2 件を同じ接続で
# 送るため、サーバーも 2 件のリクエストを読み続けて各々にエコー応答を返す
# （固定 2 イテレーション — 決定論的。$requests に受信順で収集して返す）。
$echoBody = @(
    '$requests = @()'
    'for ($i = 0; $i -lt 2; $i++) {'
    '    $hdr = New-Object byte[] 4'
    '    $offset = 0'
    '    while ($offset -lt 4) {'
    '        $read = $server.Read($hdr, $offset, 4 - $offset)'
    '        if ($read -le 0) { throw "server: client closed before request $i" }'
    '        $offset += $read'
    '    }'
    '    $len = [int]$hdr[0] + ([int]$hdr[1] * 256) + ([int]$hdr[2] * 65536) + ([int]$hdr[3] * 16777216)'
    '    if ($len -le 0 -or $len -gt 1048576) { throw "server: invalid request length: $len" }'
    '    $reqBuf = New-Object byte[] $len'
    '    $offset = 0'
    '    while ($offset -lt $len) {'
    '        $read = $server.Read($reqBuf, $offset, $len - $offset)'
    '        if ($read -le 0) { throw "server: client closed mid-request" }'
    '        $offset += $read'
    '    }'
    '    $requestJson = [System.Text.Encoding]::UTF8.GetString($reqBuf)'
    '    $requests += $requestJson'
    '    $request = $requestJson | ConvertFrom-Json'
    '    $response = @{ ok = $true; id = $request.id; result = @{ state = ''Running''; echoMethod = $request.method; echoProtocol = $request.protocol } } | ConvertTo-Json -Compress -Depth 5'
    '    $body = [System.Text.Encoding]::UTF8.GetBytes($response)'
    '    $respHdr = [byte[]](($body.Length -band 0xFF), (($body.Length -shr 8) -band 0xFF), (($body.Length -shr 16) -band 0xFF), (($body.Length -shr 24) -band 0xFF))'
    '    $server.Write($respHdr, 0, 4)'
    '    $server.Write($body, 0, $body.Length)'
    '    $server.Flush()'
    '}'
    'return $requests'
) -join "`n"
$server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $echoBody)

$results = $null
$invokeError = $null
try {
    $results = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('status', 'statistics') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000
}
catch { $invokeError = $_.Exception.Message }

$serverDone = Wait-TestIpcServer -Server $server
Assert-True ($null -eq $invokeError) "Invoke: 正常往復（エラー: $invokeError）"
Assert-True ($serverDone.Finished -and $null -eq $serverDone.Error) "Invoke: サーバー側完了（$($serverDone.Error)）"
if ($null -ne $results) {
    Assert-Equal 'Running' $results['status'].state 'Invoke: status.result.state'
    Assert-Equal 'status' $results['status'].echoMethod 'Invoke: エコーメソッド（status）'
    Assert-Equal 'statistics' $results['statistics'].echoMethod 'Invoke: エコーメソッド（statistics — 1 接続 2 メソッド）'
    Assert-Equal 1 $results['status'].echoProtocol 'Invoke: エコー protocol=1'
}
else {
    $script:Fail += 4
    Write-Host 'FAIL: Invoke: 結果アサート 4 項目スキップ（呼び出しが失敗）' -ForegroundColor Red
}
# サーバーが受け取った最初のリクエストは IpcProtocol 準拠（{id, method, protocol}）
if ($serverDone.Finished -and $null -ne $serverDone.Result) {
    $firstRequest = ($serverDone.Result | Select-Object -First 1) | ConvertFrom-Json
    Assert-Equal 'status' $firstRequest.method 'Invoke: サーバー受信 method'
}

# ---------------------------------------------------------------------------
# Invoke-VelocixIpcMethods: 無応答サーバー → 有限時間の診断可能失敗（F4 回帰）
# ---------------------------------------------------------------------------

# 2 形状（2 回目レビュー VELO-75・Qwen4-win probe 実測に基づく — ヘッダ
# .DESCRIPTION 参照）: ケース A = 真の F4 形状（probe4・読み取り経路）、
# ケース B = 書き込みパスのバウンド（probe1 形状・accept されないパイプ）。

# ケース A: accept → 要求を読み切る → 沈黙（runspace サーバー）。沈黙は
# アサート窓より長く保つ（パイプを先に閉じると「閉じ」エラーになり
# 「タイムアウト」でなくなる）。受信 method を返して書き込みパスの配送を
# 実証する（fixture が本当に要求を読んだ形状 = probe4 の検証）。
$pipeName = New-TestPipeName
$silentBody = @(
    $script:ReadRequestFragment
    'Start-Sleep -Seconds 5  # クライアントの読み取りタイムアウト（600 ms）+ Wait deadline（2.6 s）より長く無応答を維持'
    'return $request.method'
) -join "`n"
$server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $silentBody)
$invokeTimeoutMsg = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $null = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('status') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 600
}
catch { $invokeTimeoutMsg = $_.Exception.Message }
$sw.Stop()
Assert-True ($null -ne $invokeTimeoutMsg) 'Invoke: ケース A 無応答で例外（ハーネスは無期限ハングしない — F4 回帰）'
Assert-Contains $invokeTimeoutMsg '応答がありませんでした' 'Invoke: ケース A タイムアウト理由（読み取り経路）'
Assert-Contains $invokeTimeoutMsg $pipeName 'Invoke: ケース A パイプ名 diagnostics'
Assert-Contains $invokeTimeoutMsg 'status' 'Invoke: ケース A メソッド名 diagnostics'
Assert-True ($sw.ElapsedMilliseconds -lt 10000) "Invoke: ケース A タイムアウトは有限時間（$([int]$sw.ElapsedMilliseconds) ms < 10000）"
$serverDone = Wait-TestIpcServer -Server $server
Assert-True ($serverDone.Finished -and $null -eq $serverDone.Error) "Invoke: ケース A サーバー側完了（$($serverDone.Error)）"
Assert-Equal 'status' $serverDone.Result 'Invoke: ケース A サーバーが要求を受信（書き込みパス配送済み）'

# ケース B: パイプインスタンスだけ存在させ（Connect が成功するように）、
# Accept も読み取りもしない — VELO-72 で観測された「稀なパイプ再生成
# ウィンドウ」の合成再現（本セクションの元の形状）。Windows では bounded
# 書き込みが有限タイムアウトを生成する（修正前は同期 Write がここで
# 無期限ブロック — Qwen4-win probe1/probe3 実測）。macOS/Linux では
# 書き込みがバッファされ読み取りタイムアウト経路になる — いずれも
# 「有限時間内の診断可能失敗」であることのみをアサートする。
$pipeName = New-TestPipeName
$unacceptedServer = New-Object System.IO.Pipes.NamedPipeServerStream(
    $pipeName, [System.IO.Pipes.PipeDirection]::InOut, 4)
$invokeWriteMsg = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $null = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('status') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 600
}
catch { $invokeWriteMsg = $_.Exception.Message }
$sw.Stop()
Assert-True ($null -ne $invokeWriteMsg) 'Invoke: ケース B 未 accept パイプで例外（書き込み/読み取り bounded — F4 回帰）'
Assert-Contains $invokeWriteMsg $pipeName 'Invoke: ケース B パイプ名 diagnostics'
Assert-Contains $invokeWriteMsg '応答がありませんでした' 'Invoke: ケース B bounded 失敗理由（書き込みまたは読み取りタイムアウト）'
Assert-True ($sw.ElapsedMilliseconds -lt 10000) "Invoke: ケース B は有限時間（$([int]$sw.ElapsedMilliseconds) ms < 10000）"
$unacceptedServer.Dispose()

# ---------------------------------------------------------------------------
# Invoke-VelocixIpcMethods: 既存の判定の維持（IPC エラー / 無効な長さ / 上限超過）
# ---------------------------------------------------------------------------

# IPC エラー応答（ok=false）→ 従来どおり "IPC エラー (method): code"
$pipeName = New-TestPipeName
$errorBody = @(
    $script:ReadRequestFragment
    '$body = [System.Text.Encoding]::UTF8.GetBytes(''{"ok":false,"error":{"code":"ConsentRequired"}}'')'
    '$hdr = [byte[]](($body.Length -band 0xFF), (($body.Length -shr 8) -band 0xFF), (($body.Length -shr 16) -band 0xFF), (($body.Length -shr 24) -band 0xFF))'
    '$server.Write($hdr, 0, 4)'
    '$server.Write($body, 0, $body.Length)'
    '$server.Flush()'
) -join "`n"
$server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $errorBody)
$ipcErrorMsg = $null
try {
    $null = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('proxy.start') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000
}
catch { $ipcErrorMsg = $_.Exception.Message }
$serverDone = Wait-TestIpcServer -Server $server
Assert-Contains $ipcErrorMsg 'IPC エラー (proxy.start): ConsentRequired' '判定維持: IPC エラーコード'
Assert-True ($serverDone.Finished) '判定維持: サーバー完了（IPC エラー）'

# 無効なレスポンス長（長さ 0）→ 従来どおり "無効なレスポンス長"
# （リクエストを先に読み切ってから応答 — 順序を決定論的にする）
$pipeName = New-TestPipeName
$invalidLenBody = @(
    $script:ReadRequestFragment
    '$server.Write([byte[]](0, 0, 0, 0), 0, 4)'
    '$server.Flush()'
) -join "`n"
$server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $invalidLenBody)
$invalidLenMsg = $null
try {
    $null = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('status') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000
}
catch { $invalidLenMsg = $_.Exception.Message }
$serverDone = Wait-TestIpcServer -Server $server
Assert-Contains $invalidLenMsg '無効なレスポンス長: 0 バイト' '判定維持: 無効な長さ'
Assert-True ($serverDone.Finished) '判定維持: サーバー完了（無効な長さ）'

# 上限超過の長さ宣言（5,000,000 > 1024）→ 従来どおり "上限 ... を超過"（ボディは読まない）
$pipeName = New-TestPipeName
$oversizeBody = @(
    $script:ReadRequestFragment
    '# 5,000,000 = 0x004C4B40 LittleEndian'
    '$server.Write([byte[]](0x40, 0x4B, 0x4C, 0x00), 0, 4)'
    '$server.Flush()'
) -join "`n"
$server = Start-TestIpcServer -PipeName $pipeName -ScriptText (New-ServerScriptText -Body $oversizeBody)
$oversizeMsg = $null
try {
    $null = Invoke-VelocixIpcMethods -PipeName $pipeName -Methods @('status') `
        -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000 -MaxResponseBytes 1024
}
catch { $oversizeMsg = $_.Exception.Message }
$serverDone = Wait-TestIpcServer -Server $server
Assert-Contains $oversizeMsg '上限 (1024 バイト) を超過' '判定維持: 上限超過'
Assert-True ($serverDone.Finished) '判定維持: サーバー完了（上限超過）'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) {
    Write-Host 'FAIL あり — IPC クライアント ロジックの修正が必要です（合成パイプによる検証であり Windows 実機検証ではない）。' -ForegroundColor Red
    exit 1
}
Write-Host '全項目合格（合成データによるロジック検証 — Windows 実機の名前パイプ/ACL/SCM は docs/BUILD_GUIDE.md セクション 11 の実機ゲートが正本）。' -ForegroundColor Green
exit 0
