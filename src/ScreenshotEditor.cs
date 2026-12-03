using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Morror
{
    internal sealed class ScreenshotEditor
    {
        internal enum Tool { Crop, Arrow, Outline, Mask }
        internal sealed class Edit
        {
            public Tool Mode;
            public Point Start;
            public Point End;
            public Rect Bounds { get { return new Rect(Start, End); } }
        }

        static readonly Brush Mark = Brushes.OrangeRed;
        readonly Window window;
        readonly Grid surface;
        readonly Canvas marks;
        readonly BitmapSource image;
        readonly List<Edit> edits = new List<Edit>();
        Edit drag;
        bool exporting, closed;

        internal ScreenshotEditor(Window theme, BitmapSource screenshot, IntPtr nativeOwner = default(IntPtr))
        {
            image = screenshot;
            window = LocalizedXaml.Load<Window>("ScreenshotEditor.xaml");
            window.Resources.MergedDictionaries.Add(theme.Resources);
            window.Icon = theme.Icon;
            if (nativeOwner != IntPtr.Zero)
            {
                new WindowInteropHelper(window).Owner = nativeOwner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else if (theme.IsVisible)
            {
                window.Owner = theme;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            surface = Get<Grid>("Surface");
            marks = Get<Canvas>("Marks");
            surface.Width = image.PixelWidth;
            surface.Height = image.PixelHeight;
            Get<Image>("ScreenshotImage").Source = image;
            surface.MouseLeftButtonDown += StartDrag;
            surface.MouseMove += MoveDrag;
            surface.MouseLeftButtonUp += EndDrag;
            surface.LostMouseCapture += (s, e) => { if (drag != null) { drag = null; Redraw(); } };
            Get<Button>("Undo").Click += (s, e) => Undo();
            Get<Button>("Save").Click += (s, e) => Save();
            Get<Button>("Copy").Click += async (s, e) =>
            {
                if (exporting) return;
                exporting = true;
                try
                {
                    await ClipboardData.CopyImage(Render(image, edits), CancellationToken.None);
                    if (!closed) Feedback("Снимок скопирован.");
                }
                catch (Exception error) { if (!closed) Get<TextBlock>("Feedback").Text = error.Message; }
                finally { exporting = false; }
            };
            window.Closed += (s, e) => closed = true;
            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) window.Close();
                else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo(); e.Handled = true; }
            };
        }

        T Get<T>(string name) where T : class { return window.FindName(name) as T; }
        internal void Show() { window.Show(); window.Activate(); }
        void Feedback(string text) { Get<TextBlock>("Feedback").Text = Localization.Text(text); }

        Point ImagePoint(MouseEventArgs e)
        {
            Point point = e.GetPosition(surface);
            return new Point(Math.Max(0, Math.Min(image.PixelWidth, point.X)), Math.Max(0, Math.Min(image.PixelHeight, point.Y)));
        }

        void StartDrag(object sender, MouseButtonEventArgs e)
        {
            Point point = ImagePoint(e);
            Tool mode = Get<RadioButton>("Arrow").IsChecked == true ? Tool.Arrow :
                Get<RadioButton>("Outline").IsChecked == true ? Tool.Outline :
                Get<RadioButton>("Mask").IsChecked == true ? Tool.Mask : Tool.Crop;
            if (!surface.CaptureMouse()) return;
            drag = new Edit { Mode = mode, Start = point, End = point };
            e.Handled = true;
        }

        void MoveDrag(object sender, MouseEventArgs e)
        {
            if (drag == null) return;
            drag.End = ImagePoint(e);
            Redraw();
        }

        void EndDrag(object sender, MouseButtonEventArgs e)
        {
            if (drag == null) return;
            drag.End = ImagePoint(e);
            Rect bounds = drag.Bounds;
            if (drag.Mode == Tool.Arrow ? (drag.End - drag.Start).Length >= 3 : bounds.Width >= 2 && bounds.Height >= 2)
                edits.Add(drag);
            drag = null;
            surface.ReleaseMouseCapture();
            Redraw();
        }

        void Undo()
        {
            if (edits.Count == 0) return;
            edits.RemoveAt(edits.Count - 1);
            Redraw();
        }

        void Redraw()
        {
            var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, image.PixelWidth, image.PixelHeight)) };
            using (var context = group.Open())
            {
                context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, image.PixelWidth, image.PixelHeight));
                foreach (var edit in edits) Draw(context, edit, image.PixelWidth);
                if (drag != null) Draw(context, drag, image.PixelWidth);
                var crop = drag != null && drag.Mode == Tool.Crop ? drag : edits.LastOrDefault(edit => edit.Mode == Tool.Crop);
                if (crop != null)
                {
                    var pen = new Pen(Brushes.White, Math.Max(2, image.PixelWidth / 450.0)) { DashStyle = DashStyles.Dash };
                    var shade = new CombinedGeometry(GeometryCombineMode.Exclude,
                        new RectangleGeometry(new Rect(0, 0, image.PixelWidth, image.PixelHeight)), new RectangleGeometry(crop.Bounds));
                    context.DrawGeometry(new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), null, shade);
                    context.DrawRectangle(null, pen, crop.Bounds);
                }
            }
            marks.Children.Clear();
            marks.Children.Add(new Image { Source = new DrawingImage(group), Stretch = Stretch.None,
                Width = image.PixelWidth, Height = image.PixelHeight, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top });
            Get<Button>("Undo").IsEnabled = edits.Count != 0;
        }

        static void Draw(DrawingContext context, Edit edit, int width)
        {
            if (edit.Mode == Tool.Crop) return;
            if (edit.Mode == Tool.Mask)
            {
                // Round outward so no subpixel fringe exposes the original.
                var box = edit.Bounds;
                context.DrawRectangle(Brushes.Black, null, new Rect(new Point(Math.Floor(box.Left), Math.Floor(box.Top)),
                    new Point(Math.Ceiling(box.Right), Math.Ceiling(box.Bottom))));
                return;
            }
            var pen = new Pen(Mark, Math.Max(3, width / 180.0));
            if (edit.Mode == Tool.Outline) { context.DrawRectangle(null, pen, edit.Bounds); return; }
            Vector direction = edit.End - edit.Start;
            if (direction.Length < 1) return;
            double length = Math.Min(direction.Length / 2, pen.Thickness * 5);
            direction.Normalize();
            var perpendicular = new Vector(-direction.Y, direction.X) * (length / 2);
            Point basePoint = edit.End - direction * length;
            context.DrawLine(pen, edit.Start, edit.End);
            context.DrawLine(pen, edit.End, basePoint + perpendicular);
            context.DrawLine(pen, edit.End, basePoint - perpendicular);
        }

        internal static BitmapSource Render(BitmapSource image, IList<Edit> edits)
        {
            var selected = edits.LastOrDefault(edit => edit.Mode == Tool.Crop);
            Rect crop = selected == null ? new Rect(0, 0, image.PixelWidth, image.PixelHeight) : selected.Bounds;
            var output = new Int32Rect((int)Math.Floor(crop.Left), (int)Math.Floor(crop.Top),
                (int)Math.Ceiling(crop.Right) - (int)Math.Floor(crop.Left), (int)Math.Ceiling(crop.Bottom) - (int)Math.Floor(crop.Top));
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                context.PushTransform(new TranslateTransform(-output.X, -output.Y));
                context.DrawImage(image, new Rect(0, 0, image.PixelWidth, image.PixelHeight));
                foreach (var edit in edits) Draw(context, edit, image.PixelWidth);
                context.Pop();
            }
            var bitmap = new RenderTargetBitmap(output.Width, output.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            bitmap.Freeze();
            return bitmap;
        }

        void Save()
        {
            var dialog = new SaveFileDialog { Filter = "PNG|*.png", DefaultExt = ".png", AddExtension = true,
                FileName = "Karina-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture), OverwritePrompt = true };
            if (dialog.ShowDialog(window) != true) return;
            string temporary = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(Render(image, edits)));
                bool replace = File.Exists(dialog.FileName);
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write)) encoder.Save(file);
                if (replace) File.Replace(temporary, dialog.FileName, null);
                else File.Move(temporary, dialog.FileName);
                Feedback("Снимок сохранён.");
            }
            catch (Exception error) { Get<TextBlock>("Feedback").Text = error.Message; }
            finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
