#requires -Version 7.2
<#
.SYNOPSIS
Build the x64 self-contained folder and ZIP. Optionally validate an unsigned development MSIX.
.DESCRIPTION
Use a new output directory for each build. Nothing is installed or signed.
Use -NoRestore only after restoring the project for win-x64 with SelfContained=true.
#>
[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [switch] $MakeMsix,
    [switch] $NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'WinUI development requires Windows.' }
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$project = Join-Path $repo 'KittyDrive.WinUI'
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $repo ('artifacts/kitty-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw "Choose a new output directory. Already exists: $destination" }
$publish = [IO.Directory]::CreateDirectory((Join-Path $destination 'Kitty-Drive')).FullName

$flags = @('publish', "$project/KittyDrive.WinUI.csproj", '-c', 'Release', '-r', 'win-x64', '-m:1',
    '--self-contained', 'true', '-p:WindowsAppSDKSelfContained=true', '-p:DebugType=None',
    '-p:DebugSymbols=false', '-o', $publish)
if ($NoRestore) { $flags += '--no-restore' }
& dotnet @flags
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }

$assets = Get-Content -LiteralPath "$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
$deps = Get-Content -LiteralPath "$publish/KittyDrive.WinUI.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$version = ($deps.libraries.Keys | Where-Object { $_ -like 'KittyDrive.WinUI/*' }) -split '/'
$name = "Kitty-Drive-$($version[1])-win-x64"
$licenses = [IO.Directory]::CreateDirectory((Join-Path $publish 'Licenses')).FullName

function Find-KittyPackage([string] $Id) {
    $entry = @($assets.libraries.Keys | Where-Object { $_ -like "$Id/*" })
    if ($entry.Count -eq 0) {
        $entry = @($deps.libraries.Keys | Where-Object { $_ -like "runtimepack.$Id/*" } |
            ForEach-Object { $_.Substring('runtimepack.'.Length) })
    }
    if ($entry.Count -ne 1) { throw "Unable to resolve the restored package $Id." }
    foreach ($root in $assets.packageFolders.Keys) {
        $path = Join-Path $root $entry[0].ToLowerInvariant()
        if (Test-Path -LiteralPath $path -PathType Container) { return $path }
    }
    throw "Missing NuGet package $($entry[0])"
}
function Copy-KittyLicense([string] $Id, [string] $File, [string] $OutputName) {
    $path = Join-Path (Find-KittyPackage $Id) $File
    Copy-Item -LiteralPath $path -Destination (Join-Path $licenses $OutputName)
}

Copy-KittyLicense Microsoft.NETCore.App.Runtime.win-x64 LICENSE.TXT dotnet-LICENSE.txt
Copy-KittyLicense Microsoft.NETCore.App.Runtime.win-x64 THIRD-PARTY-NOTICES.TXT dotnet-NOTICES.txt
Copy-KittyLicense Microsoft.WindowsAppSDK.Base license.txt WindowsAppSDK-LICENSE.txt
Copy-KittyLicense Microsoft.WindowsAppSDK.Base NOTICE.txt WindowsAppSDK-NOTICE.txt
Copy-KittyLicense Microsoft.WindowsAppSDK.WinUI NOTICE.txt WinUI-NOTICE.txt
Copy-KittyLicense Microsoft.Web.WebView2 LICENSE.txt WebView2-LICENSE.txt
Copy-KittyLicense Microsoft.Web.WebView2 NOTICE.txt WebView2-NOTICE.txt
Copy-KittyLicense SQLite LICENSE.txt SQLite-LICENSE.txt
# The SDK's notices contain the unmodified Apache 2.0 license text, including its appendix.
$notices = Get-Content -LiteralPath "$licenses/WindowsAppSDK-NOTICE.txt" -Raw
$apache = [regex]::Match($notices, '(?ms)^[ \t]*Apache License\r?\n[ \t]*Version 2\.0, January 2004.*?limitations under the License\.')
if (-not $apache.Success -or $apache.Value -notmatch 'END OF TERMS AND CONDITIONS') {
    throw 'Include the Apache 2.0 license for SQLitePCLRaw before distributing.'
}
Set-Content -LiteralPath "$licenses/Apache-2.0.txt" -Value $apache.Value -Encoding utf8
Copy-Item -LiteralPath "$PSScriptRoot/THIRD-PARTY-NOTICES.txt" -Destination $publish
Copy-Item -LiteralPath "$PSScriptRoot/START-HERE.txt" -Destination $publish

