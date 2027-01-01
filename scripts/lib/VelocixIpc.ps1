# ===========================================================================
# VELOCIX — QA ハーネス用 IPC クライアントライブラリ（VELO-74 にVELO-16 の
# observe-longrun.ps1 インライン実装から抽出）
#
# IpcProtocol（src/MultiLAN.Core/Ipc/IpcProtocol.cs）と同じフレーム:
#   リクエスト/レスポンスとも 4 バイト LittleEndian 長さ前置 + UTF-8 JSON。
#   プロトコルバージョン 1 は IpcProtocol.Version と同期させること —
#   不一致はサーバーが ProtocolMismatch エラーを返し、呼び出し側が明示的に
#   記録する（黙って誤読しない）。
#
# VELO-74（VELO-72 所見 F4 の解消 — docs/ACCEPTANCE_RUNBOOK.md 付録E.2）:
#   レスポンス読み（ReadAsync）に**有限タイムアウト**と明確な失敗理由を
#   追加した。従来実装は NamedPipeClientStream.Read が無期限ブロックし、
#   稀なパイプ再生成ウィンドウでハーネス自体が無期限ハングした（VELO-72
#   実機 run で 1 回観測）。タイムアウト時は「どのパイプ・どのメソッドの
#   読みで・何バイト時点まで届いたか」を診断メッセージに入れ、呼び出し側の
#   既存失敗処理（サンプリングの ipcOk=false / ipcError 記録）がそのまま
#   機能する。成功判定・終了処理・フレーム検証（長さ検証/上限/ok フラグ）は
#   従来どおり。
#   2 回目レビュー（VELO-75・Qwen4-win probe 実測）: **書き込みパスも
#   バウンドした**。Windows の名前パイプでは相手（サーバー）が accept/読み
#   取りをしない場合、同期 Write が無期限ブロックする（Connect は成功するため
#   有限読み取りに到達しない — probe1/probe3: Write が 40 秒超ブロック）。
#   リクエスト書き込み（ヘッダ/ボディ）も読み取りと同じ WriteAsync +
#   CancelAfter + Wait deadline の二重バウンドにし、-ReadTimeoutMs を双方向の
#   有限上限として再利用する。
#
# 位置づけ（誠実な報告）:
#   - 観測・受入スクリプトは**読み取り専用 IPC メソッドのラウンドトリップ**のみに
#     使う（書き込みに使うのは select-service-strategy.ps1 だけ — VELO-294）。サービス自体のライフサイクル・Windows のパイプ ACL 実強制・SCM・
#     物理 NIC 挙動は検証しない（実機ゲートは docs/BUILD_GUIDE.md §11）。
#   - タイムアウト経路は macOS/Linux の合成テスト
#     （scripts/tests/Test-VelocixIpc.ps1・Unix ドメインソケット上の
#     名前パイプ）で決定論的に検証済み。Windows 実機でも有限タイムアウトを
#     probe で確認済み（Qwen4-win・VELO-75: 600 ms 上限 → 646 ms で診断
#     完全な IOException — ReadAsync の取り消し経路が実機で honored）。
#     実装は取り消しが効くランタイムでも効かないランタイムでも
#     Wait(TimeoutMs + margin) で**有限時間**に失敗する構造
#     （二重のバウンド）。
#
# 使い方:
#   . (Join-Path $PSScriptRoot 'lib/VelocixIpc.ps1')   # observe-longrun.ps1 など
#   Invoke-VelocixIpcMethods -PipeName $PipeName -Methods @('status') `
#       -ConnectTimeoutMs 5000 -ReadTimeoutMs 15000
#
# 状態: リクエスト ID カウンタ $script:IpcRequestId を使う（未定義なら
#   0 に初期化 — ドメインソース後の呼び出しスクリプト/runspace のいずれでも
#   動作する）。
#
# エンコーディング: UTF-8 (BOM 付き) / LF — VELO-123: 日本語 Windows PowerShell 5.1 は BOM なしファイルを ANSI (CP932) として解析し構文エラーになるため BOM 必須（scripts/tests/Test-LongRunPs51Compat.ps1 で検査）。
# 作成: Qwen4-mac (Multica) / 2026-12-21 (VELO-74)
# ===========================================================================

$script:VelocixIpcLibraryVersion = 'VELO-74'

