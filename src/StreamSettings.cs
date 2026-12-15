using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Web.Script.Serialization;

namespace Morror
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

        internal static string UserPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Morror", "settings.json"); }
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
