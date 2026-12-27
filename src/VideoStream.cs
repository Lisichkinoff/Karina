using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    public sealed partial class FileTransfer
    {
        internal async Task<VideoStream> OpenVideo(RemoteEntry item, CancellationToken token)
        {
            if (!item.IsVideo) throw new ArgumentException();
            string path = SharedPath(item.Path);
            long? size = await RemoteSize(path, token, 10000);
            token.ThrowIfCancellationRequested();
            if (!size.HasValue || size <= 0) throw new IOException();
            return new VideoStream(adb, serial, path, size.Value);
        }
    }

    // One loopback endpoint per player, bound to one preselected phone file.
    // The URL contains neither a local path nor an Android filename.
    internal sealed class VideoStream : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly string adb, serial, remote;
        readonly long size;
        readonly Task server;
        int disposed;
        internal Uri Url { get; private set; }

        internal VideoStream(string adb, string serial, string remote, long size)
        {
            this.adb = adb;
            this.serial = serial;
            this.remote = FileTransfer.SharedPath(remote);
            this.size = size;
            listener.Start(4);
            Url = new UriBuilder("http", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                "/" + SecondScreenProtocol.Token() + Path.GetExtension(remote).ToLowerInvariant()).Uri;
            // FFmpeg opens the next range before closing the current one on seek.
            // A paused or full send buffer must not block that second connection.
            server = Task.WhenAll(Serve(lifetime.Token), Serve(lifetime.Token), Serve(lifetime.Token));
        }

        internal async Task Play(string name, CancellationToken token)
        {
            string player = Path.Combine(Path.GetDirectoryName(adb), "ffplay.exe");
            var info = Commands.StartInfo(player, new[] {
                "-hide_banner", "-loglevel", "error", "-nostats", "-autoexit", "-framedrop",
                "-protocol_whitelist", "http,tcp", "-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpeg,mpegts",
                "-initial_request_size", "262144", "-request_size", "4194304", "-rw_timeout", "20000000",
                "-window_title", "Karina  ·  " + name, "-i", Url.AbsoluteUri
            });
            info.EnvironmentVariables["no_proxy"] = "127.0.0.1";
            var result = await Commands.RunCancellable(info, Timeout.Infinite, token);
            if (result.ExitCode != 0) throw new IOException(result.Error);
        }

        async Task Serve(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                    using (token.Register(client.Close))
                    {
                        client.SendBufferSize = 128 * 1024;
                        await Respond(client.GetStream(), token).ConfigureAwait(false);
                    }
                }
                // Seeking closes the previous HTTP request before its range has finished.
                catch (IOException) { }
                catch (SocketException) { if (token.IsCancellationRequested) return; }
                catch (ObjectDisposedException) { if (token.IsCancellationRequested) return; }
                catch (OperationCanceledException) { if (token.IsCancellationRequested) return; }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }

        async Task Respond(NetworkStream stream, CancellationToken token)
        {
            var buffer = new byte[8192];
            string header = "";
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (timeout.Token.Register(stream.Close))
            {
                timeout.CancelAfter(3000);
                int used = 0;
                while (!header.Contains("\r\n\r\n"))
                {
                    int read = await stream.ReadAsync(buffer, used, buffer.Length - used, timeout.Token).ConfigureAwait(false);
                    if (read == 0) return;
                    used += read;
                    header = Encoding.ASCII.GetString(buffer, 0, used);
                    if (used == buffer.Length) return;
                }
            }
            var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            var request = lines[0].Split(' ');
            bool valid = request.Length == 3 && (request[0] == "GET" || request[0] == "HEAD") &&
                request[1] == Url.AbsolutePath && (request[2] == "HTTP/1.1" || request[2] == "HTTP/1.0");
            string range = Array.Find(lines, line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
            long start = 0, end = size - 1;
            string status = "200 OK", extra = "";
            if (!valid) status = "404 Not Found";
            else if (range != null)
            {
                valid = ParseRange(range.Substring(6).Trim(), size, out start, out end);
                status = valid ? "206 Partial Content" : "416 Range Not Satisfiable";
                extra = "Content-Range: bytes " + (valid ? start + "-" + end : "*") + "/" + size + "\r\n";
            }
            long length = valid ? end - start + 1 : 0;
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + extra +
                "Accept-Ranges: bytes\r\nContent-Type: application/octet-stream\r\nContent-Length: " + length +
                "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, 0, response.Length, token).ConfigureAwait(false);
            if (valid && request[0] == "GET") await SendRange(stream, start, length, token).ConfigureAwait(false);
        }

        internal static bool ParseRange(string text, long size, out long start, out long end)
        {
            start = 0;
            end = size - 1;
            var range = Regex.Match(text, @"^bytes=([0-9]*)-([0-9]*)$", RegexOptions.IgnoreCase);
            if (!range.Success || size <= 0) return false;
            string first = range.Groups[1].Value, last = range.Groups[2].Value;
            if (first.Length == 0)
            {
                long suffix;
                if (!long.TryParse(last, out suffix) || suffix <= 0) return false;
                start = Math.Max(0, size - suffix);
                return true;
            }
            if (!long.TryParse(first, out start) || start >= size) return false;
            if (last.Length != 0 && !long.TryParse(last, out end)) return false;
            end = Math.Min(end, size - 1);
            return end >= start;
        }

        async Task SendRange(NetworkStream target, long start, long remaining, CancellationToken token)
        {
            // Android dd seeks directly to the containing block, even for an MP4
            // whose index is at the end. Discard at most one partial block here.
            const int block = 65536;
            int skip = (int)(start % block);
            long blocks = (start + remaining - 1) / block - start / block + 1;
            string command = "dd if=" + FileTransfer.ShellQuote(remote) + " bs=65536 skip=" +
                (start / block).ToString(CultureInfo.InvariantCulture) + " count=" +
                blocks.ToString(CultureInfo.InvariantCulture) + " 2>/dev/null";
            using (var process = new Process { StartInfo = Commands.StartInfo(adb, new[] { "-s", serial, "exec-out", command }) })
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                token.ThrowIfCancellationRequested();
                process.Start();
                Action stop = () => {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                };
                using (idle.Token.Register(stop))
                {
                    try
                    {
                        process.BeginErrorReadLine();
                        var input = process.StandardOutput.BaseStream;
                        byte[] bytes = new byte[block];
                        while (remaining > 0)
                        {
                            idle.CancelAfter(15000);
                            int read = await input.ReadAsync(bytes, 0, bytes.Length, idle.Token).ConfigureAwait(false);
                            idle.CancelAfter(Timeout.Infinite); // A paused player may stop consuming the socket.
                            if (read == 0) throw new EndOfStreamException();
                            int offset = Math.Min(skip, read);
                            skip -= offset;
                            int count = (int)Math.Min(remaining, read - offset);
                            if (count == 0) continue;
                            await target.WriteAsync(bytes, offset, count, token).ConfigureAwait(false);
                            remaining -= count;
                        }
                    }
                    finally { stop(); }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel();
            listener.Stop();
            server.ContinueWith(t => lifetime.Dispose(), TaskScheduler.Default);
        }
    }
}