function Read-ExactStreamBytes {
    <#
    .SYNOPSIS
        ストリームから正確に $Count バイトを読み集める（**有限タイムアウト付き**）。

    .DESCRIPTION
        VELO-74: 各読み取りは ReadAsync + CancellationTokenSource(CancelAfter) で
        バウンドする。タイムアウト（または取り消し）時は IOException を
        「$Context: ... タイムアウト ... 読み取りバイト数内訳」付きで投げ、
        無期限ハングを構造的に防ぐ。ストリームの途中閉じは従来どおり
        明示エラー（黙って部分データで続行しない）。

        実装メモ（二重のバウンド）: CancelAfter は「取り消しを honored する
        ランタイム」では ReadAsync を即終了させ（AggregateException →
        OperationCanceledException として捕捉しタイムアウトメッセージに変換）、
        しないランタイムでは Wait(TimeoutMs + 2000ms) の deadline が
        有限時間内の失敗を保証する。いずれの経路も呼び出しをブロックしない。

        タイムアウト後に残る pending な ReadAsync は呼び出し側の
        パイプ Dispose で処理される（.NET は dispose 時に pending 非同期 I/Oを
        完了させる）。万一未観察例外になっても .NET Core 以降はプロセスを
        落とさない。
    #>
    param(
        [Parameter(Mandatory)][System.IO.Stream]$Stream,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$Count,

        [ValidateRange(100, 2147483647)]
        [int]$TimeoutMs = 15000,

        [string]$Context = 'IPC read'
    )

    $buf = New-Object byte[] $Count
    $offset = 0
    while ($offset -lt $Count) {
        # VELO-74/F4: 有限タイムアウト付き読み取り。診断メッセージには
        # 「どの読みか（Context）・上限・完了バイト数」を入れる。
        $timeoutMessage = (
            "${Context}: ${TimeoutMs} ms 以内に応答がありませんでした" +
            "（必要 $Count バイト中 $offset バイト読み取り済み）。" +
            'パイプ名・サービスインスタンス・サービスが IPC を応答しているかを確認してください。')

        $cts = New-Object System.Threading.CancellationTokenSource
        $cts.CancelAfter($TimeoutMs)
        $completed = $false
        try {
            $task = $Stream.ReadAsync($buf, $offset, $Count - $offset, $cts.Token)
            try {
                # Wait の deadline は CancelAfter より少しだけ後ろ: 取り消しを
                # honored するランタイムは ~TimeoutMs に Task が cancelled 状態へ
                # 遷移（下の catch へ）、しないランタイムはここで bounded に抜ける。
                $completed = $task.Wait($TimeoutMs + 2000)
            }
            catch [System.AggregateException] {
                # ReadAsync 自体が失敗した（パイプ切断など）か、タイムアウトの
                # 取り消しされたか。取り消しはタイムアウトメッセージに変換し、
                # それ以外は元の例外そのまま（従来動作の維持）。
                $inner = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
                if ($inner -is [System.OperationCanceledException]) {
                    throw (New-Object System.IO.IOException($timeoutMessage))
                }
                throw $inner
            }
        }
        finally {
            $cts.Dispose()
        }

        if (-not $completed) {
            # 取り消しを honored しないランタイムの bounded 失敗経路。
            throw (New-Object System.IO.IOException(
                "$timeoutMessage（保留中の読み取りを上限時間内に取り消せず、接続を閉じます）"))
        }

        $read = $task.Result
        if ($read -le 0) {
            throw "${Context}: ストリームがフレーム途中で閉じられました（必要 $Count バイト中 $offset バイト読み取り）。"
        }
        $offset += $read
    }
    return $buf
}

