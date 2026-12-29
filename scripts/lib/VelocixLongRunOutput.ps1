<#
.SYNOPSIS
    VELOCIX — 長時間観測の成果物一式を、既存ファイルを書き換えずに確保する（VELO-156）

.DESCRIPTION
    observe-longrun.ps1 が観測を始める前に呼び出す。lib/VelocixLongRun.ps1 は
    ファイル I/O を行わない純粋関数集のため、別ファイルに分けている。

.NOTES
    作成: Claude-mac (Multica) / 2026-12-27 (VELO-156)
    検証: scripts/tests/Test-LongRunOutputSet.ps1
    エンコーディング: UTF-8 (BOM 付き) / LF — PowerShell 5.1 で読むため BOM 必須（VELO-123）。
#>

function New-LongRunOutputSet {
    <#
    .SYNOPSIS
        1 回分の成果物を空ファイルとして作成し、その絶対パスを返す。
    .DESCRIPTION
        一式は共通の <stamp> を持つ。同じ <stamp> のファイルが 1 つでもあれば、
        一式すべてを <stamp>_2, <stamp>_3, ... に切り替える（別の回のファイルと組にしない）。
        作成は FileMode.CreateNew（存在確認と作成が不可分）で、必ず samples から始める。
        このため同時に開始した回のうち samples を作れた 1 回だけがその <stamp> を使う。
        名前の衝突以外の失敗は例外にする。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$OutputDir,
        [Parameter(Mandatory = $true)][string]$Stamp,
        [switch]$IncludeServiceLog
    )

    # .NET は PowerShell の現在位置を知らないため、絶対パスに直して渡す。
    $root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
    for ($n = 1; ; $n++) {
        $id = if ($n -eq 1) { $Stamp } else { "${Stamp}_$n" }
        $set = [ordered]@{
            Samples       = [System.IO.Path]::Combine($root, "longrun_samples_$id.jsonl")
            Events        = [System.IO.Path]::Combine($root, "longrun_events_$id.csv")
            Intervals     = [System.IO.Path]::Combine($root, "longrun_intervals_$id.csv")
            Summary       = [System.IO.Path]::Combine($root, "longrun_summary_$id.json")
            ServiceLog    = [System.IO.Path]::Combine($root, "service_log_$id.log")
            ServiceLogErr = [System.IO.Path]::Combine($root, "service_log_err_$id.log")
        }
        # attach モードでも、残っているサービスログと同じ <stamp> は使わない。
        if (@($set.Values | Where-Object { Test-Path -LiteralPath $_ }).Count -gt 0) { continue }
        if (-not $IncludeServiceLog) {
            $set.ServiceLog = $null
            $set.ServiceLogErr = $null
        }

        $created = @()
        try {
            foreach ($path in @($set.Values | Where-Object { $_ })) {
                $stream = New-Object System.IO.FileStream($path, [System.IO.FileMode]::CreateNew,
                    [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                $stream.Dispose()
                $created += $path
            }
            return [PSCustomObject]$set
        }
        catch {
            $failure = $_
            # FileMode.CreateNew の「既に存在する」: Windows は 0x80070050、Unix は EEXIST (17)。
            $isCollision = $failure.Exception.GetBaseException().HResult -in @(-2147024816, 17)
            # 自分が作った空ファイルだけを、作成と逆順（samples が最後）に取り除く。
            for ($i = $created.Count - 1; $i -ge 0; $i--) { [System.IO.File]::Delete($created[$i]) }
            if (-not $isCollision) { throw $failure }
        }
    }
}
