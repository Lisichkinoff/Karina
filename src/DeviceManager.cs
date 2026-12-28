using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace Karina
{
    internal sealed class PhoneCard
    {
        internal SavedPhone Phone;
        internal Device Device;
        public string Title { get; set; }
        public string Status { get; set; }
        public string Details { get; set; }
        public string Icon { get; set; }
        public string Action { get; set; }
        public string Tone { get; set; }
        public Visibility Online { get { return Device == null ? Visibility.Collapsed : Visibility.Visible; } }
        public Visibility UsbOnly { get; set; }
    }

    public sealed partial class App
    {
        readonly Dictionary<string, SavedPhone> phones = new Dictionary<string, SavedPhone>();
        readonly Dictionary<string, DateTime> vitalsDue = new Dictionary<string, DateTime>();
        readonly HashSet<string> forgotten = new HashSet<string>();
        Dictionary<Device, string> connected = new Dictionary<Device, string>();
        static readonly string[] PhoneIcons = { "\uE8EA", "\uE70A", "\uE7F8", "\uE7FC" };
        SavedPhone editing;
        bool scanningPhones;
        bool NeedsConnectionPoll { get { return phones.Values.Any(p => !p.IPhone && (p.AutoConnect || p.PreferUsb && Running)); } }
        List<Device> pendingPhones;
        async void BeginPhoneScan(List<Device> all)
        {
            if (scanningPhones) { pendingPhones = all; return; }
            do
            {
                pendingPhones = null;
                await ScanPhones(all);
                all = pendingPhones;
            } while (!closing && all != null);
        }
        string lastCards;

        void InitializePhones(Dictionary<string, object> values)
        {
            object raw;
            if (values.TryGetValue("SavedPhones", out raw) && raw is System.Collections.IList)
            {
                var serializer = new JavaScriptSerializer();
                foreach (var item in (System.Collections.IList)raw)
                {
                    try
                    {
                        var phone = serializer.ConvertToType<SavedPhone>(item);
                        if (phone == null || !Regex.IsMatch(phone.Id ?? "", @"^(?:iphone/)?[\w.-]{2,128}$")) continue;
                        if (phone.Icon < 0 || phone.Icon >= PhoneIcons.Length) phone.Icon = 0;
                        phones[phone.Id] = phone;
                    }
                    catch (Exception error) { AddLog(error.Message); }
                }
            }
            foreach (string key in deviceStreamProfiles.Keys)
            {
                string id = Regex.Replace(key, @"^(usb|wifi)/", "");
                if (!phones.ContainsKey(id) && Regex.IsMatch(id, @"^[\w.-]{2,128}$"))
                    phones[id] = new SavedPhone { Id = id };
            }
            Get<Button>("DevicesNav").Click += async (s,e) =>
            {
                ShowPage("Devices");
                RenderPhones();
                await Refresh();
            };
            Get<Button>("AddAndroid").Click += async (s,e) =>
            {
                SelectSetup(SetupTask.Android);
                SetMode(!connected.Keys.Any(d => !d.Wireless));
                await Refresh();
            };
            Get<Button>("AddIPhone").Click += (s,e) => OpenIPhone();
            Get<ItemsControl>("PhoneCards").AddHandler(Button.ClickEvent, new RoutedEventHandler(PhoneClick));
            Get<Button>("CancelPhone").Click += (s,e) => EditPhone(null);
            Get<Button>("SavePhone").Click += (s,e) =>
            {
                if (editing == null) return;
                editing.Name = Get<TextBox>("PhoneName").Text.Trim();
                editing.Icon = Math.Max(0, Get<ComboBox>("PhoneIcon").SelectedIndex);
                editing.Favorite = Get<CheckBox>("PhoneFavorite").IsChecked == true;
                editing.AutoConnect = Get<CheckBox>("PhoneAuto").IsChecked == true;
                editing.UsbCompatibility = Get<CheckBox>("PhoneCompatibility").IsChecked == true;
                editing.SwitchWifi = Get<CheckBox>("PhoneSwitch").IsChecked == true;
                editing.PreferUsb = Get<CheckBox>("PhoneUsb").IsChecked == true;
                editing.NextAttempt = DateTime.MinValue;
                editing.Problem = null;
                if (settingsPath != null && !TrySaveStreamSettings(preferredLanguage))
                {
                    Notice(Get<TextBlock>("SettingsSaveStatus").Text);
                    return;
                }
                EditPhone(null);
                RenderPhones();
            };
            Get<Button>("ForgetPhone").Click += (s,e) => ForgetPhone();
        }

        void RememberIPhone(string id, string name, bool compatibility)
        {
            if (!Regex.IsMatch(id ?? "", @"^[\w.-]{2,128}$")) return;
            string key = "iphone/" + id;
            SavedPhone phone;
            if (!phones.TryGetValue(key, out phone)) phones[key] = phone = new SavedPhone { Id = key, AutoConnect = true };
            phone.Model = name;
            phone.UsbCompatibility = compatibility;
            phone.LastSeen = DateTime.UtcNow.Ticks;
            SaveGlobalSettings();
            RenderPhones();
        }

        bool ActiveIPhone(SavedPhone phone)
        {
            return phone.IPhone && iPhone != null && "iphone/" + iPhone.ActiveUsbId == phone.Id;
        }

        void EditPhone(SavedPhone phone)
        {
            editing = phone;
            Get<Border>("PhoneEditor").Visibility = phone == null ? Visibility.Collapsed : Visibility.Visible;
            if (phone == null) return;
            Get<TextBlock>("EditPhoneTitle").Text = (phone.Model ?? "Android") + " · " + phone.Id;
            Get<TextBox>("PhoneName").Text = phone.Name ?? "";
            Get<ComboBox>("PhoneIcon").SelectedIndex = phone.Icon;
            Get<CheckBox>("PhoneFavorite").IsChecked = phone.Favorite;
            Get<CheckBox>("PhoneAuto").IsChecked = phone.AutoConnect;
            Get<CheckBox>("PhoneAuto").Content = phone.IPhone ? Localization.Text("Восстанавливать трансляцию после обрыва USB") :
                Localization.Text("Подключать по Wi-Fi автоматически");
            Get<StackPanel>("PhoneSwitchOptions").Visibility = phone.IPhone ? Visibility.Collapsed : Visibility.Visible;
            Get<CheckBox>("PhoneCompatibility").Visibility = phone.IPhone ? Visibility.Visible : Visibility.Collapsed;
            Get<CheckBox>("PhoneCompatibility").IsChecked = phone.UsbCompatibility;
            Get<CheckBox>("PhoneSwitch").IsChecked = phone.SwitchWifi;
            Get<CheckBox>("PhoneUsb").IsChecked = phone.PreferUsb;
            Get<ScrollViewer>("MainScroll").ScrollToTop();
            Get<TextBox>("PhoneName").Focus();
        }

        void ForgetPhone()
        {
            if (editing == null || networkBusy || starting) return;
            string id = editing.Id;
            if (mirrors.Values.Any(m => m.Identity == id) || (editing.IPhone && iPhone != null && iPhone.CurrentUsbId == id.Substring(7)))
            {
                Notice(Localization.Text("Сначала остановите трансляцию этого телефона."));
                return;
            }
            if (MessageBox.Show(window, editing.IPhone ? Localization.Text("Удалить карточку и настройки USB этого iPhone?") :
                Localization.Text("Удалить карточку, профили USB и Wi-Fi и положение окна? Сопряжение Android и файлы сохранятся."),
                editing.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var rules = folders.For(id).Where(pair => pair.Automatic).ToArray();
            bool autoPhotos = photos != null && photos.Enabled(id);
            if (!editing.IPhone && (rules.Length > 0 || autoPhotos))
            {
                string details = string.Join("\n", rules.Select(pair => pair.ToString()));
                if (autoPhotos) details += "\n" + Localization.Text("Импорт фото") + " → " + photos.Folder(id);
                var choice = MessageBox.Show(window, details + "\n\n" +
                    Localization.Text("Отключить эти правила? «Нет» оставит их активными. «Отмена» сохранит карточку. Файлы останутся на месте."),
                    editing.Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.Yes)
                {
                    try
                    {
                        folders.DisableAutomatic(id);
                        if (autoPhotos) photos.Disable(id);
                        PhotoStatus(id, null);
                    }
                    catch (Exception error) { Notice(error.Message); return; }
                }
            }
            foreach (var item in interruptedMirrors.Where(m => m.Identity == id).ToArray())
            {
                if (item.Reconnect != null) item.Reconnect.Cancel();
                interruptedMirrors.Remove(item);
            }
            if (connected.ContainsValue(id)) forgotten.Add(id);
            phones.Remove(id);
            deviceStreamProfiles.Remove(id);
            deviceStreamProfiles.Remove(StreamSettings.ProfileKey(id, true));
            deviceStreamProfiles.Remove(StreamSettings.ProfileKey(id, false));
            layouts.Remove("android/" + id);
            if (streamProfileIdentity == id) ApplyStreamSettings(defaultStreamSettings);
            EditPhone(null);
            SaveGlobalSettings();
            RenderPhones();
            UpdateButtons();
        }

        string PhoneDetails(SavedPhone phone, Device device)
        {
            var lines = new List<string>();
            DeviceCapabilities info;
            if (device != null && capabilities.TryGetValue(device.Serial, out info))
            {
                lines.Add(string.Join(" · ", new[] { info.Model == phone.Title ? info.Manufacturer : info.Model, info.AndroidVersion.Length == 0 ? "" : "Android " + info.AndroidVersion,
                    info.Width > 0 ? info.ResolutionLabel : "", info.RefreshRate > 0 ? info.RefreshLabel : "" }.Where(x => !string.IsNullOrEmpty(x))));
                lines.Add(string.Join(" · ", new[] { info.Power, info.Storage }.Where(x => !string.IsNullOrEmpty(x))));
            }
            else if (device == null && phone.LastSeen > 0 && phone.LastSeen < DateTime.MaxValue.Ticks)
            {
                var seen = new DateTime(phone.LastSeen, DateTimeKind.Utc).ToLocalTime();
                lines.Add(Localization.Text("Последнее подключение — ") + seen.ToString("g"));
            }
            else lines.Add(phone.Id);
            if (!string.IsNullOrEmpty(phone.Problem)) lines.Add(phone.Problem);
            return string.Join("\n", lines.Where(x => !string.IsNullOrEmpty(x)));
        }

        void RenderPhones()
        {
            if (closing || Get<StackPanel>("DevicesPage").Visibility != Visibility.Visible) return;
            var cards = new List<PhoneCard>();
            foreach (var p in phones.Values.OrderByDescending(p => p.Favorite).ThenByDescending(p => connected.ContainsValue(p.Id) || ActiveIPhone(p))
                .ThenBy(p => p.Title))
            {
                if (p.IPhone)
                {
                    bool streaming = ActiveIPhone(p);
                    cards.Add(new PhoneCard {
                        Phone = p, Icon = PhoneIcons[p.Icon], Title = (p.Favorite ? "★  " : "") + p.Title,
                        Tone = streaming ? "#8BE2C1" : "#B7B1C9",
                        Status = streaming ? Localization.Text("●  Подключён · ") + "USB" :
                            iPhone != null && "iphone/" + iPhone.CurrentUsbId == p.Id ? iPhone.ConnectionStatus : "iPhone · USB",
                        Details = streaming ? p.Model : PhoneDetails(p, null),
                        Action = streaming ? Localization.Text("Показать окно") : Localization.Text("Трансляция"),
                        UsbOnly = Visibility.Collapsed
                    });
                    continue;
                }
                var live = connected.Where(pair => pair.Value == p.Id).Select(pair => pair.Key).ToList();
                var mirror = mirrors.Values.FirstOrDefault(m => m.Identity == p.Id);
                var search = interruptedMirrors.FirstOrDefault(m => m.Identity == p.Id && m.Reconnect != null);
                var device = live.FirstOrDefault(d => mirror != null && d.SameConnection(mirror.Device))
                    ?? live.FirstOrDefault(d => d.SameConnection(streamProfileDevice)) ?? live.OrderBy(d => d.Wireless).FirstOrDefault();
                bool usb = live.Any(d => !d.Wireless), wireless = live.Any(d => d.Wireless);
                cards.Add(new PhoneCard {
                    Phone = p, Device = device, Icon = PhoneIcons[p.Icon], Title = (p.Favorite ? "★  " : "") + p.Title,
                    Tone = device == null ? "#B7B1C9" : "#8BE2C1",
                    Status = mirror != null && !mirror.StopRequested ? (mirror.Started ? ProfileSummary(mirror) :
                        (mirror.Device.Wireless ? "Wi-Fi" : "USB") + Localization.Text(" · Ждём первый кадр…")) :
                        search != null ? SearchStatus(search) :
                        device == null ? Localization.Text("○  Не подключён") :
                        Localization.Text("●  Подключён · ") + (usb && wireless ? "USB + Wi-Fi" : usb ? "USB" : "Wi-Fi"),
                    Details = PhoneDetails(p, live.OrderBy(d => d.Wireless).FirstOrDefault()),
                    Action = search != null ? Localization.Text("Отменить") : mirror != null ? Localization.Text("Показать окно") : device != null ? Localization.Text("Трансляция") : Localization.Text("Подключить"),
                    UsbOnly = usb && !wireless ? Visibility.Visible : Visibility.Collapsed
                });
            }
            Get<TextBlock>("DeviceCount").Text = Localization.Text("Подключено устройств: ") + cards.Count(c => c.Device != null || ActiveIPhone(c.Phone)) + " / " + cards.Count;
            Get<Border>("EmptyPhones").Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            string stamp = string.Join("\n", cards.Select(c => c.Phone.Id + "|" + c.Title + c.Icon + c.Status + c.Details + c.Action +
                (c.Device == null ? "" : c.Device.Serial + c.Device.TransportId)));
            if (lastCards == stamp) return;
            lastCards = stamp;
            Get<ItemsControl>("PhoneCards").ItemsSource = cards;
        }

        async void PhoneClick(object sender, RoutedEventArgs args)
        {
            var button = args.OriginalSource as Button;
            var card = button == null ? null : button.DataContext as PhoneCard;
            if (card == null || closing || !phones.ContainsKey(card.Phone.Id)) return;
            string action = button.Tag as string;
            var search = interruptedMirrors.FirstOrDefault(m => m.Identity == card.Phone.Id && m.Reconnect != null);
            if (action == "primary" && search != null) { search.Reconnect.Cancel(); return; }
            if (starting || networkBusy || testCancellation != null) return;
            if (action == "edit") { EditPhone(card.Phone); return; }
            if (card.Phone.IPhone)
            {
                OpenIPhone();
                if (iPhone != null) await iPhone.ConnectSavedUsb(card.Phone.Id.Substring(7), card.Phone.UsbCompatibility);
                return;
            }
            var active = mirrors.Values.FirstOrDefault(m => m.Identity == card.Phone.Id);
            if (action == "primary" && active != null) { MirrorWindow.Activate(active.Process); return; }
            if (transferPage != null && transferPage.IsTransferring)
            {
                Notice(Localization.Text("Дождитесь завершения передачи файлов."));
                return;
            }
            var phone = card.Phone;
            var startup = System.Diagnostics.Stopwatch.StartNew();
            networkBusy = true;
            UpdateButtons();
            Notice(phone.Title + Localization.Text(" · Проверяем подключение…"));
            try
            {
                var all = await Commands.ListDevices(Adb, profileLifetime.Token);
                bool onlyWifi = action == "wifi";
                var target = await FindPhone(phone, all, !onlyWifi, true, card.Device == null || !card.Device.Wireless, profileLifetime.Token);
                if (closing) return;
                if (target == null)
                {
                    SelectSetup(SetupTask.Android);
                    SetMode(true);
                    SelectDevices(all.Where(d => !d.Wireless || !d.Ready).ToList(), null);
                    Notice(phone.Problem ?? SavedPhone.Diagnose(null));
                    return;
                }
                phone.Problem = null;
                SetMode(target.Wireless);
                SelectDevices(all, target.Serial);
                if (streamProfileLookup == null || await streamProfileLookup != phone.Id || closing ||
                    !target.SameConnection(streamProfileDevice))
                {
                    Notice(Localization.Text("Не удалось подтвердить устройство. Повторите подключение."));
                    return;
                }
                if (RememberPhone(target, phone.Id)) SaveGlobalSettings();
                BeginPhoneScan(all);
                Get<TextBlock>("Notice").Visibility = Visibility.Collapsed;
                if (action == "profile") { ShowPage("Settings"); Reveal("VideoPanel"); }
                else if (action == "files") { ShowPage("Files"); UpdateFilesPage(); }
                else
                {
                    SelectSetup(SetupTask.Android);
                    Notice(phone.Title + Localization.Text(" · Подключено"));
                    if (card.Device != null && action == "primary")
                    {
                        networkBusy = false;
                        await StartMirror(false, startup);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { AddLog(error.Message); Notice(SavedPhone.Diagnose(error.Message)); }
            finally { networkBusy = false; if (!closing) UpdateButtons(); }
        }

        bool RememberPhone(Device device, string identity)
        {
            if (identity == null || forgotten.Contains(identity)) return false;
            SavedPhone phone;
            if (!phones.TryGetValue(identity, out phone)) phones[identity] = phone = new SavedPhone { Id = identity };
            long now = DateTime.UtcNow.Ticks;
            string address = phone.Address, service = phone.Service;
            bool changed = now - phone.LastSeen > TimeSpan.TicksPerMinute * 5 || phone.Model != device.Model;
            if (changed) phone.LastSeen = now;
            phone.Model = device.Model;
            phone.Problem = null;
            phone.RememberTransport(device);
            return changed || phone.Address != address || phone.Service != service;
        }

        async Task ScanPhones(List<Device> all)
        {
            if (scanningPhones || closing) return;
            scanningPhones = true;
            var token = profileLifetime.Token;
            try
            {
                var next = new Dictionary<Device, string>();
                bool save = false;
                string issue = null;
                List<MdnsService> services = null;
                foreach (var device in all)
                {
                    if (!device.Ready)
                    {
                        if (device.State == "unauthorized")
                            foreach (var denied in phones.Values.Where(p => !p.IPhone && (p.Id == device.Serial || p.Address == device.Serial)))
                                denied.Problem = SavedPhone.Diagnose(device.State);
                        issue = device.State == "unauthorized" ? SavedPhone.Diagnose(device.State) : device.Wireless
                            ? SavedPhone.Diagnose(null) : Localization.Text("Устройство недоступно. Переподключите его и проверьте разрешение отладки.");
                        continue;
                    }
                    var old = connected.Keys.FirstOrDefault(d => d.SameConnection(device) && d.Model == device.Model);
                    string id = old == null ? await new FileTransfer(Adb, device.Serial).VerifiedSerial(token) : connected[old];
                    if (id == null) { issue = Localization.Text("Не удалось подтвердить устройство. Повторите подключение."); continue; }
                    next[device] = id;
                    save |= RememberPhone(device, id);
                    SavedPhone known;
                    if (device.Wireless && old == null && phones.TryGetValue(id, out known))
                    {
                        if (services == null) services = await DiscoverServices(token);
                        var service = services.FirstOrDefault(s => s.Type == SavedPhone.Tls &&
                            (s.Address == device.Serial || s.Name + "." + SavedPhone.Tls == device.Serial.TrimEnd('.')));
                        if (service != null)
                        {
                            save |= known.Address != service.Address || known.Service != service.Name;
                            known.Address = service.Address;
                            known.Service = service.Name;
                        }
                    }
                }
                foreach (var pair in connected.Where(pair => !next.Keys.Any(d => d.SameConnection(pair.Key))))
                {
                    capabilities.Remove(pair.Key.Serial);
                    vitalsDue.Remove(pair.Key.Serial);
                    SavedPhone lost;
                    if (!next.ContainsValue(pair.Value) && phones.TryGetValue(pair.Value, out lost))
                    {
                        lost.LastSeen = DateTime.UtcNow.Ticks;
                        save = true;
                    }
                }
                connected = next;
                forgotten.RemoveWhere(id => !next.ContainsValue(id));
                if (save) SaveGlobalSettings();
                var hint = Get<TextBlock>("PhoneIssue");
                hint.Text = issue ?? "";
                hint.Visibility = issue == null ? Visibility.Collapsed : Visibility.Visible;
                RenderPhones();
                await CheckConnections(token);
                if (hiddenToTray || Get<StackPanel>("DevicesPage").Visibility != Visibility.Visible) return;
                foreach (var device in next.Keys.OrderBy(d => d.Wireless).GroupBy(d => next[d]).Select(g => g.First()))
                {
                    DateTime due;
                    if (vitalsDue.TryGetValue(device.Serial, out due) && DateTime.UtcNow < due) continue;
                    if (pendingProfiles.Contains(device.Serial)) continue;
                    DeviceCapabilities info;
                    if (!capabilities.TryGetValue(device.Serial, out info))
                        capabilities[device.Serial] = info = await DeviceCapabilities.Read(Adb, device.Serial, token);
                    vitalsDue[device.Serial] = DateTime.UtcNow.AddSeconds(Running ? 90 : 30);
                    await info.ReadVitals(Adb, device.Serial, token);
                    RenderPhones();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!closing) AddLog(error.Message); }
            finally { scanningPhones = false; }
        }

        async Task CheckConnections(CancellationToken token)
        {
            if (starting || networkBusy || closing || closingFeatures || testCancellation != null) return;
            foreach (var session in mirrors.Values.ToArray())
            {
                SavedPhone p;
                if (!session.Device.Wireless || !session.Started || session.StopRequested ||
                    !phones.TryGetValue(session.Identity, out p) || !p.PreferUsb ||
                    (session.Recording != null && (session.Recording.IsBusy || session.Recording.PrivacyActive))) continue;
                var usb = connected.FirstOrDefault(pair => pair.Value == p.Id && !pair.Key.Wireless).Key;
                if (usb == null || await new FileTransfer(Adb, usb.Serial).VerifiedSerial(token) != p.Id) continue;
                if (!Owns(session) || session.StopRequested || starting || closing || closingFeatures || networkBusy || testCancellation != null || !p.PreferUsb ||
                    (session.Recording != null && (session.Recording.IsBusy || session.Recording.PrivacyActive))) continue;
                StopMirror(session, true);
                return;
            }
            var phone = phones.Values.Where(p => !p.IPhone && p.AutoConnect && !connected.ContainsValue(p.Id) && p.NextAttempt <= DateTime.UtcNow &&
                !interruptedMirrors.Any(m => m.Identity == p.Id && m.Reconnect != null))
                .OrderBy(p => p.NextAttempt).FirstOrDefault();
            if (phone == null) return;
            phone.NextAttempt = DateTime.UtcNow.AddSeconds(45);
            var all = await Commands.ListDevices(Adb, token);
            var target = await FindPhone(phone, all, false, true, false, token);
            if (closing || !phones.ContainsKey(phone.Id) || !phone.AutoConnect) return;
            if (target != null)
            {
                RememberPhone(target, phone.Id);
                SaveGlobalSettings();
                if (!Running && !starting && !networkBusy && Get<ComboBox>("Devices").SelectedItem == null)
                {
                    SetMode(true);
                    SelectDevices(all, target.Serial);
                    UpdateButtons();
                }
            }
            RenderPhones();
        }
    }
}
