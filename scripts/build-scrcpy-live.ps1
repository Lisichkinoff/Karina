param([switch]$Download, [switch]$Test)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot
$stage = Join-Path $projectRoot 'tools\scrcpy-live'
$patch = Join-Path $PSScriptRoot 'scrcpy-windows-live-resize.patch'
$recordingPatch = Join-Path $PSScriptRoot 'scrcpy-recording.patch'
$privacyPatch = Join-Path $PSScriptRoot 'scrcpy-privacy.patch'
$screenOffPatch = Join-Path $PSScriptRoot 'scrcpy-screen-off.patch'
$mousePatch = Join-Path $PSScriptRoot 'scrcpy-mouse.patch'
$audioPatch = Join-Path $PSScriptRoot 'scrcpy-audio.patch'
$audioHeader = Join-Path $PSScriptRoot 'karina-audio.h'
$cameraPatch = Join-Path $PSScriptRoot 'scrcpy-camera.patch'
$cameraHeader = Join-Path $PSScriptRoot 'karina-camera.h'
$videoPatch = Join-Path $PSScriptRoot 'scrcpy-video.patch'
$sessionPatch = Join-Path $PSScriptRoot 'scrcpy-session.patch'
$videoHeader = Join-Path $PSScriptRoot 'karina-video.h'
$videoSource = Join-Path $PSScriptRoot 'karina-video.c'
$recordingSource = Join-Path $PSScriptRoot 'scrcpy-recording.c'
$recordingHeader = Join-Path $PSScriptRoot 'scrcpy-recording.h'
$output = Join-Path $stage 'scrcpy.exe'
$stamp = Join-Path $stage 'build.sha256'
$fingerprint = (Get-FileHash -LiteralPath $patch,$recordingPatch,$privacyPatch,$screenOffPatch,$mousePatch,$audioPatch,$audioHeader,$cameraPatch,$cameraHeader,$recordingSource,$recordingHeader,$videoPatch,$videoSource,$videoHeader,$sessionPatch,$PSCommandPath).Hash -join ''
if (!$Test -and (Test-Path -LiteralPath $output) -and (Test-Path -LiteralPath $stamp) -and
    ([IO.File]::ReadAllText($stamp) -eq $fingerprint)) {
    return $output
}

$runtime = Join-Path $projectRoot 'tools\scrcpy-win64-v5.0.1'
if (!(Test-Path -LiteralPath (Join-Path $runtime 'SDL3.dll'))) { throw 'Выполните scripts\get-scrcpy.ps1.' }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

function Get-PinnedArchive([string]$Name, [string]$Url, [string]$Hash) {
    $path = Join-Path $stage $Name
    if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path).Hash -ne $Hash) {
        if (!$Download) { throw "Нет проверенного архива $Name. Выполните scripts\get-scrcpy.ps1." }
        Write-Host "Загрузка $Name…"
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $path
        if ((Get-FileHash -LiteralPath $path).Hash -ne $Hash) { throw "Неверная контрольная сумма $Name." }
    }
    return $path
}

$toolchain = Join-Path $stage 'llvm-mingw-20260616-ucrt-x86_64'
$compiler = Join-Path $toolchain 'bin\x86_64-w64-mingw32-clang.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    $llvmName = 'llvm-mingw-20260616-ucrt-x86_64.zip'
    $llvm = Get-PinnedArchive $llvmName "https://github.com/mstorsjo/llvm-mingw/releases/download/20260616/$llvmName" 'b9b68a4d276e16fa25802aaba458e4638f64b3884c290aaccdc2d87083b6ca35'
    Expand-Archive -LiteralPath $llvm -DestinationPath $stage -Force
}

