using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Win32;

namespace Karina
{
    internal sealed class AppUpdate
    {
        const string Repository = "Lisichkinoff/Karina";
        const string InstallerName = "Karina-Setup.exe";
        const string WorkerName = "Karina.Updater.exe";
        const string StagingPrefix = "Karina-update-";
        const string UpdateMutex = "Local\\Karina.Update";
        const string ReleaseHighlightsResource = "ReleaseHighlights.json";
        const int SummaryItems = 3;
        const string WorkerReadyPrefix = "Local\\Karina.UpdateReady.";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{DF58DC88-4346-493F-BCCE-9BCA671D2387}_is1";
        internal const string ApplyArgument = "--apply-update";
        internal const string SkipCheckArgument = "--skip-update-check";

        internal readonly Version Version;
        internal readonly Uri DownloadUrl;
        internal readonly long Size;
        internal readonly string Sha256;
        internal readonly string ReleaseSummary;

        AppUpdate(Version version, Uri downloadUrl, long size, string sha256, string releaseSummary)
        {
            Version = version;
            DownloadUrl = downloadUrl;
            Size = size;
            Sha256 = sha256;
            ReleaseSummary = releaseSummary;
        }

        sealed class Release
        {
            public string tag_name { get; set; }
            public bool draft { get; set; }
            public bool prerelease { get; set; }
            public string body { get; set; }
            public Asset[] assets { get; set; }
        }

        sealed class Asset
        {
            public string name { get; set; }
            public string state { get; set; }
            public long size { get; set; }
            public string digest { get; set; }
            public string browser_download_url { get; set; }
        }

        internal static AppUpdate ParseRelease(string json, Version installedVersion)
        {
            var release = new JavaScriptSerializer().Deserialize<Release>(json);
            Version version;
            if (release == null || release.draft || release.prerelease || release.assets == null ||
                !Regex.IsMatch(release.tag_name ?? "", @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
                !Version.TryParse(release.tag_name.Substring(1), out version) ||
                version <= new Version(installedVersion.Major, installedVersion.Minor, installedVersion.Build))
                return null;

            string name = "Karina-" + version + "-Setup-win64.exe";
            var url = new Uri("https://github.com/" + Repository + "/releases/download/" + release.tag_name + "/" + name);
            foreach (var asset in release.assets)
            {
                if (asset != null && asset.name == name && asset.state == "uploaded" &&
                    asset.size > 0 && asset.size <= 1024L * 1024 * 1024 &&
                    asset.browser_download_url == url.AbsoluteUri &&
                    Regex.IsMatch(asset.digest ?? "", @"\Asha256:[0-9a-fA-F]{64}\z"))
                    return new AppUpdate(version, url, asset.size, asset.digest.Substring(7), SummarizeRelease(release.body));
            }
            return null;
        }

        static string SummarizeRelease(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";

            // GitHub renders the English Markdown and hides the ASCII metadata comment.
            var metadata = Regex.Match(body, @"(?m)^<!-- karina-app-notes:v1 (?<data>[A-Za-z0-9+/=]{4,16384}) -->\r?$");
            if (metadata.Success)
            {
                try
                {
                    var localized = LocalizedSummary(Encoding.UTF8.GetString(Convert.FromBase64String(metadata.Groups["data"].Value)));
                    if (localized.Length != 0) return localized;
                }
                catch (FormatException) { }
            }

            var highlights = new List<string>(SummaryItems);
            var excerpt = new List<string>(SummaryItems);
            bool highlightSection = false, skipSection = false;
            char fence = '\0';
            string notes = Regex.Replace(body, @"(?s)<!--.*?-->", "");
            foreach (string rawLine in notes.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
                {
                    if (fence == '\0') fence = line[0];
                    else if (fence == line[0]) fence = '\0';
                    continue;
                }
                if (fence != '\0') continue;

                var heading = Regex.Match(line, @"^#{1,6}\s+(.+?)\s*#*$");
                if (heading.Success)
                {
                    string title = PlainReleaseLine(heading.Groups[1].Value).TrimEnd(':', '!');
                    bool russianHeading = Regex.IsMatch(title, @"^(Коротко|Что нового)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    bool englishHeading = Regex.IsMatch(title, @"^(Highlights|What['’]s new)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    highlightSection = Localization.Language == Localization.Russian ? russianHeading : englishHeading;
                    skipSection = !highlightSection && (russianHeading || englishHeading) ||
                        Regex.IsMatch(title, @"^(Скачать|Загрузки|Установка|Контрольные суммы|Downloads?|Installation|Checksums?|Assets)\b",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    continue;
                }
                if (skipSection) continue;

                var items = highlightSection ? highlights : excerpt;
                if (items.Count == SummaryItems) continue;
                line = PlainReleaseLine(line);
                if (!Regex.IsMatch(line, @"\p{L}") || items.Contains(line) ||
                    !highlightSection && Regex.IsMatch(line, @"\p{IsCyrillic}") != (Localization.Language == Localization.Russian)) continue;
                items.Add(line);
                if (highlights.Count == SummaryItems) break;
            }
            var summary = highlights.Count > 0 ? highlights : excerpt;
            return summary.Count == 0 ? "" : "• " + string.Join("\n• ", summary);
        }

        internal static string InstalledReleaseSummary()
        {
            using (var stream = typeof(AppUpdate).Assembly.GetManifestResourceStream(ReleaseHighlightsResource))
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream)) return LocalizedSummary(reader.ReadToEnd());
            }
        }

        static string LocalizedSummary(string json)
        {
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 8192, RecursionLimit = 6 };
                var translations = serializer.Deserialize<Dictionary<string, string[]>>(json);
                string[] notes;
                if (translations == null || !translations.TryGetValue(Localization.Language, out notes) || notes == null) return "";
                var summary = new List<string>(SummaryItems);
                foreach (string note in notes)
                {
                    if (string.IsNullOrWhiteSpace(note)) continue;
                    string line = PlainReleaseLine(note);
                    if (!Regex.IsMatch(line, @"\p{L}") || summary.Contains(line)) continue;
                    summary.Add(line);
                    if (summary.Count == SummaryItems) break;
                }
                return summary.Count == 0 ? "" : "• " + string.Join("\n• ", summary);
            }
            catch (ArgumentException) { return ""; }
            catch (InvalidOperationException) { return ""; }
        }

