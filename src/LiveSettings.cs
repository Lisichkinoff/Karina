using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

namespace Karina
{
    public sealed partial class App
    {
        static readonly string[] ViewSliders = { "ViewZoom", "PlaybackVolume" };
        static readonly string[] RateKeys = { "ManualRate", "ManualMbps", "MinimumMbps", "HighFpsBitrate", "AdaptiveBitrate" };
        static readonly int[] BarColors = { 0, 0x24242A, 0x121B30 };
        readonly DispatcherTimer watchMirrors = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        readonly DispatcherTimer saveLayout = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        Dictionary<string, object> layouts;
        string fullscreenDisplay;
        bool loadingDisplays;
        IntPtr mainHandle;

        bool RememberWindows { get { return Get<CheckBox>("RememberWindows").IsChecked == true; } }

        void InitializeWindows(Dictionary<string, object> values)
        {
            object raw;
            layouts = values.TryGetValue("WindowLayouts", out raw) ? raw as Dictionary<string, object> : null;
            if (layouts == null || !RememberWindows) layouts = new Dictionary<string, object>();
            fullscreenDisplay = values.TryGetValue("FullscreenMonitor", out raw) ? raw as string : null;
            LoadDisplays();
            var displays = Get<ComboBox>("FullscreenMonitor");
            displays.DropDownOpened += (s,e) => LoadDisplays();
            displays.SelectionChanged += (s,e) =>
            {
                if (loadingDisplays || displays.SelectedIndex < 0) return;
                fullscreenDisplay = (string)((ComboBoxItem)displays.SelectedItem).Tag;
                foreach (var m in mirrors.Values) SetDisplay(m);
                SaveGlobalSettings();
            };
            Get<CheckBox>("RememberWindows").Unchecked += (s,e) => layouts.Clear();
            Get<CheckBox>("RememberWindows").Checked += (s,e) => RememberMainWindow();
            Get<Button>("ResetZoom").Click += (s,e) => Get<Slider>("ViewZoom").Value = 100;
            foreach (string key in ViewSliders)
                Get<Slider>(key).ValueChanged += (s,e) =>
                {
                    if (applyingPreset) return;
                    var m = SelectedMirror;
                    if (m != null && m.Device.SameConnection(streamProfileDevice))
                    {
                        m.Settings[key] = (int)Get<Slider>(key).Value;
                        SetView(m);
                    }
                    qualitySave.Stop();
                    qualitySave.Start();
                };
            foreach (string key in new[] {"ScreenFit", "ScreenBars"})
                Get<ComboBox>(key).SelectionChanged += (s,e) => SaveStreamSettings();

            if (layouts.ContainsKey("main")) window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (s,e) =>
            {
                mainHandle = new WindowInteropHelper(window).Handle;
                RestoreLayout(mainHandle, "main", false);
            };
            window.LocationChanged += (s,e) => RememberMainWindow();
            window.SizeChanged += (s,e) => RememberMainWindow();
            window.StateChanged += (s,e) => RememberMainWindow();
            saveLayout.Tick += (s,e) => FlushLayouts();
            watchMirrors.Tick += (s,e) =>
            {
                foreach (var m in mirrors.Values.ToArray()) InspectWindow(m);
            };
        }

        void LoadDisplays()
        {
            loadingDisplays = true;
            try
            {
                var list = Get<ComboBox>("FullscreenMonitor");
                list.Items.Clear();
                list.Items.Add(new ComboBoxItem { Content = Localization.Text("Текущий монитор"), Tag = "" });
                list.SelectedIndex = 0;
                foreach (var display in Screen.AllScreens)
                {
                    string name = display.DeviceName;
                    list.Items.Add(new ComboBoxItem { Tag = name, Content = name.Substring(name.LastIndexOf('\\') + 1)
                        + "  ·  " + display.Bounds.Width + " × " + display.Bounds.Height });
                    if (name == fullscreenDisplay) list.SelectedIndex = list.Items.Count - 1;
                }
            }
            finally { loadingDisplays = false; }
        }

        void SetDisplay(MirrorSession m)
        {
            if (m.Handle != IntPtr.Zero)
                MirrorWindow.SetDisplay(m.Handle, Screen.AllScreens.FirstOrDefault(d => d.DeviceName == fullscreenDisplay));
        }

        static void SetView(MirrorSession m)
        {
            if (m.Handle == IntPtr.Zero) return;
            MirrorWindow.SetView(m.Handle, (int)m.Settings["ViewZoom"], (int)m.Settings["PlaybackVolume"],
                BarColors[(int)m.Settings["ScreenBars"]], (int)m.Settings["ScreenFit"] == 1);
        }

        static string LayoutKey(MirrorSession m)
        {
            // Wi-Fi addresses and ports can be reassigned to other phones.
            return m.Device.Wireless && m.Device.Serial == m.Identity ? null : "android/" + m.Identity;
        }

