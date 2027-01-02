<#
.SYNOPSIS
    VELOCIX — 保存済みの帯域計測 JSON で、測定前後の Tailscale の証跡を照合する（VELO-332）

.DESCRIPTION
    verify-bandwidth.ps1 が保存した velocix-verify_<stamp>.json の TailscaleEvidence.Before / After を比べる。
    ファイルを読むだけで、採取、通信、設定変更は行わない。H3 / T5 / B4 の合否は判定しない
    （AcceptanceVerdict は常に NOT_EVALUATED）。

    Status:
      NO_DIFFERENCE     前後とも完全に採取され、差分がない（前後とも 0 件の場合を含む）
      DIFFERENCE_FOUND  前後とも完全に採取され、差分がある（Differences）
      INSUFFICIENT      判定不能（Reasons）。Differences は空配列ではなく null

    Reasons の Code。Side は Before / After、ファイル全体の理由では null:
      FileUnreadable      UTF-8 または JSON のオブジェクトとして不正、またはキーが重複
      NotVerifyReport     帯域計測の結果 JSON ではない
      LegacyFormat        TailscaleEvidence がない（VELO-331 より前の形式）
      UnsupportedSchema   SchemaVersion が 1 ではない
      CaptureFailed       アダプターの一覧を取得できなかった（未検出ではない）
      CapturePartial      一部の値またはルートを取得できなかった
      FieldInvalid        必要な項目がない、型や値が不正、または項目どうしが矛盾する
      CaptureOrderInvalid After の採取時刻が Before より後ではない（時計の変更、前後の取り違え）

    比べる項目:
      アダプター  InterfaceGuid で対応付け、Name、InterfaceDescription、InterfaceIndex、Status、Identity を比べる
      ルート      アダプターごとに DestinationPrefix、NextHop、RouteMetric の組と件数を比べる（並び順は無視）。
                  メトリックだけの変更は RouteRemoved と RouteAdded の組になる

    限界:
      - 測定の直前と直後の 2 時点だけを比べる。途中で変化して元に戻った場合は分からない。
      - Tailscale の通信が正常か、変化の原因が VELOCIX かは分からない。
      - NO_DIFFERENCE でも、TailscaleAdapterCount が 0 なら Tailscale との共存を示す資料にはならない。
      - ファイルが変更されていないことは確認できない。

    Differences にはアダプター名と Tailscale のアドレスが含まれる。公開の場には Status、Reasons、
    DifferenceCounts だけを貼る（これらにアドレスは含まれない）。

.PARAMETER Path
    保存済みの velocix-verify_<stamp>.json。ワイルドカードは展開しない。

.EXAMPLE
    .\scripts\compare-tailscale-evidence.ps1 -Path .\artifacts\velocix-verify_<stamp>.json | ConvertTo-Json -Depth 4

.NOTES
    終了コード: 0 = NO_DIFFERENCE / 1 = 実行できない / 2 = INSUFFICIENT / 3 = DIFFERENCE_FOUND。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-CompareTailscaleEvidence.ps1（合成データのみ）。
#>

[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$Path)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixSampleReader.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixTailscaleEvidence.ps1')

$adapterFields = 'Name', 'InterfaceDescription', 'InterfaceIndex', 'Status', 'Identity'
$kinds = 'AdapterAdded', 'AdapterRemoved', 'AdapterChanged', 'RouteAdded', 'RouteRemoved'
$reasons = New-Object System.Collections.ArrayList

function Add-Reason {
    param([string]$Code, $Side, [string]$Detail)
    [void]$reasons.Add([PSCustomObject][ordered]@{ Code = $Code; Side = $Side; Detail = $Detail })
}

# -ceq は NUL などの不可視文字を無視するため、序数で比べる。
function Test-SameText { param($A, $B) return [string]::Equals([string]$A, [string]$B, [StringComparison]::Ordinal) }
function Test-OneOf { param($Value, [string[]]$Allowed) return ($Value -is [string] -and [Array]::IndexOf($Allowed, $Value) -ge 0) }
function Test-Text { param($Value) return ($Value -is [string] -and $Value.Length -gt 0) }
function Test-Count { param($Value) return ((Test-JsonInteger $Value) -and $Value -ge 0) }

# 不正な値は例外にする。位置だけを示し、アドレスなどの値は含めない。
function Assert-Field { param([bool]$Valid, [string]$Name) if (-not $Valid) { throw "$Name の型や値が不正です。" } }

