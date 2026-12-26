param($dir,$action)
$ErrorActionPreference='Stop'
$id="KittyLab!"+[Security.Principal.WindowsIdentity]::GetCurrent().User.Value+"!"+[IO.Path]::GetFileName($dir)
$m=[Windows.Storage.Provider.StorageProviderSyncRootManager,Windows.Storage.Provider,ContentType=WindowsRuntime]
if($action -eq 'remove'){
 $m::Unregister($id)
 if($m::GetCurrentSyncRoots().Id -contains $id){throw 'still registered'}
 'unregistered';exit
}
if($action -eq 'register'){
 Add-Type -AssemblyName System.Runtime.WindowsRuntime
 $folder=[Windows.Storage.StorageFolder,Windows.Storage,ContentType=WindowsRuntime]
 $op=$folder::GetFolderFromPathAsync($dir)
 $as=([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {$_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'})[0]
 $i=[Windows.Storage.Provider.StorageProviderSyncRootInfo,Windows.Storage.Provider,ContentType=WindowsRuntime]::new()
 $i.Path=$as.MakeGenericMethod($folder).Invoke($null,@($op)).GetAwaiter().GetResult()
 $i.Id=$id;$i.DisplayNameResource='Kitty Drive Lab';$i.IconResource="$env:SystemRoot\System32\imageres.dll,0"
 $i.Version='1.0';$i.HydrationPolicy='Full';$i.PopulationPolicy='AlwaysFull';$i.InSyncPolicy='FileLastWriteTime';$i.AllowPinning=$true
 $i.Context=[System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::AsBuffer([guid]::NewGuid().ToByteArray())
 $m::Register($i)
 'registered';exit
}
$shell=New-Object -ComObject Shell.Application

if($action -in 'inspect','inspect-local'){
 $key="HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\$id"
 $cls=(Get-ItemProperty -LiteralPath $key).NamespaceCLSID
 $pinned=(Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$cls").'System.IsPinnedToNameSpaceTree'
 $entry=@($shell.Namespace(0).Items() | Where-Object {$_.Name -eq 'Kitty Drive Lab' -and $_.Path -eq $dir})
 if($entry.Count -ne 1 -or $pinned -ne 1){throw 'navigation mismatch'}
 Write-Host "navigation mapped, pinned=$pinned"
 if($action -eq 'inspect-local'){
  Write-Host 'Synthetic quota'
  $numbers=@(1GB,10GB)
 }else{
 $numbers=(python mergedfetch.py quota) -split ' '
 if($LASTEXITCODE -ne 0 -or $numbers.Count -ne 2){throw 'quota unavailable'}
 }
 $q=[Windows.Storage.Provider.StorageProviderQuotaUI,Windows.Storage.Provider,ContentType=WindowsRuntime]::new()
 $q.QuotaUsedInBytes=[long]$numbers[0];$q.QuotaTotalInBytes=[long]$numbers[1]
 $q.QuotaUsedLabel=('Kitty Drive Lab: {0:P2}' -f ($q.QuotaUsedInBytes/$q.QuotaTotalInBytes))
 $ui=[Windows.Storage.Provider.StorageProviderStatusUI,Windows.Storage.Provider,ContentType=WindowsRuntime]::new()
 $ui.QuotaUI=$q
 if($ui.QuotaUI.QuotaUsedInBytes -ne [long]$numbers[0] -or $ui.QuotaUI.QuotaTotalInBytes -ne [long]$numbers[1]){throw "quota mismatch"}
 Write-Host "quota object" $ui.QuotaUI.QuotaUsedLabel $ui.QuotaUI.QuotaUsedInBytes $ui.QuotaUI.QuotaTotalInBytes
 exit
}
$item=$shell.Namespace($dir).ParseName('sample.bin')
foreach($v in $item.Verbs()){
 $name=$v.Name -replace '&',''
 if($name -match '空间|保留|space|keep|设备'){Write-Host $name}
 if(($action -eq 'free' -and $name -match '释放空间|Free up space') -or ($action -eq 'pin' -and $name -match '始终保留|Always keep')){
 $v.DoIt();Write-Host "invoked $action";exit 0
 }
}

if($action -in "free","pin"){throw "Missing shell command: $action"}
