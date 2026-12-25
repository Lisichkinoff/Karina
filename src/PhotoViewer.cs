using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Karina
{
    internal sealed class PhotoViewer
    {
        readonly Window window;
        readonly Image photo;
        readonly ScrollViewer scroll;
        readonly FileTransfer transfer;
        readonly PhotoImages thumbnails;
        readonly List<RemoteEntry> files;
        CancellationTokenSource request;
        int index;
        bool original, actualSize, closed;
        Point anchor;

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }

        internal PhotoViewer(Window owner, FileTransfer transfer, PhotoImages thumbnails,
            IEnumerable<RemoteEntry> entries, RemoteEntry selected, Action onClose)
        {
            this.transfer = transfer;
            this.thumbnails = thumbnails;
            files = entries.Where(item => !item.IsDirectory && FileTransfer.IsImage(item.Name)).ToList();
            index = files.IndexOf(selected);
            window = LocalizedXaml.Load<Window>("PhotoViewer.xaml");
            window.Owner = owner;
            window.Icon = owner.Icon;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.Width = Math.Min(window.Width, SystemParameters.WorkArea.Width);
            window.Height = Math.Min(window.Height, SystemParameters.WorkArea.Height);
            WindowFrame.Bind(window, Get<Border>("WindowFrame"), Get<Button>("Close"));
            Get<Button>("Maximize").Click += (s,e) => {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            };
            photo = Get<Image>("Photo");
            scroll = Get<ScrollViewer>("PhotoScroll");
            window.PreviewKeyDown += (s,e) => {
                if (e.Key == Key.Escape) Close();
                else if (e.Key == Key.Left) ShowAt(index - 1);
                else if (e.Key == Key.Right) ShowAt(index + 1);
                else return;
                e.Handled = true;
            };
            Get<Button>("Previous").Click += (s,e) => ShowAt(index - 1);
            Get<Button>("Next").Click += (s,e) => ShowAt(index + 1);
            Get<Button>("Reload").Click += (s,e) => ShowAt(index);
            Get<Button>("Zoom").Click += (s,e) => Zoom(!actualSize);
            photo.MouseLeftButtonDown += (s,e) => {
                if (!original) return;
                e.Handled = true;
                if (e.ClickCount == 2) { Zoom(!actualSize); return; }
                if (!actualSize) return;
                var point = e.GetPosition(scroll);
                anchor = new Point(scroll.HorizontalOffset + point.X, scroll.VerticalOffset + point.Y);
                photo.CaptureMouse();
            };
            photo.MouseMove += (s,e) => {
                if (!photo.IsMouseCaptured) return;
                var point = e.GetPosition(scroll);
                scroll.ScrollToHorizontalOffset(anchor.X - point.X);
                scroll.ScrollToVerticalOffset(anchor.Y - point.Y);
            };
            photo.MouseLeftButtonUp += (s,e) => photo.ReleaseMouseCapture();
            window.Closed += (s,e) => {
                closed = true;
                if (request != null) request.Cancel();
                photo.Source = null;
                onClose();
            };
        }

        internal void Show()
        {
            window.Show();
            window.Activate();
            ShowAt(index);
        }

        internal void Close() { if (!closed) window.Close(); }

        void Zoom(bool native)
        {
            actualSize = native && original;
            photo.ReleaseMouseCapture();
            scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility =
                actualSize ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
            var bitmap = photo.Source as BitmapSource;
            var dpi = VisualTreeHelper.GetDpi(window);
            photo.Width = actualSize ? bitmap.PixelWidth / dpi.DpiScaleX : double.NaN;
            photo.Height = actualSize ? bitmap.PixelHeight / dpi.DpiScaleY : double.NaN;
            photo.Stretch = actualSize ? Stretch.Fill : Stretch.Uniform;
            photo.Cursor = actualSize ? Cursors.SizeAll : Cursors.Hand;
            var zoom = Get<Button>("Zoom");
            zoom.IsEnabled = original;
            zoom.Content = actualSize ? Localization.Text("По размеру окна") : "100%";
            zoom.ToolTip = photo.ToolTip = actualSize ? Localization.Text("По размеру окна") : Localization.Text("Исходный размер");
            if (actualSize)
            {
                scroll.UpdateLayout();
                scroll.ScrollToHorizontalOffset(scroll.ScrollableWidth / 2);
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 2);
            }
        }

        async void ShowAt(int next)
        {
            if (closed || next < 0 || next >= files.Count) return;
            if (request != null) request.Cancel();
            index = next;
            var item = files[index];
            Get<Button>("Previous").IsEnabled = index > 0;
            Get<Button>("Next").IsEnabled = index + 1 < files.Count;
            Get<TextBlock>("PhotoName").Text = item.Name;
            Get<TextBlock>("PhotoName").ToolTip = item.Path;
            Get<TextBlock>("Position").Text = (index + 1) + " / " + files.Count;
            Get<TextBlock>("Resolution").Text = "";
            Get<Border>("Message").Visibility = Visibility.Visible;
            Get<TextBlock>("PhotoStatus").Text = Localization.Text("Загрузка оригинала…");
            Get<Button>("Reload").Visibility = Visibility.Collapsed;
            original = false;
            photo.Source = item.Preview ?? thumbnails.Find(item);
            Zoom(false);
            using (var pending = new CancellationTokenSource())
            {
                request = pending;
                try
                {
                    var image = await transfer.ReadPhoto(item, pending.Token);
                    if (pending.IsCancellationRequested || closed) return;
                    photo.Source = image;
                    original = true;
                    Get<Button>("Zoom").IsEnabled = true;
                    Get<TextBlock>("Resolution").Text = image.PixelWidth + " × " + image.PixelHeight + "   ·   " + item.SizeLabel;
                    Get<Border>("Message").Visibility = Visibility.Collapsed;
                    // A photo opened before its thumbnail arrived can supply that
                    // thumbnail itself, even if it exceeds the automatic preview limit.
                    if (thumbnails.Find(item) == null)
                    {
                        try
                        {
                            var small = await Task.Run(() => PhotoImages.ThumbnailCopy(image), pending.Token);
                            if (!pending.IsCancellationRequested && !closed) thumbnails.Remember(item, small);
                        }
                        catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
                    }
                }
                catch (Exception)
                {
                    if (pending.IsCancellationRequested || closed) return;
                    Get<TextBlock>("PhotoStatus").Text = Localization.Text("Не удалось открыть оригинал. Проверьте подключение и поддержку формата в Windows.");
                    Get<Button>("Reload").Visibility = Visibility.Visible;
                }
                finally { if (request == pending) request = null; }
            }
        }
    }
}