# Use the same headers as the DLLs in the pinned scrcpy release.
$dependencies = @(
    @{ Folder='ffmpeg-9.0.2'; File='ffmpeg-9.0.2.tar.xz'; Url='https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz'; Hash='8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e' },
    @{ Folder='SDL-release-3.4.18'; File='sdl-3.4.18.tar.gz'; Url='https://codeload.github.com/libsdl-org/SDL/tar.gz/refs/tags/release-3.4.18'; Hash='c4b08b950bd29d83caae0ab8d884298d27046a9d30700fb42841c50992665c90' },
    @{ Folder='libusb-1.0.30'; File='libusb-1.0.30.tar.gz'; Url='https://codeload.github.com/libusb/libusb/tar.gz/refs/tags/v1.0.30'; Hash='2ae28adb0bb9558c86135c4e1c11b320b0805461e207a64a6e520a114094bf07' }
)
foreach ($dependency in $dependencies) {
    if (!(Test-Path -LiteralPath (Join-Path $stage $dependency.Folder))) {
        $archive = Get-PinnedArchive $dependency.File $dependency.Url $dependency.Hash
        & tar.exe -xf $archive -C $stage
        if ($LASTEXITCODE -ne 0) { throw "Не удалось распаковать $archive." }
    }
}

$sourceZip = Get-PinnedArchive 'scrcpy-5.0.1.zip' 'https://codeload.github.com/Genymobile/scrcpy/zip/refs/tags/v5.0.1' '79cd9d6eaf874f41cbff081014ddc15a4e4a3e156c7b338dd199b3bcb701302d'
$sourceStage = Join-Path $stage 'client-source'
Expand-Archive -LiteralPath $sourceZip -DestinationPath $sourceStage -Force
$relativeSource = 'tools/scrcpy-live/client-source/scrcpy-5.0.1'
$source = Join-Path $projectRoot $relativeSource
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $patch $recordingPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить исправление scrcpy.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $privacyPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить паузу трансляции scrcpy.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $screenOffPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось добавить управление экраном телефона в scrcpy.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $mousePatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить исправление очереди мыши scrcpy.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $audioPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить настройки звука scrcpy.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $cameraPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить поддержку веб-камеры.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $videoPatch
if ($LASTEXITCODE -ne 0) { throw 'Не удалось применить обработку изображения.' }
& git.exe -C $projectRoot apply "--directory=$relativeSource" --whitespace=nowarn $sessionPatch
if ($LASTEXITCODE) { throw 'Не удалось добавить настройки активной трансляции.' }

$include = Join-Path $stage 'include'
$usbInclude = Join-Path $include 'libusb-1.0'
$avInclude = Join-Path $include 'libavutil'
New-Item -ItemType Directory -Force -Path $usbInclude,$avInclude | Out-Null
Copy-Item -LiteralPath (Join-Path $stage 'libusb-1.0.30\libusb\libusb.h') -Destination $usbInclude -Force
Set-Content -LiteralPath (Join-Path $avInclude 'avconfig.h') -Encoding ascii -Value @(
    '#define AV_HAVE_BIGENDIAN 0'
    '#define AV_HAVE_FAST_UNALIGNED 1'
)
Set-Content -LiteralPath (Join-Path $include 'config.h') -Encoding ascii -Value @(
    '#define SCRCPY_VERSION "5.0.1"'
    '#define PREFIX ""'
    '#define PORTABLE 1'
    '#define DEFAULT_LOCAL_PORT_RANGE_FIRST 27183'
    '#define DEFAULT_LOCAL_PORT_RANGE_LAST 27199'
    '#define HAVE_STRDUP 1'
    '#define HAVE_ASPRINTF 1'
    '#define HAVE_VASPRINTF 1'
    '#define HAVE_D3D11VA 1'
    '#define HAVE_USB 1'
)

