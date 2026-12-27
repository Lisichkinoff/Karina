using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Karina
{
    internal sealed class RecordingLibrary : IDisposable
    {
        readonly string encoder;
        readonly string folder;
        CancellationTokenSource preview;
        Task previewWork = Task.FromResult(0);
        bool disposed;
        int loadVersion;
        internal UserControl Content { get; private set; }

        sealed class Clip
        {
            public string Path { get; set; }
            public string Name { get { return System.IO.Path.GetFileNameWithoutExtension(Path); } }
            public string Details { get; set; }
            public DateTime Modified { get; set; }
        }

        internal RecordingLibrary(string encoder, string folder)
        {
            this.encoder = encoder;
            this.folder = folder;
            Content = LocalizedXaml.Load<UserControl>("RecordingLibrary.xaml");
            Content.IsVisibleChanged += (s, e) =>
            {
                if (Content.IsVisible) Reload();
                else if (preview != null) preview.Cancel();
            };
            Get<Button>("Refresh").Click += async (s, e) => await Load();
            Get<Button>("Folder").Click += (s, e) => Run(() =>
            {
                Directory.CreateDirectory(folder);
                Launch(folder);
            });
            Get<Button>("Play").Click += (s, e) => Play();
            Get<ListBox>("Recordings").MouseDoubleClick += (s, e) => { if (Selected != null) Play(); };
            Get<Button>("Reveal").Click += (s, e) => Run(() =>
            {
                if (Selected == null) return;
                var start = new ProcessStartInfo("explorer.exe", "/select," + Protocol.Quote(Selected.Path)) { UseShellExecute = true };
                using (Process.Start(start)) { }
            });
            Get<Button>("Rename").Click += async (s, e) => await Rename();
            Get<ListBox>("Recordings").SelectionChanged += (s, e) => previewWork = Select();
        }

        T Get<T>(string name) where T : class { return Content.FindName(name) as T; }
        Clip Selected { get { return Get<ListBox>("Recordings").SelectedItem as Clip; } }
        public void Dispose()
        {
            disposed = true;
            if (preview != null) preview.Cancel();
        }
        internal async void Reload()
        {
            if (!disposed && Content.IsVisible && !Get<TextBox>("RecordingName").IsKeyboardFocusWithin) await Load();
        }

        async Task Load(string selectedPath = null)
        {
            int version = ++loadVersion;
            selectedPath = selectedPath ?? (Selected == null ? null : Selected.Path);
            try
            {
                var clips = await Task.Run(() => Directory.Exists(folder)
                    ? Directory.EnumerateFiles(folder, "*.mp4").Select(ReadClip).Where(clip => clip != null).ToArray()
                    : new Clip[0]);
                if (disposed || version != loadVersion) return;
                var items = Get<ListBox>("Recordings");
                items.ItemsSource = clips.OrderByDescending(clip => clip.Modified).ToArray();
                items.SelectedItem = clips.FirstOrDefault(clip => string.Equals(clip.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
                if (items.SelectedIndex < 0 && items.Items.Count != 0) items.SelectedIndex = 0;
                Get<Border>("EmptyLibrary").Visibility = clips.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Get<Grid>("RecordingWorkspace").Visibility = clips.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                Get<TextBlock>("Status").Text = "";
            }
            catch (Exception error) { if (!disposed && version == loadVersion) Get<TextBlock>("Status").Text = error.Message; }
        }

        static Clip ReadClip(string path)
        {
            try
            {
                var info = new FileInfo(path);
                TimeSpan? duration = Mp4Duration.Read(path);
                string details = info.LastWriteTime.ToString("g") + " · " + TransferQueue.FormatBytes(info.Length);
                if (duration.HasValue) details += " · " + StreamStats.FormatDuration(duration.Value);
                return new Clip { Path = path, Details = details, Modified = info.LastWriteTimeUtc };
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        async Task Select()
        {
            if (preview != null) preview.Cancel();
            var clip = Selected;
            Get<Button>("Play").IsEnabled = Get<Button>("Reveal").IsEnabled = Get<Button>("Rename").IsEnabled = clip != null;
            var name = Get<TextBox>("RecordingName");
            name.IsEnabled = clip != null;
            name.Text = clip == null ? "" : clip.Name;
            var image = Get<Image>("Preview");
            image.Source = null;
            var status = Get<TextBlock>("PreviewStatus");
            status.Visibility = Visibility.Visible;
            status.Text = Localization.Text(clip == null ? "Выберите запись" : "Загрузка превью…");
            if (clip == null || disposed || !Content.IsVisible) return;
            using (var cancellation = new CancellationTokenSource())
            {
                preview = cancellation;
                string temporary = Path.Combine(Path.GetTempPath(), "Karina-preview-" + Guid.NewGuid().ToString("N") + ".png");
                try
                {
                    var result = await Commands.RunCancellable(encoder, 8000, cancellation.Token,
                        "-v", "error", "-i", clip.Path, "-frames:v", "1", "-vf", "scale=480:-2", "-threads", "1", temporary);
                    if (result.ExitCode != 0) throw new IOException(result.Combined);
                    if (cancellation.IsCancellationRequested || disposed) return;
                    using (var file = File.OpenRead(temporary))
                        image.Source = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    status.Visibility = Visibility.Collapsed;
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    Trace.WriteLine(error);
                    if (!disposed && !cancellation.IsCancellationRequested) status.Text = Localization.Text("Превью недоступно");
                }
                finally
                {
                    if (preview == cancellation) preview = null;
                    try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        async Task Rename()
        {
            var clip = Selected;
            if (clip == null) return;
            string requested = Get<TextBox>("RecordingName").Text.Trim();
            try
            {
                if (requested.Length == 0 || requested.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    requested == "." || requested == ".." || requested.EndsWith(".", StringComparison.Ordinal))
                    throw new IOException(Localization.Text("Введите допустимое имя записи."));
                string target = Path.Combine(folder, requested + ".mp4");
                if (string.Equals(target, clip.Path, StringComparison.OrdinalIgnoreCase)) return;
                if (preview != null) preview.Cancel();
                await previewWork;
                if (disposed) return;
                File.Move(clip.Path, target);
                await Load(target);
            }
            catch (Exception error) { if (!disposed) Get<TextBlock>("Status").Text = error.Message; }
        }

        void Play() { Run(() => { if (Selected != null) Launch(Selected.Path); }); }
        static void Launch(string path) { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { } }
        void Run(Action action)
        {
            try { action(); }
            catch (Exception error) { Get<TextBlock>("Status").Text = error.Message; }
        }
    }

    internal static class Mp4Duration
    {
        static ulong ReadNumber(BinaryReader input, int bytes)
        {
            ulong value = 0;
            for (int i = 0; i < bytes; i++) value = (value << 8) | input.ReadByte();
            return value;
        }

        static long FindBox(BinaryReader reader, long end, string name)
        {
            var stream = reader.BaseStream;
            while (stream.Position <= end - 8)
            {
                long offset = stream.Position;
                ulong size = ReadNumber(reader, 4);
                string type = new string(reader.ReadChars(4));
                if (size == 1) size = ReadNumber(reader, 8);
                else if (size == 0) size = (ulong)(end - offset);
                if (size < (ulong)(stream.Position - offset) || size > (ulong)(end - offset)) break;
                long next = offset + (long)size;
                if (type == name) return next;
                stream.Position = next;
            }
            return -1;
        }

        internal static TimeSpan? Read(string path)
        {
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream, System.Text.Encoding.ASCII))
            {
                long movie = FindBox(reader, stream.Length, "moov");
                if (movie < 0) return null;
                long header = FindBox(reader, movie, "mvhd");
                if (header < 0 || stream.Position + 20 > header) return null;
                int version = reader.ReadByte();
                if (version != 0 && version != 1) return null;
                int width = version == 1 ? 8 : 4;
                if (stream.Position + 3 + width * 3 + 4 > header) return null;
                stream.Position += 3 + width * 2;
                ulong scale = ReadNumber(reader, 4);
                ulong duration = ReadNumber(reader, width);
                double seconds = scale == 0 ? -1 : (double)duration / scale;
                return seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? (TimeSpan?)TimeSpan.FromSeconds(seconds) : null;
            }
        }
    }
}
