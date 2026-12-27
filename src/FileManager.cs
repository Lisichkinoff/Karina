using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    internal static class FileSearch
    {
        static readonly string[] types = {
            "", "", ".mp4 .mkv .webm .mov .avi .m4v .3gp .mpeg .mpg .ts",
            ".pdf .doc .docx .xls .xlsx .ppt .pptx .odt .ods .odp .txt .csv .rtf .md .epub",
            ".zip .7z .tar .gz .rar .bz2 .xz .tgz .zst"
        };
        static readonly HashSet<string> videos = new HashSet<string>(types[2].Split(' '), StringComparer.OrdinalIgnoreCase);
        internal static bool IsVideo(string path) { return videos.Contains(Path.GetExtension(path)); }
        internal static bool Matches(RemoteEntry item, string text, int type, long min, long max, DateTime? from, DateTime? to)
        {
            if (text.StartsWith("*.")) text = text.Substring(1);
            if (text.StartsWith(".") ? !item.Name.EndsWith(text, StringComparison.OrdinalIgnoreCase) :
                item.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) < 0) return false;
            if (from.HasValue || to.HasValue)
            {
                if (!item.Modified.HasValue) return false;
                var day = item.Modified.Value.ToLocalTime().Date;
                if (day < from || day > to) return false;
            }
            if ((min > 0 || max < long.MaxValue) && !(item.Bytes >= min && item.Bytes <= max)) return false;
            if (type <= 0) return true;
            if (item.IsDirectory) return false;
            if (type == 1) return FileTransfer.IsImage(item.Name);
            if (type == 2) return IsVideo(item.Name);
            return types[type].Split(' ').Contains(Path.GetExtension(item.Name), StringComparer.OrdinalIgnoreCase);
        }
    }

    public sealed partial class FileTransfer
    {
        internal FileTransfer CreateSession()
        {
            return new FileTransfer(adb, new Device { Serial = serial, Model = deviceName, Wireless = wireless }, history);
        }

        static bool ValidChild(string directory, string name)
        {
            if (!ValidEntryName(name)) return false;
            try { SharedPath(directory + "/" + name); return true; }
            catch (ArgumentException) { return false; }
        }

        internal static string ChildPath(string parent, string name)
        {
            parent = SharedPath(parent);
            if (!ValidChild(parent, name) || string.IsNullOrWhiteSpace(name) || Encoding.UTF8.GetByteCount(name) > 255)
                throw new ArgumentException(Localization.Text("Недопустимое имя файла."));
            return parent + "/" + name;
        }

        internal static string ManagedPath(string path)
        {
            path = SharedPath(path);
            if (!path.StartsWith("/sdcard/", StringComparison.Ordinal) ||
                path.Equals("/sdcard/Android", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/sdcard/Android/media", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/sdcard/Android/media/ru.morror.monitor", StringComparison.OrdinalIgnoreCase) ||
                InKarinaInbox(path))
                throw new ArgumentException(Localization.Text("Недопустимый путь на телефоне."));
            return path;
        }

        internal async Task Change(string action, string source, string destination, CancellationToken token)
        {
            string path = ManagedPath(source);
            string arg = ShellQuote(path);
            string command;
            switch (action)
            {
                case "NewFolder": command = "mkdir -- " + arg; break;
                case "DeleteFile": command = "rm -r -- " + arg; break;
                case "CopyFile":
                case "MoveFile":
                case "RenameFile":
                    string target = ManagedPath(destination);
                    if ((target + "/").StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
                        throw new IOException(Localization.Text("Выберите другую папку или имя."));
                    string dest = ShellQuote(target);
                    command = "test ! -e " + dest + " && " + (action == "CopyFile"
                        ? "cp -Rn -- " + arg + " " + dest
                        : "mv -nT -- " + arg + " " + dest + " && test ! -e " + arg);
                    break;
                default: throw new ArgumentException();
            }
            var result = await Run(token, "shell", command);
            if (result.ExitCode != 0 && (action == "RenameFile" || action == "MoveFile") &&
                Regex.IsMatch(result.Combined, @"(?i)(unknown|invalid|unrecognized|bad) option[^\r\n]*\bT\b"))
            {
                string dest = ShellQuote(ManagedPath(destination));
                result = await Run(token, "shell", "test ! -e " + dest + " && mv -n -- " + arg + " " + dest + " && test ! -e " + arg);
            }
            if (result.ExitCode != 0)
                throw new IOException(Localization.Text("Проверьте права доступа и совпадения имён: ") + path);
        }

        internal async Task<List<RemoteEntry>> Tree(string root, CancellationToken token, bool strict = true)
        {
            root = SharedPath(root);
            string prefix = root + "/.";
            string cmd = "find " + ShellQuote(prefix) + " -mindepth 1 " +
                @"\( -path '*/Android/data' -o -path '*/Android/obb' -o -path '*/KarinaInbox' \) -prune -o " +
                @"\( -type d -o -type f \) -exec stat -c '%f|%s|%Y|%n' -- {} +";
            var result = await Run(token, "shell", cmd);
            if (result.ExitCode != 0 && (strict || result.Output.Length == 0))
                throw new IOException(Localization.Text("Не удалось прочитать данные папки: ") + root);
            return await Task.Run(() => ParseDetailedListing(root, result.Output, true, token), token);
        }

        internal async Task<HashSet<string>> RecentlyAdded(CancellationToken token)
        {
            long since = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();
            var result = await Run(token, "shell", "content query --uri content://media/external/file --projection _data --where " +
                ShellQuote("date_added >= " + since.ToString(CultureInfo.InvariantCulture)));
            if (result.ExitCode != 0 || result.Combined.Contains("Exception") || result.Combined.Contains("Error while"))
                throw new IOException(Localization.Text("Нет доступа к медиатеке Android."));
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in result.Output.Split('\n'))
            {
                var match = Regex.Match(line.TrimEnd('\r'), @"^Row: \d+ _data=(?:/storage/emulated/\d+|/sdcard)(/.*)$");
                if (match.Success) paths.Add("/sdcard" + match.Groups[1].Value);
            }
            return paths;
        }

        internal async Task<string> Revision(string remote, CancellationToken token)
        {
            var stat = await Run(token, "shell", "stat -c '%s:%Y' -- " + ShellQuote(SharedPath(remote)));
            if (stat.ExitCode != 0 || !Regex.IsMatch(stat.Output.Trim(), @"^\d+:-?\d+$"))
                throw new IOException(Localization.Text("Размер файла изменился."));
            return stat.Output.Trim();
        }
    }
}
