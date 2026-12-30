# Second Monitor 2.0

Android can extend the desktop or mirror your primary Windows display over USB or Wi-Fi. Both applications are version 0.17.1. Select **Mirror the primary display** to stream the entire primary screen, including personal content. This mode preserves its proportions and skips the virtual driver and Windows scaling controls.

## Quick start

1. Open **«Второй экран»** (Second screen) in Karina.
2. Install the included virtual display component once and approve the Windows administrator prompt. Karina verifies the driver files and the Windows-trusted catalog signature before using SetupAPI/NewDev to install the unmodified driver package. Test signing and third-party root certificates are not enabled.
3. Connect and authorize Android by USB or Wi-Fi, select the device and enable the second monitor.
4. Karina installs its APK if the receiver is missing or older than the bundled version. It starts the receiver once the Windows display is ready. Some Android vendors require a separate setting that allows installation through USB debugging.
5. Once the first frame appears, move a Windows application onto the virtual monitor at the selected position. A temporary **2** on the desktop helps distinguish an empty workspace from a black video surface.

Choose an edge or enter the tablet’s top-left X and Y in Windows desktop pixels. Negative positions work. The edges must touch without overlap. If the right side is occupied, the default position is beyond the rightmost display. Use **Identify displays** to show Karina’s numbers. Settings take effect on start. **Apply** restarts an active stream after layout, scale or orientation changes. Automatic rotation can require another driver mode. Windows scaling uses optional per-source DPI queries for the virtual display only. Leave it at the current setting on systems that decline these queries.

If you see a black screen, stop the stream and select **Compatibility mode for a black screen**. This switches to GDI capture, TextureView rendering and standard decoder latency. Try HD 30 Hz and use Identify to check for a visible desktop. The app fits the picture inside the available Android window, including landscape cutout areas when permitted. A different aspect ratio or a system-enforced safe area can leave margins.

After short Wi-Fi interruptions Karina can recover twice per session. It checks the device serial before accepting a new wireless transport. If no serial is available, only the original ADB connection is eligible. If recovery fails, reconnect the device using the same connection and select **«Возобновить»** (Resume) to restart with the previous settings.

Once Windows sends the first video packet, Karina tracks progress using the Android MediaCodec render callback counter. Five seconds without progress produces a warning. After ten seconds Karina closes the stalled session, detaches the display and offers **Retry · HD 30 FPS** on the same connection. Selecting that option enables compatibility mode, uses a 1280-pixel long-edge budget and keeps the touch and audio preferences. The regular start button still uses the selected settings.

Open **«Скачать Karina на Android по QR-коду»** in the **«Второй экран»** section of the main window. Select an authorized Android device connected by USB or wireless debugging. Karina transfers the bundled APK through that connection. Scan the download QR with the camera on the selected phone or click **«Установить на подключённый Android»** to install it from Windows.

To download before pairing, select your PC's address on the same local network as your phone. If Windows Firewall blocks the connection, **«Разрешить скачивание в Windows»** requests a temporary rule scoped to the current app, address, port and local subnet. Scan the download code with the Android camera, open the APK and confirm installation. The code expires after five minutes or when you close the section.

Requirements: Windows 10/11 x64, .NET Framework 4.8, Windows Media Foundation, Android 8.0+ and H.264 decoding through Android MediaCodec. The display component and the first registration of a previously unsupported display size require administrator approval. Root access on Android is not required.

The receiver's Disconnect button hides after three seconds to avoid covering Windows controls. On a letterboxed view, touching an empty margin reveals it again. Android's normal Back gesture also closes the receiver.

## Device-native full-screen resolution

**Auto · device-native resolution** is the default. Karina reads the effective Android display size, including any system resolution override, and uses the dimensions for the selected orientation for both the Windows virtual monitor and the video stream. A Pixel 8 therefore uses **2400 × 1080**, instead of a fixed 1920 × 1080 desktop with a different aspect ratio.

HD and Full HD are long-edge budgets, not forced 16:9 modes:

| Pixel 8 setting | Monitor and stream |
| --- | --- |
| Auto | 2400 × 1080 |
| Full HD | 1920 × 864 |
| HD | 1280 × 576 |