function Write-ExactStreamBytes {
    <#
    .SYNOPSIS
        ストリームへ正確に $Buffer バイトを書き込む（**有限タイムアウト付き**）。

    .DESCRIPTION
        VELO-74（2 回目レビュー — Qwen4-win probe1/probe3 実測）: リクエストの
        書き込みパスにも Read-ExactStreamBytes と同じ二重バウンド（bounded）を
        適用する。
        Windows の名前パイプでは相手プロセスが accept/読み取りをしない場合、
        同期 Write が無期限ブロックする（Connect は成功するため、有限読み取り
        の前にハーネスがハングしていた — probe1: pipe インスタンスのみ /
        probe3: accept 済みだが読まない）。WriteAsync + CancelAfter +
        Wait(TimeoutMs + 2000) により、取り消しが honored するランタイムでも
        しないランタイムでも有限時間内の失敗を保証する。

        タイムアウト（または取り消し）時は IOException を
        「$Context: ... タイムアウト ... 書き込みバイト数内訳」付きで投げ、
        無期限ハングを構造的に防ぐ。ストリームの途中閉じは明示エラー
        （黙って部分データで続行しない — 読み取り側と同じ規約）。

        実装メモ: NamedPipeStream.Flush は no-op — bounded Wait の完了時点で
        データはパイプに渡っている（旧 Write+Flush の挙動を維持）。
        タイムアウト後に残る pending な WriteAsync は呼び出し側のパイプ
        Dispose で処理される（読み取り側と同じ）。
    #>
    param(
        [Parameter(Mandatory)][System.IO.Stream]$Stream,
        [Parameter(Mandatory)][byte[]]$Buffer,

        [ValidateRange(100, 2147483647)]
        [int]$TimeoutMs = 15000,

        [string]$Context = 'IPC write'
    )

    $offset = 0
    while ($offset -lt $Buffer.Length) {
        # VELO-74/F4（書き込み側）: 診断メッセージには「どの書きか（Context）・
        # 上限・完了バイト数・推定原因」を入れる。
        $timeoutMessage = (
            "${Context}: ${TimeoutMs} ms 以内に応答がありませんでした" +
            "（必要 $($Buffer.Length) バイト中 $offset バイト書き込み済み — " +
            '相手プロセスが accept/読み取りをしていない可能性）。' +
            'パイプ名・サービスインスタンス・サービスが IPC リクエストを' +
            '読み取り始めているかを確認してください。')

        $cts = New-Object System.Threading.CancellationTokenSource
        $cts.CancelAfter($TimeoutMs)
        $completed = $false
        try {
            $task = $Stream.WriteAsync($Buffer, $offset, $Buffer.Length - $offset, $cts.Token)
            try {
                # Wait の deadline は CancelAfter より少しだけ後ろ（読み取り側と
                # 同じ二重バウンド構造）。
                $completed = $task.Wait($TimeoutMs + 2000)
            }
            catch [System.AggregateException] {
                # WriteAsync 自体が失敗した（パイプ切断など）か、タイムアウトの
                # 取り消しされたか。取り消しはタイムアウトメッセージに変換し、
                # それ以外は元の例外そのまま。
                $inner = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
                if ($inner -is [System.OperationCanceledException]) {
                    throw (New-Object System.IO.IOException($timeoutMessage))
                }
                throw $inner
            }
        }
        finally {
            $cts.Dispose()
        }

        if (-not $completed) {
            # 取り消しを honored しないランタイムの bounded 失敗経路。
            throw (New-Object System.IO.IOException(
                "$timeoutMessage（保留中の書き込みを上限時間内に取り消せず、接続を閉じます）"))
        }

        # WriteAsync は Task（バイト数なし）を返す: 成功時は残余バッファ全量が
        # 書き込み済み（部分書き込みは例外 — 閉じられたストリームは上の
        # AggregateException 経路で明示エラーになる。読み取り側の .Result
        # バイト数内訳とは異なる規約）。
        $offset = $Buffer.Length
    }
}