        void AttachLiveWindow(MirrorSession m, IntPtr handle)
        {
            m.Handle = handle;
            if ((bool)m.Settings["Control"] && (int)m.Settings["KeyboardMode"] == 0)
                MirrorWindow.SyncKeyboard(handle, (bool)m.Settings["SyncKeyboard"]);
            SetDisplay(m);
            SetView(m);
            RestoreLayout(handle, LayoutKey(m), true);
            watchMirrors.Start();
        }

        void InspectWindow(MirrorSession m)
        {
            if (m.Handle == IntPtr.Zero || m.Process.HasExited) return;
            if (m.RequestedRate != 0 && DateTime.UtcNow > m.RateDeadline)
                RateFeedback(m, Localization.Text("Нет подтверждения от телефона. Настройки применятся при следующем запуске."));
            if (m == SelectedMirror && m.AudioEnabled) RenderAudioStatus(m);
            var rect = MirrorWindow.Bounds(m.Handle);
            bool full = MirrorWindow.Fullscreen(m.Handle, rect);
            if (m.Toolbar != null)
                m.Toolbar.UpdateFullscreen(full && Get<CheckBox>("FullscreenHide").IsChecked == true, rect);
            if (rect.IsEmpty) { m.LastBounds = Rectangle.Empty; return; }
            m.LastBounds = rect;
            RememberLayout(LayoutKey(m), rect, full ? 2 : MirrorWindow.IsZoomed(m.Handle) ? 1 : 0);
        }

        void RememberMainWindow()
        {
            if (closing || !window.IsLoaded || !window.IsVisible || window.WindowState == WindowState.Minimized) return;
            RememberLayout("main", MirrorWindow.Bounds(mainHandle), window.WindowState == WindowState.Maximized ? 1 : 0);
        }

        void RememberLayout(string key, Rectangle rect, int mode)
        {
            if (!RememberWindows || key == null || rect.Width < 80 || rect.Height < 80) return;
            object raw;
            var data = layouts.TryGetValue(key, out raw) ? raw as Dictionary<string, object> : null;
            if (data == null) layouts[key] = data = new Dictionary<string, object>();
            bool changed = false;
            if (mode == 0)
            {
                var display = Screen.FromRectangle(rect);
                var area = display.WorkingArea;
                if (!area.IntersectsWith(rect)) return;
                changed |= Put(data, "Display", display.DeviceName);
                changed |= Put(data, "X", rect.X - area.X);
                changed |= Put(data, "Y", rect.Y - area.Y);
                changed |= Put(data, "Width", rect.Width);
                changed |= Put(data, "Height", rect.Height);
            }
            changed |= Put(data, "Mode", mode);
            if (!changed) return;
            saveLayout.Stop();
            saveLayout.Start();
        }

        static bool Put(Dictionary<string, object> data, string key, object value)
        {
            object old;
            if (data.TryGetValue(key, out old) && Equals(old, value)) return false;
            data[key] = value;
            return true;
        }

        static int ReadInt(Dictionary<string, object> data, string key)
        {
            object raw;
            return data.TryGetValue(key, out raw) && raw is int ? (int)raw : 0;
        }

        void RestoreLayout(IntPtr handle, string key, bool mirror)
        {
            object raw;
            if (!RememberWindows || key == null || !layouts.TryGetValue(key, out raw)) return;
            var data = raw as Dictionary<string, object>;
            if (data == null) return;
            int width = ReadInt(data, "Width"), height = ReadInt(data, "Height");
            if (width >= 80 && height >= 80 && width <= 65535 && height <= 65535)
            {
                string name = data.TryGetValue("Display", out raw) ? raw as string : null;
                var screen = Screen.AllScreens.FirstOrDefault(d => d.DeviceName == name) ?? Screen.PrimaryScreen;
                MirrorWindow.Place(handle, MirrorWindow.Fit(screen.WorkingArea, ReadInt(data, "X"), ReadInt(data, "Y"), width, height));
            }
            int mode = ReadInt(data, "Mode");
            if (mirror && mode == 2) MirrorWindow.ToggleFullscreen(handle);
            if (mode == 1)
            {
                if (mirror) MirrorWindow.ShowWindowAsync(handle, 3);
                else window.WindowState = WindowState.Maximized;
            }
        }

        void FlushLayouts()
        {
            if (!saveLayout.IsEnabled) return;
            saveLayout.Stop();
            SaveGlobalSettings();
        }

