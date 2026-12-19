using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Web.Script.Serialization;

namespace Karina
{
    internal static class StreamSettings
    {
        internal const string DeviceProfilesKey = "DeviceProfiles";
        // A slash cannot occur in a stable ro.serialno. Keep 0.10.1's unqualified
        // entry as a read-only baseline until each transport gets its own settings.
        internal static string ProfileKey(string identity, bool wireless)
        {
            return (wireless ? "wifi/" : "usb/") + identity;
        }

        internal static Dictionary<string, object> Profile(Dictionary<string, object> profiles, string identity, bool wireless)
        {
            object saved;
            if (profiles.TryGetValue(ProfileKey(identity, wireless), out saved) && saved is Dictionary<string, object>)
                return (Dictionary<string, object>)saved;
            return profiles.TryGetValue(identity, out saved) ? saved as Dictionary<string, object> : null;
        }
        const int MaxSettingsJsonLength = 1024 * 1024;

        static readonly Lazy<string> SettingsFile = new Lazy<string>(() =>
            MigrateSettings(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        internal static string UserPath { get { return SettingsFile.Value; } }

        internal static string MigrateSettings(string root)
        {
            string current = Path.Combine(root, "Karina"), previous = Path.Combine(root, "Morror");
            string marker = Path.Combine(current, ".migration-complete");
            string result = Path.Combine(current, "settings.json");
            if (!Directory.Exists(previous) || File.Exists(marker)) return result;
            try
            {
                Directory.CreateDirectory(current);
                foreach (string file in new[] { "settings.json", "transfer-history.jsonl" })
                    CopyState(previous, current, file);
                foreach (string folder in new[] { "PhotoSync", "transfer-folders" })
                {
                    string source = Path.Combine(previous, folder);
                    if (!Directory.Exists(source)) continue;
                    foreach (string file in Directory.GetFiles(source, folder == "PhotoSync" ? "*.sync" : "*.json"))
                        CopyState(previous, current, Path.Combine(folder, Path.GetFileName(file)));
                }
                File.WriteAllText(marker, "0.12.0");
            }
            catch (Exception error) { Trace.WriteLine(error); }
            return result;
        }

        static void CopyState(string source, string destination, string name)
        {
            string from = Path.Combine(source, name), to = Path.Combine(destination, name);
            if (!File.Exists(from) || File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            string temp = to + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(from, temp);
                try { File.Move(temp, to); }
                catch (IOException) { if (!File.Exists(to)) throw; }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static Dictionary<string, object> Load(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, object>();
            var values = new JavaScriptSerializer { MaxJsonLength = MaxSettingsJsonLength }.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            return values ?? new Dictionary<string, object>();
        }

        internal static string Language(Dictionary<string, object> values)
        {
            object language;
            return Localization.Normalize(values.TryGetValue(Localization.SettingsKey, out language) ? language as string : null);
        }

        internal static string LoadLanguage(string path)
        {
            try { return Language(Load(path)); }
            catch (Exception error)
            {
                Trace.WriteLine(error);
                return Localization.Russian;
            }
        }

        internal static void Save(string path, Dictionary<string, object> values)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, new JavaScriptSerializer { MaxJsonLength = MaxSettingsJsonLength }.Serialize(values));
                if (!File.Exists(path))
                {
                    try { File.Move(temporary, path); return; }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
                File.Replace(temporary, path, null);
            }
            finally { File.Delete(temporary); }
        }
    }
}
