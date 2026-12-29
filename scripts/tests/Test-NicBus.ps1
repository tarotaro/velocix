# Exercise the public JSON command without Windows providers or live devices.
$ErrorActionPreference = 'Stop'
$diagnostic = Join-Path $PSScriptRoot '../diagnose-nic-bus.ps1'
$ids = @('denied', 'pci', 'usb', 'virtual', '', 'other', 'empty')
function Get-NetAdapter {
    param([switch]$IncludeHidden, $ErrorAction)
    if (!$IncludeHidden) { throw 'Hidden adapters omitted' }
    foreach ($id in $ids) {
        [pscustomobject]@{
            ifIndex = [array]::IndexOf($ids, $id) + 1
            InterfaceGuid = 'fixture-guid'
            Name = 'PCIe USB Ethernet'
            Virtual = $id -eq 'virtual'
            PnPDeviceID = $id
        }
    }
}
function Get-PnpDeviceProperty {
    param($InstanceId, $KeyName, $ErrorAction)
    if ($KeyName -ne 'DEVPKEY_Device_EnumeratorName') { throw 'Unexpected key' }
    $data = switch ($InstanceId) {
        'pci' { 'PCI' }
        'usb' { 'USB' }
        'other' { 'ROOT' }
        'empty' { $null }
        'denied' { throw [UnauthorizedAccessException]::new('Denied') }
        default { throw 'Unexpected instance' }
    }
    [pscustomobject]@{ Data = $data }
}

$rows = (& $diagnostic) | ConvertFrom-Json
if (($rows.ConnectionType -join ',') -ne 'Unknown,PCI,USB,Virtual,Unknown,Unknown,Unknown' -or
    ($rows.InterfaceIndex -join ',') -ne '1,2,3,4,5,6,7' -or
    !$rows[0].ErrorId -or $rows[0].Evidence -ne 'PnpQueryFailed' -or
    $rows[1].Enumerator -ne 'PCI' -or $rows[2].Enumerator -ne 'USB' -or
    $rows[3].Evidence -ne 'NetAdapter.Virtual' -or
    $rows[4].Evidence -ne 'MissingPnpDeviceId' -or
    $rows[5].Enumerator -ne 'ROOT' -or $rows[6].Evidence -ne 'MissingEnumerator') {
    throw "Unexpected diagnostic result: $($rows | ConvertTo-Json)"
}
$ids = @('usb')
if (!(& $diagnostic).TrimStart().StartsWith('[')) { throw 'Expected singleton array' }
$ids = @()
if ((& $diagnostic) -notmatch '^\s*\[\s*\]\s*$') { throw 'Expected empty array' }
Write-Output 'NIC bus fixtures passed'
