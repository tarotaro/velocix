<#
.SYNOPSIS
    VELOCIX — Tailscale のアダプターとルートの証跡を採取する（VELO-331）

.DESCRIPTION
    verify-bandwidth.ps1 から dot-source し、測定の前後に 1 回ずつ呼び出す。結果 JSON の
    TailscaleEvidence.Before / After になる。読み取り専用で、合否は判定しない。

.NOTES
    テスト: scripts/tests/Test-TailscaleEvidence.ps1
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要。
#>

. (Join-Path $PSScriptRoot 'VelocixDefaultRoute.ps1')

# Tailscale の Windows クライアントが Wintun アダプターの作成時に指定する固定 GUID
$script:TailscaleInterfaceGuid = '{37217669-42DA-4657-A55B-0D995D328250}'

# アダプターが Tailscale である可能性を示す根拠（なければ空）。保存済み証跡の照合
# （compare-tailscale-evidence.ps1）も同じ条件で確かめる。
function Get-TailscaleIdentityBasis {
    param([string]$Name, [string]$Description, [string]$Guid)
    if ($Guid -eq $script:TailscaleInterfaceGuid) { 'InterfaceGuid' }
    if ($Description -like '*Tailscale*') { 'InterfaceDescription' }
    if ($Name -like '*Tailscale*') { 'Name' }
    if ($Description -like '*Wintun*') { 'WintunDescription' }
}

# 管理者権限の有無。確認できなければ $null
function Get-IsElevatedOrNull {
    try {
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        return ([System.Security.Principal.WindowsPrincipal]$identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch { return $null }
}

<#
.SYNOPSIS
    1 つのインターフェイスのルートを採取する（例外は投げない）。
.DESCRIPTION
    Status : 'Ok'（0 件を含む）/ 'Partial'（一部の値が欠測）/ 'Failed'
    Routes : 整列済みの配列。'Failed' では $null とし、0 件の空配列と区別する
#>
function Get-InterfaceRouteEvidence {
    param($InterfaceIndex)

    if ($null -eq $InterfaceIndex) {
        return [PSCustomObject]@{ Status = 'Failed'; Detail = 'InterfaceIndex が不明なため、ルートを取得できない'; Routes = $null }
    }
    try {
        $raw = @(Get-NetRoute -InterfaceIndex $InterfaceIndex -ErrorAction Stop | Where-Object { $null -ne $_ })
    }
    catch {
        if (-not (Test-IsRouteNotFoundError -ErrorRecord $_)) {
            return [PSCustomObject]@{ Status = 'Failed'; Detail = "ルートの取得失敗: $($_.Exception.Message)"; Routes = $null }
        }
        $raw = @()
    }

    $incomplete = 0
    $routes = @(foreach ($r in $raw) {
            $index = ConvertTo-RouteNumberOrNull $r.InterfaceIndex
            # 別のインターフェイスのルートは含めない
            if ($null -ne $index -and $index -ne $InterfaceIndex) { continue }
            $route = [PSCustomObject]@{
                DestinationPrefix = $(if ($r.DestinationPrefix) { [string]$r.DestinationPrefix } else { $null })
                NextHop           = $(if ($r.NextHop) { [string]$r.NextHop } else { $null })
                RouteMetric       = ConvertTo-RouteNumberOrNull $r.RouteMetric
            }
            if ($null -eq $index -or $null -eq $route.DestinationPrefix -or $null -eq $route.NextHop -or $null -eq $route.RouteMetric) { $incomplete++ }
            $route
        })
    return [PSCustomObject]@{
        Status = $(if ($incomplete -gt 0) { 'Partial' } else { 'Ok' })
        Detail = $(if ($incomplete -gt 0) { "$incomplete 件のルートに欠測値がある" } else { '' })
        Routes = @($routes | Sort-Object DestinationPrefix, NextHop, RouteMetric)
    }
}

<#
.SYNOPSIS
    Tailscale のアダプターと、そのインターフェイスのルートを採取する（例外は投げない）。
.DESCRIPTION
    Status : 'Ok'      — 必要な値をすべて取得（アダプター 0 件を含む）
             'Partial' — 一部の値またはルートを取得できない
             'Failed'  — アダプターの一覧を取得できない（Adapters は $null。未検出ではない）
    Adapters[].Identity :
             'Tailscale'   — 固定 GUID または説明が Tailscale を示す
             'Unconfirmed' — 変更できる接続名、または Wintun という説明だけが一致
                             （別の VPN の可能性がある）
#>
function Get-TailscaleEvidence {
    $evidence = [PSCustomObject]@{
        CapturedAt          = [DateTime]::UtcNow.ToString('o')
        IsElevated          = Get-IsElevatedOrNull
        Status              = 'Failed'
        Detail              = ''
        ScannedAdapterCount = $null
        Adapters            = $null
    }
    try {
        $all = @(Get-NetAdapter -ErrorAction Stop | Where-Object { $null -ne $_ })
        $problems = @()
        $adapters = @(foreach ($a in $all) {
                $name = [string]$a.Name
                $description = [string]$a.InterfaceDescription
                $guid = [string]$a.InterfaceGuid
                $basis = @(Get-TailscaleIdentityBasis -Name $name -Description $description -Guid $guid)
                if ($basis.Count -eq 0) {
                    if (-not $name -or -not $description) { $problems += "名前または説明が欠測し、Tailscale か判別できないアダプターがある（名前: '$name'）" }
                    continue
                }

                $index = ConvertTo-RouteNumberOrNull $a.ifIndex
                $routes = Get-InterfaceRouteEvidence -InterfaceIndex $index
                $adapter = [PSCustomObject]@{
                    Name                 = $(if ($name) { $name } else { $null })
                    InterfaceDescription = $(if ($description) { $description } else { $null })
                    InterfaceGuid        = $(if ($guid) { $guid } else { $null })
                    InterfaceIndex       = $index
                    Status               = $(if ($a.Status) { [string]$a.Status } else { $null })
                    Identity             = $(if ($basis -contains 'InterfaceGuid' -or $basis -contains 'InterfaceDescription') { 'Tailscale' } else { 'Unconfirmed' })
                    IdentityBasis        = $basis
                    RouteStatus          = $routes.Status
                    RouteDetail          = $routes.Detail
                    Routes               = $routes.Routes
                }
                $missing = @('Name', 'InterfaceDescription', 'InterfaceGuid', 'InterfaceIndex', 'Status' | Where-Object { $null -eq $adapter.$_ })
                if ($missing.Count -gt 0) { $problems += "アダプター '$name': $($missing -join ', ') が欠測" }
                if ($routes.Status -ne 'Ok') { $problems += "アダプター '$name': $($routes.Detail)" }
                $adapter
            })
        $evidence.ScannedAdapterCount = $all.Count
        $evidence.Adapters = @($adapters | Sort-Object InterfaceGuid, Name)
        $evidence.Detail = $problems -join '; '
        $evidence.Status = if ($problems.Count -gt 0) { 'Partial' } else { 'Ok' }
    }
    catch {
        # 証跡を採取できなくても、帯域の測定結果は失わない
        $evidence.Detail = "アダプターの取得失敗: $($_.Exception.Message)"
    }
    return $evidence
}
