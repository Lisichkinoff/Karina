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
        long next;
        internal int Limit(bool wireless)
        {
            int cap = Megabytes;
            return wireless && Adaptive && Streaming && (cap == 0 || cap > 4) ? 4 : cap;
        }
        internal Task Charge(int bytes, bool wireless, CancellationToken token)
        {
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

        // Raw shell v2 keeps binary data separate from stderr. Backpressure pauses the
        // live pipe without restarting adb or re-sending the beginning of a file.
        Task<CommandResult> StreamCopy(bool upload, string remote, string local, long expected,
            Action<long,long> report, CancellationToken token)
        {
            var progress = new Progress<long>(n => { if (report != null) report(n, expected); });
            var flow = Flow;
            return Task.Run(async () =>
            {
                var info = Commands.StartInfo(adb, new[] { "-s", serial, "shell", "-T",
                    (upload ? "cat > " : "cat -- ") + ShellQuote(remote) });
                info.RedirectStandardInput = true;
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
                            var stdin = process.StandardInput.BaseStream;
                            if (!upload) stdin.Close();
                            Stream input = upload ? file : process.StandardOutput.BaseStream;
                            Stream target = upload ? stdin : file;
                            var watch = Stopwatch.StartNew();
                            byte[] buffer = new byte[65536];
                            long total = 0;
                            while (true)
                            {
                                await flow.Wait(token);
                                idle.CancelAfter(45000);
                                int count = input.Read(buffer, 0, buffer.Length);
                                if (count == 0) break;
                                total += count;
                                if (total > expected) throw new IOException(Localization.Text("Размер файла изменился."));
                                target.Write(buffer, 0, count);
                                idle.CancelAfter(Timeout.Infinite);
                                await flow.Bandwidth.Charge(count, wireless, token);
                                if (watch.ElapsedMilliseconds >= 180 || total == expected)
                                {
                                    ((IProgress<long>)progress).Report(total);
                                    watch.Restart();
                                }
                            }
                            if (upload) stdin.Close();
                            process.WaitForExit();
                            idle.Token.ThrowIfCancellationRequested();
                            return new CommandResult { ExitCode = process.ExitCode, Error = await errors, Output = await output };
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

        internal async Task<bool> SameContent(string remote, string local, CancellationToken token)
        {
            var result = await Commands.RunCancellable(adb, 1800000, token, "-s", serial, "shell",
                "sha256sum < " + ShellQuote(SharedPath(remote)));
            if (result.ExitCode != 0 || result.Output.Trim().Length < 64)
                throw new IOException(Localization.Text("Телефон не вернул SHA-256."));
            string digest = await Task.Run(() =>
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
                    return BitConverter.ToString(hash.Hash).Replace("-", "");
                }
            }, token);
            return digest.Equals(result.Output.Trim().Substring(0, 64), StringComparison.OrdinalIgnoreCase);
        }

        async Task Verify(string remote, string local, long bytes, CancellationToken token)
        {
            if (bytes >= 64L * 1024 * 1024 && !await SameContent(remote, local, token))
                throw new IOException(Localization.Text("Контрольные суммы SHA-256 не совпадают."));
            if (Flow != null) await Flow.Wait(token);
        }
    }
}
