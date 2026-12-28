using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Karina
{
    internal sealed class PictureControls : IDisposable
    {
        readonly MemoryMappedFile mapping;
        readonly MemoryMappedViewAccessor view;

        internal PictureControls(ProcessStartInfo start)
        {
            string name = @"Local\Karina.Picture." + Guid.NewGuid().ToString("N");
            mapping = MemoryMappedFile.CreateNew(name, 28);
            try { view = mapping.CreateViewAccessor(); }
            catch { mapping.Dispose(); throw; }
            start.EnvironmentVariables["KARINA_PICTURE"] = name;
        }

        internal void Write(int[] controls, bool bypass)
        {
            view.WriteArray<int>(0, controls, 0, 6);
            view.Write(24, bypass ? 1 : 0);
        }

        public void Dispose() { view.Dispose(); mapping.Dispose(); }
    }

    public sealed partial class App
    {
        // The last six values match the native picture control mapping.
        static readonly string[] QualitySliders = {
            "ManualMbps", "MinimumMbps", "Brightness", "Contrast", "Saturation", "Sharpness", "Gamma", "Temperature"
        };
        static readonly int[][] Looks = {
            new[] {0, 100, 100, 0, 100, 0}, new[] {0, 108, 130, 15, 100, 0},
            new[] {-3, 110, 93, 10, 106, 20}, new[] {3, 108, 110, 35, 108, -5}
        };
        readonly DispatcherTimer qualitySave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        bool adjustingPicture;
        CancellationTokenSource testCancellation;
        VideoEncoder recommendation;

        static Dictionary<string, object> FallbackVideo(Dictionary<string, object> values)
        {
            var fallback = new Dictionary<string, object>(values);
            fallback["DecoderMode"] = 0;
            return fallback;
        }

        static int VideoTarget(Dictionary<string, object> values, int fps, bool wifi)
        {
            return (bool)values["ManualRate"] ? (int)values["ManualMbps"] :
                Protocol.TargetMbps((int)values["Quality"], fps, wifi, (bool)values["HighFpsBitrate"]);
        }

        internal static string[] VideoArguments(Device phone, Dictionary<string, object> values,
            int fps, bool audio, VideoEncoder encoder, bool test)
        {
            bool control = !test && (bool)values["Control"];
            var args = Protocol.MirrorArguments(phone.Serial, (int)values["Quality"], fps, !test && audio, control,
                !test && (bool)values["AlwaysOnTop"], !test && (bool)values["ClipboardSync"], (int)values["KeyboardMode"] == 0,
                !test && (bool)values["ScreenOff"], phone.Wireless, encoder == null ? "h264" : encoder.Codec,
                encoder == null ? null : encoder.Name, (bool)values["HighFpsBitrate"],
                (bool)values["ManualRate"] ? (int)values["ManualMbps"] : 0, (int)values["DecoderMode"], (bool)values["LowLatency"]).ToList();
            string options = "--video-codec-options=i-frame-interval:int=2";
            if ((bool)values["AdaptiveBitrate"])
            {
                options += ",karina-adaptive:int=1";
                int floor = Math.Min((int)values["MinimumMbps"], VideoTarget(values, fps, phone.Wireless));
                if (floor > 0) options += ",karina-min:int=" + (floor * 1000000);
            }
            args.Add(options);
            if (test) args.Add("--time-limit=6");
            return args.ToArray();
        }

        static PictureControls ConfigureVideo(ProcessStartInfo start, Dictionary<string, object> settings)
        {
            start.EnvironmentVariables.Remove("KARINA_PICTURE");
            if ((bool)settings["LowLatency"])
            {
                start.EnvironmentVariables["KARINA_LOW_LATENCY"] = "1";
                return null;
            }
            start.EnvironmentVariables.Remove("KARINA_LOW_LATENCY");
            var picture = new PictureControls(start);
            picture.Write(QualitySliders.Skip(2).Select(key => (int)settings[key]).ToArray(), false);
            return picture;
        }

        void InitializeQuality()
        {
            qualitySave.Tick += (s,e) => FlushQuality();

            foreach (var name in QualitySliders)
            {
                string key = name;
                Get<Slider>(key).ValueChanged += (s,e) =>
                {
                    if (applyingPreset || adjustingPicture) return;
                    if (key == "ManualMbps" || key == "MinimumMbps") UpdateFrameRateSummary();
                    else UpdatePicture(true);
                    ClearTest();
                    qualitySave.Stop();
                    qualitySave.Start();
                };
            }
            foreach (string key in new[] {"ManualRate", "LowLatency", "AdaptiveBitrate", "HighFpsBitrate"})
            {
                Get<CheckBox>(key).Checked += (s,e) => QualityModeChanged();
                Get<CheckBox>(key).Unchecked += (s,e) => QualityModeChanged();
            }
            foreach (string key in new[] {"DecoderMode", "Quality", "FrameRate", "StreamPreset"})
                Get<ComboBox>(key).SelectionChanged += (s,e) => { if (!applyingPreset) ClearTest(); };
            Get<ComboBox>("DecoderMode").SelectionChanged += (s,e) => SaveStreamSettings();
            Get<ComboBox>("PicturePreset").SelectionChanged += (s,e) =>
            {
                int index = Get<ComboBox>("PicturePreset").SelectedIndex;
                if (applyingPreset || adjustingPicture || index < 0 || index >= Looks.Length) return;
                adjustingPicture = true;
                try
                {
                    for (int i=0; i<6; i++) Get<Slider>(QualitySliders[i+2]).Value = Looks[index][i];
                    Get<CheckBox>("BypassPicture").IsChecked = false;
                }
                finally { adjustingPicture = false; }
                UpdatePicture(true);
                ClearTest();
                SaveStreamSettings();
            };
            Get<CheckBox>("BypassPicture").Checked += (s,e) => UpdatePicture(true);
            Get<CheckBox>("BypassPicture").Unchecked += (s,e) => UpdatePicture(true);
            Get<Button>("TestPerformance").Click += async (s,e) => await TestPerformance();
            Get<Button>("ApplyPerformance").Click += (s,e) =>
            {
                if (recommendation == null || !CanFindVideoEncoders) return;
                applyingPreset = true;
                try { RenderVideoEncoderChoices(recommendation); }
                finally { applyingPreset = false; }
                SaveStreamSettings();
                Get<TextBlock>("TestProgress").Text = Localization.Text("Рекомендация сохранена для этого подключения.");
                Get<Button>("ApplyPerformance").Visibility = Visibility.Collapsed;
                recommendation = null;
            };
        }

        void FlushQuality()
        {
            if (!qualitySave.IsEnabled) return;
            qualitySave.Stop();
            SaveStreamSettings();
        }

        void QualityModeChanged()
        {
            if (applyingPreset) return;
            UpdateFrameRateSummary();
            ClearTest();
        }

        void RestoreQuality(Dictionary<string, object> values)
        {
            foreach (string name in QualitySliders)
            {
                object raw;
                var slider = Get<Slider>(name);
                if (values.TryGetValue(name, out raw) && raw is int && (int)raw >= slider.Minimum && (int)raw <= slider.Maximum)
                    slider.Value = (int)raw;
            }
            Get<CheckBox>("BypassPicture").IsChecked = false;
            Get<TextBlock>("PictureHint").Text = "";
            UpdatePicture(false);
            UpdateFrameRateSummary();
        }

        void UpdatePicture(bool publish)
        {
            if (adjustingPicture || publish && applyingPreset) return;
            int[] controls = QualitySliders.Skip(2).Select(key => (int)Get<Slider>(key).Value).ToArray();
            int preset = Array.FindIndex(Looks, p => p.SequenceEqual(controls));
            adjustingPicture = true;
            try { Get<ComboBox>("PicturePreset").SelectedIndex = preset < 0 ? Looks.Length : preset; }
            finally { adjustingPicture = false; }
            for (int i=0; i<controls.Length; i++)
            {
                string text = i == 4 ? (controls[i]/100.0).ToString("0.00") :
                    controls[i].ToString() + (i >= 1 && i <= 3 ? "%" : "");
                Get<TextBlock>(QualitySliders[i+2]+"Value").Text = text;
            }
            var active = SelectedMirror;
            if (active == null || active.Picture == null || !active.Device.SameConnection(streamProfileDevice)) return;
            for (int i=0; i<controls.Length; i++) active.Settings[QualitySliders[i+2]] = controls[i];
            active.Picture.Write(controls, Get<CheckBox>("BypassPicture").IsChecked == true);
            if (active.Stats != null && active.Stats.FilterUnavailable)
                Get<TextBlock>("PictureHint").Text = Localization.Text("Фильтры недоступны на этом устройстве. Показан оригинал.");
        }

        void RenderQuality(int rate)
        {
            bool manual = Get<CheckBox>("ManualRate").IsChecked == true;
            Get<DockPanel>("ManualMbpsRow").Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            Get<CheckBox>("HighFpsBitrate").Visibility = !manual ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ManualMbpsValue").Text = rate.ToString();
            bool adaptive = Get<CheckBox>("AdaptiveBitrate").IsChecked == true;
            Get<DockPanel>("MinimumMbpsRow").Visibility = adaptive ? Visibility.Visible : Visibility.Collapsed;
            var floor = Get<Slider>("MinimumMbps");
            bool wasAdjusting = adjustingPicture;
            adjustingPicture = true;
            floor.Maximum = rate;
            adjustingPicture = wasAdjusting;
            Get<TextBlock>("MinimumMbpsValue").Text = floor.Value == 0 ? Localization.Text("Авто") : floor.Value.ToString();
            UpdatePictureAvailability();
        }

        void UpdatePictureAvailability()
        {
            var panel = Get<Expander>("PicturePanel");
            bool lowLatency = Get<CheckBox>("LowLatency").IsChecked == true;
            panel.IsEnabled = !lowLatency && testCancellation == null;
            System.Windows.Automation.AutomationProperties.SetHelpText(panel, lowLatency
                ? Localization.Text("Отключите минимальную задержку в разделе «Кодеки и задержка»")
                : Localization.Text("Цвет, яркость, резкость"));
        }

        void UpdateQualityButtons(bool editable)
        {
            var m = SelectedMirror;
            bool live = m != null && !starting && !m.StopRequested && streamProfileIdentity != null && m.Device.SameConnection(streamProfileDevice);
            bool rate = live && (bool)m.Settings["Control"] && !m.Stats.FixedRateOnly;
            foreach (string name in RateKeys) Get<Control>(name).IsEnabled = editable || rate;
            Get<CheckBox>("LowLatency").IsEnabled = editable;
            Get<CheckBox>("AutoReconnect").IsEnabled = editable || live;
            foreach (string key in new[] { "ScreenFit", "ScreenBars", "ViewZoom", "ResetZoom" })
                Get<Control>(key).IsEnabled = editable || live;
            bool sound = live ? m.AudioEnabled : editable && Get<CheckBox>("Audio").IsChecked == true;
            Get<Slider>("PlaybackVolume").IsEnabled = sound;
            Get<CheckBox>("AdaptiveAudio").IsEnabled = sound;
            Get<CheckBox>("StableAudio").IsEnabled = sound;
            RenderAudioStatus(m);
            Get<TextBlock>("LiveHint").Visibility = m == null ? Visibility.Collapsed : Visibility.Visible;
            RenderRateStatus(m);
            Get<Button>("TestPerformance").IsEnabled = CanFindVideoEncoders || testCancellation != null;
            Get<CheckBox>("BypassPicture").IsEnabled = SelectedMirror != null;
            Get<Button>("ApplyPerformance").IsEnabled = CanFindVideoEncoders;
            UpdatePictureAvailability();
        }

        void ClearTest()
        {
            recommendation = null;
            Get<Button>("ApplyPerformance").Visibility = Visibility.Collapsed;
            Get<TextBlock>("TestProgress").Text = Get<TextBlock>("TestResults").Text = "";
        }

        internal sealed class Trial
        {
            internal VideoEncoder Encoder;
            internal double Sent, Fps, Loss, Mbps, Cost, Spread;
            internal string Decoder;
            internal double Score { get { return Fps * (1 - Loss) - Spread * 0.3 - Cost * 0.25; } }
        }

        internal static Trial MeasureTrial(VideoEncoder encoder, string output)
        {
            var sent = new List<int>();
            var shown = new List<int>();
            var rates = new List<double>();
            var stats = new StreamStats("", "", 0, true);
            int skipped = 0;
            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("KARINA_RATE ") && stats.ReadMirrorTelemetry(line) && stats.SentFps.HasValue)
                {
                    sent.Add(stats.SentFps.Value);
                    rates.Add(stats.Bitrate.Value);
                }
                else if (!stats.ReadMirrorTelemetry(line))
                {
                    var match = ScrcpyFps.Match(line.Trim());
                    int fps, drops;
                    if (!match.Success || !int.TryParse(match.Groups[1].Value, out fps)) continue;
                    int.TryParse(match.Groups[2].Value, out drops);
                    shown.Add(fps);
                    skipped += drops;
                }
            }
            if (sent.Count < 2 || shown.Count < 2 || sent.Average() < 10 || shown.Sum() == 0) return null;
            double avg = shown.Average();
            return new Trial { Encoder = encoder, Sent = sent.Average(), Fps = avg, Mbps = rates.Average(),
                Decoder = stats.Decoder ?? "—", Loss = (double)skipped / (shown.Sum()+skipped),
                Cost = (stats.DecodeMs ?? 0) + (stats.PresentMs ?? 0),
                Spread = Math.Sqrt(shown.Average(x => (x-avg)*(x-avg))) };
        }

        async Task TestPerformance()
        {
            if (testCancellation != null) { testCancellation.Cancel(); return; }
            if (!CanFindVideoEncoders) return;
            FlushQuality();
            ClearTest();
            var device = streamProfileDevice;
            int generation = streamProfileGeneration;
            var settings = CaptureStreamSettings();
            int fps = SelectedFrameRate();
            var progress = Get<TextBlock>("TestProgress");
            var results = Get<TextBlock>("TestResults");
            var button = Get<Button>("TestPerformance");
            var trials = new List<Trial>();
            testCancellation = CancellationTokenSource.CreateLinkedTokenSource(profileLifetime.Token);
            var token = testCancellation.Token;
            button.Content = Localization.Text("Отменить");
            UpdateButtons();
            try
            {
                progress.Text = Localization.Text("Получаем список кодировщиков…");
                var list = await ReadEncoders(device, token);
                token.ThrowIfCancellationRequested();
                bool unknown;
                videoEncoders = VideoEncoder.ParseAvailable(list, out unknown);
                var selected = SelectedVideoEncoder();
                applyingPreset = true;
                try { RenderVideoEncoderChoices(selected); } finally { applyingPreset = false; }
                // Keep the screen-sharing part of the test under 25 seconds.
                var candidates = videoEncoders.GroupBy(e => e.Codec)
                    .Select(group => group.FirstOrDefault(e => e.Matches(selected)) ?? group.First()).ToArray();
                if (candidates.Length == 0)
                {
                    progress.Text = Localization.Text("Подходящие кодировщики не найдены. Используйте автоматический H.264.");
                    return;
                }
                for (int i=0; i<candidates.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var encoder = candidates[i];
                    progress.Text = string.Format(Localization.Text("Проба {0} из {1} · {2} · 6 секунд"), i+1, candidates.Length, encoder.CodecLabel);
                    var args = VideoArguments(device, settings, fps, false, encoder, true);
                    var start = Commands.StartInfo(Path.Combine(runtime, "scrcpy.exe"), args);
                    start.EnvironmentVariables["ADB"] = Adb;
                    start.EnvironmentVariables["SCRCPY_ICON_DIR"] = runtime;
                    string result = encoder.CodecLabel + " · ";
                    try
                    {
                        using (var picture = ConfigureVideo(start, settings))
                        {
                            var run = await Commands.RunCancellable(start, 18000, token);
                            token.ThrowIfCancellationRequested();
                            var trial = run.ExitCode == 0 ? MeasureTrial(encoder, run.Combined) : null;
                            if (trial != null)
                            {
                                trials.Add(trial);
                                result += string.Format(Localization.Text("{0} · телефон {1:0.#} FPS · ПК {2:0.#} FPS · пропуски {3:0.#}% · {4:0.#} Мбит/с"),
                                    trial.Decoder, trial.Sent, trial.Fps, trial.Loss*100, trial.Mbps);
                            }
                            else result += run.ExitCode == 0 ? Localization.Text("Мало данных. Добавьте движение на экране.") :
                                Localization.Text("Не удалось запустить этот режим.");
                        }
                    }
                    catch (TimeoutException) { result += Localization.Text("Время ожидания истекло."); }
                    token.ThrowIfCancellationRequested();
                    results.Text += result + Environment.NewLine;
                    AddLog(result);
                }
                var best = trials.OrderByDescending(t => t.Score).FirstOrDefault();
                if (best == null)
                {
                    progress.Text = Localization.Text("Нет подходящих проб. Проверьте подключение и повторите тест с движением.");
                    return;
                }
                recommendation = best.Encoder;
                progress.Text = Localization.Text("Рекомендуемый кодировщик · ") + recommendation.Label;
                Get<Button>("ApplyPerformance").Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) { if (!closing) ClearTest(); }
            catch (Exception ex)
            {
                if (!closing && generation == streamProfileGeneration)
                {
                    progress.Text = Localization.Text("Не удалось выполнить тест. Подробности в журнале.");
                    AddLog(ex.Message);
                }
            }
            finally
            {
                testCancellation.Dispose();
                testCancellation = null;
                button.Content = Localization.Text("Проверить производительность");
                UpdateButtons();
            }
        }

        async Task<string> ReadEncoders(Device device, CancellationToken token)
        {
            var start = Commands.StartInfo(Path.Combine(runtime, "scrcpy.exe"), new[] { "--serial=" + device.Serial, "--list-encoders" });
            start.EnvironmentVariables["ADB"] = Adb;
            var result = await Commands.RunCancellable(start, 10000, token);
            if (result.ExitCode != 0 || !result.Combined.Contains("List of video encoders:"))
                throw new IOException(result.Combined);
            return result.Combined;
        }
    }
}