foreach ($file in @('KittyDrive.WinUI.exe', 'KittyDrive.WinUI.pri', 'MainWindow.xbf', 'App.xbf',
    'Assets/Kitty.ico', 'Assets/Cloud.svg', 'Assets/Kitty.png', 'LICENSE',
    'KittyDrive.Sync.dll', 'zh-Hans/KittyDrive.WinUI.resources.dll', 'coreclr.dll', 'Microsoft.ui.xaml.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) { throw "Missing $file" }
}
$files = @(Get-ChildItem -LiteralPath $publish -File -Recurse -Force)
foreach ($file in $files) {
    if ($file.Name -match '\.(pdb|dpapi|db|log|key|pfx|dat|pem|env)$' -or
        ($file.Extension -eq '.json' -and $file.Name -notin 'KittyDrive.WinUI.deps.json', 'KittyDrive.WinUI.runtimeconfig.json')) {
        throw "Unexpected file in build: $($file.Name)"
    }
}

if ($MakeMsix) {
    $manifest = (Resolve-Path -LiteralPath "$PSScriptRoot/AppxManifest.xml").Path
    if (([xml](Get-Content -Raw -LiteralPath $manifest)).Package.Identity.Version -ne ($version[1] + '.0')) {
        throw 'Update the MSIX version in AppxManifest.xml.'
    }
    $sdk = Find-KittyPackage Microsoft.Windows.SDK.BuildTools
    $makeAppx = Get-ChildItem -LiteralPath "$sdk/bin" -Recurse -File -Filter 'makeappx.exe' |
        Where-Object { $_.Directory.Name -eq 'x64' } | Select-Object -First 1
    if (-not $makeAppx) { throw 'Missing x64 MakeAppx.exe.' }
    # Reuse the original transparent PNG frames. Shell icon variants need a
    # package resource index that also includes embedded WinUI XAML.
    $priTool = Join-Path $makeAppx.DirectoryName 'makepri.exe'
    $priRoot = Join-Path $destination 'shell-assets'
    $assetsDir = [IO.Directory]::CreateDirectory((Join-Path $priRoot 'Assets')).FullName
    $ico = [IO.File]::ReadAllBytes((Join-Path $publish 'Assets/Kitty.ico'))
    for ($i = 0; $i -lt [BitConverter]::ToUInt16($ico, 4); $i++) {
        $entry = 6 + 16 * $i
        $size = if ($ico[$entry]) { [int]$ico[$entry] } else { 256 }
        $offset = [BitConverter]::ToInt32($ico, $entry + 12)
        $count = [BitConverter]::ToInt32($ico, $entry + 8)
        if ([BitConverter]::ToString($ico, $offset, 8) -ne '89-50-4E-47-0D-0A-1A-0A') { throw "Expected PNG icon at $size" }
        $png = [byte[]]::new($count)
        [Array]::Copy($ico, $offset, $png, 0, $count)
        if ($size -eq 48) { [IO.File]::WriteAllBytes("$assetsDir/KittyApp.png", $png) }
        foreach ($form in 'unplated', 'lightunplated') {
            [IO.File]::WriteAllBytes("$assetsDir/KittyApp.targetsize-$($size)_altform-$form.png", $png)
        }
    }
    $config = Join-Path $destination 'shell-pri.xml'
    & $priTool createconfig /cf $config /dq en-US /pv 10.0.0 /o | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot create shell resource configuration.' }
    # Keep languages in one package and include XAML in its primary index.
    [xml]$settings = Get-Content -LiteralPath $config -Raw
    if ($settings.resources.SelectSingleNode('packaging')) {
        [void]$settings.resources.RemoveChild($settings.resources.packaging)
    }
    $settings.Save($config)
    Copy-Item -LiteralPath "$publish/KittyDrive.WinUI.pri" -Destination $priRoot
    $merged = Join-Path $destination 'resources.pri'
    & $priTool new /pr $priRoot /cf $config /mn $manifest /of $merged /o | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot generate shell resource index.' }
    $dump = Join-Path $destination 'package-resources.xml'
    & $priTool dump /if $merged /of $dump /o | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot inspect package resource index.' }
    [xml]$map = Get-Content -LiteralPath $dump -Raw
    foreach ($key in 'App.xbf', 'MainWindow.xbf', 'KittyApp.png') {
        if (!$map.SelectSingleNode("//NamedResource[@name='$key']")) { throw "Missing package resource: $key" }
    }
    $layout = Join-Path $destination 'msix-files.map'
    $package = Join-Path $destination "$name.unsigned.msix"
    $lines = @('[Files]', ('"' + $manifest + '" "AppxManifest.xml"'))
    $lines += $files | ForEach-Object { '"' + $_.FullName + '" "' + [IO.Path]::GetRelativePath($publish, $_.FullName) + '"' }
    $lines += '"' + $merged + '" "resources.pri"'
    $lines += Get-ChildItem -LiteralPath $assetsDir -Recurse -File | ForEach-Object {
        '"' + $_.FullName + '" "' + [IO.Path]::GetRelativePath($priRoot, $_.FullName) + '"'
    }
    Set-Content -LiteralPath $layout -Value $lines -Encoding utf8BOM
    & $makeAppx.FullName pack /f $layout /p $package /nc
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed ($LASTEXITCODE)." }
    Write-Host "Unsigned development package only: $package"
}

$zip = Join-Path $destination "$name.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$zip.sha256" -Value ($hash + '  ' + [IO.Path]::GetFileName($zip)) -Encoding ascii
Write-Host "Portable ZIP: $zip"
Write-Host "SHA-256: $hash"
