# Morror

**Mirror Android or iPhone on Windows, or use Android as a native Windows second monitor over USB or Wi-Fi.**

Morror combines a Russian-language WPF desktop interface, [scrcpy 5.0.1](https://github.com/Genymobile/scrcpy/tree/v5.0.1) for Android-to-PC mirroring, and a native Android receiver for PC-to-Android display extension. The Windows scrcpy client includes Morror's fix for live video updates during window moves and resizes.

**Latest release: 0.9.7.** Both Windows packages include Android and iPhone mirroring, the native second-monitor APK, the video encoder and the signed virtual display driver.

[Published releases](https://github.com/Lisichkinoff/Morror/releases) · [Download 0.9.7 installer](https://github.com/Lisichkinoff/Morror/releases/download/v0.9.7/Morror-0.9.7-Setup-win64.exe) · [Download 0.9.7 portable ZIP](https://github.com/Lisichkinoff/Morror/releases/download/v0.9.7/Morror-0.9.7-win64.zip) · [Second-monitor guide](docs/second-screen.md)

## Features

| Android → Windows | Windows → Android |
| --- | --- |
| Screen, audio, mouse and keyboard control through scrcpy | A real extended Windows desktop through a signed virtual display driver |
| USB, Wi-Fi QR pairing and USB-to-Wi-Fi migration | USB or the same Android wireless-debugging QR pairing |
| Quality presets, native resolution and configurable FPS limits | Native Android MediaCodec receiver; no browser or WebView |
| Physical UHID keyboard with multilingual layouts | Automatic device-native resolution and aspect-preserving HD/FHD modes |
| Gallery, thumbnails, file transfer and clipboard actions | Multitouch input with a filter for touch-generated mouse movement |
| Tray controls, live pinning and connection logs | System audio through WASAPI loopback and Android AudioTrack |

The desktop UI uses Russian labels. On the home page, choose Android mirroring, iPhone mirroring, or an Android second monitor. File transfer is available from the sidebar.

## Screenshots

These screenshots are from Morror 0.9.1. Desktop screenshots use a simulated device and generated images, without personal files or clipboard contents.

### Connection dashboard

![Morror 0.9.1 connection dashboard with a demonstration Android device](docs/images/overview.png)

### Native second-monitor setup

Device-native resolution is selected by default. The included display component is installed once, and Morror installs its Android receiver on the selected authorized device.

![Native second-monitor settings with automatic device resolution](docs/images/second-monitor.png)

### Mirroring settings

![Mirroring quality, keyboard, audio and tray settings](docs/images/settings.png)

### Files and clipboard

![Android gallery and file-transfer controls with synthetic demonstration images](docs/images/files-and-clipboard.png)

### Android receiver

A real Pixel 8 displaying a **synthetic test pattern at 2400 × 1080**, with the image reaching both screen edges. This demonstrates the native receiver and aspect ratio, not a Windows desktop screenshot or a performance benchmark.

![Native Android receiver filling the Pixel 8 display at 2400 by 1080](docs/images/native-android.png)

## Requirements and installation

- **Windows:** Windows 10 version 1809 or later / Windows 11, x64, .NET Framework 4.8.
- **Android mirroring:** an authorized USB or wireless ADB connection. Android audio forwarding requires Android 11 or later; unlock Android 11 before starting.
- **Second monitor:** Android 8.0 or later, Android H.264 decoding, Windows Media Foundation, and the included signed Virtual Display Driver.
- **QR pairing:** Android 11 or later with Wireless debugging enabled.

The Windows installer runs per user. Windows asks for administrator approval to install the virtual display component, enable it for a second-screen session, or register a previously unsupported monitor resolution. Root access on Android is not required.

Run `dist/Morror-0.9.7/Morror.exe`, install `dist/Morror-0.9.7-Setup-win64.exe`, or extract the entire `dist/Morror-0.9.7-win64.zip`. Keep the runtime, QRCoder library and license files together.

Starting with 0.9.3, Morror checks GitHub Releases in the background on startup. The update notice shows up to three short highlights from the release notes before downloading. **Скачать** downloads and verifies the installer, applies the update in the current folder, and reopens Morror. **Позже** dismisses the notice until the next launch. To upgrade from 0.9.2 or earlier, exit the running app from its tray menu and install the current version manually once.

## Mirror iPhone on your PC

Open **iPhone** in the Morror sidebar and choose a connection in the main window. Once the first video frame arrives, Morror opens a separate window with video and audio. Drag the window's edges or corners to resize it. The window follows changes in phone orientation, and its title bar offers pinning, fullscreen, a clipboard screenshot and incoming FPS. Press **F11** or **Alt+F** for fullscreen and **Esc** to return.

- **USB** — Connect a data cable, unlock the iPhone and choose **Trust** when prompted. If this PC has not been configured for wired capture, click **Настроить USB в Windows**, select the phone in the driver utility and set up the per-device USB capture filter. Return to Morror, select the iPhone and click **Начать трансляцию**. If the stream stutters, stop it and try **Снизить нагрузку по USB**. This requests a compatibility mode that can reduce the source resolution. The USB driver utility may need an administrator, and downloads Apple USB support from Apple when needed. Compatibility depends on the device, iOS version and Windows driver policy.
- **Wi-Fi** — Connect the iPhone and PC to the same private network. Choose **Wi-Fi · AirPlay** and click **Запустить AirPlay**. Allow the receiver on private networks if Windows Firewall asks. On the iPhone, open **Control Center → Screen Mirroring** and choose **Morror**. Stop mirroring or close the Morror iPhone window to end the session.

If Morror is absent from Screen Mirroring, click **Настроить сеть AirPlay** in the iPhone section and approve the Windows administrator prompt. Morror updates the private-network TCP/UDP rules for its receiver and starts AirPlay again automatically. Set your trusted home network to **Private** in Windows, use the same router on both devices, and check VPN routing or guest-network client isolation. A running receiver alone does not confirm that the phone can discover it. Start mirroring from Control Center on the iPhone.

The iPhone section opens in AirPlay mode without USB scanning. Selecting USB performs lightweight device discovery. Native capture errors include their details to help diagnose driver or handshake failures.

The iPhone window uses [iPhoneMirror v1.8.3](https://github.com/RayrenSX/iPhoneMirror/tree/v1.8.3). [Apple's AirPlay instructions](https://support.apple.com/en-us/102661) explain how to find Screen Mirroring on the phone.

## Mirror Android on your PC

### USB

Enable **Developer options → USB debugging**, connect a data-capable cable, unlock the phone and authorize the PC. Select the device and start mirroring.

### Wi-Fi with a QR code

1. Put the PC and Android device on the same local network. The PC may use Ethernet.
2. In Morror, select Wi-Fi and **«Подключить по QR-коду»** (Connect by QR code).
3. On Android, open **Developer options → Wireless debugging → Pair device with QR code**.
4. Scan using Android's wireless-debugging scanner, finish pairing and start mirroring.

For manual pairing, use the IP address, pairing port and six-digit code from Android's pairing dialog. The connection port shown on the main Wireless debugging screen is a different port. If mDNS discovery is unavailable, enter that connection address after pairing; the pairing itself remains saved. IPv4 and bracketed IPv6 addresses are supported.

For older devices, connect and authorize USB first, then use **USB → Wi-Fi** in Morror. This enables legacy ADB TCP/IP on port 5555 until the phone restarts. Use a trusted network. Morror does not modify your router or firewall, and does not restart the shared ADB server.

Android-to-PC audio over Wi-Fi uses a 120 ms target buffer to absorb brief packet delays (USB keeps the engine default). This trades a little audio latency for fewer interruptions; video and controls do not receive an extra buffer. Severe network congestion can still cause interruptions.

### Quality, keyboard and tray controls

| Preset | Long edge | Capture limit | Video bitrate |
| --- | --- | --- | --- |
| Balanced, default | 1280 px | 60 FPS | 8 Mbps |
| Lower load | 720 px | 30 FPS | 4 Mbps |
| Sharp | 1920 px | 60 FPS | 16 Mbps |
| Smooth | 720 px | 60 FPS | 4 Mbps |

Settings also expose 2K, QHD, 4K, original resolution, higher FPS limits and an uncapped mode. While mirroring, Morror shows measured FPS alongside the configured limit. Actual frame rate depends on the device, encoder and connection. Higher limits increase load. Morror saves mirroring preferences as you change them and restores them at startup. Video quality applies on the next mirroring session.

The default `--keyboard=uhid` mode supports physical-keyboard layouts, including Russian and English. During mirroring, press **Alt+K** to configure Android's physical keyboard. Language switching is usually **Ctrl+Space**; Android layouts are independent of Windows layouts. A compatible SDK keyboard mode is available for devices that cannot use UHID.

Morror can hide to the tray after the mirror opens. Double-click its tray icon to restore settings. Stopping or losing the stream restores them automatically. The Android mirroring toolbar shows measured FPS and provides controls for pinning, fullscreen, screenshots and stopping the stream. If phone-screen power saving is enabled, **Alt+Shift+O** turns the Android screen back on.

After an unexpected interruption, reconnect the phone using the same connection and select **Возобновить** (Resume). Morror starts the Android stream with the previous settings. The second-monitor window offers the same action after it detaches the interrupted display.

## Use Android as a second monitor

1. Open **«Второй экран»** (Second screen) in the sidebar. Configure the connection in the main window.
2. Install the included display component once and approve the Windows prompt.
3. Connect by USB or QR-paired Wi-Fi and select the authorized device.
4. Keep **Auto · device-native resolution** selected and enable the monitor.
5. Morror installs the native Android receiver if it is missing or older than the bundled APK, then starts it. When the first frame arrives, you can move Windows applications onto the extended display.

No desktop browser, screen-sharing picker or Android WebView is used. The same bounded, authenticated TCP protocol runs through a session-owned ADB reverse tunnel for both USB and Wi-Fi.

### Full-screen resolution

Auto mode uses the effective Android panel dimensions in landscape orientation. For a Pixel 8, Windows and the video stream use **2400 × 1080**, rather than forcing a 16:9 desktop into a wider phone screen.

| Mode on a Pixel 8 | Windows monitor and video size |
| --- | --- |
| Auto / native | 2400 × 1080 |
| Full HD budget | 1920 × 864 |
| HD budget | 1280 × 576 |

A new size is added to the driver's configuration with a backup, preserving existing modes, GPU options and monitor counts. Windows may request administrator approval the first time; the virtual driver is refreshed without restarting physical graphics adapters.

### Touch and current limitations

Touch events are delivered to the virtual monitor through Windows touch APIs. Morror filters mouse-movement messages promoted from its touch input, while allowing ordinary physical mouse movement. Touch can still activate another Windows window and change keyboard focus, as on a normal touchscreen. This is not a separate Windows user session.

The current receiver uses landscape orientation. Pen pressure, tilt, palm rejection and automatic monitor rotation are not implemented. Protected video, elevated windows and applications with specialized input can have limitations. System audio is the PC's shared output mix, not per-window audio. Encoder selection prefers NVENC or hardware Media Foundation and falls back to software Media Foundation; actual latency and FPS depend on the PC.

See the [full second-monitor guide](docs/second-screen.md) for lifecycle details and the hardware-validation status.

## Files and clipboard

The Windows installer adds **Morror — на телефон** to File Explorer's **Send to** menu. Select files or folders, open the context menu and choose that entry. On Windows 11, **Show more options** opens the classic context menu. In Morror, confirm the Android recipient, choose a destination and select **Отправить** (Send). The sender supports authorized USB and Wi-Fi connections.

The gallery shows shared Android storage as thumbnails or as a list with file size and modification time. Search the current folder by name and sort by name, date or size. Use Ctrl or Shift to select files across pages, then save them to a folder on Windows or copy a single file into the clipboard.

Send files or whole folders from the gallery or drag them onto its window. Folder uploads preserve subfolders and empty directories. Morror remembers the selected Android destination per device. In automatic mode, individual photos go to `Pictures/Morror` and other files and folders go to `Download/Morror`. Morror preserves existing files when names collide and can open the last upload after Android media indexing succeeds.

The transfer status shows bytes copied, speed and an estimated remaining time when the total size is available. After a cancellation or failure, **Повторить оставшиеся** continues the queue from the first unfinished item. Transfers can run as long as data keeps moving. An idle transfer times out after about 45 seconds without progress.

Text clipboard synchronization is available during mirroring. Android image/URI clipboard data is not synchronized automatically, and uploading a picture does not paste it into an Android message. Private application storage and cloud-only files are outside the gallery's scope. The system clipboard is read for upload only after a user action.

## Build from source

Run in PowerShell from the repository root:

```powershell
./scripts/get-scrcpy.ps1
./scripts/get-qr-dependencies.ps1 -IncludeTests
./scripts/get-native-monitor-dependencies.ps1 -BuildTools
./scripts/build-android-monitor.ps1
./scripts/get-iphone-dependencies.ps1
./build.ps1 -Test
./scripts/test-second-screen.ps1
./scripts/get-installer-tools.ps1
./scripts/build-installer.ps1 -SkipBuild -Test
```

The desktop build uses the .NET Framework C# compiler; a separate .NET SDK is not required. Android builds use a pinned JDK and Android SDK without Gradle. Dependency archives are pinned by version and SHA-256. Toolchains and downloaded archives stay in ignored directories. The APK signing key is created locally under `tools/native-monitor`; preserve it for compatible APK updates and do not commit it.

Outputs go to `dist/Morror-<version>`. `build.ps1` accepts `-OutputDirectory`. The Android APK, native encoder, signed driver package and licenses are included in the Windows payload.

For each Windows release, bump `AppVersion.Number` in `src/AssemblyInfo.cs` and the assembly identity in `src/app.manifest`, then build the installer. Attach `Morror-<version>-Setup-win64.exe` to the stable GitHub release tagged `v<version>` in `Lisichkinoff/Morror`. The updater reads the asset size and SHA‑256 digest from the GitHub Releases API. Publish the release as latest after the installer finishes uploading.

Use a `## Что нового` or `## Highlights` section in the GitHub release description for the in-app summary. Keep it to one to three short, user-facing bullets. Morror shows a short excerpt when that section is absent.

## Validation

Automated checks cover ADB arguments and timeouts, pairing and device selection, connection migration, gallery/file-transfer limits, clipboard payloads, tray/window behavior, native H.264 packet boundaries, authenticated monitor sessions, resolution calculations and configuration backups. UI screenshots use test fixtures. Installer tests use isolated destinations and preserve unrelated files.

Hardware checks on a Pixel 8 over Wi-Fi verified the native Android decoder, 2400 × 1080 full-screen output and returning touch events. The installed Windows virtual monitor was switched to 2400 × 1080 at 60 Hz while preserving physical monitor dimensions, positions and primary selection. These checks do not establish universal device compatibility, sustained FPS, latency or USB-cable performance; see the guide for remaining validation.

The USB display hotfix also verifies a real Pixel 8 over USB: Windows CCD activates and resizes a detached virtual display while retaining exact physical timings, and the Android receiver displays an RGB fixture captured from that 1920 × 864 Windows desktop. Returning touch and monitor detachment passed. A short NVENC sample reported 51.8 FPS; extended-duration performance, end-to-end latency and system audio still require separate checks.

## Credits and licenses

Android-to-PC capture and control are provided by **scrcpy**, developed by **Genymobile** and **[Romain Vimont (rom1v)](https://github.com/rom1v)**. Morror builds the Windows client with its [live resize patch](scripts/scrcpy-windows-live-resize.patch) and bundles the server and libraries from the pinned release.

```text
Copyright (C) 2018 Genymobile
Copyright (C) 2018-2026 Romain Vimont
```

scrcpy uses the Apache License 2.0. Its [license](licenses/scrcpy-LICENSE.txt) is preserved in this repository and in the runtime. Native second-monitor support uses the MIT-licensed Virtual Display Driver and a separate LGPL FFmpeg executable. QRCoder is MIT-licensed. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and the bundled licenses for attribution, exact versions, hashes and source links.
