using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    public sealed class QrSession
    {
        public string ServiceName { get; private set; }
        public string Password { get; private set; }
        public string Payload { get { return "WIFI:T:ADB;S:" + ServiceName + ";P:" + Password + ";;"; } }
        public QrSession()
        {
            using (var random = RandomNumberGenerator.Create())
            {
                var name = new byte[8]; var secret = new byte[16];
                random.GetBytes(name); random.GetBytes(secret);
                ServiceName = "studio-karina-" + BitConverter.ToString(name).Replace("-", "").ToLowerInvariant();
                Password = BitConverter.ToString(secret).Replace("-", "").ToLowerInvariant();
            }
        }
    }

    public sealed class MdnsService
    {
        public string Name;
        public string Type;
        public string Address;
        public string Host { get { return Address.Substring(0, Address.LastIndexOf(':')); } }
    }

    public sealed class PairingResult
    {
        public bool Connected;
        public string Address;
        public string Serial;
    }

    public sealed class WirelessPairing
    {
        readonly Func<string[], CancellationToken, Task<CommandResult>> execute;
        readonly Func<CancellationToken, Task> pause;
        readonly Action<string> log;
        string connectionError;
        public WirelessPairing(string adb, Action<string> log = null, int connectTimeout = 5000) : this((args, token) =>
            args[0] == "pair" ? AdbPairing.Run(adb, args, token) : Commands.RunCancellable(adb,
            args[0] == "connect" ? connectTimeout : 2000, token, args), token => Task.Delay(450, token), log) { }
        internal WirelessPairing(Func<string[], CancellationToken, Task<CommandResult>> execute, Func<CancellationToken, Task> pause, Action<string> log = null)
        { this.execute = execute; this.pause = pause; this.log = log ?? delegate { }; }

        public static List<MdnsService> ParseServices(string output)
        {
            var services = new List<MdnsService>();
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Regex.Match(line.Trim(), @"^(\S+)\s+(_adb-tls-(?:pairing|connect)\._tcp)\.?\s+(\S+)\s*$");
                if (!match.Success) continue;
                try
                {
                    string type = match.Groups[2].Value;
                    string name = match.Groups[1].Value.TrimEnd('.');
                    if (name.EndsWith("." + type, StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - type.Length - 1);
                    services.Add(new MdnsService { Name = name, Type = type, Address = Protocol.Endpoint(match.Groups[3].Value) });
                }
                catch (ArgumentException) { } // Ignore unresolved/invalid service records.
            }
            return services;
        }

        async Task<List<MdnsService>> Discover(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var result = await execute(new[] { "mdns", "services" }, cancellation);
                return result.ExitCode == 0 ? ParseServices(result.Output) : null;
            }
            catch (TimeoutException) { return null; }
        }

        public Task<PairingResult> ConnectHost(string endpoint, CancellationToken cancellation, int attempts = 12)
        {
            return FindConnection(Protocol.Endpoint(endpoint), null, null, attempts, cancellation);
        }

        const string ConnectType = "_adb-tls-connect._tcp";
        const string PairType = "_adb-tls-pairing._tcp";
        static string Host(string endpoint) { return endpoint.Substring(0, endpoint.LastIndexOf(':')); }
        static bool MatchesAlias(string serial, string name)
        {
            return !string.IsNullOrEmpty(name) && string.Equals(serial.TrimEnd('.'), name + "." + ConnectType, StringComparison.OrdinalIgnoreCase);
        }

        async Task<PairingResult> ReadyTransport(List<MdnsService> services, string guid, CancellationToken token)
        {
            if (services.Count == 0 && string.IsNullOrEmpty(guid)) return null;
            CommandResult result;
            try { result = await execute(new[] { "devices", "-l" }, token); }
            catch (TimeoutException) { return null; }
            if (result.ExitCode != 0) return null;
            foreach (var device in Protocol.ParseDevices(result.Output).Where(d => d.Ready && d.Wireless))
            {
                var match = services.FirstOrDefault(s => s.Address == device.Serial || MatchesAlias(device.Serial, s.Name));
                if (match != null || MatchesAlias(device.Serial, guid))
                    return new PairingResult { Connected = true, Serial = device.Serial, Address = match == null ? null : match.Address };
            }
            return null;
        }

        async Task<PairingResult> Probe(string address, CancellationToken token)
        {
            try
            {
                if (await Connect(address, token)) return new PairingResult { Connected = true, Address = address, Serial = address };
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { if (!token.IsCancellationRequested) throw; }
            return null;
        }

        async Task<PairingResult> ProbePorts(List<string> addresses, CancellationToken token)
        {
            using (var round = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                round.CancelAfter(2000);
                var pending = addresses.Select(a => Probe(a, round.Token)).ToList();
                while (pending.Count > 0)
                {
                    var finished = await Task.WhenAny(pending);
                    pending.Remove(finished);
                    var ready = await finished;
                    if (ready == null) continue;
                    round.Cancel();
                    await Task.WhenAll(pending);
                    return ready;
                }
                return null;
            }
        }

        async Task<PairingResult> FindConnection(string endpoint, string guid, List<MdnsService> snapshot, int attempts, CancellationToken cancellation)
        {
            string host = Host(endpoint);
            var tried = new Dictionary<string, int>();
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                budget.CancelAfter(9000);
                try
                {
                    for (int attempt = 0; attempt < attempts; attempt++)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        // ADB may have opened a transport as soon as pairing finished.
                        var records = snapshot ?? await Discover(budget.Token) ?? new List<MdnsService>();
                        snapshot = null;
                        var services = records.Where(s => s.Type == ConnectType && s.Host == host &&
                            (string.IsNullOrEmpty(guid) || string.Equals(s.Name, guid, StringComparison.OrdinalIgnoreCase))).ToList();
                        var ready = await ReadyTransport(services, guid, budget.Token);
                        cancellation.ThrowIfCancellationRequested();
                        if (ready != null) return ready;

                        // Try at most two ports together. Prefer newly advertised ports on the next pass.
                        var addresses = services.Select(s => s.Address).Distinct()
                            .OrderBy(a => tried.ContainsKey(a) ? tried[a] : -1).Take(2).ToList();
                        if (addresses.Count > 0)
                        {
                            foreach (string address in addresses) tried[address] = attempt;
                            ready = await ProbePorts(addresses, budget.Token);
                            cancellation.ThrowIfCancellationRequested();
                            if (ready != null) return ready;
                        }
                        if (attempt + 1 < attempts) await pause(budget.Token);
                    }
                }
                catch (OperationCanceledException) { cancellation.ThrowIfCancellationRequested(); }
            }
            cancellation.ThrowIfCancellationRequested();
            return new PairingResult();
        }

        public async Task<bool> Connect(string endpoint, CancellationToken cancellation)
        {
            endpoint = Protocol.Endpoint(endpoint);
            var connected = await execute(new[] { "connect", endpoint }, cancellation);
            connectionError = connected.Combined;
            log("ADB connect " + endpoint + " · " + connected.Combined);
            // A lost CLI response can still leave a usable transport.
            if (!ProtocolFault(connected) && (connected.ExitCode != 0 ||
                !Regex.IsMatch(connected.Combined, @"(?im)^\s*(?:already )?connected to "))) return false;
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) await pause(cancellation);
                var state = await execute(new[] { "-s", endpoint, "get-state" }, cancellation);
                connectionError = state.Combined;
                if (state.ExitCode == 0 && state.Output.Trim() == "device") return true;
                if (i == 2) log("ADB get-state " + endpoint + " · " + state.Combined);
            }
            return false;
        }

        static bool ProtocolFault(CommandResult result)
        {
            return result.Combined.IndexOf("protocol fault", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public async Task<PairingResult> ConnectByAddress(string endpoint, CancellationToken cancellation)
        {
            endpoint = Protocol.Endpoint(endpoint);
            var services = await Discover(cancellation);
            if (services != null && services.Any(s => s.Type == PairType && s.Address == endpoint))
            {
                var addresses = services.Where(s => s.Type == ConnectType && s.Host == Host(endpoint) && s.Address != endpoint)
                    .Select(s => s.Address).Distinct().ToList();
                if (addresses.Count != 1)
                    throw new InvalidOperationException(Localization.Text("Введите IP:порт с главной страницы «Беспроводная отладка» на телефоне. Код для этого шага не нужен."));
                log("ADB mDNS · pair " + endpoint + " · connect " + addresses[0]);
                endpoint = addresses[0];
            }
            if (!await Connect(endpoint, cancellation))
                throw new InvalidOperationException(SavedPhone.Diagnose(connectionError));
            return new PairingResult { Connected = true, Address = endpoint, Serial = endpoint };
        }

        public async Task<PairingResult> PairByCode(string endpoint, string code, string connectAddress, CancellationToken cancellation, Action<string> progress = null)
        {
            endpoint = Protocol.Endpoint(endpoint);
            code = Protocol.PairingCode(code);
            List<MdnsService> services = null;
            if (!string.IsNullOrWhiteSpace(connectAddress)) connectAddress = Protocol.Endpoint(connectAddress);
            if (string.IsNullOrWhiteSpace(connectAddress) || connectAddress == endpoint)
            {
                connectAddress = null;
                services = await Discover(cancellation);
                // Only correct a confirmed mix-up. Never guess a host, choose among
                // multiple pairing sessions or send a manual code to a QR session.
                if (services != null && services.Any(s => s.Type == ConnectType && s.Address == endpoint) &&
                    !services.Any(s => s.Type == PairType && s.Address == endpoint))
                {
                    var ports = services.Where(s => s.Type == PairType && s.Host == Host(endpoint) &&
                        !s.Name.StartsWith("studio-", StringComparison.OrdinalIgnoreCase)).Select(s => s.Address).Distinct().ToList();
                    if (ports.Count != 1)
                        throw new InvalidOperationException(Localization.Text("Указан порт подключения. Откройте на телефоне окно с кодом и введите IP:порт из этого окна."));
                    log("ADB mDNS · connect " + endpoint + " · pair " + ports[0]);
                    endpoint = ports[0];
                }
            }
            else if (Host(connectAddress) != Host(endpoint))
                throw new ArgumentException(Localization.Text("IP-адреса сопряжения и подключения должны совпадать. Проверьте оба поля или очистите поле подключения."));
            string guid = await PairEndpoint(endpoint, code, cancellation);
            if (progress != null) progress(Localization.Text("Сопряжение выполнено. Ищем порт подключения…"));
            if (connectAddress != null)
            {
                try
                {
                    if (await Connect(connectAddress, cancellation))
                        return new PairingResult { Connected = true, Address = connectAddress, Serial = connectAddress };
                }
                catch (TimeoutException) { }
            }
            return await FindConnection(endpoint, guid, services, 12, cancellation);
        }

        async Task<string> PairEndpoint(string endpoint, string secret, CancellationToken cancellation)
        {
            log("ADB pair " + endpoint);
            var paired = await execute(new[] { "pair", endpoint, secret }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (paired.ExitCode != 0 || !Regex.IsMatch(paired.Combined, @"(?im)^\s*Successfully paired\b"))
            {
                log("ADB pair " + endpoint + " · error: " + paired.Combined.Replace(secret, "***"));
                if (secret.Length != 6)
                    throw new InvalidOperationException(Localization.Text("Не удалось выполнить сопряжение. Создайте новый QR-код и повторите сканирование на телефоне."));
                if (paired.Combined.IndexOf("wrong password", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidOperationException(Localization.Text("Код не подошёл или связь прервалась. Откройте окно сопряжения заново и введите новый код и порт."));
                if (paired.Combined.IndexOf("Unable to start pairing client", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidOperationException(Localization.Text("Не удалось открыть соединение для сопряжения. Проверьте общую сеть и IP:порт из окна с кодом. Оставьте это окно открытым."));
                if (ProtocolFault(paired))
                    throw new InvalidOperationException(Localization.Text("ADB не подтвердил сопряжение. Если ПК уже есть в списке на телефоне, подключитесь по адресу с главной страницы. Иначе получите новый код и порт."));
                throw new InvalidOperationException(Localization.Text("Сопряжение не завершено. Проверьте адрес и код на телефоне и повторите попытку."));
            }
            log(Localization.Text("Сопряжение выполнено. Ищем порт подключения…"));
            return Regex.Match(paired.Combined, @"\[guid=([^\]\s]+)\]", RegexOptions.IgnoreCase).Groups[1].Value;
        }

        public static string WifiAddress(string output)
        {
            // Read the Wi-Fi interface itself, never a VPN/mobile default route.
            var match = Regex.Match(output, @"(?m)^\d+:\s+(?:wlan|swlan|wifi)\S*\s+inet\s+(\d{1,3}(?:\.\d{1,3}){3})/\d+");
            if (!match.Success) throw new InvalidOperationException(Localization.Text("Подключите телефон к Wi-Fi и оставьте USB-кабель подключённым."));
            return Protocol.Endpoint(match.Groups[1].Value + ":5555");
        }

        public async Task<PairingResult> Pair(QrSession session, Action<string> progress, CancellationToken cancellation)
        {
            int errors = 0, retries = 0, scans = 0;
            string previous = null;
            progress(Localization.Text("Ожидаем сканирование QR-кода на телефоне…"));
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var services = await Discover(cancellation);
                errors = services == null ? errors + 1 : 0;
                if (errors >= 3) throw new InvalidOperationException(Localization.Text("Не удалось включить обнаружение телефона. Попробуйте ручное сопряжение по коду."));
                var phone = services == null ? null : services.Where(s => s.Type == PairType &&
                    string.Equals(s.Name, session.ServiceName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.Address == previous).FirstOrDefault();
                if (phone == null && previous == null && ++scans == 25)
                    progress(Localization.Text("Уже отсканировали код? Проверьте, что телефон и ПК в одной сети, или подключитесь по коду ниже. Поиск продолжается."));
                if (phone != null)
                {
                    progress(Localization.Text("Телефон найден. Выполняем сопряжение…"));
                    string guid = null;
                    try { guid = await PairEndpoint(phone.Address, session.Password, cancellation); }
                    catch (InvalidOperationException) { if (previous != null) throw; }
                    catch (TimeoutException) { if (previous != null) throw; }
                    if (guid != null)
                    {
                        progress(Localization.Text("Сопряжение выполнено. Подключаем телефон по Wi-Fi…"));
                        return await FindConnection(phone.Address, guid, services, 12, cancellation);
                    }
                    previous = phone.Address;
                }
                if (previous != null && ++retries >= 5) throw new TimeoutException();
                await pause(cancellation);
            }
        }
    }
}
