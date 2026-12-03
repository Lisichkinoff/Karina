using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Morror
{
    internal static class ClipboardData
    {
        internal static Task CopyImage(BitmapSource image, CancellationToken cancellation)
        {
            var data = new DataObject();
            data.SetImage(image);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            var png = new MemoryStream();
            encoder.Save(png);
            png.Position = 0;
            data.SetData("PNG", png);
            return Write(data, cancellation);
        }

        internal static async Task Write(DataObject data, CancellationToken cancellation)
        {
            for (int attempt = 0; ; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try { Clipboard.SetDataObject(data, true); return; }
                catch (ExternalException)
                {
                    if (attempt >= 3) throw new IOException(Localization.Text("Буфер Windows занят другим приложением. Повторите копирование."));
                }
                await Task.Delay(100, cancellation);
            }
        }
    }
}
