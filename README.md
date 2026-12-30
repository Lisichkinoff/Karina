# Karina

Karina mirrors your Android or iPhone screen on Windows, turns an Android device into a second monitor, and transfers files between Android and your PC over USB or Wi-Fi.

[Windows installer](https://github.com/Lisichkinoff/Karina/releases/download/v0.17.1/Karina-0.17.1-Setup-win64.exe) · [Portable version](https://github.com/Lisichkinoff/Karina/releases/download/v0.17.1/Karina-0.17.1-win64.zip) · [Android APK 0.17.1](https://github.com/Lisichkinoff/Karina/releases/download/v0.17.1/Karina-0.17.1.apk) · [All releases](https://github.com/Lisichkinoff/Karina/releases) · [SHA-256](https://github.com/Lisichkinoff/Karina/releases/download/v0.17.1/SHA256SUMS.txt)

![Karina home screen in English with a connected Android device](docs/images/overview.png)

## What Karina can do

| Use case | Features |
| --- | --- |
| **Android → Windows** | Independent windows for multiple phones, video and audio, mouse and keyboard control, a shared text clipboard, MP4 recording, and annotated screenshots. |
| **iPhone → Windows** | Video and audio over AirPlay or USB, a separate resizable window, and annotated screenshots. |
| **Windows → Android** | Extended desktop, the device's native resolution, touch input, and system audio streaming. |
| **File transfer in both directions** | Gallery, search, sorting, drag and drop, a transfer queue, and persistent transfer history. On Android, use **Send files to PC**, **Share → Karina**, or **Inbox from PC**. |

## Installation

- **Windows.** You need 64-bit Windows 10 version 1809 or later or 64-bit Windows 11, plus .NET Framework 4.8. Run the installer or extract the entire portable archive and open `Karina.exe`.
- **Android.** In-app file transfer and second-screen mode require Android 8.0 or later. QR code pairing and audio streaming from the phone require Android 11 or later.
- **Upgrading.** Exit Karina from the system tray and run the installer. Both Windows packages include the Android companion app. Connect your phone and choose **Send files from Android → Enable** in Karina on your PC to install or update it. You can also download the APK separately.

Karina checks GitHub for new releases and shows the highlights in your interface language. To read the highlights for the installed version, open **Settings → Application → What's new**.

## Connecting devices

To switch between English and Russian, open **Settings → Application → Interface language**, select a language, and choose **Apply and restart**.

### Android

- **Devices.** Open **Devices** to start a mirror, open files or edit the current profile. Use the gear to name the phone, choose its icon and pin it as a favorite. The card shows the model, Android version, display, battery and available storage when reported. Battery and free space refresh only while the page is open, at most every 30 seconds or every 90 seconds during mirroring.
- **Starting and recovering in 0.15.0.** Karina waits for both the player window and the first video frame. Device cards show the active profile and remaining search time. You can cancel even while the player is starting after a connection change.
- **Saved connections.** After the first Wi-Fi setup, choose **Connect** on a saved card or enable automatic Wi-Fi connection. Karina checks existing ADB connections and the matching wireless debugging service, then tries the saved address. It verifies the phone's serial number. If discovery is blocked or Android revokes authorization, check the current port or pair again. Automatic connection leaves video off. **Forget device** removes the card, USB and Wi-Fi profiles and Android mirror placement. To revoke trust, also forget the PC on the phone.
- **USB.** Connect your phone with a USB data cable, enable **USB debugging** in Developer options, and authorize the connection on your phone. In Karina, select **Show Android on PC** and start mirroring.
- **Wi-Fi.** Connect both devices to the same network. In Karina, select **Connect with a QR code**. On your phone, open **Developer options → Wireless debugging → Pair device with QR code** and scan the code. You can also enter a pairing code manually.
- **Phone profiles.** Select a phone and connection, then open **Settings → Video quality**. Karina saves resolution, FPS, video encoder, sound and control preferences separately for USB and Wi-Fi. Both profiles inherit your previous settings when upgrading from 0.10.1. If Android cannot provide a stable identifier over Wi-Fi, changes apply only to the current connection. Karina automatically checks the selected phone for hardware H.264, H.265, AV1 and VP9 encoders when it connects. Open **Settings → Codecs and latency** to choose an encoder or use **Refresh list** to check again. Discovery keeps your saved selection. On older Android versions the list may include software encoders because Android does not report acceleration. Automatic H.264 remains the default and is retried if the selected encoder fails at startup.
- **High frame rates.** Select **HD / 120 FPS** or **Full HD / 120 FPS** on the Android dashboard. These presets limit the longer side to 1280 or 1920 pixels. The FPS setting is a ceiling. Motion, phone refresh rate, capture, encoder, connection and PC display all affect what you see. Static screens can send very few frames.
- **Video quality.** With **Boost bitrate above 60 FPS** enabled, the Full HD target rises from 16 Mbps at 60 FPS to 24 Mbps over USB or 20 Mbps over Wi-Fi at 120 FPS. The increase stops at 120 FPS. Unlimited mode keeps the base bitrate. Quick settings show the starting target. Disable the boost under **Settings → Bitrate** to keep the base bitrate for the selected connection.
- **Adaptive streaming.** Under **Settings → Bitrate**, adaptive bitrate reduces the video target when the phone repeatedly blocks while sending frames. At higher FPS it reacts to shorter stalls. It gradually restores the selected bitrate after recovery. Under **Audio and connection**, the adaptive audio buffer grows after underruns and shrinks after stable playback. These settings are independent for USB and Wi-Fi.
- **Auto-reconnect.** Karina looks for the same phone for up to one minute after a disconnect. With Wi-Fi set up, enable USB-to-Wi-Fi recovery and automatic return to USB independently under **Devices → Device settings**. The video briefly stops while Karina applies the other connection's profile. A manual stop or privacy pause prevents automatic restart. Recordings must be restarted manually. Choose **Cancel** to stop searching or **Resume** to retry.
- **Record and pause.** Use the mirroring toolbar to record MP4 clips and pause both the display and recording. The **Recordings** tab in the main window lists saved clips and lets you rename them or open them in your video player.
- **Mirroring toolbar.** Use the arrow to collapse or expand the controls. Click **Turn off phone screen** or press **Alt+O** to turn the Android display off during a session with controls enabled. Press **Alt+Shift+O** to turn it back on.

### Picture and performance

Select your Android phone and open **Settings**. Expand a category to edit it. Karina saves streaming preferences separately for each phone and connection.

- **Performance test.** Stop mirroring and play a video or game with steady motion on the phone. Start the test to show silent, view-only previews on the PC. Karina tests one available encoder per codec for six seconds each, using the chosen resolution, FPS limit and PC decoder. It compares rendered FPS, variation, skips and processing times. A still screen can produce too few frames. Use **Apply recommendation** to save the selected encoder. Repeat the test after major changes in network conditions or device settings.
- **Bitrate.** Set a starting target from 1 to 100 Mbps, or leave automatic selection on. Turn off adaptive bitrate for a fixed target. With adaptation on, the minimum slider sets a lower bound. Zero restores the automatic floor. Actual traffic depends on motion and the encoder.
- **PC decoding.** Choose automatic, Direct3D 11 hardware decoding or FFmpeg software decoding. If an explicit hardware mode fails at startup, Karina retries H.264 with automatic decoding.
- **Picture.** Select Standard, Vivid, Cinema or Gaming and adjust brightness, contrast, saturation, sharpness, gamma and temperature. Compare with the original while mirroring. The Direct3D 11 filter changes the next displayed frame and leaves the Android screen and MP4 recording untouched. Other renderers display the original.
- **Low latency.** Raises decoder thread priority, bypasses picture filters and reduces the initial playback buffer to 25 ms over USB or 50 ms over Wi-Fi. If you hear repeated dropouts, turn on **Stable audio** in Quick settings. It raises the minimum playback buffer to 80 ms over USB or 120 ms over Wi-Fi. This can add playback delay and leaves the recording unchanged.
- **Log.** Android statistics include the decoder, time spent in decoder and display calls, FPS range over the most recent ten seconds, skipped frames, bitrate changes, and scrcpy process CPU, RAM and GPU video decoder activity where available. These timings do not measure end-to-end latency.

### Android tools

These features use an authorized Android debugging connection over USB or Wi-Fi.

- **Quick settings.** Open **Show Android on PC → Quick settings** or click the gear in the mirror toolbar. Adjust the bitrate on supported phones, toggle adaptive buffering or Stable audio, and change fullscreen scaling and bar color during playback. These settings follow the selected phone and connection. Changing the codec, resolution or FPS requires restarting the stream.
- **Mirror toolbar.** Under **Settings → Window and toolbar**, choose a corner, visible buttons, the FPS counter and whether to start collapsed. Reset the defaults at any time.
- **Webcam.** On a compatible Android 12+ phone, open **Webcam**, choose the front or rear camera and click **Start camera**. For video calls, install the OBS Virtual Camera driver from OBS Studio before launching Karina. Leave virtual camera output off in OBS and select **OBS Virtual Camera** in your video app. Without the driver, Karina shows a preview. The camera does not capture audio. Close the preview or click **Stop camera** to end capture.

### iPhone

- **Saved USB iPhones.** After a successful USB mirror, open **Devices** to start the same phone again, choose compatibility mode or disable automatic recovery. Reconnect the same iPhone within 45 seconds of a cable disconnect to resume. AirPlay requires selecting Karina on the iPhone. The receiver can restart if it stops while waiting. The window follows changes in aspect ratio and uses the app's window placement preference.
- **AirPlay.** Connect your iPhone and PC to the same private network. In Karina, open **iPhone → Start AirPlay**, then select **Control Center → Screen Mirroring → Karina** on your phone. If the receiver does not appear in the list, select **Set up the AirPlay network** in Karina.
- **USB.** Connect and unlock your iPhone, then tap **Trust** when prompted. On your first connection, you may need to select **Set up USB on Windows**.

### Android as a second screen

Open **Second screen** and select your connected Android device. Choose **Extend the desktop** and install the bundled virtual display driver, or **Mirror the primary display** without the driver. Set placement, orientation, encoder, touch mode and refresh rate. Auto goes up to 90 Hz. Manual 120/144 Hz and Windows Ink are experimental. Click **Enable monitor**. Windows may ask for administrator permissions to install the driver or add a new resolution. See the [second-screen guide](docs/second-screen.md) for details and test results.

## Stream statistics

The log reports startup times in milliseconds from the launch request or the start of recovery. Android reports the first presentation call and iPhone reports the first received frame. AirPlay selection time is shown separately and is included in the total. These measurements describe startup, not the delay between input and display. The Android session summary counts long frame intervals, which can also occur during pauses or when the screen is static.

Open **Log** during a session and select a stream. The chart covers the last 60 seconds. Android mirroring shows encoded frames sent by the phone and frames rendered on the PC per second, skipped frames, measured video bitrate and current bitrate target. The log distinguishes manual adjustments from changes caused by sending delays or recovery. Audio statistics show the playback buffer, the number of gaps and the total duration of silence inserted to cover missing samples. Compare sustained rates during motion since the two counters sample independently. iPhone shows incoming FPS. Second screen reports Android decoder render callbacks, skipped frames, measured video bitrate and frame feedback time. Feedback includes the return trip to the PC and excludes capture and encoding.

The event list retains recent connection messages and session summaries while Karina is running. Filter the list by severity, copy it or save it as a text file. Review device names, network addresses and file paths before sharing the log.

## Photos and files

The gallery requests a small still frame from Android for each visible video. Folder tiles show the first non-hidden file in alphabetical order if it is a supported photo or video. Subfolders are skipped. A folder or video icon remains visible when a thumbnail is unavailable. You can still save the original.

Double-click a video or press Enter to stream it from the connected phone. Karina reads the requested parts over USB or Wi-Fi without creating a local video file. Press Space to pause, Left or Right to seek ten seconds, F for full screen, M to mute, or Esc to close the player. Closing the player or leaving the Files page stops the stream.

Double-click a photo or press Enter to view the original. Left and Right follow the current search and sort order. Double-click the image to switch between fit and 100%, drag to pan, and press Esc to close. Karina keeps up to 128 MiB of recent thumbnails in memory for the active phone. It reuses thumbnails when you scroll back and checks the file size and modification time when a folder is reloaded.

![Photos and files in English, with the Android gallery and transfer controls](docs/images/files-and-clipboard.png)

- **File manager in 0.13.0.** Open **Photos and files → Files** and use the folder menu or the path above the gallery to navigate shared Android storage. Switch to the list for sizes and modification dates. Select items with Ctrl or Shift to copy, move, rename (F2), inspect or delete (Del). Confirmed deletion includes the contents of selected folders.
- **Search.** Type a name or extension such as *.pdf. The filter button adds subfolders, type, size and date ranges. Recent additions use the Android media index for the last seven days.
- **From PC to Android.** Drop files or folders onto the file list to copy them into the open folder. **Send** opens additional tools and a separate destination picker. To receive files in the Android app, select **Karina inbox** on your PC and open **Inbox from PC** on your phone.
- **Drag to Windows.** Karina first downloads the selection to **Downloads → Karina**. Keep the mouse button down or use **Drag to PC** once the files are ready.
- **Folder sync.** In **Sync**, select a phone folder and a Windows folder, choose the direction and mode, then add the pair. **Sync now** starts a pass. **On connection** runs once when Karina next detects the phone, including at startup. The first pass copies missing files, including files in subfolders. New-only leaves existing names alone. New-and-changed compares both files against the SHA-256 digest from the last successful sync. Older pairs establish this baseline only when both copies agree. If the two existing versions disagree on the first pass or both change, Karina leaves them in place and reports the conflict. Deleting a file never removes its counterpart. A missing copy may be restored on the next pass.
- **Transfers.** Pause, resume or cancel a batch, choose the next waiting item, or retry unfinished items. The main window can stay minimized to the tray. During Wi-Fi mirroring, **Prioritize mirroring** shares a 4 MB/s wireless file transfer limit across Karina and its File Explorer send windows. Persistent sending delays reduce the limit in steps to 1 MB/s. It gradually returns to 4 MB/s when the link recovers. A lower manual limit always applies. Stopping the last wireless stream restores the saved transfer limit. Karina verifies ADB file transfers with SHA-256, including when a phone disconnects before confirming an upload. If the contents have changed, choose whether to send a separate copy.
- **From Android to PC.** On your phone, tap **Share → Karina** or choose **Send files to PC** in the app. Once connected, Karina saves the files to **Downloads → Karina**. You can also use the gallery on your PC to save selected files or copy them to the clipboard.
- **Auto-sync photos.** Enable it once per Android phone. Karina checks DCIM/Camera while running, including in the tray. It copies new pictures to a device folder in **Pictures → Karina**. Use **Open folder** to find them. Existing images and videos are skipped. Disabling sync leaves both copies intact. Re-enabling starts from that point.
- **Clipboard.** With the gallery focused, press **Ctrl+C** to copy selected Android files or **Ctrl+V** to send Windows files, folders, an image or text to Android. Text is sent as a UTF-8 TXT file. A copied TXT file up to 1 MiB can also be pasted as text. **Text snippets → Add from clipboard** keeps up to ten manually selected entries in memory until you clear them, switch phones, disconnect or exit.
- **Transfer in both directions via QR code.** Connect both devices to the same local network. Open **Photos and files → Transfer via QR code** on Windows and **Transfer via QR code** on Android, then scan the code once. Send files or folders from either device, or drop them into the QR window on Windows. The phone receives them under **Received from PC**. Windows saves them in **Downloads → Karina** by default. Change the Windows destination in the QR window before sending. Keep both windows open to resume interrupted transfers in the same session. You can cancel an outgoing batch without rescanning. Each path supports up to 32 components and 4096 UTF-8 bytes. This works with USB and wireless debugging disabled.
- The installer adds a **Karina to phone** shortcut to the **Send to** menu in Windows File Explorer. If a transfer is interrupted, select **Retry remaining files** in Karina.

<details>
<summary>More screenshots</summary>

**Recording library**

![Recording library with a selected clip, preview, and playback controls](docs/images/recordings.png)

**Second screen**

![Connecting an Android device as a second monitor from the main window](docs/images/second-monitor.png)

**iPhone and AirPlay**

![Setting up iPhone screen mirroring over AirPlay](docs/images/iphone.png)

**Mirroring settings**

![Resolution, frame rate, and device control settings in Karina](docs/images/settings.png)

</details>

The screenshots show an English-language development build of Karina for Windows with a test device and sample files.

## Building from source

Run these commands from the repository root in PowerShell.

```powershell
./scripts/get-scrcpy.ps1
./scripts/get-qr-dependencies.ps1 -IncludeTests
./scripts/get-native-monitor-dependencies.ps1 -BuildTools
./scripts/build-android-monitor.ps1
./scripts/get-iphone-dependencies.ps1
./scripts/get-installer-tools.ps1
./build.ps1 -Test
# Run selected suites or repeat the USB / Wi-Fi switch test after building Desktop
./build.ps1 -TestSuite Pairing,Transfer
./test-output/Karina.DesktopTests.exe --switch-cycles
# Measure 30 repeat launches using the simulated Android player
./build.ps1 -TestSuite Desktop -DesktopScenario Startup
# Build and sign a separate test APK and run the Java QR tests
./scripts/build-android-monitor.ps1 -Test
./build.ps1 -AndroidApk test-output/android-monitor/Karina.apk -OutputDirectory test-output/preview
```

The full test run opens windows and tests the toolbar with simulated mouse, pen and touch input. Use an idle interactive desktop. Run `./build.ps1 -TestSuite ToolbarInput` to repeat just that check. The installer tests use temporary directories.

The Windows build is written to `dist/Karina-<version>` and uses the .NET Framework 4.8 compiler. The Android app builds with pinned versions of the JDK and Android SDK. Keep your local APK signing key outside Git so you can sign future updates with the same key.

For a GitHub release, add the public description to `docs/releases/<version>.md` and the English and Russian highlights to `docs/releases/<version>-app.json`. Use the generated `Karina-<version>-release-notes.md` as the GitHub release body, including its metadata comment. The installer build generates this file, and `scripts/prepare-release-notes.ps1` can generate the same description on its own.

## Credits and licenses

Android mirroring uses [scrcpy 5.0.1](https://github.com/Genymobile/scrcpy/tree/v5.0.1) by Genymobile and Romain Vimont (rom1v). iPhone mirroring uses [iPhoneMirror 1.8.3](https://github.com/RayrenSX/iPhoneMirror/tree/v1.8.3). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and the [licenses](licenses) directory for third-party components and their license terms.