# pwsh 7 の ConvertFrom-Json は、時刻に見える文字列を DateTime に変え、元の表記を失う。
# 5.1 と同じ結果にするため、すべての文字列値の先頭に目印を付けて読み、Remove-TextMark で外す。
function Add-TextMark {
    param([string]$Json)
    return [regex]::Replace($Json, '"((?:[^"\\]|\\.)*)"(\s*:)?', [System.Text.RegularExpressions.MatchEvaluator]{
            param($match)
            if ($match.Groups[2].Success) { $match.Value } else { '"~' + $match.Groups[1].Value + '"' }
        })
}
function Remove-TextMark {
    param($Value)
    if ($Value -is [string]) { return $Value.Substring(1) }
    if ($Value -is [array]) { return , @(foreach ($item in $Value) { Remove-TextMark $item }) }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        foreach ($property in $Value.PSObject.Properties) { $property.Value = Remove-TextMark $property.Value }
    }
    return $Value
}

# 採取側が書く UTC の往復形式（小数 7 桁と Z）だけを受け入れる。
function ConvertTo-CapturedAt {
    param($Value)
    $parsed = [DateTime]::MinValue
    Assert-Field ($Value -is [string] -and $Value -cmatch '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z\z' -and
        [DateTime]::TryParseExact($Value, 'o', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsed)) 'CapturedAt'
    return $parsed
}

# IP アドレスなら 4 か 6、違えば 0。IPAddress の解析は '1' や '010.0.0.1' も IPv4 とみなすため、IPv4 は表記も確かめる。
function Get-AddressVersion {
    param($Value)
    if ($Value -isnot [string]) { return 0 }
    if ($Value -cmatch '^(?:(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])(?:\.(?!\z)|\z)){4}\z') { return 4 }
    $address = $null
    if ($Value -cmatch '^[0-9A-Fa-f:.]*:[0-9A-Fa-f:.]*(?:%[0-9]{1,9})?\z' -and [System.Net.IPAddress]::TryParse($Value, [ref]$address)) { return 6 }
    return 0
}
# 'アドレス/プレフィックス長' のアドレスが有効で、長さが範囲内なら 4 か 6、違えば 0。
function Get-PrefixVersion {
    param($Value)
    if ($Value -isnot [string] -or $Value -cnotmatch '^([^/]+)/(0|[1-9][0-9]{0,2})\z') { return 0 }
    $length = [int]$Matches[2]
    $version = Get-AddressVersion $Matches[1]
    if ($length -gt $(if ($version -eq 4) { 32 } else { 128 })) { return 0 }
    return $version
}

