using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Karina
{
    internal static class QrFileProtocol
    {
        internal const string Version = "KARINA-FILES/2";
        internal const int Pair = 0, Upload = 1, Download = 2;
        internal const int ChunkSize = 256 * 1024, MaxEntries = 1000;
        internal const long DirectoryEntry = -2;
        static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static int ReadByte(Stream stream)
        {
            int value = stream.ReadByte();
            if (value < 0) throw new EndOfStreamException();
            return value;
        }

        internal static int ReadInt(Stream stream) { return IPAddress.NetworkToHostOrder(BitConverter.ToInt32(Read(stream, 4), 0)); }
        internal static long ReadLong(Stream stream) { return IPAddress.NetworkToHostOrder(BitConverter.ToInt64(Read(stream, 8), 0)); }
        internal static void WriteInt(Stream stream, int value) { Write(stream, BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value))); }
        internal static void WriteLong(Stream stream, long value) { Write(stream, BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value))); }
        internal static void Write(Stream stream, byte[] bytes) { stream.Write(bytes, 0, bytes.Length); }
        internal static string ReadAscii(Stream stream, int count) { return Encoding.ASCII.GetString(Read(stream, count)); }
        internal static void WriteAscii(Stream stream, string value) { Write(stream, Encoding.ASCII.GetBytes(value)); }

        internal const int Rejected = 2;

        internal static string[] ValidatePath(string path)
        {
            string[] parts = path.Split('/');
            if (parts.Length > 32 || Utf8.GetByteCount(path) > 4096 ||
                parts.Any(part => part.Length == 0 || part == "." || part == ".." ||
                    part.Contains("\\") || part.Any(char.IsControl)))
                throw new InvalidDataException(Localization.Text("Недопустимый путь QR (до 32 компонентов и 4096 байт): ") + path);
            return parts;
        }

        internal static string ReadText(Stream stream)
        {
            int count = ReadInt(stream);
            if (count < 1 || count > 4096) throw new IOException("Invalid QR file path length");
            try { return Utf8.GetString(Read(stream, count)); }
            catch (DecoderFallbackException error) { throw new IOException("Invalid QR file path encoding", error); }
        }

        internal static void WriteText(Stream stream, string value)
        {
            byte[] data = Utf8.GetBytes(value);
            if (data.Length < 1 || data.Length > 4096) throw new IOException("Invalid QR file path length");
            WriteInt(stream, data.Length);
            Write(stream, data);
        }

        internal static byte[] Read(Stream stream, int count)
        {
            var buffer = new byte[count];
            Read(stream, buffer, count);
            return buffer;
        }

        internal static void Read(Stream stream, byte[] buffer, int count)
        {
            for (int offset = 0; offset < count;)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        internal static byte[] PrefixHash(Stream input, long size, byte[] buffer)
        {
            using (var hash = SHA256.Create())
            {
                while (size != 0)
                {
                    int count = (int)Math.Min(size, buffer.Length);
                    Read(input, buffer, count);
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                    size -= count;
                }
                hash.TransformFinalBlock(buffer, 0, 0);
                return hash.Hash;
            }
        }

        internal static void Ack(Stream stream, bool accepted)
        {
            stream.WriteByte(accepted ? (byte)1 : (byte)0);
            stream.Flush();
        }
    }
}
