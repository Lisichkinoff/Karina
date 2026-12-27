using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    internal sealed class SavedPhone
    {
        public string Id, Model, Name, Address, Service;
        public int Icon;
        public bool Favorite, AutoConnect, SwitchWifi, PreferUsb;
        public bool UsbCompatibility;
        public long LastSeen;
        internal DateTime NextAttempt;
        internal bool IPhone { get { return Id.StartsWith("iphone/", StringComparison.Ordinal); } }
        internal string Problem;
        internal string Title { get { return !string.IsNullOrEmpty(Name) ? Name : Model ?? Id; } }

        internal const string Tls = "_adb-tls-connect._tcp";
        internal void RememberTransport(Device device)
        {
            if (!device.Wireless) return;
            string serial = device.Serial.TrimEnd('.');
            if (serial.EndsWith("." + Tls, StringComparison.OrdinalIgnoreCase))
                Service = serial.Substring(0, serial.Length - Tls.Length - 1);
            else
                try { Address = Protocol.Endpoint(serial); }
                catch (ArgumentException) { }
        }

        internal IEnumerable<string> Candidates(IEnumerable<MdnsService> services)
        {
            // A service name is a discovery hint only. Never accept a model or IP as identity.
            foreach (var item in services.Where(s => s.Type == Tls &&
                (s.Name == Service || s.Name.StartsWith("adb-" + Id + "-", StringComparison.Ordinal))))
                yield return item.Address;
            string old;
            try { old = Protocol.Endpoint(Address ?? ""); }
            catch (ArgumentException) { yield break; }
            yield return old;
        }

        internal static string Diagnose(string result)
        {
            string text = (result ?? "").ToLowerInvariant();
            if (text.Contains("unauthorized"))
                return Localization.Text("Разблокируйте телефон и подтвердите «Разрешить отладку».");
            if (text.Contains("authenticate") || text.Contains("authentication") || text.Contains("pairing") || text.Contains("tls handshake"))
                return Localization.Text("Android отклонил подключение. Откройте «Беспроводная отладка» и повторите сопряжение в Karina по QR-коду или коду.");
            if (text.Contains("refused") || text.Contains("10061"))
                return Localization.Text("Порт недоступен. Включите беспроводную отладку и проверьте новый порт на телефоне.");
            return Localization.Text("Телефон недоступен. Проверьте общую сеть Wi-Fi и беспроводную отладку или подключите USB.");
        }
    }

    public sealed partial class App
    {
        async Task<Device> VerifyPhone(SavedPhone phone, IEnumerable<Device> candidates, CancellationToken token)
        {
            foreach (var device in candidates)
            {
                if (!device.Ready)
                {
                    if (device.State == "unauthorized" && (device.Serial == phone.Id || device.Serial == phone.Address))
                        phone.Problem = SavedPhone.Diagnose(device.State);
                    continue;
                }
                string id = await new FileTransfer(Adb, device.Serial).VerifiedSerial(token);
                if (id == phone.Id) return device;
                if (device.Serial == phone.Address)
                    phone.Problem = Localization.Text("По сохранённому адресу не удалось подтвердить этот телефон. Проверьте адрес в настройках отладки.");
            }
            return null;
        }

        async Task<List<MdnsService>> DiscoverServices(CancellationToken token)
        {
            try
            {
                var mdns = await Commands.RunCancellable(Adb, 2200, token, "mdns", "services");
                if (mdns.ExitCode == 0) return WirelessPairing.ParseServices(mdns.Output);
            }
            catch (TimeoutException) { }
            return new List<MdnsService>();
        }

        async Task<Device> FindPhone(SavedPhone phone, List<Device> available, bool usb, bool wireless,
            bool preferUsb, CancellationToken token)
        {
            phone.Problem = null;
            var found = await VerifyPhone(phone, available.Where(d => d.Wireless ? wireless : usb)
                .OrderByDescending(d => d.Wireless != preferUsb), token);
            if (found != null || !wireless) return found;

            var services = await DiscoverServices(token);
            foreach (string address in phone.Candidates(services).Distinct().Take(4))
            {
                if (available.Any(d => d.Ready && d.Serial == address)) continue;
                try
                {
                    var response = await Commands.RunCancellable(Adb, 3500, token, "connect", address);
                    if (response.Combined.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 || response.ExitCode != 0 ||
                        response.Combined.IndexOf("cannot", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (phone.Problem == null) phone.Problem = SavedPhone.Diagnose(response.Combined);
                    }
                }
                catch (TimeoutException) { }
                var refreshed = await Commands.ListDevices(Adb, token);
                available.Clear();
                available.AddRange(refreshed);
                found = await VerifyPhone(phone, available.Where(d => d.Wireless), token);
                if (found == null) continue;
                if (found.Serial == address)
                {
                    var service = services.FirstOrDefault(s => s.Address == address && s.Type == SavedPhone.Tls);
                    if (service != null) phone.Service = service.Name;
                }
                return found;
            }
            if (phone.Problem == null) phone.Problem = SavedPhone.Diagnose(null);
            return null;
        }

        async Task<Device> FindReturningPhone(MirrorSession previous, List<Device> available, CancellationToken token)
        {
            SavedPhone phone;
            if (!phones.TryGetValue(previous.Identity, out phone))
            {
                phone = new SavedPhone { Id = previous.Identity };
                phone.RememberTransport(previous.Device);
            }
            bool wifiBefore = previous.Device.Wireless;
            var target = await FindPhone(phone, available, !wifiBefore || phone.PreferUsb || previous.ReturningToUsb,
                wifiBefore || phone.SwitchWifi, !wifiBefore || phone.PreferUsb || previous.ReturningToUsb, token);
            return target != null && !mirrors.ContainsKey(target.Serial) ? target : null;
        }

        Dictionary<string, object> TransportSettings(string identity, bool wireless)
        {
            var values = new Dictionary<string, object>(defaultStreamSettings);
            var saved = StreamSettings.Profile(deviceStreamProfiles, identity, wireless);
            if (saved == null) return values;
            foreach (var pair in saved)
            {
                object original;
                if (values.TryGetValue(pair.Key, out original) && original is bool && pair.Value is bool)
                    values[pair.Key] = pair.Value;
                if (!(pair.Value is int)) continue;
                int index = (int)pair.Value;
                if (SelectionSettings.Contains(pair.Key) || pair.Key == "ScreenFit" || pair.Key == "ScreenBars")
                {
                    if (index >= 0 && index < Get<System.Windows.Controls.ComboBox>(pair.Key).Items.Count)
                        values[pair.Key] = index;
                }
                else if (QualitySliders.Contains(pair.Key) || ViewSliders.Contains(pair.Key))
                {
                    var slider = Get<System.Windows.Controls.Slider>(pair.Key);
                    if (index >= slider.Minimum && index <= slider.Maximum) values[pair.Key] = index;
                }
            }
            var encoder = VideoEncoder.FromSettings(saved);
            if (encoder != null)
            {
                values["VideoCodec"] = encoder.Codec;
                values["VideoEncoder"] = encoder.Name;
            }
            return values;
        }
    }
}
