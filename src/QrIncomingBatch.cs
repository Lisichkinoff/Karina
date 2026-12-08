using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Morror
{
    internal sealed class QrIncomingBatch : IDisposable
    {
        sealed class Entry
        {
            internal string RemotePath, LocalPath, Partial;
            internal long Size;
            internal bool Finished;
        }

        readonly string folder;
        readonly List<Entry> entries = new List<Entry>();
        readonly Dictionary<string, string> directories = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly byte[] buffer = new byte[QrFileProtocol.ChunkSize];
        internal readonly string Id;
        internal readonly int Count;
        internal int Completed { get; private set; }

        internal QrIncomingBatch(string id, int count, string folder)
        {
            Id = id;
            Count = count;
            this.folder = folder;
        }

        internal void ReadEntry(Stream stream, int index, CancellationToken token, Action<string> received)
        {
            string path = QrFileProtocol.ReadText(stream);
            long size = QrFileProtocol.ReadLong(stream);
            if (size < QrFileProtocol.DirectoryEntry) throw new IOException("Invalid QR file size");
            var parts = path.Split('/');
            if (parts.Length > 32 || parts.Any(part => part.Length == 0 || part == "." || part == ".." ||
                part.Contains("\\") || part.Any(char.IsControl))) throw new IOException("Invalid QR file path");
            var entry = index < entries.Count ? entries[index] : null;
            if (entry != null && (entry.RemotePath != path || entry.Size != size)) throw new IOException("QR transfer has changed");
            if (entry != null && entry.Finished) { QrFileProtocol.Ack(stream, true); return; }

            Directory.CreateDirectory(folder);
            int parentDepth = size == QrFileProtocol.DirectoryEntry ? parts.Length : parts.Length - 1;
            string parent = DirectoryFor(parts, parentDepth);
            if (entry == null)
            {
                entry = new Entry { RemotePath = path, Size = size };
                if (size != QrFileProtocol.DirectoryEntry)
                    entry.Partial = Path.Combine(parent, ".karina-qr-" + Guid.NewGuid().ToString("N") + ".part");
                entries.Add(entry);
            }

            if (size != QrFileProtocol.DirectoryEntry)
            {
                ReadFile(stream, entry, token);
                string target = FileTransfer.NewLocalPath(parent, parts[parts.Length - 1]);
                File.Move(entry.Partial, target);
                entry.LocalPath = target;
                entry.Partial = null;
            }
            entry.Finished = true;
            Completed++;
            if (entry.LocalPath != null) received(entry.LocalPath);
            QrFileProtocol.Ack(stream, true);
        }

        string DirectoryFor(string[] parts, int depth)
        {
            string parent = folder;
            string key = "";
            for (int index = 0; index < depth; index++)
            {
                key += "/" + parts[index];
                string child;
                if (!directories.TryGetValue(key, out child))
                {
                    child = FileTransfer.NewLocalPath(parent, parts[index]);
                    Directory.CreateDirectory(child);
                    directories.Add(key, child);
                }
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid QR destination folder");
                parent = child;
            }
            return parent;
        }

        void ReadFile(Stream stream, Entry entry, CancellationToken token)
        {
            using (var output = new FileStream(entry.Partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, QrFileProtocol.ChunkSize))
            {
                long offset = output.Length;
                stream.WriteByte(0);
                QrFileProtocol.WriteLong(stream, offset);
                if (offset > 0) QrFileProtocol.Write(stream, QrFileProtocol.PrefixHash(output, offset, buffer));
                stream.Flush();
                int resume = QrFileProtocol.ReadByte(stream);
                if (resume == 0) { output.SetLength(0); output.Position = 0; }
                else if (resume != 1) throw new IOException("Invalid QR resume response");
                int count;
                while ((count = QrFileProtocol.ReadInt(stream)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (count < 0 || count > buffer.Length || output.Position > long.MaxValue - count ||
                        entry.Size >= 0 && output.Position + count > entry.Size) throw new IOException("Invalid QR file data length");
                    QrFileProtocol.Read(stream, buffer, count);
                    output.Write(buffer, 0, count);
                }
                if (entry.Size >= 0 && output.Position != entry.Size) throw new IOException("QR file is incomplete");
            }
        }

        public void Dispose()
        {
            foreach (var entry in entries.Where(item => item.Partial != null))
                try { File.Delete(entry.Partial); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }
}
