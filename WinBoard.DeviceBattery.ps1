$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null=[Windows.Devices.Enumeration.DeviceInformation,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
$null=[Windows.Devices.Enumeration.DeviceInformationCollection,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
$null=[Windows.Devices.Bluetooth.BluetoothDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
$null=[Windows.Devices.Bluetooth.BluetoothLEDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
$asTask=[System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
$await=$asTask.MakeGenericMethod([Windows.Devices.Enumeration.DeviceInformationCollection])
$addresses=@{}
$devices=@()
foreach($selector in @([Windows.Devices.Bluetooth.BluetoothDevice]::GetDeviceSelectorFromConnectionStatus('Connected'),
                       [Windows.Devices.Bluetooth.BluetoothLEDevice]::GetDeviceSelectorFromConnectionStatus('Connected'))){
    $op=[Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync($selector,[string[]]@('System.Devices.Aep.DeviceAddress'),'AssociationEndpoint')
    $task=$await.Invoke($null,@($op))
    if(!$task.Wait(5000)){throw 'Bluetooth query timed out'}
    foreach($device in $task.Result){
        $address=([string]$device.Properties['System.Devices.Aep.DeviceAddress']) -replace '[:-]',''
        if(!$address -and $device.Id -match '-((?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2})$'){
            $address=$Matches[1] -replace ':',''
        }
        $key=if($address -match '^[0-9A-Fa-f]{12}$'){$address}else{$device.Id}
        if($addresses.ContainsKey($key)){continue}
        $item=[pscustomobject]@{Name=$device.Name;Percent=$null;Connection="蓝牙"}
        $addresses[$key]=$item
        $devices+=$item
    }
}
$nodes=Get-PnpDevice -PresentOnly
foreach($node in $nodes){
    if($node.InstanceId -match '^USB\\VID_19F5&PID_[0-9A-F]{4}\\NUPHY_'){
        $desc=Get-PnpDeviceProperty -InstanceId $node.InstanceId -KeyName 'DEVPKEY_Device_BusReportedDeviceDesc' -ErrorAction SilentlyContinue
        $name=if($desc.Data){"NuPhy $($desc.Data)"}else{'NuPhy 键盘'}
        $devices+=[pscustomobject]@{Name=$name;Percent=$null;Connection="USB"}
        continue
    }
    if($node.InstanceId -notmatch '^BTH(?:ENUM|LE)\\.*?DEV_([0-9A-F]{12})(?:\\|[&_]|$)'){continue}
    $item=$addresses[$Matches[1]]
    if(!$item -or $null -ne $item.Percent){continue}
    $value=Get-PnpDeviceProperty -InstanceId $node.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' -ErrorAction SilentlyContinue
    if($null -ne $value.Data -and $value.Data -ge 0 -and $value.Data -le 100){$item.Percent=[int]$value.Data}
}
ConvertTo-Json -InputObject @($devices) -Compress