The image keeps the device's aspect ratio and touch coordinates cover the same Windows monitor. If the native size cannot be decoded, encoded or transmitted, Auto also tries the Full HD and HD budgets. Rare odd dimensions are rounded to even values required by H.264 YUV420.

Karina reads the current Windows display mode directly in physical pixels on each check. It does not rely on the Windows Forms screen cache, which can retain a previous device's dimensions after a mode change.

If the driver does not advertise the requested size and refresh rate, Karina requests Windows administrator approval, adds that mode to `vdd_settings.xml`, retains a backup and refreshes only the MttVDD device. Existing resolutions, GPU settings, comments, monitor counts and other options are preserved. Physical graphics adapters are not restarted. Subsequent connections using an already supported mode do not need that registration step. Cancelling the prompt stops setup with an explanation instead of silently substituting a different aspect ratio.

The USB display hotfix enables, resizes and detaches the selected virtual path through Windows CCD (`SetDisplayConfig`). A legacy `ChangeDisplaySettingsEx` activation failed on an otherwise healthy detached MttVDD display. CCD preserves the supplied physical paths and exact target timings, including fractional refresh rates, and asks Windows to resolve only the virtual target's timing. It validates the requested configuration before applying it and reports the numeric Windows error on failure.

## USB

Enable USB debugging, connect a data-capable cable, unlock Android and authorize the PC. Select USB in the second-monitor dialog and choose the wired device.

Video, audio and touch share a session-owned `adb reverse --no-rebind tcp:<port> tcp:<port>` tunnel. Wi-Fi is not required for local transmission. Karina does not replace another tool's forwarding rule or restart the shared ADB server.

## Wi-Fi and QR pairing

Select Wi-Fi and **«Беспроводная отладка · QR или код»**. On Android 11+, open **Developer options → Wireless debugging → Pair device with QR code**, then scan from that screen. The regular camera may interpret this pairing QR as a Wi-Fi network. Select a previously authorized wireless device directly from the device list. If discovery fails, expand **«Подключиться по коду или IP:порту»**. The Android pairing window displays the six-digit code and pairing address. The main Wireless debugging screen displays the address used to connect after pairing.

After pairing, Karina installs and starts the receiver through ADB. The native stream travels over an ADB reverse tunnel through the authorized connection. Modern Android QR/TLS pairing provides the wireless-debugging transport encryption; no cloud relay or public HTTP server is used. Legacy `adb tcpip` connections should be used only on trusted networks.

## Touch and the mouse cursor

Windows receives native `InjectTouchInput` contacts in the virtual monitor's coordinates. Windows can also promote touch into mouse messages. While its injected contacts are active, Karina suppresses only touch-generated mouse movement on its virtual monitor. Physical mouse events and other mouse sources continue through the normal input chain. It does not continually warp the cursor back with `SetCursorPos`.

Touch can activate another Windows window and change keyboard focus, as on a normal touchscreen. The receiver does not create an independent Windows user session. Protected or elevated windows, DRM video and specialized input applications can impose restrictions.

Windows applications interpret native multitouch, pinch, scrolling and press-and-hold gestures. Trackpad mode instead moves the shared PC pointer. Tap to click, hold for 550 ms and release for a right click, or scroll with two fingers.

Experimental pen mode uses Windows synthetic pen input. Pressure, tilt, hover, barrel and eraser depend on Android tool events and Windows Ink support. The receiver cancels finger contacts near detected pen events and briefly suppresses new touches. This heuristic can suppress intentional touches and cannot identify every palm.

## Recovering from capture and encoder errors

If FFmpeg stops or supplies no frames for five seconds, Karina keeps the display and the authenticated tunnel open. It restarts video using GDI with the current encoder, then tries a lower supported frame rate and software encoding if needed. The virtual display retains its resolution, position and refresh rate. Audio and input continue through the existing connection. Android resets just its decoder and receives fresh H.264 headers and a keyframe. A render callback for a new frame confirms recovery.

The **Log** shows the capture method, encoder, stream rate, FFmpeg diagnostics and recovery steps. Long error output is bounded, keeping the opening and closing lines. If the recovery options run out, Karina closes the session and offers a compatible HD 30 FPS retry. A changed desktop layout, a lost connection, the Stop button and a stalled Android decoder follow their own cleanup paths.

