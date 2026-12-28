using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Karina
{
    public sealed partial class App
    {
        PhotoSync photos;
        int photoTick;
        string photoId, photoMessage;
        bool changingToolbar;
        Process camera;
        DispatcherTimer cameraTimeout;
        string cameraName;
        bool cameraReady, publishCamera;

        int ToolbarCorner { get { return Get<ComboBox>("BarCorner").SelectedIndex; } }
        int HiddenCommands
        {
            get
            {
                int mask = 0;
                for (int i = 0; i < MirrorToolbar.Commands.Length; i++)
                    if (Get<CheckBox>("Bar" + MirrorToolbar.Commands[i]).IsChecked != true) mask |= 1 << i;
                return mask;
            }
        }

        void RestoreToolbar(Dictionary<string,object> values)
        {
            changingToolbar = true;
            object value;
            int corner = values.TryGetValue("BarCorner", out value) && value is int ? (int)value : 0;
            int mask = values.TryGetValue("BarHidden", out value) && value is int ? (int)value : 0;
            Get<ComboBox>("BarCorner").SelectedIndex = corner >= 0 && corner < 4 ? corner : 0;
            Get<CheckBox>("BarCollapsed").IsChecked = values.TryGetValue("BarCollapsed", out value) && value is bool && (bool)value;
            for (int i = 0; i < MirrorToolbar.Commands.Length; i++)
                Get<CheckBox>("Bar" + MirrorToolbar.Commands[i]).IsChecked = (mask & (1 << i)) == 0;
            changingToolbar = false;
        }

        void ToolbarChanged()
        {
            if (changingToolbar) return;
            SaveGlobalSettings();
            foreach (var session in mirrors.Values)
                if (session.Toolbar != null) session.Toolbar.Configure(ToolbarCorner, HiddenCommands, null);
        }

        async void OpenQuickSettings(MirrorSession session)
        {
            RestoreFromTray();
            SelectSetup(SetupTask.Android);
            if (session != SelectedMirror)
            {
                SetMode(session.Device.Wireless);
                await Refresh(session.Device.Serial);
                if (closing) return;
                if (session != SelectedMirror) { Notice(Localization.Text("Выберите устройство трансляции.")); return; }
            }
            Reveal("QuickSettings");
        }

        void Reveal(string name)
        {
            var control = Get<FrameworkElement>(name);
            var panel = control as Expander;
            if (panel != null) panel.IsExpanded = true;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => control.BringIntoView()));
        }

        void LinkQuick(string quick, string name)
        {
            var original = Get<Control>(name);
            var target = Get<Control>(quick);
            if (original is ComboBox)
                ((ComboBox)target).ItemsSource = ((ComboBox)original).Items.Cast<ComboBoxItem>().Select(item => item.Content.ToString()).ToArray();
            var property = original is ComboBox ? ComboBox.SelectedIndexProperty :
                original is Slider ? Slider.ValueProperty : CheckBox.IsCheckedProperty;
            target.SetBinding(property, new Binding(property.Name) { Source = original, Mode = BindingMode.TwoWay });
            target.SetBinding(UIElement.IsEnabledProperty, new Binding("IsEnabled") { Source = original, Mode = BindingMode.OneWay });
        }

        void InitializeAndroidTools()
        {
            LinkQuick("QuickQuality", "Quality");
            LinkQuick("QuickFps", "FrameRate");
            LinkQuick("SettingsAudio", "Audio");
            LinkQuick("QuickControl", "Control");
            LinkQuick("QuickClipboard", "ClipboardSync");
            LinkQuick("QuickAdaptive", "AdaptiveBitrate");
            LinkQuick("QuickManualRate", "ManualRate");
            LinkQuick("QuickManualMbps", "ManualMbps");
            LinkQuick("QuickAdaptiveAudio", "AdaptiveAudio");
            LinkQuick("QuickStableAudio", "StableAudio");
            LinkQuick("QuickScreenFit", "ScreenFit");
            LinkQuick("QuickScreenBars", "ScreenBars");
            LinkQuick("QuickReconnect", "AutoReconnect");
            LinkQuick("QuickPin", "AlwaysOnTop");
            LinkQuick("QuickViewZoom", "ViewZoom");
            LinkQuick("QuickPlaybackVolume", "PlaybackVolume");
            Get<Button>("EditToolbar").Click += (s,e) => { ShowPage("Settings"); Reveal("ToolbarCard"); };
            Get<ComboBox>("BarCorner").SelectionChanged += (s,e) => ToolbarChanged();
            foreach (string key in MirrorToolbar.Commands.Concat(new[] { "Collapsed" }))
            {
                var check = Get<CheckBox>("Bar" + key);
                check.Checked += (s,e) => ToolbarChanged();
                check.Unchecked += (s,e) => ToolbarChanged();
            }
            Get<Button>("BarReset").Click += (s,e) => { RestoreToolbar(new Dictionary<string,object>()); ToolbarChanged(); };
            Get<Button>("ToggleCamera").Click += (s,e) => { if (camera != null) StopCamera(); else StartCamera(); };
            publishCamera = HasVirtualCamera();
            CameraHint();
            Get<Button>("TogglePhotos").Click += async (s,e) => await TogglePhotos();
            Get<Button>("ShowPhotos").Click += (s,e) =>
            {
                if (photos == null || !HasPersistentStreamProfile) return;
                try
                {
                    string folder = photos.Folder(streamProfileIdentity);
                    Directory.CreateDirectory(folder);
                    using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
                }
                catch (Exception error) { Notice(error.Message); }
            };
            if (settingsPath == null) return;
            try
            {
                string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                photos = new PhotoSync(Path.Combine(Path.GetDirectoryName(settingsPath), "PhotoSync"),
                    string.IsNullOrEmpty(pictures) ? FileTransfer.ReceiveFolder() : Path.Combine(pictures, "Karina"), transferHistory);
                photos.Status = (id,message) => { AddLog(message); PhotoStatus(id, message); };
                photos.Bandwidth = folders.Bandwidth;
            }
            catch (Exception error) { AddLog(error.Message); }
        }

        void RenderAndroidTools()
        {
            if (tray != null) tray.SetRunning(mirrors.Count, camera != null);
            Get<TextBlock>("QuickLock").Visibility = SelectedMirror != null ? Visibility.Visible : Visibility.Collapsed;
            bool ready = streamProfileDevice != null && !networkBusy && !starting;
            Get<Button>("ToggleCamera").IsEnabled = camera != null || ready;
            Get<Button>("ToggleCamera").Content = Localization.Text(camera == null ? "Включить камеру" : "Выключить камеру");
            Get<ComboBox>("CameraFacing").IsEnabled = camera == null;
            bool available = photos != null && HasPersistentStreamProfile;
            bool enabled = available && photos.Enabled(streamProfileIdentity);
            Get<Button>("TogglePhotos").IsEnabled = available && ready && (enabled || !photos.Busy);
            Get<Button>("TogglePhotos").Content = Localization.Text(enabled ? "Отключить" : "Включить");
            Get<Button>("ShowPhotos").IsEnabled = available;
            Get<TextBlock>("PhotoStatus").Text = !available ? Localization.Text("Подключите телефон с постоянным идентификатором.")
                : photoId == streamProfileIdentity && photoMessage != null ? photoMessage
                : enabled ? Localization.Text("Синхронизация включена.") : Localization.Text("Синхронизация выключена.");
        }

        void PhotoStatus(string id, string message)
        {
            if (closing) return;
            photoId = id;
            photoMessage = message;
            RenderAndroidTools();
        }

        async Task TogglePhotos()
        {
            if (photos == null || !HasPersistentStreamProfile) return;
            string id = streamProfileIdentity;
            try
            {
                if (photos.Enabled(id)) photos.Disable(id);
                else
                {
                    if (photos.Busy) return;
                    var task = photos.Enable(Adb, streamProfileDevice, id);
                    PhotoStatus(id, Localization.Text("Проверяем папку камеры…"));
                    await task;
                }
                PhotoStatus(id, null);
            }
            catch (Exception error) { PhotoStatus(id, error.Message); }
        }

        async Task PollPhotos()
        {
            if (photos == null || !photos.Any || photos.Busy) return;
            try { await photos.Poll(Adb); }
            catch (Exception error) { if (!closing) AddLog(error.Message); }
            if (!closing) RenderAndroidTools();
        }

        static bool HasVirtualCamera()
        {
            try
            {
                using (var key = Registry.ClassesRoot.OpenSubKey(@"CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}\InprocServer32"))
                    return key != null && File.Exists(key.GetValue(null) as string);
            }
            catch { return false; }
        }

        void CameraHint()
        {
            Get<TextBlock>("CameraStatus").Text = Localization.Text(publishCamera
                ? "При включении видео станет доступно приложениям через OBS Virtual Camera."
                : "Только предпросмотр. Для видеозвонков установите OBS Virtual Camera и перезапустите Karina.");
        }

        void StartCamera()
        {
            var device = streamProfileDevice;
            if (device == null || camera != null || closing) return;
            try
            {
                cameraName = device.Label;
                var start = Commands.StartInfo(Path.Combine(runtime, "scrcpy.exe"), new[] {
                    "--serial=" + device.Serial, "--window-title=Karina · " + Localization.Text("Веб-камера") + " · " + cameraName,
                    "--video-source=camera", "--camera-facing=" + (Get<ComboBox>("CameraFacing").SelectedIndex == 1 ? "back" : "front"),
                    "--max-size=1280", "--video-codec=h264",
                    "--video-bit-rate=6M", "--no-audio", "--no-control", "--hwdec=disabled", "--window-width=720"
                });
                start.EnvironmentVariables["ADB"] = Adb;
                start.EnvironmentVariables["SCRCPY_ICON_DIR"] = runtime;
                start.EnvironmentVariables["KARINA_OBS_CAMERA"] = publishCamera ? "1" : "0";
                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                camera = process;
                cameraReady = false;
                DataReceivedEventHandler output = (s,e) =>
                {
                    if (e.Data == null || window.Dispatcher.HasShutdownStarted) return;
                    window.Dispatcher.BeginInvoke(new Action(() => CameraOutput(process, e.Data)));
                };
                process.OutputDataReceived += output;
                process.ErrorDataReceived += output;
                process.Exited += (s,e) => window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (camera != process) return;
                    StopCamera();
                    if (!cameraReady) Get<TextBlock>("CameraStatus").Text = Localization.Text("Камера недоступна. Проверьте Android 12+, подключение и доступ к камере.");
                }));
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                cameraTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
                cameraTimeout.Tick += (s,e) =>
                {
                    if (camera != process || cameraReady) return;
                    StopCamera();
                    Get<TextBlock>("CameraStatus").Text = Localization.Text("Камера не ответила. Проверьте подключение телефона.");
                };
                cameraTimeout.Start();
                Get<TextBlock>("CameraStatus").Text = cameraName + " · " + Localization.Text("Запуск камеры…");
                RenderAndroidTools();
            }
            catch (Exception error) { StopCamera(); Get<TextBlock>("CameraStatus").Text = error.Message; }
        }

        void CameraOutput(Process process, string line)
        {
            if (camera != process) return;
            if (!line.Contains("KARINA_CAM ")) { if (line.Contains("ERROR")) AddLog(line); return; }
            cameraReady = true;
            cameraTimeout.Stop();
            string status = line.Contains("KARINA_CAM live") ? "Выберите OBS Virtual Camera в приложении для звонков."
                : line.Contains("KARINA_CAM preview") ? "Предпросмотр без передачи в приложения."
                : "Только предпросмотр. Виртуальная камера недоступна или уже занята.";
            Get<TextBlock>("CameraStatus").Text = cameraName + " · " + Localization.Text(status);
        }

        void StopCamera()
        {
            var process = camera;
            if (process == null) return;
            camera = null;
            if (cameraTimeout != null) { cameraTimeout.Stop(); cameraTimeout = null; }
            try
            {
                if (!process.HasExited && (!process.CloseMainWindow() || !process.WaitForExit(900))) process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (Exception error) { AddLog(error.Message); }
            process.Dispose();
            CameraHint();
            RenderAndroidTools();
        }
    }
}