        static string PlainReleaseLine(string line)
        {
            const int maxLength = 90;
            line = Regex.Replace(line, @"^(?:[-+*>]|[0-9]+[.)])\s+", "");
            line = Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"<[^>]+>|https?://[^\s<>]+", "");
            line = WebUtility.HtmlDecode(line).Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", "");
            line = Regex.Replace(line, @"[\p{Cc}\p{Cf}\s]+", " ").Trim();
            if (line.Length <= maxLength) return line;
            int split = line.LastIndexOf(' ', maxLength - 1);
            if (split < maxLength / 2) split = char.IsHighSurrogate(line[maxLength - 2]) ? maxLength - 2 : maxLength - 1;
            return line.Substring(0, split).TrimEnd('.', ',', ':') + "…";
        }

        internal static async Task<AppUpdate> CheckAsync(CancellationToken cancellation)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                var request = CreateRequest(new Uri("https://api.github.com/repos/" + Repository + "/releases/latest"));
                request.Accept = "application/vnd.github+json";
                using (deadline.Token.Register(request.Abort))
                using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK) return null;
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        var json = await reader.ReadToEndAsync().ConfigureAwait(false);
                        return ParseRelease(json, new Version(AppVersion.Number));
                    }
                }
            }
        }

        static HttpWebRequest CreateRequest(Uri uri)
        {
            var request = WebRequest.CreateHttp(uri);
            request.UserAgent = "Karina/" + AppVersion.Number;
            request.AllowAutoRedirect = false;
            return request;
        }

        internal async Task<string> DownloadAsync(IProgress<int> progress, CancellationToken cancellation)
        {
            string folder = Path.Combine(Path.GetTempPath(), StagingPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(20));
                    await DownloadFileAsync(Path.Combine(folder, InstallerName), progress, deadline.Token).ConfigureAwait(false);
                }
                return folder;
            }
            catch
            {
                DeleteStaging(folder);
                throw;
            }
        }

        async Task DownloadFileAsync(string file, IProgress<int> progress, CancellationToken cancellation)
        {
            var uri = DownloadUrl;
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                var request = CreateRequest(uri);
                using (cancellation.Register(request.Abort))
                using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                {
                    int status = (int)response.StatusCode;
                    if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                    {
                        Uri next;
                        if (!Uri.TryCreate(uri, response.Headers["Location"], out next) || !IsDownloadHost(next))
                            throw new IOException(Localization.Text("GitHub вернул недопустимый адрес установщика."));
                        uri = next;
                        continue;
                    }
                    if (status != 200 || (response.ContentLength >= 0 && response.ContentLength != Size))
                        throw new IOException(Localization.Text("Размер установщика не совпадает с данными релиза."));

                    using (var stream = response.GetResponseStream())
                    using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        long received = 0;
                        int percent = 0;
                        int count;
                        var buffer = new byte[65536];
                        while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
                        {
                            received += count;
                            if (received > Size) throw new IOException(Localization.Text("Размер установщика превышает размер в релизе."));
                            await output.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
                            int nextPercent = (int)(received * 100 / Size);
                            if (nextPercent != percent) progress.Report(percent = nextPercent);
                        }
                        if (received != Size) throw new IOException(Localization.Text("Загрузка установщика прервалась."));
                    }
                    await Task.Run(() => VerifyInstaller(file, Sha256), cancellation).ConfigureAwait(false);
                    return;
                }
            }
            throw new IOException(Localization.Text("Слишком много перенаправлений при скачивании."));
        }

        static bool IsDownloadHost(Uri uri)
        {
            return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
                (uri.Host == "github.com" || uri.Host == "release-assets.githubusercontent.com" ||
                 uri.Host == "objects.githubusercontent.com" || uri.Host == "github-releases.githubusercontent.com");
        }

        static void VerifyInstaller(string file, string expected)
        {
            using (var stream = File.OpenRead(file))
            using (var sha256 = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "");
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(Localization.Text("Контрольная сумма установщика не совпадает с данными GitHub."));
            }
        }

        internal async Task StartInstallerAsync(string folder, CancellationToken cancellation)
        {
            string executable = typeof(AppUpdate).Assembly.Location;
            string worker = Path.Combine(folder, WorkerName);
            File.Copy(executable, worker, true);
            int processId;
            using (var process = Process.GetCurrentProcess()) processId = process.Id;
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, WorkerReadyPrefix + Path.GetFileName(folder)))
            using (var process = Process.Start(new ProcessStartInfo(worker, Protocol.Arguments(new[]
                {
                    ApplyArgument, processId.ToString(), executable, Version.ToString(), Sha256
                })) { UseShellExecute = false, WorkingDirectory = folder }))
            {
                int result = await Task.Run(() => WaitHandle.WaitAny(new WaitHandle[] { ready, cancellation.WaitHandle }, 10000)).ConfigureAwait(false);
                if (result == 0) return;
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                cancellation.ThrowIfCancellationRequested();
                throw new IOException(Localization.Text("Процесс обновления не запустился."));
            }
        }

        internal static bool IsInstalling()
        {
            Mutex mutex;
            if (!Mutex.TryOpenExisting(UpdateMutex, out mutex)) return false;
            mutex.Dispose();
            return true;
        }

        internal static void Apply(string[] args)
        {
            string worker = typeof(AppUpdate).Assembly.Location;
            string folder = Path.GetDirectoryName(worker);
            int processId;
            Version version;
            if (args.Length != 5 || !int.TryParse(args[1], out processId) || processId <= 0 ||
                !Version.TryParse(args[3], out version) || version.Build < 0 || version.Revision >= 0 ||
                !Regex.IsMatch(args[4], @"\A[0-9a-fA-F]{64}\z") ||
                Path.GetFileName(worker) != WorkerName || !Path.GetFileName(folder).StartsWith(StagingPrefix, StringComparison.Ordinal))
                return;

            string executable = args[2];
            string destination = Path.GetDirectoryName(executable);
            if (!Path.IsPathRooted(executable) || string.IsNullOrEmpty(destination) ||
                !string.Equals(Path.GetFileName(executable), "Karina.exe", StringComparison.OrdinalIgnoreCase))
                return;

            bool restart = false;
            string failure = null;
            bool created;
            using (var mutex = new Mutex(true, UpdateMutex, out created))
            {
                if (!created) return;
                try
                {
                    using (var ready = EventWaitHandle.OpenExisting(WorkerReadyPrefix + Path.GetFileName(folder))) ready.Set();
                    WaitForApplication(processId);
                    restart = true;
                    string installer = Path.Combine(folder, InstallerName);
                    VerifyInstaller(installer, args[4]);
                    string arguments = "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010 /CLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /DIR=" + Protocol.Quote(destination);
                    if (!IsInstalledIn(destination)) arguments += " /KARINAPORTABLEUPDATE";
                    using (var setup = Process.Start(new ProcessStartInfo(installer, arguments)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = folder
                    }))
                    {
                        setup.WaitForExit();
                        if (setup.ExitCode == 3010) throw new IOException(Localization.Text("Для завершения обновления требуется перезагрузка Windows."));
                        if (setup.ExitCode != 0) throw new IOException(Localization.Text("Код завершения установщика: ") + setup.ExitCode + ".");
                    }
                    string expectedVersion = version + ".0";
                    if (FileVersionInfo.GetVersionInfo(executable).FileVersion != expectedVersion)
                        throw new IOException(Localization.Text("Версия приложения после установки не совпадает с версией релиза."));
                }
                catch (Exception error)
                {
                    failure = error.Message;
                }
                finally
                {
                    DeleteStaging(folder);
                    mutex.ReleaseMutex();
                }
            }

            if (failure != null)
                MessageBox.Show(Localization.Text("Не удалось завершить обновление Karina.\n\n") + failure, Localization.Text("Обновление Karina"), MessageBoxButton.OK, MessageBoxImage.Warning);
            if (!restart) return;
            try
            {
                using (Process.Start(new ProcessStartInfo(executable, SkipCheckArgument)
                {
                    UseShellExecute = false,
                    WorkingDirectory = destination
                })) { }
            }
            catch (Win32Exception error)
            {
                MessageBox.Show(Localization.Text("Не удалось снова открыть Karina.\n\n") + error.Message, Localization.Text("Обновление Karina"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        static void WaitForApplication(int processId)
        {
            Process process;
            try { process = Process.GetProcessById(processId); }
            catch (ArgumentException) { return; }
            using (process)
            {
                if (!process.WaitForExit(30000)) throw new IOException(Localization.Text("Karina не завершил работу. Закройте приложение и повторите попытку."));
            }
        }

        static bool IsInstalledIn(string destination)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                {
                    var installed = key == null ? null : key.GetValue("InstallLocation") as string;
                    return !string.IsNullOrEmpty(installed) &&
                        string.Equals(installed.TrimEnd('\\'), destination.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (SecurityException) { return HasUninstaller(destination); }
            catch (UnauthorizedAccessException) { return HasUninstaller(destination); }
        }

        static bool HasUninstaller(string destination)
        {
            return File.Exists(Path.Combine(destination, "unins000.exe")) &&
                File.Exists(Path.Combine(destination, "unins000.dat"));
        }

        internal static void DeleteStaging(string folder)
        {
            if (folder == null) return;
            try { File.Delete(Path.Combine(folder, InstallerName)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try
            {
                File.Delete(Path.Combine(folder, WorkerName));
                Directory.Delete(folder);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void CleanOldDownloads()
        {
            try
            {
                foreach (string folder in Directory.EnumerateDirectories(Path.GetTempPath(), StagingPrefix + "*"))
                {
                    Guid folderId;
                    if (Guid.TryParseExact(Path.GetFileName(folder).Substring(StagingPrefix.Length), "N", out folderId) &&
                        Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddDays(-1) &&
                        (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                        DeleteStaging(folder);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
