using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Karina
{
    // One instance per launch, even when two phones have the same model.
    internal sealed class StreamStats
    {
        internal readonly string Name;
        internal int Limit;
        internal readonly bool TracksDrops;
        internal readonly NativeMonitorServer Monitor;
        internal readonly Stopwatch Age = Stopwatch.StartNew();
        internal string Details;
        internal long Drops;
        internal long LongIntervals, LongIntervalMs;
        internal double? Fps, Bitrate, Feedback;
        internal double? TargetMbps;
        internal int? AudioBufferMs, SentFps;
        internal int? AudioMode;
        internal long AudioGaps;
        internal double SilenceMs;
        internal bool LowLatency;
        internal readonly WifiPriority Priority = new WifiPriority();
        internal int? FileLimit;
        internal string RateReason;
        readonly Queue<double> recentGaps = new Queue<double>();
        internal bool SuggestStableAudio
        {
            get
            {
                return LowLatency && (AudioMode.GetValueOrDefault() & 2) == 0 &&
                    recentGaps.Count >= 3 && Age.Elapsed.TotalSeconds - recentGaps.Peek() <= 15;
            }
        }
        internal bool FixedRateOnly;
        internal int PlayerId, RateChanges;
        internal string Decoder;
        internal double? DecodeMs, PresentMs;
        internal bool FilterUnavailable;
        internal string Resources = "";
        internal bool Sampling;
        double decodeTime, presentTime;
        double? previousTarget;
        double rateTime;
        double congestionUntil;

        internal void ManualRateApplied()
        {
            Priority.Sample("steady", Stopwatch.GetTimestamp());
            RateReason = "manual";
            congestionUntil = 0;
        }

        internal bool ReadMirrorTelemetry(string line, bool wireless = false)
        {
            int pos = line.IndexOf("KARINA_", StringComparison.Ordinal);
            if (pos < 0) return false;
            string[] fields = line.Substring(pos).Trim().Split(' ');
            int target, measured, sent = 0;
            if (fields[0] == "KARINA_FRAME_GAP" && fields.Length == 2 &&
                int.TryParse(fields[1], out measured) && measured >= 250)
            {
                // Static content and deliberate pauses can produce these intervals too.
                LongIntervals++;
                LongIntervalMs += measured;
                return true;
            }
            if (fields[0] == "KARINA_DECODE" && fields.Length == 4 && int.TryParse(fields[3], out measured) && measured >= 0)
            {
                Decoder = fields[1] + " · " + fields[2];
                DecodeMs = measured / 1000.0;
                decodeTime = Age.Elapsed.TotalSeconds;
                return true;
            }
            if (fields[0] == "KARINA_PRESENT" && fields.Length == 2 && int.TryParse(fields[1], out measured) && measured >= 0)
            {
                PresentMs = measured / 1000.0;
                presentTime = Age.Elapsed.TotalSeconds;
                return true;
            }
            if (fields[0] == "KARINA_FILTER_UNAVAILABLE") { FilterUnavailable = true; return true; }
            if (fields[0] == "KARINA_RATE" && (fields.Length == 3 ||
                (fields.Length == 4 || fields.Length == 5) && int.TryParse(fields[3], out sent) && sent >= 0) && int.TryParse(fields[1], out target)
                && int.TryParse(fields[2], out measured) && target > 0 && measured >= 0)
            {
                string reason = fields.Length == 5 ? fields[4] : null;
                if (reason != null && reason != "pressure" && reason != "blocked" && reason != "down" &&
                    reason != "up" && reason != "clear" && reason != "steady") return false;
                SentFps = fields.Length >= 4 ? (int?)sent : null;
                double next = target / 1000000.0;
                if (wireless && reason != null) Priority.Sample(reason, Stopwatch.GetTimestamp());
                if (reason == "down" || reason == "blocked")
                    congestionUntil = Age.Elapsed.TotalSeconds + 10;
                if (reason == "up") congestionUntil = 0;
                if (reason == "down" || reason == "up") RateReason = reason;
                if (TargetMbps.HasValue && TargetMbps.Value != next) { previousTarget = TargetMbps; RateChanges++; }
                TargetMbps = next;
                Bitrate = measured / 1000000.0;
                rateTime = Age.Elapsed.TotalSeconds;
                return true;
            }
            if (fields[0] == "KARINA_AUDIO" && (fields.Length == 2 || fields.Length == 3 &&
                int.TryParse(fields[2], out sent) && sent >= 0 && sent <= 3) && int.TryParse(fields[1], out target) && target > 0)
            {
                AudioBufferMs = target;
                if (fields.Length == 3)
                {
                    if (AudioMode != sent) recentGaps.Clear();
                    AudioMode = sent;
                }
                return true;
            }
            if (fields[0] == "KARINA_UNDERRUN" && fields.Length == 4 &&
                int.TryParse(fields[1], out target) && target >= 0 &&
                int.TryParse(fields[2], out measured) && measured >= 0 &&
                int.TryParse(fields[3], out sent) && sent > 0)
            {
                AudioGaps += target;
                SilenceMs += 1000.0 * measured / sent;
                for (int i = 0; i < Math.Min(3, target); i++)
                {
                    if (recentGaps.Count == 3) recentGaps.Dequeue();
                    recentGaps.Enqueue(Age.Elapsed.TotalSeconds);
                }
                return true;
            }
            if (fields[0] == "KARINA_RATE_UNSUPPORTED") FixedRateOnly = true;
            return false;
        }
        internal long? LastDrops;
        internal bool Low, Stalled;
        internal readonly Queue<Sample> History = new Queue<Sample>();
        internal sealed class Sample
        {
            internal double Time;
            internal double?[] Values;
        }

        double lastSample = -1, lastBytesTime, totalFps;
        long lastBytes;
        int samples;
        internal StreamStats(string name, string details, int limit, bool tracksDrops, NativeMonitorServer monitor = null)
        {
            Name = name;
            Details = details;
            Limit = limit;
            TracksDrops = tracksDrops;
            Monitor = monitor;
        }

        public override string ToString() { return Name; }
        internal static string FormatDuration(TimeSpan time)
        {
            return string.Format("{0:00}:{1:00}:{2:00}", time.Ticks / TimeSpan.TicksPerHour, time.Minutes, time.Seconds);
        }
        internal string Duration { get { return FormatDuration(Age.Elapsed); } }

        internal void Report(double? fps, long? dropped)
        {
            Fps = fps;
            LastDrops = dropped;
            Drops += dropped ?? 0;
            double now = Age.Elapsed.TotalSeconds;
            if (fps.HasValue) { samples++; totalFps += fps.Value; }
            lastSample = now;
            History.Enqueue(new Sample { Time = now, Values = new double?[] { fps, dropped, Bitrate, Feedback } });
            Trim(now);
        }

        internal void Trim(double now)
        {
            while (History.Count > 120 || History.Count > 0 && History.Peek().Time < now - 60) History.Dequeue();
            if (lastSample >= 0 && now - lastSample > 3) { Fps = null; LastDrops = null; }
            if (Monitor == null && now - rateTime > 3) { Bitrate = null; SentFps = null; }
            if (now - decodeTime > 3) DecodeMs = null;
            if (now - presentTime > 3) PresentMs = null;
        }

        internal string PerformanceDetails()
        {
            double rendered = History.Sum(h => h.Values[0] ?? 0);
            double lost = History.Sum(h => h.Values[1] ?? 0);
            string line = Decoder ?? "";
            if (DecodeMs.HasValue) line += Localization.Text(" · Декодирование ") + DecodeMs.Value.ToString("0.00") + Localization.Text(" мс");
            if (PresentMs.HasValue) line += Localization.Text(" · Вывод ") + PresentMs.Value.ToString("0.00") + Localization.Text(" мс");
            if (DecodeMs > 80 || PresentMs > 80)
                line += Localization.Text(" · Высокая задержка изображения. Уменьшите битрейт или разрешение.");
            if (Age.Elapsed.TotalSeconds < congestionUntil)
                line += Environment.NewLine + Localization.Text("Задержки при отправке видео. Уменьшите битрейт или используйте USB.");
            if (RateReason == "down") line += Environment.NewLine + Localization.Text("Битрейт снижен из-за задержек отправки.");
            if (RateReason == "up") line += Environment.NewLine + Localization.Text("Канал стабилен. Битрейт повышен.");
            if (RateReason == "manual") line += Environment.NewLine + Localization.Text("Битрейт задан вручную.");
            if (FileLimit.HasValue) line += Environment.NewLine + Localization.Text("Общий лимит файлов по Wi-Fi, МБ/с: ") + FileLimit;
            if (SuggestStableAudio) line += Environment.NewLine + Localization.Text("Звук прерывается. Включите «Устойчивый звук» в быстрых настройках.");
            if (previousTarget.HasValue) line += Localization.Text(" · Смен битрейта ") + RateChanges + " (" + previousTarget.Value.ToString("0.##") + " → " + TargetMbps.Value.ToString("0.##") + ")";
            if (rendered+lost > 0) line += Localization.Text(" · Пропуски за минуту ") + (lost*100/(lost+rendered)).ToString("0.0") + "%";
            var recent = History.Where(h => h.Values[0].HasValue && h.Time >= Age.Elapsed.TotalSeconds-10).ToArray();
            if (recent.Length >= 3 && Fps.HasValue)
            {
                line += " · " + recent.Min(h => h.Values[0]) + "–" + recent.Max(h => h.Values[0]) + " FPS";
                double drops = recent.Sum(h => h.Values[1] ?? 0);
                if (drops >= 3 && drops * 19 > recent.Sum(h => h.Values[0].Value))
                    line += Environment.NewLine + Localization.Text("Частые пропуски на ПК. Попробуйте аппаратный декодер или меньшее разрешение.");
            }
            if (FilterUnavailable) line += Environment.NewLine + Localization.Text("Фильтры недоступны на этом устройстве. Показан оригинал.");
            return line.Trim(' ', '·') + (Resources.Length == 0 ? "" : Environment.NewLine + Resources);
        }

        // Sample only the selected mirror, off the UI thread. Some Windows
        // drivers have no VideoDecode counters. Never substitute 0% for missing data.
        internal async void SampleResources()
        {
            if (PlayerId <= 0 || Sampling || !Age.IsRunning) return;
            Sampling = true;
            try
            {
                Resources = await Task.Run(() =>
                {
                    using (var player = Process.GetProcessById(PlayerId))
                    {
                        var counters = new List<PerformanceCounter>();
                        try
                        {
                            try
                            {
                                string prefix = "pid_" + PlayerId + "_";
                                var engines = new PerformanceCounterCategory("GPU Engine");
                                foreach (var name in engines.GetInstanceNames().Where(n => n.StartsWith(prefix) && n.Contains("engtype_VideoDecode")))
                                {
                                    var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                                    counters.Add(counter);
                                    counter.NextValue();
                                }
                            }
                            catch (Exception) { /* Optional GPU driver counters. */ }
                            var start = player.TotalProcessorTime;
                            var clock = Stopwatch.StartNew();
                            System.Threading.Thread.Sleep(500);
                            player.Refresh();
                            double cpu = (player.TotalProcessorTime - start).TotalSeconds * 100 / clock.Elapsed.TotalSeconds / Environment.ProcessorCount;
                            string gpu = "—";
                            try { if (counters.Count > 0) gpu = Math.Min(100, counters.Max(c => c.NextValue())).ToString("0.#") + "%"; }
                            catch (Exception) { }
                            return "scrcpy · CPU " + cpu.ToString("0.#") + "% · RAM " + (player.WorkingSet64 / 1048576) + " MB · GPU Video Decode " + gpu;
                        }
                        finally { foreach (var counter in counters) counter.Dispose(); }
                    }
                });
            }
            catch (Exception) { Resources = ""; }
            finally { Sampling = false; }
        }

        internal void ReadMonitor(MonitorMetrics current)
        {
            double now = Age.Elapsed.TotalSeconds;
            double elapsed = now - lastBytesTime;
            if (elapsed < 0.5) return;
            Bitrate = (current.VideoBytes - lastBytes) * 8.0 / elapsed / 1000000.0;
            Feedback = current.Stalled ? null : current.FeedbackMs;
            if(current.VideoRate>0)Limit=current.VideoRate;
            if(current.TargetKbps>0)
            {
                double next=current.TargetKbps/1000.0;
                if(TargetMbps.HasValue && TargetMbps.Value!=next){previousTarget=TargetMbps;RateChanges++;}
                TargetMbps=next;
            }
            lastBytes = current.VideoBytes;
            lastBytesTime = now;
            Report(current.Stalled ? 0 : current.Fps, Math.Max(0, current.TotalDrops - Drops));
        }

        internal string Summary()
        {
            string avg = samples == 0 ? "—" : (totalFps / samples).ToString("0.#");
            return Name + " · " + Duration + Localization.Text(" · Средний FPS ") + avg +
                (TracksDrops ? Localization.Text(" · Пропуски ") + Drops : "") + AudioSummary() +
                (LongIntervals == 0 ? "" : string.Format(Localization.Text(" · Интервалы между кадрами от 250 мс, включая статичный экран и паузы: {0} ({1} мс)"), LongIntervals, LongIntervalMs));
        }

        internal string AudioSummary()
        {
            return !AudioBufferMs.HasValue && AudioGaps == 0 ? "" :
                string.Format(Localization.Text(" · Перебои звука: {0} ({1:0.#} мс)"), AudioGaps, SilenceMs);
        }
    }

    internal sealed class StreamDiagnostics
    {
        readonly Window window;
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        readonly ComboBox sources, metric, filter;
        readonly Canvas plot;
        readonly ListBox log;
        readonly Expander panel;
        readonly List<Entry> events = new List<Entry>();
        int characters;
        bool changing;
        StreamStats iphone;
        internal StreamStats SecondScreen;
        T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        internal StreamStats Current { get { return sources.SelectedItem as StreamStats; } }
        static string T(string text) { return Localization.Text(text); }

        internal StreamDiagnostics(Window owner)
        {
            window = owner;
            sources = Get<ComboBox>("StatsSource");
            metric = Get<ComboBox>("StatsMetric");
            plot = Get<Canvas>("StatsPlot");
            panel = Get<Expander>("StatsPanel");
            log = Get<ListBox>("Log");
            filter = Get<ComboBox>("LogFilter");
            sources.SelectionChanged += (s, e) => SelectSource();
            metric.SelectionChanged += (s, e) => Render();
            plot.SizeChanged += (s, e) => Render();
            panel.Expanded += (s, e) => Render();
            panel.IsVisibleChanged += (s, e) => Render();
            timer.Tick += (s, e) => Tick();
            owner.Closed += (s, e) => timer.Stop();
            filter.SelectionChanged += (s, e) => Rebuild();
            Get<Button>("LogCopy").Click += (s, e) => Export(false);
            Get<Button>("LogExport").Click += (s, e) => Export(true);
        }

        internal StreamStats Start(string name, string details, int limit, bool drops, NativeMonitorServer monitor = null)
        {
            var stream = new StreamStats(name, details, limit, drops, monitor);
            sources.Items.Add(stream);
            if (sources.SelectedIndex < 0) sources.SelectedItem = stream;
            if (!timer.IsEnabled) timer.Start();
            if (monitor != null) SecondScreen = stream;
            return stream;
        }

        internal void End(StreamStats stream)
        {
            if (stream == null || !sources.Items.Contains(stream)) return;
            stream.Age.Stop();
            if (stream.Monitor != null) stream.Drops = stream.Monitor.Metrics.TotalDrops;
            if (SecondScreen == stream) SecondScreen = null;
            Append(stream.Summary());
            sources.Items.Remove(stream);
            if (sources.Items.Count == 0) timer.Stop();
            else if (sources.SelectedIndex < 0) sources.SelectedIndex = 0;
        }

        internal void IPhoneSample(string name, string size, int? fps)
        {
            if (name == null) { End(iphone); iphone = null; return; }
            if (iphone == null)
            {
                iphone = Start(name, size, 0, false);
                Append(T("Запуск трансляции: ") + name);
            }
            iphone.Details = size + T(" · Входной поток");
            if (fps.HasValue) iphone.Report(fps, null);
        }

        void Tick()
        {
            if (Current != null && panel.IsVisible && panel.IsExpanded && Current.Age.Elapsed.Seconds % 3 == 0)
                Current.SampleResources();
            foreach (StreamStats stream in sources.Items)
            {
                stream.Trim(stream.Age.Elapsed.TotalSeconds);
                if (stream.Monitor == null) continue;
                var m = stream.Monitor.Metrics;
                stream.ReadMonitor(m);
                if (m.Stalled != stream.Stalled || m.LowFps != stream.Low)
                {
                    bool warning = m.Stalled || m.LowFps;
                    Append(stream.Name + " · " + (m.Stalled ? stream.Monitor.Status :
                        m.LowFps ? T("Частота кадров снизилась.") : T("Вывод кадров восстановлен.")), warning ? 1 : 0);
                    stream.Stalled = m.Stalled;
                    stream.Low = m.LowFps;
                }
            }
            Render();
        }

        void SelectSource()
        {
            var current = Current;
            Get<StackPanel>("StatsContent").Visibility = current == null ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("StatsEmpty").Visibility = current == null ? Visibility.Visible : Visibility.Collapsed;
            if (current == null) return;
            changing = true;
            metric.SelectedIndex = 0;
            for (int i = 1; i < metric.Items.Count; i++)
                ((ComboBoxItem)metric.Items[i]).Visibility = (i == 1 ? current.TracksDrops : current.Monitor != null || i == 2 && current.TracksDrops)
                    ? Visibility.Visible : Visibility.Collapsed;
            changing = false;
            Render();
        }

        void Render()
        {
            var current = Current;
            if (changing || current == null || !panel.IsVisible || !panel.IsExpanded || metric.SelectedIndex < 0) return;
            int index = metric.SelectedIndex;
            string details = current.Details;
            if(current.Monitor!=null)
            {
                var video=current.Monitor.Metrics;
                details+=" · "+video.CaptureMethod+" · "+video.VideoCodec.ToUpperInvariant();
            }
            if (current.TargetMbps.HasValue) details += T(" · Цель ") + current.TargetMbps.Value.ToString("0.##") + T(" Мбит/с");
            if (current.AudioBufferMs.HasValue) details += T(" · Буфер звука ") + current.AudioBufferMs + T(" мс");
            details += current.AudioSummary();
            if (current.FixedRateOnly) details += T(" · Кодировщик отклонил смену битрейта");
            if (current.Limit > 0) details += T(" · Лимит ") + current.Limit + " FPS";
            if (current.SentFps.HasValue) details += T(" · С телефона ") + current.SentFps + " FPS";
            if (current.TracksDrops && current.Fps.HasValue) details += T(" · На ПК ") + current.Fps.Value.ToString("0.#") + " FPS";
            if (current.TracksDrops) details += T(" · Пропуски ") + current.Drops;
            if (current.TracksDrops)
            {
                string performance = current.PerformanceDetails();
                if (performance.Length > 0) details += Environment.NewLine + performance;
            }
            if (current.Monitor != null)
            {
                var m = current.Monitor.Metrics;
                details += Environment.NewLine + string.Format(T("Отправлено {0} · Декодировано {1} · На вывод {2} · Сброшено на ПК {3}"),
                    m.Sent, m.Decoded, m.Rendered, m.Dropped);
                if(m.Congested)details+=T(" · задержки Wi-Fi");
                if (m.Stalled || m.LowFps)
                    details += Environment.NewLine + (m.Stalled ? current.Monitor.Status : T("Частота кадров снизилась."));
            }
            Get<TextBlock>("StatsDetails").Text = details;
            Get<TextBlock>("StatsDuration").Text = current.Duration;
            double? value = new double?[] { current.Fps, current.LastDrops, current.Bitrate, current.Feedback }[index];
            string unit = new[] { " FPS", T(" за интервал"), T(" Мбит/с"), T(" мс") }[index];
            Get<TextBlock>("StatsValue").Text = value.HasValue ? value.Value.ToString("0.##") + unit : "—";
            var hint = Get<TextBlock>("StatsHint");
            hint.Text = index == 3 ? T("От выхода кодировщика до подтверждения вывода Android, включая обратный путь.") :
                index == 1 ? T("Кадры, пропущенные за один отчётный интервал.") : "";
            hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Draw(current, index);
        }

        void Draw(StreamStats stream, int index)
        {
            plot.Children.Clear();
            double width = plot.ActualWidth, height = plot.ActualHeight;
            if (width < 2 || height < 2) return;
            double now = stream.Age.Elapsed.TotalSeconds;
            double max = Math.Max(index == 0 ? stream.Limit : 1,
                Math.Ceiling(stream.History.Select(p => p.Values[index] ?? 0).DefaultIfEmpty().Max()));
            Get<TextBlock>("StatsScale").Text = "0 – " + max.ToString("0");
            for (int n = 1; n <= 3; n++)
                plot.Children.Add(new Line { X2 = width, Y1 = height*n/4, Y2 = height*n/4,
                    Stroke = Brushes.White, Opacity = 0.09 });
            var accent = (Brush)window.FindResource("Accent");
            Polyline line = null;
            double previous = -10;
            foreach (var sample in stream.History)
            {
                double? v = sample.Values[index];
                if (!v.HasValue || now - sample.Time > 60) { line = null; continue; }
                double x = 2 + (width-4)*(1-(now-sample.Time)/60);
                double y = 3 + (height-6)*(1-v.Value/max);
                if (line == null || sample.Time - previous > 3)
                {
                    line = new Polyline { Stroke = accent, StrokeThickness = 2 };
                    plot.Children.Add(line);
                }
                line.Points.Add(new Point(x,y));
                var dot = new Ellipse { Width = 4, Height = 4, Fill = accent };
                Canvas.SetLeft(dot,x-2); Canvas.SetTop(dot,y-2);
                plot.Children.Add(dot);
                previous = sample.Time;
            }
        }

        sealed class Entry
        {
            internal string Text;
            internal int Level;
        }

        internal void Append(string message, int level = 0)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (level == 0)
            {
                string text = message.ToLowerInvariant();
                if (text.Contains("error:") || text.Contains("ошибка") || text.Contains("не удалось") || text.Contains("failed")) level = 2;
                else if (text.Contains("warn:") || text.Contains("warning:") || text.Contains("предупреждение")) level = 1;
            }
            var item = new Entry { Text = DateTime.Now.ToString("HH:mm:ss") + "  " +
                (message.Length > 20000 ? message.Substring(0,20000) : message), Level = level };
            events.Add(item);
            characters += item.Text.Length;
            if (characters > 40000 || events.Count > 600)
            {
                while (characters > 25000 || events.Count > 400)
                {
                    characters -= events[0].Text.Length;
                    events.RemoveAt(0);
                }
                Rebuild();
            }
            else if (Matches(item)) Show(item);
        }

        bool Matches(Entry entry) { return filter.SelectedIndex <= 0 || filter.SelectedIndex == entry.Level; }

        void Show(Entry entry)
        {
            var row = new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap };
            if (entry.Level > 0) row.Foreground = entry.Level == 1 ? Brushes.Khaki : Brushes.LightSalmon;
            log.Items.Add(row);
            if (log.IsVisible) log.ScrollIntoView(row);
        }

        void Rebuild()
        {
            log.Items.Clear();
            Get<TextBlock>("LogFeedback").Text = "";
            foreach (var entry in events.Where(Matches)) Show(entry);
        }

        internal string FilteredText()
        {
            return string.Join(Environment.NewLine, events.Where(Matches).Select(e => e.Text));
        }

        void Export(bool save)
        {
            var feedback = Get<TextBlock>("LogFeedback");
            string text = FilteredText();
            if (text.Length == 0) { feedback.Text = T("Нет событий для экспорта."); return; }
            try
            {
                if (save)
                {
                    var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "Karina-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt",
                        Filter = "TXT (*.txt)|*.txt", DefaultExt = ".txt" };
                    if (dialog.ShowDialog(window) != true) return;
                    File.WriteAllText(dialog.FileName, text, Encoding.UTF8);
                }
                else Clipboard.SetText(text);
                feedback.Text = save ? T("Журнал сохранён.") : T("Журнал скопирован.");
            }
            catch (Exception error) { feedback.Text = error.Message; }
        }
    }
}
