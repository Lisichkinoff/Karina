using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Morror
{
    public static class AndroidMonitorClient
    {
        internal static async Task<int> OpenDownloadTunnel(string adb, string serial, int hostPort)
        {
            var result = await Commands.Run(adb, 8000, "-s", serial, "reverse", "--no-rebind", "tcp:0", "tcp:" + hostPort);
            int phonePort;
            if (result.ExitCode != 0 || !int.TryParse(result.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out phonePort) ||
                phonePort < 1 || phonePort > 65535)
                throw new IOException(Localization.Text("Не удалось открыть канал скачивания. Переподключите телефон и разрешите отладку."));
            return phonePort;
        }

        internal static async Task CloseDownloadTunnel(string adb, string serial, int phonePort)
        {
            try
            {
                var result = await Commands.Run(adb, 5000, "-s", serial, "reverse", "--remove", "tcp:" + phonePort);
                if (result.ExitCode != 0) System.Diagnostics.Trace.WriteLine(result.Combined);
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
        }

        internal static long BundledVersion(string apk)
        {
            string versionFile = Path.ChangeExtension(apk, ".version");
            long version;
            return File.Exists(versionFile) && long.TryParse(File.ReadAllText(versionFile).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out version) && version > 0 ? version : 0;
        }

        internal static async Task EnsureInstalled(string adb, string serial, string apk, Action installing)
        {
            long bundledVersion = BundledVersion(apk);
            if (bundledVersion > 0)
            {
                long installedVersion = await InstalledVersion(adb, serial);
                if (installedVersion == bundledVersion) return;
                if (installedVersion > bundledVersion)
                    throw new IOException(Localization.Text("На Android установлена более новая версия Karina. Обновите Karina на ПК."));
            }
            installing();
            await Install(adb, serial, apk);
        }

        internal static async Task<long> InstalledVersion(string adb, string serial, string user = null)
        {
            CommandResult result;
            try
            {
                if (user == null)
                {
                    var currentUser = await Commands.Run(adb, 8000, "-s", serial, "shell", "am", "get-current-user");
                    int userId;
                    if (currentUser.ExitCode != 0 || !int.TryParse(currentUser.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out userId)) return 0;
                    user = userId.ToString(CultureInfo.InvariantCulture);
                }
                result = await Commands.Run(adb, 8000, "-s", serial, "shell", "pm", "list", "packages", "--user",
                    user, "--show-versioncode", "ru.morror.monitor");
            }
            catch (TimeoutException) { return 0; }
            if (result.ExitCode != 0) return 0;
            var match = Regex.Match(result.Output, @"^package:ru\.morror\.monitor[ \t]+versionCode:([0-9]+)[ \t]*\r?$", RegexOptions.Multiline);
            long installedVersion;
            return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out installedVersion)
                ? installedVersion : 0;
        }

        public static async Task Install(string adb,string serial,string apk)
        {
            CommandResult result;
            try{result=await Commands.Run(adb,120000,"-s",serial,"install","-r",apk);}
            catch(TimeoutException){throw new IOException(Localization.Text("Время установки Karina истекло. Разблокируйте Android, подтвердите запрос установки на устройстве и повторите запуск."));}
            if(result.ExitCode!=0||!result.Output.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries).Any(line=>line.Trim()=="Success"))
                throw new IOException(InstallationError(result.Combined));
        }

        public static string InstallationError(string output)
        {
            string hint;
            if(output.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE")||output.Contains("INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES"))
                hint=Localization.Text("На Android уже есть Karina с другой подписью. Удалите старое приложение Karina на устройстве и повторите запуск.");
            else if(output.Contains("INSTALL_FAILED_VERSION_DOWNGRADE"))
                hint=Localization.Text("На Android установлена более новая версия Karina. Обновите Karina на ПК до той же или более новой версии.");
            else if(output.Contains("INSTALL_FAILED_USER_RESTRICTED")||output.Contains("INSTALL_CANCELED_BY_USER")||output.Contains("INSTALL_FAILED_ABORTED"))
                hint=Localization.Text("Android запретил установку. Разблокируйте устройство и подтвердите запрос. На Xiaomi проверьте «Для разработчиков → Установка через USB», если этот пункт доступен. Политика администратора устройства также может запрещать установку.");
            else if(output.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE"))
                hint=Localization.Text("На Android недостаточно свободного места. Освободите место и повторите запуск.");
            else if(output.Contains("INSTALL_FAILED_OLDER_SDK"))
                hint=Localization.Text("Karina требует Android 8.0 или новее.");
            else
                hint=Localization.Text("Проверьте подключение Android, разблокируйте устройство и подтвердите запрос установки, если он появился.");
            return Localization.Text("Не удалось установить Karina. ")+hint+Localization.Text("\nОтвет Android: ")+output.Trim();
        }
    }
}