# 1 時点の証跡が Get-TailscaleEvidence の書く完全な形であることを確認し、比較用の形で返す。
# 完全でなければ理由を記録し、$null を返す。
function Read-Side {
    param($Evidence, [string]$Side)
    try {
        Assert-JsonObject $Evidence @($Side) 'TailscaleEvidence'
        $data = $Evidence.$Side
        Assert-JsonObject $data @('CapturedAt', 'IsElevated', 'Status', 'Detail', 'ScannedAdapterCount', 'Adapters') $Side
        Assert-Field (Test-OneOf $data.Status 'Ok', 'Partial', 'Failed') 'Status'
        if ($data.Status -eq 'Failed') { Add-Reason CaptureFailed $Side "アダプターの取得に失敗した。理由は JSON の $Side.Detail"; return }
        if ($data.Status -eq 'Partial') { Add-Reason CapturePartial $Side "一部の値またはルートを取得できなかった。理由は JSON の $Side.Detail"; return }

        $capturedAt = ConvertTo-CapturedAt $data.CapturedAt
        Assert-Field ($null -eq $data.IsElevated -or $data.IsElevated -is [bool]) 'IsElevated'
        Assert-Field ($data.Detail -is [string] -and $data.Detail.Length -eq 0) 'Detail（Status=Ok では空）'
        Assert-Field ($data.Adapters -is [array]) 'Adapters'
        Assert-Field ((Test-Count $data.ScannedAdapterCount) -and $data.ScannedAdapterCount -ge $data.Adapters.Count) 'ScannedAdapterCount'

        $adapters = @{}
        $routeCount = 0
        for ($i = 0; $i -lt $data.Adapters.Count; $i++) {
            $at = "Adapters[$i]"
            $a = $data.Adapters[$i]
            Assert-JsonObject $a @('Name', 'InterfaceDescription', 'InterfaceGuid', 'InterfaceIndex', 'Status', 'Identity', 'IdentityBasis', 'RouteStatus', 'RouteDetail', 'Routes') $at
            foreach ($name in 'Name', 'InterfaceDescription', 'Status') { Assert-Field (Test-Text $a.$name) "$at.$name" }
            Assert-Field (Test-Count $a.InterfaceIndex) "$at.InterfaceIndex"
            $guid = [guid]::Empty
            Assert-Field ($a.InterfaceGuid -is [string] -and [guid]::TryParse($a.InterfaceGuid, [ref]$guid)) "$at.InterfaceGuid"
            $key = $guid.ToString('B').ToUpperInvariant()
            if ($adapters.ContainsKey($key)) { throw "$at の InterfaceGuid が重複しています。" }

            # 採取側と同じ条件で根拠を求め直し、保存された根拠と識別結果が一致することを確かめる。
            $basis = @(Get-TailscaleIdentityBasis -Name $a.Name -Description $a.InterfaceDescription -Guid $a.InterfaceGuid)
            Assert-Field ($basis.Count -gt 0 -and $a.IdentityBasis -is [array] -and $a.IdentityBasis.Count -eq $basis.Count) "$at.IdentityBasis（GUID、説明、名前と一致しない場合を含む）"
            for ($j = 0; $j -lt $basis.Count; $j++) { Assert-Field (Test-OneOf $a.IdentityBasis[$j] $basis[$j]) "$at.IdentityBasis（GUID、説明、名前と一致しない場合を含む）" }
            $identity = if ($basis -contains 'InterfaceGuid' -or $basis -contains 'InterfaceDescription') { 'Tailscale' } else { 'Unconfirmed' }
            Assert-Field (Test-OneOf $a.Identity $identity) "$at.Identity（IdentityBasis と一致しない場合を含む）"

            # 全体が Ok なら、ルートもすべて取得できている。
            Assert-Field (Test-OneOf $a.RouteStatus 'Ok') "$at.RouteStatus（Status=Ok と矛盾する場合を含む）"
            Assert-Field ($a.RouteDetail -is [string] -and $a.RouteDetail.Length -eq 0) "$at.RouteDetail（RouteStatus=Ok では空）"
            Assert-Field ($a.Routes -is [array]) "$at.Routes"
            $routes = New-Object System.Collections.ArrayList
            for ($j = 0; $j -lt $a.Routes.Count; $j++) {
                $r = $a.Routes[$j]
                Assert-JsonObject $r @('DestinationPrefix', 'NextHop', 'RouteMetric') "$at.Routes[$j]"
                $version = Get-PrefixVersion $r.DestinationPrefix
                Assert-Field ($version -ne 0) "$at.Routes[$j].DestinationPrefix"
                Assert-Field ((Get-AddressVersion $r.NextHop) -eq $version) "$at.Routes[$j].NextHop（宛先と IPv4 / IPv6 が異なる場合を含む）"
                Assert-Field (Test-Count $r.RouteMetric) "$at.Routes[$j].RouteMetric"
                [void]$routes.Add("$($r.DestinationPrefix) via $($r.NextHop) metric $($r.RouteMetric)")
            }
            $routeCount += $routes.Count
            $adapters[$key] = [PSCustomObject]@{ Data = $a; Routes = $routes }
        }
        return [PSCustomObject]@{
            CapturedAt = $capturedAt
            Adapters   = $adapters
            Summary    = [PSCustomObject][ordered]@{
                CapturedAt              = $capturedAt.ToString('o')
                TailscaleAdapterCount   = @($data.Adapters | Where-Object { $_.Identity -eq 'Tailscale' }).Count
                UnconfirmedAdapterCount = @($data.Adapters | Where-Object { $_.Identity -eq 'Unconfirmed' }).Count
                RouteCount              = $routeCount
            }
        }
    }
    catch { Add-Reason FieldInvalid $Side $_.Exception.Message }
}

function New-Difference {
    param([string]$Kind, [string]$Guid, $Field, $Before, $After)
    return [PSCustomObject][ordered]@{ Kind = $Kind; InterfaceGuid = $Guid; Field = $Field; Before = $Before; After = $After }
}
function Get-AdapterText { param($Data) return (@($adapterFields | ForEach-Object { "$_=$($Data.$_)" }) -join ', ') }

