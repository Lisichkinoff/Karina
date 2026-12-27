using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    internal sealed class TransferBandwidth
    {
        internal volatile int Megabytes;
        internal volatile bool Adaptive = true, Streaming;
        long next, nextRefresh;
        internal Action RefreshLimits;
        const string StreamEvent = @"Local\Karina.WirelessMirror";
        EventWaitHandle signal;
        internal void SetStreaming(bool active)
        {
            Streaming = active;
            // The named event lives until the last mirroring process releases it.
            if (active && signal == null)
            {
                try { signal = new EventWaitHandle(true, EventResetMode.ManualReset, StreamEvent); }
                catch (UnauthorizedAccessException error) { Trace.WriteLine(error); }
                catch (WaitHandleCannotBeOpenedException error) { Trace.WriteLine(error); }
            }
            if (!active && signal != null) { signal.Dispose(); signal = null; }
        }

        internal static bool WirelessMirrorActive()
        {
            EventWaitHandle handle;
            if (!EventWaitHandle.TryOpenExisting(StreamEvent, out handle)) return false;
            using (handle) return handle.WaitOne(0);
        }
        internal int Limit(bool wireless)
        {
            int cap = Megabytes;
            return wireless && Adaptive && Streaming && (cap == 0 || cap > 4) ? 4 : cap;
        }
        internal Task Charge(int bytes, bool wireless, CancellationToken token)
        {
            if (RefreshLimits != null && Stopwatch.GetTimestamp() >= nextRefresh)
            {
                nextRefresh = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                RefreshLimits();
            }
            int limit = Limit(wireless);
            if (limit == 0) return Task.FromResult(0);
            lock (this)
            {
                long now = Stopwatch.GetTimestamp();
                next = Math.Max(now, next) + (long)bytes * Stopwatch.Frequency / (limit * 1048576L);
                int delay = (int)((next - now) * 1000 / Stopwatch.Frequency);
                return delay < 8 ? Task.FromResult(0) : Task.Delay(delay, token);
            }
        }
    }

    internal sealed class TransferFlow
    {
        internal readonly TransferBandwidth Bandwidth;
        internal volatile bool Paused;
        internal TransferFlow(TransferBandwidth bandwidth) { Bandwidth = bandwidth; }
        internal async Task Wait(CancellationToken token)
        {
            while (Paused) await Task.Delay(100, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    public sealed partial class FileTransfer
    {
        internal TransferFlow Flow;
        internal bool Wireless { get { return wireless; } }
        internal bool StableIdentity(string id) { return !string.IsNullOrEmpty(id) && (!wireless || id != serial); }

        // Windows "shell -T" can translate LF to CRLF on stdout and stop at
        // Ctrl-Z on stdin. The binary exec commands lack remote exit codes.
        // Downloads reserve the last byte for cat's status. Uploads check the
        // remote size before committing the temporary file in PushFile.
        Task<CommandResult> StreamCopy(bool upload, string remote, string local, long expected,
            Action<long,long> report, CancellationToken token)
        {
            var progress = new Progress<long>(n => { if (report != null) report(n, expected); });
            var flow = Flow;
            return Task.Run(async () =>
            {
                var info = Commands.StartInfo(adb, upload
                    ? new[] { "-s", serial, "exec-in", "cat > " + ShellQuote(remote) }
                    : new[] { "-s", serial, "exec-out", "cat -- " + ShellQuote(remote) + " 2>/dev/null && printf 1 || printf 0" });
                info.RedirectStandardInput = upload;
                using (var file = new FileStream(local, upload ? FileMode.Open : FileMode.CreateNew,
                    upload ? FileAccess.Read : FileAccess.Write, FileShare.Read, 65536))
                using (var process = new Process { StartInfo = info })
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
                            var errors = process.StandardError.ReadToEndAsync();
                            var output = upload ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
                            Stream input = upload ? file : process.StandardOutput.BaseStream;
                            Stream target = upload ? process.StandardInput.BaseStream : file;
                            var watch = Stopwatch.StartNew();
                            byte[] buffer = new byte[65536];
                            int pending = 0;
                            long total = 0;
                            long limit = expected;
                            while (true)
                            {
                                await flow.Wait(token);
                                idle.CancelAfter(45000);
                                int count = input.Read(buffer, pending, buffer.Length - pending);
                                if (count == 0) break;
                                if (!upload)
                                {
                                    count += pending - 1;
                                    pending = 1;
                                }
                                total += count;
                                if (total > limit)
                                {
                                    // A camera file may have grown since the folder was listed.
                                    if (!upload && limit == expected)
                                        limit = await RemoteSize(remote, token, 10000) ?? limit;
                                    if (total > limit) throw new IOException(Localization.Text("Размер файла изменился."));
                                }
                                target.Write(buffer, 0, count);
                                if (!upload) buffer[0] = buffer[count];
                                idle.CancelAfter(Timeout.Infinite);
                                await flow.Bandwidth.Charge(count, wireless, token);
                                if (watch.ElapsedMilliseconds >= 180 || total == expected)
                                {
                                    ((IProgress<long>)progress).Report(Math.Min(total, expected));
                                    watch.Restart();
                                }
                            }
                            if (upload) target.Close();
                            process.WaitForExit();
                            idle.Token.ThrowIfCancellationRequested();
                            bool readFailed = !upload && (pending == 0 || buffer[0] != '1');
                            return new CommandResult { ExitCode = readFailed ? 1 : process.ExitCode, Error = await errors, Output = await output };
                        }
                        catch
                        {
                            stop();
                            token.ThrowIfCancellationRequested();
                            if (idle.IsCancellationRequested) throw new TimeoutException(Localization.Text("45 секунд без прогресса. Проверьте подключение и повторите передачу."));
                            throw;
                        }
                    }
                }
            }, token);
        }

        internal async Task<string> RemoteDigest(string remote, CancellationToken token)
        {
            var result = await Commands.RunCancellable(adb, 1800000, token, "-s", serial, "shell",
                "sha256sum < " + ShellQuote(SharedPath(remote)));
            var match = System.Text.RegularExpressions.Regex.Match(result.Output.Trim(), @"^([a-fA-F0-9]{64})(?:\s+-)?$");
            if (result.ExitCode != 0 || !match.Success)
                throw new IOException(Localization.Text("Телефон не вернул SHA-256."));
            return match.Groups[1].Value.ToLowerInvariant();
        }

        internal static Task<string> LocalDigest(string local, CancellationToken token)
        {
            return Task.Run(() =>
            {
                using (var stream = File.OpenRead(local))
                using (var hash = SHA256.Create())
                {
                    byte[] buffer = new byte[262144];
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.TransformBlock(buffer, 0, count, null, 0);
                    }
                    hash.TransformFinalBlock(buffer, 0, 0);
                    return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                }
            }, token);
        }

        internal async Task<bool> SameContent(string remote, string local, CancellationToken token)
        {
            return await LocalDigest(local, token) == await RemoteDigest(remote, token);
        }

        async Task<string> Verify(string remote, string local, CancellationToken token, string expectedDigest = null)
        {
            if (Flow != null) await Flow.Wait(token);
            string digest = await RemoteDigest(remote, token);
            if (digest != (expectedDigest ?? await LocalDigest(local, token)))
                throw new IOException(Localization.Text("Контрольные суммы SHA-256 не совпадают."));
            return digest;
        }
    }
}