function Invoke-VelocixIpcMethods {
    <#
    .SYNOPSIS
        1 接続あたり複数の読み取り専用 IPC メソッドを往復する
        （GUI 実装と同じ短命接続方針）。

    .DESCRIPTION
        リクエストは {id, method, protocol}。-Parameters にメソッド名 → params を
        渡したメソッドだけ params を付ける（VELO-294）。戻り値: メソッド名 → result。

        VELO-74: レスポンス読み（ヘッダ 4 バイト + ボディ）に
        -ReadTimeoutMs をスルーする（無期限ハング防止 — 付録E.2-F4）。
        2 回目レビュー（VELO-75）: リクエスト書き込み（ヘッダ + ボディ）も
        同じ -ReadTimeoutMs の有限上限でバウンドする（Write-ExactStreamBytes —
        Windows では相手 accept 時の同期 Write が無期限ブロックし得る、
        Qwen4-win probe1/probe3 実測）。接続タイムアウト（-ConnectTimeoutMs）は
        従来どおり Connect のみ。フレーム検証（無効な長さ・上限超過・
        ok=false の IPC エラー）と終了処理（finally の Dispose）は
        VELO-16 から不変。
    #>
    param(
        [Parameter(Mandatory)][string]$PipeName,
        [Parameter(Mandatory)][string[]]$Methods,

        [ValidateRange(1, 2147483647)]
        [int]$ConnectTimeoutMs,

        [ValidateRange(100, 2147483647)]
        [int]$ReadTimeoutMs = 15000,

        [ValidateRange(1, 2147483647)]
        [int]$MaxResponseBytes = 1048576,

        [hashtable]$Parameters = @{},

        [switch]$PreserveStatusUptimeText
    )

    if (-not $script:IpcRequestId) { $script:IpcRequestId = 0 }

    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(
        '.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::None)
    try {
        $pipe.Connect($ConnectTimeoutMs)
        $results = @{}
        foreach ($m in $Methods) {
            $script:IpcRequestId++
            $req = [PSCustomObject]@{ id = $script:IpcRequestId; method = $m; protocol = 1 }
            if ($Parameters.ContainsKey($m)) { $req | Add-Member -NotePropertyName params -NotePropertyValue $Parameters[$m] }
            $body = [System.Text.Encoding]::UTF8.GetBytes(($req | ConvertTo-Json -Compress))
            $len = $body.Length
            # LittleEndian 長さ前置（プラットフォームのエンディアンに依存しない明示的な変換）
            $hdr = [byte[]](($len -band 0xFF), (($len -shr 8) -band 0xFF), (($len -shr 16) -band 0xFF), (($len -shr 24) -band 0xFF))
            # VELO-74（2 回目レビュー）: 書き込みパスも有限バウンド — Windows の
            # 名前パイプでは相手（サーバー）が accept/読み取りをしない場合、同期
            # Write が無期限ブロックする（Qwen4-win probe1/probe3 実測: Connect
            # 成功 → Write 40 秒超ブロック — 有限読み取りに到達しない）。
            # 読み取りと同じ二重バウンド・同じ有限上限（-ReadTimeoutMs を双方向で
            # 再利用）。NamedPipeStream.Flush は no-op — bounded Wait 完了時点で
            # データはパイプに渡っている（旧 Write+Flush の挙動を維持）。
            Write-ExactStreamBytes -Stream $pipe -Buffer $hdr -TimeoutMs $ReadTimeoutMs `
                -Context "$PipeName '$m' リクエストヘッダ"
            Write-ExactStreamBytes -Stream $pipe -Buffer $body -TimeoutMs $ReadTimeoutMs `
                -Context "$PipeName '$m' リクエストボディ"

            $headerBuf = Read-ExactStreamBytes -Stream $pipe -Count 4 `
                -TimeoutMs $ReadTimeoutMs -Context "$PipeName '$m' レスポンスヘッダ"
            # LittleEndian 32 バイト長。明示的な [int] 昇格で計算する:
            # PowerShell の -shl は [byte] の被演算子だと byte 内でラップされ
            # 上位バイトが切り離されるため、長さを過小読みしてレスポンスが途中で切れる
            # （VELO-16 の smoke 観測で nics/statistics レスポンス > 255 バイト時に
            # 顕在化することを検出し修正 — 256 バイト未満のレスポンスでは表れない）。
            $respLen = [int]$headerBuf[0] + ([int]$headerBuf[1] * 256) +
                ([int]$headerBuf[2] * 65536) + ([int]$headerBuf[3] * 16777216)
            if ($respLen -le 0) { throw "無効なレスポンス長: $respLen バイト" }
            if ($respLen -gt $MaxResponseBytes) { throw "レスポンスが上限 ($MaxResponseBytes バイト) を超過: $respLen バイト" }
            $respBuf = Read-ExactStreamBytes -Stream $pipe -Count $respLen `
                -TimeoutMs $ReadTimeoutMs -Context "$PipeName '$m' レスポンスボディ"
            $resp = ([System.Text.Encoding]::UTF8.GetString($respBuf)) | ConvertFrom-Json

            if (-not $resp.ok) {
                $code = if ($resp.error -and $resp.error.code) { [string]$resp.error.code } else { 'Unknown' }
                throw "IPC エラー ($m): $code"
            }
            if ($PreserveStatusUptimeText -and $m -eq 'status') {
                # The Framework JSON parser rounds -1e-400 to unsigned zero.
                # Read the numeric spelling before using uptime as recovery evidence.
                Add-Type -AssemblyName System.Runtime.Serialization
                $reader = [System.Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader(
                    [byte[]]$respBuf, [System.Xml.XmlDictionaryReaderQuotas]::Max)
                try {
                    $document = New-Object System.Xml.XmlDocument
                    $document.Load($reader)
                    $resultName = $resp.PSObject.Properties['result'].Name
                    $uptimeName = $resp.result.PSObject.Properties['uptimeSeconds'].Name
                    if ($uptimeName) {
                        $fields = $document.SelectNodes("/root/$resultName/$uptimeName")
                        if ($fields.Count -ne 1) { throw 'Ambiguous status uptimeSeconds' }
                        if ($fields[0].GetAttribute('type') -eq 'number') {
                            $resp.result.uptimeSeconds = $fields[0].InnerText
                        }
                    }
                }
                finally { $reader.Dispose() }
            }
            $results[$m] = $resp.result
        }
        return $results
    }
    finally {
        $pipe.Dispose()
    }
}
