<#
.SYNOPSIS
    Emit one JSON array describing the local Windows network adapters.
.DESCRIPTION
    Includes hidden adapters. Virtual is the NetAdapter driver's flag.
    USB and PCI identify the PnP enumerator of the adapter device itself.
    PCI does not establish PCI Express capability, generation or slot.
    Unknown rows retain the reason. Failure to enumerate adapters terminates
    the command, so an unavailable inventory cannot look like an empty one.
#>
[CmdletBinding()]
param()

$rows = @(foreach ($nic in Get-NetAdapter -IncludeHidden -ErrorAction Stop) {
    $type = 'Unknown'
    $enumerator = $null
    $reason = 'MissingPnpDeviceId'
    $errorId = $null

    if ($nic.Virtual -eq $true) {
        $type = 'Virtual'
        $reason = 'NetAdapter.Virtual'
    }
    elseif ($nic.PnPDeviceID) {
        try {
            $property = Get-PnpDeviceProperty -InstanceId $nic.PnPDeviceID -KeyName 'DEVPKEY_Device_EnumeratorName' -ErrorAction Stop
            $enumerator = $property.Data
            $reason = 'MissingEnumerator'
            if ($enumerator) {
                $reason = 'DEVPKEY_Device_EnumeratorName'
                switch ($enumerator) {
                    'USB' { $type = 'USB' }
                    'PCI' { $type = 'PCI' }
                }
            }
        }
        catch {
            $reason = 'PnpQueryFailed'
            $errorId = $_.FullyQualifiedErrorId
        }
    }

    [pscustomobject]@{
        InterfaceIndex = $nic.ifIndex
        InterfaceGuid  = $nic.InterfaceGuid
        ConnectionType = $type
        Evidence       = $reason
        Enumerator     = $enumerator
        ErrorId        = $errorId
    }
})
ConvertTo-Json -InputObject $rows -Depth 3