# 前後のルートを件数も含めて比べる。
function Compare-Routes {
    param([string]$Guid, $Before, $After)
    $remaining = New-Object System.Collections.ArrayList
    foreach ($route in $After) { [void]$remaining.Add($route) }
    foreach ($route in $Before) {
        $index = $remaining.IndexOf($route)
        if ($index -ge 0) { $remaining.RemoveAt($index) } else { New-Difference RouteRemoved $Guid $null $route $null }
    }
    foreach ($route in $remaining) { New-Difference RouteAdded $Guid $null $null $route }
}

$item = Get-Item -LiteralPath $Path
if ($item -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $Path" }
$bytes = [System.IO.File]::ReadAllBytes($item.FullName)

# --- 読み取り ---
$report = $null
try {
    $text = (New-Object System.Text.UTF8Encoding($false, $true)).GetString($bytes).TrimStart([char]0xFEFF)
    Assert-StrictJsonObject $text
    $report = Add-TextMark $text | ConvertFrom-Json
}
catch { Add-Reason FileUnreadable $null 'UTF-8 の JSON オブジェクトとして読めないか、キーが重複している' }

$before = $null
$after = $null
if ($null -ne $report) {
    $names = [string[]]@($report.PSObject.Properties | ForEach-Object { $_.Name })
    if ([Array]::IndexOf($names, 'TailscaleBefore') -lt 0 -or [Array]::IndexOf($names, 'TailscaleAfter') -lt 0) {
        Add-Reason NotVerifyReport $null 'TailscaleBefore / TailscaleAfter がない'
    }
    elseif ([Array]::IndexOf($names, 'TailscaleEvidence') -lt 0) {
        Add-Reason LegacyFormat $null 'TailscaleEvidence がない（VELO-331 より前の形式）'
    }
    else {
        $evidence = Remove-TextMark $report.TailscaleEvidence
        try {
            Assert-JsonObject $evidence @('SchemaVersion') 'TailscaleEvidence'
            Assert-Field (Test-JsonInteger $evidence.SchemaVersion) 'SchemaVersion'
            if ($evidence.SchemaVersion -ne 1) { Add-Reason UnsupportedSchema $null "SchemaVersion は $($evidence.SchemaVersion)、対応は 1" }
            else {
                $before = Read-Side $evidence 'Before'
                $after = Read-Side $evidence 'After'
            }
        }
        catch { Add-Reason FieldInvalid $null $_.Exception.Message }
        if ($null -ne $before -and $null -ne $after -and $after.CapturedAt -le $before.CapturedAt) {
            Add-Reason CaptureOrderInvalid $null 'After の採取時刻が Before より後ではない'
        }
    }
}

# --- 照合（前後とも完全な証跡だけ）---
$differences = $null
$counts = $null
if ($reasons.Count -eq 0) {
    $differences = @(foreach ($guid in @(@($before.Adapters.Keys) + @($after.Adapters.Keys) | Sort-Object -Unique)) {
            $old = $before.Adapters[$guid]
            $new = $after.Adapters[$guid]
            if ($null -eq $old) { New-Difference AdapterAdded $guid $null $null (Get-AdapterText $new.Data) }
            elseif ($null -eq $new) { New-Difference AdapterRemoved $guid $null (Get-AdapterText $old.Data) $null }
            else {
                foreach ($field in $adapterFields) {
                    if (-not (Test-SameText $old.Data.$field $new.Data.$field)) { New-Difference AdapterChanged $guid $field $old.Data.$field $new.Data.$field }
                }
            }
            Compare-Routes $guid $(if ($old) { $old.Routes }) $(if ($new) { $new.Routes })
        })
    $counts = [ordered]@{}
    foreach ($kind in $kinds) { $counts[$kind] = @($differences | Where-Object { $_.Kind -eq $kind }).Count }
    $counts = [PSCustomObject]$counts
}

# --- 出力 ---
$status = if ($reasons.Count) { 'INSUFFICIENT' } elseif ($differences.Count) { 'DIFFERENCE_FOUND' } else { 'NO_DIFFERENCE' }

[PSCustomObject][ordered]@{
    Status            = $status
    AcceptanceVerdict = 'NOT_EVALUATED'
    Reasons           = @($reasons)
    DifferenceCounts  = $counts
    Differences       = $differences
    Before            = $(if ($before) { $before.Summary })
    After             = $(if ($after) { $after.Summary })
    Path              = $item.FullName
    Sha256            = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
}

exit @{ NO_DIFFERENCE = 0; INSUFFICIENT = 2; DIFFERENCE_FOUND = 3 }[$status]