## Video, audio and teardown

The Windows host captures the virtual display directly and encodes H.264 using a separate LGPL FFmpeg process. Automatic selection tries NVENC, AMD AMF, Intel Quick Sync, hardware or software Media Foundation and OpenH264. A named DXGI device uses a D3D11 upload on that adapter. Manual encoder choices stay explicit. Karina probes the selected Android panel and AVC decoder, sends a 512 KiB sample to measure link capacity, and tests FFmpeg at the intended size. Rates above 60 Hz also require a timed synthetic encode. Windows must advertise the virtual mode and confirm its position, size and refresh after activation. Auto is capped at 90 Hz. Manual 120 and 144 Hz are experimental. A lower supported rate can be selected. Sustained performance depends on both devices and the connection.

The encoder probe uses the requested resolution and bitrate. On supported NVIDIA setups, Karina probes Desktop Duplication on the selected virtual display and passes GPU frames directly to NVENC. GDI capture covers other configurations. Video frames are sent as soon as the encoder outputs them. Under congestion, the Windows sender drops queued frames and resumes at the next IDR. Android skips late decoded frames. The Windows status reports the Android decoder’s render callbacks. They can arrive in batches and do not verify the content of the image. Wi-Fi adaptation lowers the target after three slow samples and raises it after twelve healthy samples. Rate changes restart the encoder at a keyframe and can briefly interrupt video. Input travels in the opposite direction with pending move events combined and input written ahead of telemetry.

Before changing, registering or detaching a virtual display, Karina captures active physical display modes, including refresh rates. If Windows changes those modes, Karina reapplies and verifies their original settings; failure stops setup with an explanation. This protection is covered by a simulated 240 → 60 → 240 Hz regression. Behavior on other physical 240 Hz displays still requires hardware validation.

Android decodes through MediaCodec into a SurfaceView. Its screen stays awake during transmission; the keep-awake flag is cleared when the session ends. The desktop does not launch a browser or a screen-sharing picker.

If Android runs out of decoder input buffers, it waits for the next independent H.264 picture. The log counts frames dropped by the PC queue, skipped decoder input and decoded frames discarded before display. The optional feedback packet (type 19) echoes the original host timestamp about once a second on a decoder render callback. It is enabled by the host's `frameFeedback` flag. The measured interval includes queuing and the return path, and does not measure when the pixels become visible.

Audio is the current default Windows output mix, captured through WASAPI loopback and sent as stereo PCM float to Android AudioTrack. It can include other applications. Karina does not change the default audio endpoint or Windows volume.

Stop closes the encoder, stream, touch filter and the session's ADB reverse port. A wireless interruption can trigger bounded recovery before the virtual display is detached. A half-open connection times out after three seconds without a control heartbeat. A receiver that never connects has a twenty-second setup timeout.

Starting the second screen requests Windows administrator approval to enable MttVDD for that session. The helper disables it when the session ends or Karina exits. If an older build left the virtual display listed in Windows, open **Второй экран → Скрыть виртуальный монитор** and confirm the Windows prompt once. Use Apply for layout changes in Karina. External layout changes can stop the session.

The APK uses a local build signing key under the ignored `tools/native-monitor` directory. Preserve that key for APK updates. Android may require manual removal of an older Karina Monitor APK if a replacement was signed with a different key.

If setup stops while configuring Windows, the Android receiver remains installed for the next attempt. Installation failures show the original Android response and a specific hint for a signing conflict, a newer installed version, insufficient storage or restricted installation. On Xiaomi, unlock the device, approve the installation prompt and check **Developer options → Install via USB**, if that setting is available. Karina does not automatically remove an existing receiver or bypass Android restrictions.

## Validation status

Run `./scripts/test-second-screen.ps1 -RecoveryOnly` to simulate capture loss, encoder hangs, reduced FPS, CPU fallback and exhausted retries without accessing the desktop or a phone. To test on a selected phone, `./scripts/test-second-screen.ps1 -AndroidRecoverySerial <serial>` installs the companion if needed and streams a moving test pattern through two simulated failures.

