using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Karina
{
    // One cache per connected phone page. The values contain only decoded, small
    // pixel buffers. Keeping BitmapImage.StreamSource here would retain the originals.
    internal sealed class PhotoImages
    {
        sealed class Thumbnail
        {
            internal object Key;
            internal RemoteEntry Entry;
            internal BitmapSource Image;
            internal long Bytes;

            internal void Detach()
            {
                if (Entry == null || Entry.Preview != Image) return;
                Entry.Preview = null;
                Entry.PreviewHint = null;
            }

            internal void Attach(RemoteEntry entry)
            {
                if (Entry == entry && entry.Preview == Image) return;
                Detach();
                Entry = entry;
                entry.Preview = Image;
                entry.PreviewHint = entry.IsDirectory ? Localization.Text("Папка") : entry.IsVideo ? entry.SizeLabel : "";
            }
        }

        const int ThumbnailEdge = 200;
        readonly long limit;
        long used;
        readonly LinkedList<Thumbnail> recent = new LinkedList<Thumbnail>();
        readonly Dictionary<object, LinkedListNode<Thumbnail>> index = new Dictionary<object, LinkedListNode<Thumbnail>>();

        internal PhotoImages(long limit = 128L * 1024 * 1024) { this.limit = limit; }

        static object Key(RemoteEntry entry)
        {
            // With a metadata-free listing reuse only the exact same entry.
            if (!entry.Modified.HasValue || !entry.Bytes.HasValue) return entry;
            return Tuple.Create(entry.Path, entry.Modified.Value.Ticks, entry.Bytes.Value);
        }

        internal BitmapSource Find(RemoteEntry entry)
        {
            LinkedListNode<Thumbnail> node;
            if (!index.TryGetValue(Key(entry), out node)) return null;
            recent.Remove(node);
            recent.AddFirst(node);
            node.Value.Attach(entry);
            return node.Value.Image;
        }

        internal void Remember(RemoteEntry entry, BitmapSource image)
        {
            var key = Key(entry);
            long bytes = (long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8) + 1024;
            if (Find(entry) != null) return;
            if (bytes > limit)
            {
                entry.PreviewHint = Localization.Text("Без превью · доступен оригинал");
                return;
            }
            while (used + bytes > limit || recent.Count >= 4096)
            {
                var old = recent.Last.Value;
                old.Detach();
                index.Remove(old.Key);
                recent.RemoveLast();
                used -= old.Bytes;
            }
            var value = new Thumbnail { Key = key, Image = image, Bytes = bytes };
            index.Add(key, recent.AddFirst(value));
            value.Attach(entry);
            used += bytes;
        }

        internal void Clear()
        {
            foreach (var old in recent) old.Detach();
            recent.Clear();
            index.Clear();
            used = 0;
        }

        static int Orientation(BitmapFrame frame)
        {
            try
            {
                var metadata = frame.Metadata as BitmapMetadata;
                if (metadata != null)
                {
                    object value = metadata.GetQuery("/app1/ifd/{ushort=274}") ?? metadata.GetQuery("/ifd/{ushort=274}");
                    if (value is ushort) return (ushort)value;
                }
            }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
            catch (System.Runtime.InteropServices.COMException) { }
            return 1;
        }

        internal static BitmapSource Decode(Stream stream, bool small)
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[0];
            int orientation = Orientation(frame);
            int width = frame.PixelWidth, height = frame.PixelHeight;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (small && Math.Max(width, height) > ThumbnailEdge)
            {
                if (width >= height) bitmap.DecodePixelWidth = ThumbnailEdge;
                else bitmap.DecodePixelHeight = ThumbnailEdge;
            }
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            BitmapSource result = bitmap;
            if (orientation >= 2 && orientation <= 8)
            {
                var transform = Matrix.Identity;
                if (orientation == 2 || orientation == 5 || orientation == 7) transform.Scale(-1, 1);
                if (orientation == 4) transform.Scale(1, -1);
                if (orientation == 3) transform.Rotate(180);
                if (orientation == 6 || orientation == 7) transform.Rotate(90);
                if (orientation == 5 || orientation == 8) transform.Rotate(-90);
                result = new TransformedBitmap(bitmap, new MatrixTransform(transform));
            }
            result.Freeze();
            if (!small) return result;
            return ThumbnailCopy(result);
        }

        internal static BitmapSource ThumbnailCopy(BitmapSource result)
        {
            int edge = Math.Max(result.PixelWidth, result.PixelHeight);
            if (edge > ThumbnailEdge)
            {
                double scale = (double)ThumbnailEdge / edge;
                result = new TransformedBitmap(result, new ScaleTransform(scale, scale));
            }
            var copy = new WriteableBitmap(result);
            copy.Freeze();
            return copy;
        }
    }
}
