param([switch]$Test, [string]$OutputDirectory, [string]$AndroidApk,
    [ValidateSet('IPhone','IPhoneProcess','Core','Devices','Tray','Desktop','ToolbarInput','Pairing','Transfer','SecondScreen','Installer')]
    [string[]]$TestSuite, [ValidateSet('Full','Startup','SwitchCycles')][string]$DesktopScenario = 'Full')
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$framework = Split-Path $compiler
$version = & (Join-Path $projectRoot 'scripts\get-app-version.ps1')
if (!$OutputDirectory) { $OutputDirectory = 'dist\Karina-' + $version }
$output = if ([System.IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $projectRoot $OutputDirectory }
if (!(Test-Path -LiteralPath $compiler)) { throw 'Нужен .NET Framework 4.8 (встроен в Windows 10/11).' }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$references = @('System.dll','System.Core.dll','System.Xaml.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Web.dll','System.Web.Extensions.dll','Microsoft.CSharp.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$qrLibrary = Join-Path $projectRoot 'tools\qrcoder-1.8.1\lib\net40\QRCoder.dll'
if (!(Test-Path -LiteralPath $qrLibrary)) { throw 'Сначала выполните scripts\get-qr-dependencies.ps1.' }
$references += '/reference:' + $qrLibrary
$localization = @('Localization.cs','EnglishStrings.cs') | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$localizedWindows = @('LocalizedXaml.cs','StreamSettings.cs','ScreenshotEditor.cs','ClipboardData.cs') | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources = @('Core.cs','App.cs','TrayController.cs','WirelessPairing.cs','QrPairingDialog.cs','MirrorWindow.cs','DeviceCapabilities.cs','FileTransfer.cs','ClipboardTransfer.cs','TransferPage.cs','SecondScreenProtocol.cs','MonitorResolution.cs','ScreenTouchInjection.cs','NativeMonitor.cs','DisplayTopology.cs','VirtualMonitorDriver.cs','WasapiMonitorAudio.cs','AndroidMonitorClient.cs','SecondScreenDialog.cs','AssemblyInfo.cs') | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += 'AppUpdate.cs','MonitorCapture.cs','MonitorOptions.cs','MonitorInput.cs','MonitorApkDownload.cs','MonitorApkFirewall.cs','SendFilesDialog.cs','WindowFrame.cs','MirrorToolbar.cs','MirrorRecording.cs','MirrorSession.cs','RecordingLibrary.cs','TransferQueue.cs','TransferFolderDialog.cs','AndroidShareReceiver.cs','TransferHistory.cs' | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += $localization + $localizedWindows
$sources += Join-Path $projectRoot 'src\StreamDiagnostics.cs'
$sources += Join-Path $projectRoot 'src\VideoQuality.cs'
$sources += Join-Path $projectRoot 'src\LiveSettings.cs'
$sources += Join-Path $projectRoot 'src\AndroidTools.cs'
$sources += Join-Path $projectRoot 'src\AdbPairing.cs'
$sources += 'DeviceManager.cs','DeviceConnections.cs' | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += Join-Path $projectRoot 'src\PhotoSync.cs'
$sources += 'FileManager.cs','TransferStream.cs','FolderSync.cs','FileWorkspace.cs','GalleryPanel.cs' | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += 'PhotoViewer.cs','PhotoImages.cs' | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += Join-Path $projectRoot 'src\VideoStream.cs'
$sources += 'QrFileReceiver.cs','QrFileDialog.cs','QrFileProtocol.cs','QrIncomingBatch.cs' | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$iphoneShared = @('IPhoneMirrorDialog.cs','IPhoneStreamWindow.cs','IPhoneMirrorEngine.cs','IPhoneNetwork.cs') | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$sources += $iphoneShared
$iphoneWindows = @('IPhoneWindow.xaml','IPhonePage.xaml','IPhoneStreamWindow.xaml','ScreenshotEditor.xaml') | ForEach-Object { '/resource:' + (Join-Path $projectRoot ('src\' + $_)) + ',' + $_ }
$resources = @('MainWindow.xaml','QrWindow.xaml','TransferPage.xaml','SecondScreenWindow.xaml','SecondScreenPage.xaml','SendFilesWindow.xaml','MirrorToolbar.xaml','TransferFolderWindow.xaml','TransferFolderPage.xaml','RecordingLibrary.xaml') | ForEach-Object { '/resource:' + (Join-Path $projectRoot ('src\' + $_)) + ',' + $_ }
$resources += $iphoneWindows
$resources += '/resource:' + (Join-Path $projectRoot 'src\QrFileWindow.xaml') + ',QrFileWindow.xaml'
$resources += '/resource:' + (Join-Path $projectRoot 'src\PhotoViewer.xaml') + ',PhotoViewer.xaml'
$thumbnail = & (Join-Path $projectRoot 'scripts\build-video-thumbnail.ps1')
$resources += '/resource:' + $thumbnail + ',VideoThumbnail.zip'
$releaseHighlights = Join-Path $projectRoot "docs\releases\$version-app.json"
if (Test-Path -LiteralPath $releaseHighlights) { $resources += '/resource:' + $releaseHighlights + ',ReleaseHighlights.json' }
$icon = Join-Path $projectRoot 'assets\karina.ico'
$mirrorIcon = Join-Path $projectRoot 'assets\karina.png'
if (!(Test-Path -LiteralPath $icon) -or !(Test-Path -LiteralPath $mirrorIcon)) { & (Join-Path $projectRoot 'scripts\build-icon.ps1') }
$iconResource = '/resource:' + $icon + ',Karina.ico'
$resources += $iconResource
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /utf8output ("/out:" + (Join-Path $output 'Karina.exe')) ("/win32icon:" + $icon) $resources ("/win32manifest:" + (Join-Path $projectRoot 'src\app.manifest')) $references $sources
if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции Karina.' }
$engine = Join-Path $projectRoot 'tools\scrcpy-win64-v5.0.1'
if (!(Test-Path -LiteralPath (Join-Path $engine 'scrcpy.exe'))) { throw 'Сначала выполните scripts\get-scrcpy.ps1.' }
$liveEngine = & (Join-Path $projectRoot 'scripts\build-scrcpy-live.ps1')
$liveServer = & (Join-Path $projectRoot 'scripts\build-scrcpy-server.ps1') -Test:$Test
$runtime = Join-Path $output 'runtime'
New-Item -ItemType Directory -Force -Path $runtime | Out-Null
$nativeTools = Join-Path $projectRoot 'tools\native-monitor'
$iphoneSource = Join-Path $projectRoot 'tools\iphone-mirror-1.8.3'
if (!(Test-Path -LiteralPath (Join-Path $iphoneSource 'iPhoneMirror.Core.dll'))) { throw 'Сначала выполните scripts\get-iphone-dependencies.ps1.' }
$iphoneRuntime = Join-Path $runtime 'iphone'
New-Item -ItemType Directory -Path $iphoneRuntime -Force | Out-Null
Copy-Item -Path (Join-Path $iphoneSource '*') -Destination $iphoneRuntime -Recurse -Force
$iphoneSources = @('IPhoneApp.cs','WindowFrame.cs','AssemblyInfo.cs') | ForEach-Object { Join-Path $projectRoot ('src\' + $_) }
$iphoneSources += $iphoneShared + $localization + $localizedWindows
$iphoneTheme = '/resource:' + (Join-Path $projectRoot 'src\MainWindow.xaml') + ',MainWindow.xaml'
& $compiler /nologo /target:winexe /platform:x64 /main:Karina.IPhoneApp /optimize+ /utf8output ("/out:" + (Join-Path $iphoneRuntime 'Karina.iPhone.exe')) ("/win32icon:" + $icon) $iphoneTheme $iphoneWindows $iconResource ("/win32manifest:" + (Join-Path $projectRoot 'src\app.manifest')) $references $iphoneSources
if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции компонента iPhone.' }
$nativeApk = if ($AndroidApk) { (Resolve-Path -LiteralPath $AndroidApk).Path } else { Join-Path $nativeTools 'Karina.apk' }
$nativeEncoder = Get-ChildItem -LiteralPath (Join-Path $nativeTools 'ffmpeg') -Filter ffmpeg.exe -Recurse -File | Select-Object -First 1 -ExpandProperty FullName
if (!(Test-Path -LiteralPath $nativeApk) -or !$nativeEncoder) { throw 'Выполните scripts\get-native-monitor-dependencies.ps1 -BuildTools и scripts\build-android-monitor.ps1.' }
$aapt = Get-ChildItem -LiteralPath (Join-Path $nativeTools 'android-tools') -Filter aapt2.exe -Recurse -File | Select-Object -First 1 -ExpandProperty FullName
if (!$aapt) { throw 'Для чтения версии APK нужны Android Build Tools. Выполните scripts\get-native-monitor-dependencies.ps1 -BuildTools.' }
Push-Location -LiteralPath (Split-Path $nativeApk)
try {
    $apkInfo = & $aapt dump badging (Split-Path $nativeApk -Leaf)
    if ($LASTEXITCODE -ne 0 -or $apkInfo[0] -notmatch "^package: name='ru\.morror\.monitor' versionCode='([1-9][0-9]*)'") {
        throw 'Не удалось прочитать версию Karina.apk.'
    }
    $apkVersion = $Matches[1]
} finally { Pop-Location }
Copy-Item -LiteralPath $nativeApk -Destination (Join-Path $runtime 'Karina.apk') -Force
[IO.File]::WriteAllText((Join-Path $runtime 'Karina.version'), $apkVersion)
Copy-Item -LiteralPath $nativeEncoder -Destination (Join-Path $runtime 'ffmpeg.exe') -Force
Copy-Item -LiteralPath (Join-Path (Split-Path $nativeEncoder) 'ffplay.exe') -Destination (Join-Path $runtime 'ffplay.exe') -Force
$driverRuntime = Join-Path $runtime 'monitor-driver'
New-Item -ItemType Directory -Force -Path $driverRuntime | Out-Null
Copy-Item -LiteralPath (Join-Path $nativeTools 'driver\VirtualDisplayDriver\MttVDD.inf'),(Join-Path $nativeTools 'driver\VirtualDisplayDriver\MttVDD.dll'),(Join-Path $nativeTools 'driver\VirtualDisplayDriver\mttvdd.cat'),(Join-Path $nativeTools 'driver\VirtualDisplayDriver\vdd_settings.xml') -Destination $driverRuntime -Force
Get-ChildItem -LiteralPath $engine -File | Where-Object {
    $_.Name -notin @('scrcpy.exe','scrcpy.png') -and $_.Extension -in @('.exe','.dll','.txt','.png')
} | ForEach-Object {
    $destination = Join-Path $runtime $_.Name
    # ADB may be serving this or another app: do not overwrite identical running components.
    if (!(Test-Path -LiteralPath $destination) -or (Get-FileHash -LiteralPath $_.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        Copy-Item -LiteralPath $_.FullName -Destination $destination -Force
    }
}
# scrcpy loads its window icon separately from the Karina executable.
Copy-Item -LiteralPath $liveServer -Destination (Join-Path $runtime 'scrcpy-server') -Force
Copy-Item -LiteralPath $mirrorIcon -Destination (Join-Path $runtime 'scrcpy.png') -Force
$brandingDir = Join-Path (Join-Path $projectRoot 'test-output') ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $brandingDir | Out-Null
try {
    $iconTool = Join-Path $brandingDir 'SetScrcpyIcon.exe'
    $brandedEngine = Join-Path $brandingDir 'scrcpy.exe'
    & $compiler /nologo /target:exe ("/out:" + $iconTool) (Join-Path $projectRoot 'scripts\SetScrcpyIcon.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать замену значка scrcpy.' }
    Copy-Item -LiteralPath $liveEngine -Destination $brandedEngine
    & $iconTool $brandedEngine $icon
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось заменить значок scrcpy.' }
    $destination = Join-Path $runtime 'scrcpy.exe'
    if (!(Test-Path -LiteralPath $destination) -or (Get-FileHash -LiteralPath $brandedEngine).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        Copy-Item -LiteralPath $brandedEngine -Destination $destination -Force
    }
} finally {
    Remove-Item -LiteralPath (Join-Path $brandingDir 'SetScrcpyIcon.exe'),(Join-Path $brandingDir 'scrcpy.exe') -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $brandingDir -ErrorAction SilentlyContinue
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md'),(Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\second-screen.md') -Destination (Join-Path $output 'SECOND-SCREEN.md') -Force
$publicDocs = New-Item -ItemType Directory -Force -Path (Join-Path $output 'docs')
foreach ($item in 'images','releases','second-screen.md') {
    Copy-Item -LiteralPath (Join-Path $projectRoot "docs\$item") -Destination $publicDocs.FullName -Recurse -Force
}
$licenses = Join-Path $output 'licenses'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses\scrcpy-LICENSE.txt') -Destination $licenses -Force
$scrcpyChanges = 'scrcpy-windows-live-resize.patch','scrcpy-recording.patch','scrcpy-privacy.patch','scrcpy-screen-off.patch','scrcpy-mouse.patch','scrcpy-recording.c','scrcpy-recording.h','scrcpy-audio.patch','karina-audio.h','scrcpy-adaptive.patch','AdaptiveBitrate.java','scrcpy-camera.patch','karina-camera.h' |
    ForEach-Object { Join-Path $projectRoot ('scripts\' + $_) }
Copy-Item -LiteralPath $scrcpyChanges -Destination $licenses -Force
foreach ($change in 'karina-video.h','karina-video.c','scrcpy-video.patch','scrcpy-session.patch','scrcpy-rate.patch','LayoutMatcher.java','KeyboardLayoutSync.java') {
    Copy-Item -LiteralPath (Join-Path $projectRoot "scripts\$change") -Destination $licenses -Force
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses\VDD-LICENSE.txt'),(Join-Path $projectRoot 'licenses\FFmpeg-LICENSE.txt'),(Join-Path $projectRoot 'licenses\FFmpeg-GPLv3.txt') -Destination $licenses -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses\ZXing-LICENSE.txt'),(Join-Path $projectRoot 'licenses\ZXing-NOTICE.txt') -Destination $licenses -Force
Copy-Item -LiteralPath $qrLibrary -Destination $output -Force
Copy-Item -LiteralPath $icon -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'tools\qrcoder-1.8.1\LICENSE.txt') -Destination (Join-Path $output 'LICENSE-QRCoder.txt') -Force
if ($Test -or $TestSuite) {
    $testOutput = Join-Path $projectRoot 'test-output'
    New-Item -ItemType Directory -Force -Path $testOutput | Out-Null
    $failures = [Collections.Generic.List[string]]::new()
    function Invoke-KarinaTestSuite([string]$Name, [scriptblock]$Run) {
        if ($TestSuite -and $Name -notin $TestSuite) { return }
        Write-Host "=== $Name ==="
        try {
            & $Run
            Write-Host "PASS $Name"
        } catch {
            $failures.Add($Name)
            Write-Warning "FAIL $Name - $_"
        }
    }

    function Initialize-KarinaFixture([switch]$WithDecoder) {
        $fakeRuntime = Join-Path $testOutput 'FakeRuntime'
        New-Item -ItemType Directory -Force -Path $fakeRuntime | Out-Null
        $fakeAdb = Join-Path $fakeRuntime 'adb.exe'
        & $compiler /nologo /target:exe /platform:x64 /utf8output ("/out:" + $fakeAdb) $references (Join-Path $projectRoot 'tests\FakeDevice.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции тестового устройства.' }
        Copy-Item -LiteralPath $fakeAdb -Destination (Join-Path $fakeRuntime 'scrcpy.exe') -Force
        Copy-Item -LiteralPath $fakeAdb -Destination (Join-Path $fakeRuntime 'ffplay.exe') -Force
        Set-Content -LiteralPath (Join-Path $fakeRuntime 'scrcpy-server') -Value 'Test fixture only'
        Copy-Item -LiteralPath $qrLibrary -Destination $testOutput -Force
        if (!$WithDecoder) { return }
        if (!(Test-Path -LiteralPath $decoderLibrary)) { throw 'Для проверок QR выполните scripts\get-qr-dependencies.ps1 -IncludeTests.' }
        Copy-Item -LiteralPath $decoderLibrary -Destination $testOutput -Force
    }
    $decoderLibrary = Join-Path $projectRoot 'tools\zxing-0.16.11\lib\net40\zxing.dll'
    Invoke-KarinaTestSuite 'IPhone' {
        $iphoneTestExe = Join-Path $testOutput 'Karina.IPhoneTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /main:IPhoneTests /utf8output ("/out:" + $iphoneTestExe) $iphoneTheme $iphoneWindows $iconResource $references $iphoneSources (Join-Path $projectRoot 'tests\IPhoneTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок iPhone.' }
        & $iphoneTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки iPhone завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'IPhoneProcess' {
        $iphoneProcessTestExe = Join-Path $testOutput 'Karina.IPhoneProcessTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /utf8output ("/out:" + $iphoneProcessTestExe) (Join-Path $projectRoot 'tests\IPhoneProcessTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок процесса iPhone.' }
        & $iphoneProcessTestExe (Join-Path $iphoneRuntime 'Karina.iPhone.exe')
        if ($LASTEXITCODE -ne 0) { throw 'Проверки процесса iPhone завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'Core' {
        $testExe = Join-Path $testOutput 'Karina.Tests.exe'
        & $compiler /nologo /target:exe /platform:x64 /utf8output ("/out:" + $testExe) /reference:System.dll /reference:System.Core.dll $localization (Join-Path $projectRoot 'src\Core.cs') (Join-Path $projectRoot 'tests\CoreTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок.' }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'Devices' {
        $deviceTestExe = Join-Path $testOutput 'Karina.DeviceTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /utf8output ("/out:" + $deviceTestExe) /reference:System.dll /reference:System.Core.dll $localization (Join-Path $projectRoot 'src\Core.cs') (Join-Path $projectRoot 'src\DeviceCapabilities.cs') (Join-Path $projectRoot 'tests\DeviceTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок устройств.' }
        & $deviceTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки устройств завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'Tray' {
        $trayTestExe = Join-Path $testOutput 'Karina.TrayTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /utf8output ("/out:" + $trayTestExe) $iconResource /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll $localization (Join-Path $projectRoot 'src\TrayController.cs') (Join-Path $projectRoot 'tests\TrayTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок трея.' }
        & $trayTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки трея завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'ToolbarInput' {
        $inputTestExe = Join-Path $testOutput 'Karina.ToolbarInputTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /main:ToolbarInputTests /utf8output ("/out:" + $inputTestExe) $resources $references $sources (Join-Path $projectRoot 'tests\ToolbarInputTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок ввода.' }
        & $inputTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Не прошла проверка ввода на панели.' }
    }
    Invoke-KarinaTestSuite 'Desktop' {
        Initialize-KarinaFixture -WithDecoder
        $desktopTestExe = Join-Path $testOutput 'Karina.DesktopTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /main:DesktopTests /utf8output ("/out:" + $desktopTestExe) $resources $references ("/reference:" + $decoderLibrary) $sources (Join-Path $projectRoot 'tests\DesktopTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок окна.' }
        if ($DesktopScenario -eq 'Startup') { & $desktopTestExe --startup }
        elseif ($DesktopScenario -eq 'SwitchCycles') { & $desktopTestExe --switch-cycles }
        else { & $desktopTestExe }
        if ($LASTEXITCODE -ne 0) { throw 'Проверки окна завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'Pairing' {
        $testOutput = Join-Path $testOutput 'Pairing'
        New-Item -ItemType Directory -Force -Path $testOutput | Out-Null
        Copy-Item -LiteralPath $qrLibrary,$decoderLibrary -Destination $testOutput -Force
        $pairingTestExe = Join-Path $testOutput 'Karina.PairingTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /main:PairingTests /utf8output ("/out:" + $pairingTestExe) $resources $references ("/reference:" + $decoderLibrary) $sources (Join-Path $projectRoot 'tests\PairingTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок QR.' }
        & $pairingTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки QR завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'Transfer' {
        $testOutput = Join-Path $testOutput 'Transfer'
        Initialize-KarinaFixture
        $transferTestExe = Join-Path $testOutput 'Karina.TransferTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /main:TransferTests /utf8output ("/out:" + $transferTestExe) $resources $references $sources (Join-Path $projectRoot 'tests\TransferTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок передачи файлов.' }
        & $transferTestExe
        if ($LASTEXITCODE -ne 0) { throw 'Проверки передачи файлов завершились с ошибкой.' }
    }
    Invoke-KarinaTestSuite 'SecondScreen' {
        & (Join-Path $projectRoot 'scripts\test-second-screen.ps1')
    }
    Invoke-KarinaTestSuite 'Installer' {
        & (Join-Path $projectRoot 'scripts\build-installer.ps1') -SkipBuild -Test -PayloadDirectory $output -OutputDirectory (Join-Path $testOutput 'setup')
    }
    if ($failures.Count) { throw ("Не прошли проверки: " + ($failures -join ', ')) }
}
Write-Host "Готово: $output\Karina.exe"