The 0.17.0 synthetic suite covers refresh selection, network limits, adaptive rate changes, manual DXGI selection on an RTX 4070, software encoding, orientation and pen packets, layout and timeout recovery. The physical-device results below describe earlier versions. Samsung A22 on Android 13, high refresh, scale, rotation, pen devices, AMD and Intel all need hardware testing for 0.17.0.

Run `./scripts/test-second-screen.ps1 -StreamOnly` to test synthetic video, frame timeouts and recovery without injecting desktop touch events or changing display modes.

- Native protocol tests cover authentication, packet bounds, ordered touch contacts and H.264 NAL/AUD boundaries across arbitrary input fragments.
- Synthetic video passes through the real encoder, TCP server and an independent H.264 decoder. Tests verify session cleanup and listening-port closure.
- A dedicated Windows input fixture verifies native touch and scoped cursor-movement filtering, accounting for concurrent physical mouse events and a two-pixel rounding tolerance.
- Resolution tests cover wide phones, 16:10 and 4:3 tablets, Android overrides, even dimensions, preserving existing driver settings, atomic replacement and configuration backups.
- Regression tests cover restoring a simulated physical monitor from 60 Hz to its original 240 Hz, exact physical-path preservation in CCD, actual NVENC selection on the local RTX 4070, client loss, missing heartbeats and automatic UI cleanup.
- A real **Pixel 8 over Wi-Fi** decoded 60 frames at **2400 × 1080**, returned touch events and displayed the synthetic pattern at both screen edges without black side bars. The screenshot was visually checked; personal desktop content was not captured for that test.
- The installed Windows virtual monitor advertised and accepted **2400 × 1080 at 60 Hz**, while physical monitor sizes, positions and primary selection were preserved.
- The current CCD implementation activated a previously detached virtual monitor at **2400 × 1080**, changed it to **1920 × 864**, then detached it. Tests verified exact physical target timings, fractional refresh rates, layout and restoration of the original Windows topology.
- A real **Pixel 8 over USB** rendered an RGB fixture captured from the actual **1920 × 864 Windows virtual desktop**, with the new Android decoder thread. A phone screenshot confirmed all three color panels, and touch returned through the same ADB reverse tunnel. A short sample reported **51.8 FPS** with NVENC; this is not a sustained-throughput or end-to-end-latency benchmark. Cleanup detached the virtual display and preserved physical display timings.

Extended-duration USB/Wi-Fi sessions, measured end-to-end latency and system-audio behavior on physical hardware still need separate validation. This implementation does not claim complete SuperDisplay feature parity.

## Development

Run:

```powershell
./scripts/get-native-monitor-dependencies.ps1 -BuildTools
./scripts/build-android-monitor.ps1
./build.ps1 -Test
./scripts/test-second-screen.ps1
```

JDK, Android SDK, FFmpeg and VDD archives are pinned by version and SHA-256. Development toolchains are not included in the installed application.

`tests/NativeAndroidSmoke.cs` exercises the APK on an explicitly selected authorized device using synthetic video. `scripts/test-monitor-display.ps1` explicitly applies registered virtual-display modes, verifies exact physical timings and restores the original topology. `scripts/test-usb-monitor.ps1 -Serial <authorized-USB-serial>` exercises real virtual-desktop capture, the Android receiver and returning touch using an owned RGB fixture. These hardware tests change the selected virtual monitor and are not part of the default automated suite.

Implementation:

- `android/`: native receiver, MediaCodec, AudioTrack and touch events.
- `src/SecondScreenDialog.cs`: UI, APK installation, pairing and session lifecycle.
- `src/MonitorResolution.cs`: device dimensions and preserving driver configuration.
- `src/VirtualMonitorDriver.cs`: signed component installation, mode registration and virtual-display configuration.
- `src/DisplayTopology.cs`: CCD path validation, exact physical-mode preservation and virtual-display activation/detachment.
- `src/NativeMonitor.cs`: bounded native TCP protocol and H.264 streaming.
- `src/ScreenTouchInjection.cs`: native touch and scoped mouse-promotion filtering.
- `src/WasapiMonitorAudio.cs`: shared-output audio capture.

See [third-party notices](../THIRD-PARTY-NOTICES.md) for component licenses and source links.