        void RenderKeyboardHint()
        {
            var m = SelectedMirror;
            bool? matched = m == null ? null : m.LayoutMatched;
            Get<TextBlock>("KeyboardHint").Text = Get<ComboBox>("KeyboardMode").SelectedIndex != 0
                ? Localization.Text("Синхронизация доступна в режиме физической клавиатуры.")
                : Get<CheckBox>("SyncKeyboard").IsChecked != true
                ? Localization.Text("Для ручного переключения используйте Ctrl+Пробел. Alt+K открывает настройки телефона.")
                : matched == false ? Localization.Text("Не удалось подобрать раскладку. Откройте настройки клавиатуры scrcpy на телефоне через Alt+K или переключите язык вручную через Ctrl+Пробел.")
                : matched == true ? Localization.Text("Раскладка совпадает с Windows.")
                : Localization.Text("Добавьте нужные языки для клавиатуры scrcpy на Android. При смене языка в Windows и возврате в окно Karina подберёт раскладку. Alt+K открывает настройки телефона.");
        }

        void RenderAudioStatus(MirrorSession m)
        {
            var status = Get<TextBlock>("AudioStatus");
            string text = "";
            if (m != null && m.AudioEnabled && m.Stats != null)
            {
                if (m.RequestedAudioMode.HasValue)
                    text = DateTime.UtcNow < m.AudioDeadline ? Localization.Text("Меняем буфер звука…") :
                        Localization.Text("Нет ответа от проигрывателя. Режим сохранён для следующего запуска.");
                else if (m.Stats.AudioBufferMs.HasValue)
                    text = Localization.Text("Буфер звука, мс: ") + m.Stats.AudioBufferMs + m.Stats.AudioSummary();
                if (m.Stats.SuggestStableAudio)
                    text += Environment.NewLine + Localization.Text("Звук прерывается. Включите «Устойчивый звук» в быстрых настройках.");
            }
            if (status.Text == text) return;
            status.Text = text;
            status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        void ApplyLiveSettings(Dictionary<string, object> values)
        {
            var m = SelectedMirror;
            if (m == null || !m.Device.SameConnection(streamProfileDevice) || m.Handle == IntPtr.Zero) return;
            m.Settings["AutoReconnect"] = values["AutoReconnect"];
            if (Put(m.Settings, "SyncKeyboard", values["SyncKeyboard"]) &&
                (bool)m.Settings["Control"] && (int)m.Settings["KeyboardMode"] == 0)
            {
                m.LayoutMatched = null;
                MirrorWindow.SyncKeyboard(m.Handle, (bool)m.Settings["SyncKeyboard"]);
                RenderKeyboardHint();
            }
            if (Put(m.Settings, "ScreenFit", values["ScreenFit"]) | Put(m.Settings, "ScreenBars", values["ScreenBars"]))
                SetView(m);
            if (m.AudioEnabled && (Put(m.Settings, "AdaptiveAudio", values["AdaptiveAudio"]) |
                Put(m.Settings, "StableAudio", values["StableAudio"])))
            {
                int mode = ((bool)values["AdaptiveAudio"] ? 1 : 0) | ((bool)values["StableAudio"] ? 2 : 0);
                m.RequestedAudioMode = mode;
                m.AudioDeadline = MirrorWindow.SetAudioMode(m.Handle, mode) ? DateTime.UtcNow.AddSeconds(5) : DateTime.MinValue;
                RenderAudioStatus(m);
            }
            bool changed = false;
            foreach (string key in RateKeys) changed |= Put(m.Settings, key, values[key]);
            if (!changed || !(bool)m.Settings["Control"] || m.Stats.FixedRateOnly) return;
            int rate = VideoTarget(m.Settings, m.FpsLimit, m.Device.Wireless);
            int min = (bool)m.Settings["AdaptiveBitrate"] ? Math.Min(rate, (int)m.Settings["MinimumMbps"]) : -1;
            if (!MirrorWindow.SetRate(m.Handle, rate, min))
            {
                RateFeedback(m, Localization.Text("Нет подтверждения от телефона. Настройки применятся при следующем запуске."));
                return;
            }
            RateFeedback(m, Localization.Text("Применяем битрейт…"));
            m.RequestedRate = rate;
            m.RateDeadline = DateTime.UtcNow.AddSeconds(5);
        }

        void RateFeedback(MirrorSession m, string text)
        {
            m.RequestedRate = 0;
            m.RateStatus = text;
            if (m == SelectedMirror) RenderRateStatus(m);
        }

        void RenderRateStatus(MirrorSession m)
        {
            var status = Get<TextBlock>("RateStatus");
            status.Text = m == null ? "" : !(bool)m.Settings["Control"]
                ? Localization.Text("Для изменения битрейта нужен доступ к управлению телефоном.")
                : m.Stats.FixedRateOnly ? Localization.Text("Кодировщик отклонил изменение. Новое значение сохранено для следующего запуска.")
                : m.RateStatus;
            status.Visibility = string.IsNullOrEmpty(status.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