$client = Join-Path $source 'app'
$meson = Get-Content -LiteralPath (Join-Path $client 'meson.build') -Raw
$common = [regex]::Match($meson, '(?s)\Asrc = \[(.*?)\]').Groups[1].Value
$sources = @([regex]::Matches($common, "'(src/[^']+\.c)'") | ForEach-Object { $_.Groups[1].Value })
if (!$sources) { throw 'Не удалось прочитать список исходников scrcpy.' }
$sources += @(
    $recordingSource
    $videoSource
    'src/util/command.c','src/sys/win/file.c','src/sys/win/process.c','src/interop/interop_d3d11va.c'
    'src/usb/aoa_hid.c','src/usb/gamepad_aoa.c','src/usb/keyboard_aoa.c','src/usb/mouse_aoa.c','src/usb/scrcpy_otg.c','src/usb/usb.c'
)
$resourceCompiler = Join-Path $toolchain 'bin\x86_64-w64-mingw32-windres.exe'
$resource = Join-Path $stage 'scrcpy-resource.o'
$temporary = Join-Path $stage 'scrcpy-building.exe'
$flags = @(
    '-std=c11','-O2','-DNDEBUG','-D_GNU_SOURCE','-D_POSIX_C_SOURCE=200809L','-D_XOPEN_SOURCE=700','-D_WIN32_WINNT=0x0600','-DWINVER=0x0600'
    '-Isrc','-I',$include,'-I',$PSScriptRoot,'-I',(Join-Path $stage 'ffmpeg-9.0.2'),'-I',(Join-Path $stage 'SDL-release-3.4.18\include')
)
$libraries = @(
    '-L',$runtime,'-l:avformat-63.dll','-l:avcodec-63.dll','-l:avutil-61.dll','-l:swresample-7.dll','-l:SDL3.dll','-l:libusb-1.0.dll','-lws2_32'
)
Push-Location -LiteralPath $client
try {
    & $resourceCompiler -i scrcpy-windows.rc -O coff -o $resource
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать ресурсы scrcpy.' }
    & $compiler @flags @sources $resource @libraries -o $temporary
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать клиент scrcpy.' }
    if ($Test) {
        $testExecutable = Join-Path $stage 'scrcpy-live-window-test.exe'
        $testSources = @($sources | Where-Object { $_ -ne 'src/main.c' }) + (Join-Path $projectRoot 'tests\ScrcpyLiveWindow.c')
        & $compiler @flags @testSources @libraries -o $testExecutable
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать проверку трансляции scrcpy.' }
        $start = [Diagnostics.ProcessStartInfo]::new($testExecutable)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.EnvironmentVariables['PATH'] = $runtime + ';' + $env:PATH
        $start.EnvironmentVariables['SCRCPY_ICON_DIR'] = $runtime
        $process = [Diagnostics.Process]::Start($start)
        try {
            $liveOutput = $process.StandardOutput.ReadToEndAsync()
            if (!$process.WaitForExit(15000)) {
                $process.Kill()
                throw 'Проверка окна трансляции не завершилась.'
            }
            $liveLog = $liveOutput.GetAwaiter().GetResult()
            Write-Host $liveLog
            if ($process.ExitCode -ne 0) { throw 'Проверка окна трансляции не прошла.' }
            if ([regex]::Matches($liveLog, '(?m)^INFO: KARINA_FIRST_FRAME\r?$').Count -ne 1) {
                throw 'Проигрыватель должен сообщить о первом кадре ровно один раз.'
            }
        } finally { $process.Dispose() }

        $recordingTest = Join-Path $stage 'scrcpy-recording-test.exe'
        $recordingTestSources = @($sources | Where-Object { $_ -ne 'src/main.c' }) + (Join-Path $projectRoot 'tests\ScrcpyRecording.c')
        & $compiler @flags @recordingTestSources @libraries -o $recordingTest
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать проверку записи scrcpy.' }
        $ffmpeg = Get-ChildItem -LiteralPath (Join-Path $projectRoot 'tools\native-monitor\ffmpeg') -Filter ffmpeg.exe -File -Recurse |
            Select-Object -First 1 -ExpandProperty FullName
        function Test-RecordingCodec([string]$codec, [string[]]$encoderOptions) {
            $sample = Join-Path $stage 'sr-recording-fixture.mp4'
            & $ffmpeg -v error -y -f lavfi -i testsrc2=size=128x72:rate=10 -f lavfi -i sine=sample_rate=48000 -t 2 @encoderOptions -g 5 -c:a libopus -ac 2 $sample
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать видео для проверки записи scrcpy.' }
            # scrcpy ships FFmpeg with muxers for recording and no MP4 input demuxer.
            # Use the full FFprobe to give the fixture the same packet inputs as a device.
            $ffprobe = Join-Path (Split-Path $ffmpeg) 'ffprobe.exe'
            $probe = & $ffprobe -v error -show_packets -show_streams -show_data -of json $sample
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать пакеты тестового видео.' }
            $fixture = ($probe -join "`n") | ConvertFrom-Json
            if ($fixture.streams[0].codec_name -ne $codec) { throw "Неверный кодек тестового видео для $codec." }
            $packetFile = Join-Path $stage 'sr-recording-fixture.bin'
            function Write-FixturePacket($writer, [byte]$stream, [byte]$flags, [long]$pts, [string]$dump) {
                $hex = ($dump -split "`n" | ForEach-Object {
                    if ($_ -match '^\s*[0-9a-f]{8}: (.+?)\s{2,}') { $Matches[1] -replace ' ','' }
                }) -join ''
                $bytes = New-Object byte[] ($hex.Length / 2)
                for ($offset = 0; $offset -lt $bytes.Length; $offset++) {
                    $bytes[$offset] = [Convert]::ToByte($hex.Substring($offset * 2, 2), 16)
                }
                $writer.Write($stream)
                $writer.Write($flags)
                $writer.Write($pts)
                $writer.Write([int]$bytes.Length)
                $writer.Write($bytes)
            }
            $writer = [IO.BinaryWriter]::new([IO.File]::Create($packetFile))
            try {
                foreach ($stream in $fixture.streams) {
                    if ($stream.codec_name -eq 'vp9') { continue }
                    Write-FixturePacket $writer $stream.index 0 ([long]::MinValue) $stream.extradata
                }
                foreach ($packet in $fixture.packets) {
                    $pts = [double]::Parse($packet.pts_time, [Globalization.CultureInfo]::InvariantCulture)
                    Write-FixturePacket $writer $packet.stream_index ([byte]($packet.flags.StartsWith('K'))) ([long]($pts * 1000000)) $packet.data
                }
            } finally { $writer.Dispose() }
            $prefix = Join-Path $stage ('Запись ' + [Guid]::NewGuid().ToString('N'))
            $testStart = [Diagnostics.ProcessStartInfo]::new($recordingTest)
            $testStart.UseShellExecute = $false
            $testStart.CreateNoWindow = $true
            $testStart.RedirectStandardOutput = $true
            $testStart.WorkingDirectory = $stage
            $testStart.Arguments = "sr-recording-fixture.bin $codec"
            $testStart.EnvironmentVariables['PATH'] = $runtime + ';' + $env:PATH
            $testStart.EnvironmentVariables['KARINA_RECORD_PREFIX'] = $prefix
            $recordProcess = [Diagnostics.Process]::Start($testStart)
            try {
                $recordOutput = $recordProcess.StandardOutput.ReadToEndAsync()
                if (!$recordProcess.WaitForExit(15000)) {
                    $recordProcess.Kill()
                    throw 'Проверка записи не завершилась.'
                }
                Write-Host ($recordOutput.GetAwaiter().GetResult())
                if ($recordProcess.ExitCode -ne 0) { throw "Проверка записи завершилась с кодом $($recordProcess.ExitCode)." }
                foreach ($index in 1,2) {
                    $file = "$prefix-$index.mp4"
                    & $ffmpeg -v error -xerror -i $file -map 0:v:0 -map 0:a:0 -f null NUL
                    if ($LASTEXITCODE -ne 0) { throw 'Не удалось декодировать сохранённую MP4-запись.' }
                    if ($index -eq 2) {
                        $seconds = & $ffprobe -v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 $file
                        if ($LASTEXITCODE -ne 0 -or [double]::Parse($seconds, [Globalization.CultureInfo]::InvariantCulture) -ge 1.15) {
                            throw 'MP4 содержит интервал паузы.'
                        }
                    }
                    Remove-Item -LiteralPath $file
                }
                Write-Host "PASS Two $codec MP4 recordings with decodable video and audio, including pause removal and shutdown finalization."
            } finally { $recordProcess.Dispose() }
        }
        Test-RecordingCodec 'h264' @('-c:v', 'libopenh264')
        Test-RecordingCodec 'av1' @('-c:v', 'libaom-av1', '-cpu-used', '8', '-lag-in-frames', '0')
        Test-RecordingCodec 'vp9' @('-c:v', 'libvpx-vp9', '-deadline', 'realtime', '-lag-in-frames', '0')
    }
} finally { Pop-Location }
Move-Item -LiteralPath $temporary -Destination $output -Force
[IO.File]::WriteAllText($stamp, $fingerprint)
return $output
