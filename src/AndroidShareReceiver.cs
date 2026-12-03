using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Morror
{
    sealed class AndroidShareReceiver
    {
        const string Inbox = "content://ru.morror.monitor.share";
        const string MissingInbox = "Could not find provider: ru.morror.monitor.share";
        const string Empty = "Result: Bundle[{item=empty}]";
        const string Acknowledged = "Result: Bundle[{ack=true}]";
        static readonly Regex Entry = new Regex(@"^Result: Bundle\[\{item=([0-9]{13}-[0-9a-f]{32}/[0-9]{3}):([0-9]+):([A-Za-z0-9+/=]{1,2048}):([A-Za-z0-9+/]{43}=)\}\]$", RegexOptions.CultureInvariant);
        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
        readonly string adb;
        readonly Func<string> receiveFolder;
        readonly Action<List<string>> received;
        readonly Action<string> log;
        readonly Action<List<Device>> setupRequired;
        readonly long bundledVersion;
        readonly TransferHistory history;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly Dictionary<string, DateTime> retryAfter = new Dictionary<string, DateTime>();
        readonly HashSet<string> missingInbox = new HashSet<string>();
        readonly Dictionary<string, long> versions = new Dictionary<string, long>();
        readonly HashSet<string> saved = new HashSet<string>();
        Task poll;
        internal bool IsReceiving { get; private set; }

        internal AndroidShareReceiver(string adb, Func<string> receiveFolder, Action<List<string>> received, Action<string> log,
            Action<List<Device>> setupRequired = null, long bundledVersion = 0, TransferHistory history = null)
        {
            this.adb = adb;
            this.receiveFolder = receiveFolder;
            this.received = received;
            this.log = log;
            this.setupRequired = setupRequired;
            this.bundledVersion = bundledVersion;
            this.history = history;
        }

        internal Task Poll()
        {
            if (lifetime.IsCancellationRequested) return Task.FromResult(0);
            if (poll == null || poll.IsCompleted) poll = CheckDevices(lifetime.Token);
            return poll;
        }

        internal async Task Stop()
        {
            lifetime.Cancel();
            if (poll != null) await poll;
            lifetime.Dispose();
        }

        internal void CheckOnNextPoll(string serial) { retryAfter.Remove(serial); }

        internal void SetupCompleted(string serial)
        {
            missingInbox.Remove(serial);
            versions.Remove(serial);
            CheckOnNextPoll(serial);
        }

        async Task CheckDevices(CancellationToken token)
        {
            var files = new List<string>();
            try
            {
                var devices = await Commands.ListDevices(adb, token);
                var ready = devices.Where(device => device.Ready).ToList();
                var serials = ready.Select(device => device.Serial).ToArray();
                missingInbox.IntersectWith(serials);
                foreach (string serial in retryAfter.Keys.Except(serials).ToArray()) retryAfter.Remove(serial);
                foreach (string serial in versions.Keys.Except(serials).ToArray()) versions.Remove(serial);
                foreach (var device in ready)
                {
                    DateTime retry;
                    if (retryAfter.TryGetValue(device.Serial, out retry) && DateTime.UtcNow < retry) continue;
                    try
                    {
                        if (!await Receive(device, files, token)) retryAfter[device.Serial] = DateTime.UtcNow.AddSeconds(30);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        retryAfter[device.Serial] = DateTime.UtcNow.AddSeconds(15);
                        log(Localization.Text("Приём из Android (") + device.Model + "): " + error.Message);
                    }
                    finally { IsReceiving = false; }
                }
                if (!token.IsCancellationRequested && setupRequired != null)
                    setupRequired(ready.Where(device => NeedsSetup(device.Serial)).ToList());
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { log(Localization.Text("Приём из Android: ") + error.Message); }
            finally { if (!token.IsCancellationRequested && files.Count != 0) received(files); }
        }

        bool NeedsSetup(string serial)
        {
            long version;
            return missingInbox.Contains(serial) || versions.TryGetValue(serial, out version) && version > 0 && version < bundledVersion;
        }

        async Task<bool> Receive(Device device, List<string> files, CancellationToken token)
        {
            string serial = device.Serial;
            var userResult = await Commands.RunCancellable(adb, 8000, token, "-s", serial, "shell", "am", "get-current-user");
            int userId;
            if (userResult.ExitCode != 0 || !int.TryParse(userResult.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out userId)) return false;
            string user = userId.ToString(CultureInfo.InvariantCulture);
            if (bundledVersion > 0 && setupRequired != null && !versions.ContainsKey(serial))
                versions[serial] = await AndroidMonitorClient.InstalledVersion(adb, serial, user);
            // Process a full Android share before polling again, with a bound if more shares arrive continuously.
            for (int count = 0; count < 100; count++)
            {
                var next = await InboxCall(serial, user, "next", token);
                if (next.Combined.Contains(MissingInbox)) missingInbox.Add(serial);
                if (next.ExitCode != 0) return false;
                string response = next.Output.Trim();
                if (response == Empty) { missingInbox.Remove(serial); return true; }
                var entry = Entry.Match(response);
                if (!entry.Success) return false;
                IsReceiving = true;
                missingInbox.Remove(serial);
                string id = entry.Groups[1].Value;
                if (!saved.Contains(id))
                {
                    long bytes;
                    if (!long.TryParse(entry.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out bytes))
                        throw new IOException(Localization.Text("Некорректный размер файла в очереди."));
                    string name = StrictUtf8.GetString(Convert.FromBase64String(entry.Groups[3].Value));
                    string path = await Copy(serial, user, id, name, bytes, Convert.FromBase64String(entry.Groups[4].Value), token);
                    saved.Add(id);
                    files.Add(path);
                    if (history != null) history.Add(new TransferHistoryEntry { DeviceId = serial, DeviceName = device.Model,
                        LocalPath = path, State = "completed" });
                }
                var ack = await InboxCall(serial, user, "ack", token, id);
                if (ack.ExitCode != 0 || ack.Output.Trim() != Acknowledged) throw new IOException(Localization.Text("Телефон не подтвердил получение файла. Повторяем подтверждение при следующем подключении."));
                saved.Remove(id);
            }
            return true;
        }

        Task<CommandResult> InboxCall(string serial, string user, string method, CancellationToken token, string id = null)
        {
            var args = new List<string> { "-s", serial, "shell", "content", "call", "--user", user, "--uri", Inbox, "--method", method };
            if (id != null) args.AddRange(new[] { "--arg", id });
            return Commands.RunCancellable(adb, 8000, token, args.ToArray());
        }

        async Task<string> Copy(string serial, string user, string id, string name, long length, byte[] digest, CancellationToken token)
        {
            string folder = receiveFolder();
            Directory.CreateDirectory(folder);
            string partial = Path.Combine(folder, ".morror-share-" + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await CopyBytes(serial, user, id, partial, length, digest, token);
                for (;;)
                {
                    string destination = FileTransfer.NewLocalPath(folder, name);
                    try { File.Move(partial, destination); return destination; }
                    catch (IOException)
                    {
                        if (!File.Exists(destination) && !Directory.Exists(destination)) throw;
                    }
                }
            }
            finally { File.Delete(partial); }
        }

        async Task CopyBytes(string serial, string user, string id, string partial, long length, byte[] digest, CancellationToken token)
        {
            var args = new[] { "-s", serial, "exec-out", "content", "read", "--user", user, "--uri", Inbox + "/" + id };
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var process = new Process { StartInfo = Commands.StartInfo(adb, args) })
            using (var hash = SHA256.Create())
            {
                process.Start();
                var errors = process.StandardError.ReadToEndAsync();
                using (idle.Token.Register(() => StopProcess(process)))
                {
                    idle.CancelAfter(IdleTimeout);
                    try
                    {
                        long total = 0;
                        using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            var source = process.StandardOutput.BaseStream;
                            byte[] buffer = new byte[65536];
                            int count;
                            while ((count = await source.ReadAsync(buffer, 0, buffer.Length, idle.Token)) != 0)
                            {
                                idle.CancelAfter(IdleTimeout);
                                total += count;
                                if (total > length) throw new IOException(Localization.Text("Размер полученных данных не совпадает с размером файла."));
                                hash.TransformBlock(buffer, 0, count, buffer, 0);
                                await output.WriteAsync(buffer, 0, count, idle.Token);
                            }
                        }
                        await Task.Run(() => process.WaitForExit());
                        string error = await errors;
                        idle.Token.ThrowIfCancellationRequested();
                        hash.TransformFinalBlock(new byte[0], 0, 0);
                        if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(error) || total != length || !hash.Hash.SequenceEqual(digest))
                            throw new IOException(Localization.Text("Файл с телефона получен не полностью. Передача будет повторена."));
                    }
                    catch
                    {
                        StopProcess(process);
                        token.ThrowIfCancellationRequested();
                        if (idle.IsCancellationRequested) throw new TimeoutException(Localization.Text("Телефон не передаёт данные 45 секунд. Передача будет повторена."));
                        throw;
                    }
                }
            }
        }

        static void StopProcess(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
