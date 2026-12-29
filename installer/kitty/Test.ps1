#requires -Version 7.2
<#
.SYNOPSIS
Run Kitty Drive + relevant upstream tests on Windows. No Google account or rclone is used.
.DESCRIPTION
The Windows tests register and unregister disposable Cloud Files roots under a new NTFS directory.
-Window checks the native application and tray callback. -MotionPreview also records WinUI frames.
-NoRestore uses previously restored package assets.
-NoBuild runs already compiled Release tests. For window checks, provide the Debug
publish directory in -PublishedWindow to run without compiling or publishing.
#>
[CmdletBinding()]
param(
    [switch] $Window, [switch] $MotionPreview, [switch] $NoRestore, [string] $TestDirectory,
    [switch] $NoBuild, [string] $PublishedWindow
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows is required.' }
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
if (-not $TestDirectory) { $TestDirectory = Join-Path $repo 'artifacts/acceptance' }
$session = [IO.Directory]::CreateDirectory((Join-Path $TestDirectory ([guid]::NewGuid().ToString('N')))).FullName
$classes = @(
    'Kitty', 'CloudNamespacePlanningTests', 'ConflictCopiesTests', 'DownloadVersionTests',
    'FetchPlaceholdersContractTest', 'FileVersionsTests', 'FolderPollScheduleTests', 'HoldsLocalFilesTests', 'ItemStatesTests',
    'KeptVersionsTests', 'LocalChangePlannerTests', 'LocalDeleteTests', 'ServerChangesTests',
    'ServerConnectionTests', 'ServerNamesTests', 'ShownFoldersTests', 'SqliteMetadataStoreTests',
    'SyncSchedulerTests', 'UnreportedRenamesTests', 'UnsettledConflictsTests', 'CfInteropLayoutTests',
    'CloudFilesCapabilityTests', 'DriveChangeTests', 'DriveIndicatorTests', 'DriveOverlapTests',
    'ItemsUnderWayTests', 'ListingTimesTests', 'ProblemsTests', 'TransferLogTests',
    'UploadRetriesTests'
)
$filter = ($classes | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
$restore = @()
if ($NoRestore) { $restore += '--no-restore' }
$testFlags = @($restore)
if ($NoBuild) { $testFlags += '--no-build' }
if ($NoBuild -and ($Window -or $MotionPreview) -and -not $PublishedWindow) {
    throw 'Specify the prebuilt Debug directory in -PublishedWindow when combining -NoBuild with window checks.'
}
$previousTests = $env:KITTY_TEST_HOME
$previousSmoke = $env:KITTY_SMOKE_DIR
try {
    $env:KITTY_TEST_HOME = $session
    $env:KITTY_SMOKE_DIR = $session
    Write-Host "Isolated acceptance run: $session"
    & dotnet test "$repo/OpenCfDrive.Tests" -c Release -m:1 --filter $filter --results-directory $session --logger trx @testFlags
    if ($LASTEXITCODE -ne 0) { throw "Test suite failed ($LASTEXITCODE)." }
    if (-not ($Window -or $MotionPreview)) { return }

    if ($PublishedWindow) {
        $publish = (Resolve-Path -LiteralPath $PublishedWindow).Path
    } else {
        $publish = Join-Path $session 'Debug'
        & dotnet publish "$repo/KittyDrive.WinUI" -c Debug -r win-x64 -m:1 --self-contained true -p:WindowsAppSDKSelfContained=true -o $publish @restore
        if ($LASTEXITCODE -ne 0) { throw "Debug publish failed ($LASTEXITCODE)." }
    }
    $options = @('--smoke-test', '--check-tray')
    if ($MotionPreview) { $options += '--motion-preview' }
    $process = Start-Process -FilePath "$publish/KittyDrive.WinUI.exe" -ArgumentList $options -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(420000)) { throw "Check the isolated test process $($process.Id)." }
    $test = Get-ChildItem -LiteralPath "$session/WindowTests" -Directory | Select-Object -First 1
    $log = Join-Path $test.FullName 'test.log'
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
    if ($process.ExitCode -ne 0) { throw "WinUI checks failed ($($process.ExitCode))." }
    if ($MotionPreview) {
        $frames = Join-Path $test.FullName 'motion/frames.ffconcat'
        if (-not (Test-Path -LiteralPath $frames)) {
            Write-Warning 'No animation frames recorded. Check Windows animation effects and the test log.'
        } elseif (Get-Command ffmpeg -ErrorAction SilentlyContinue) {
            & ffmpeg -nostdin -v error -f concat -safe 1 -i $frames -an -vf 'fps=25,pad=ceil(iw/2)*2:ceil(ih/2)*2' -c:v libx264 -threads 4 -crf 15 -pix_fmt yuv420p -movflags '+faststart' "$session/Kitty-Drive-preview.mp4"
            if ($LASTEXITCODE -ne 0) { throw "Encoding failed ($LASTEXITCODE)." }
        } else { Write-Host "ffmpeg not found. Use the frame list at $frames" }
    }
}
finally {
    $env:KITTY_TEST_HOME = $previousTests
    $env:KITTY_SMOKE_DIR = $previousSmoke
}
