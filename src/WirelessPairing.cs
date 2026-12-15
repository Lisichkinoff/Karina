using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Morror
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
                ServiceName = "studio-morror-" + BitConverter.ToString(name).Replace("-", "").ToLowerInvariant();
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
        public WirelessPairing(string adb) : this((args, token) => Commands.RunCancellable(adb,
            args[0] == "pair" ? 10000 : args[0] == "connect" ? 5000 : 2000, token, args), token => Task.Delay(450, token)) { }
        internal WirelessPairing(Func<string[], CancellationToken, Task<CommandResult>> execute, Func<CancellationToken, Task> pause) { this.execute = execute; this.pause = pause; }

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
            string host = endpoint.Substring(0, endpoint.LastIndexOf(':'));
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
            if (connected.ExitCode != 0 || !Regex.IsMatch(connected.Combined, @"(?im)^\s*(?:already )?connected to ")) return false;
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) await pause(cancellation);
                var state = await execute(new[] { "-s", endpoint, "get-state" }, cancellation);
                if (state.ExitCode == 0 && state.Output.Trim() == "device") return true;
            }
            return false;
        }

        public async Task<PairingResult> PairByCode(string endpoint, string code, string connectAddress, CancellationToken cancellation)
        {
            endpoint = Protocol.Endpoint(endpoint);
            code = Protocol.PairingCode(code);
            if (!string.IsNullOrWhiteSpace(connectAddress)) connectAddress = Protocol.Endpoint(connectAddress);
            string guid = await PairEndpoint(endpoint, code, cancellation);
            if (string.IsNullOrWhiteSpace(connectAddress)) return await FindConnection(endpoint, guid, null, 12, cancellation);
            try { return new PairingResult { Connected = await Connect(connectAddress, cancellation), Address = connectAddress }; }
            catch (TimeoutException) { return new PairingResult(); }
        }

        async Task<string> PairEndpoint(string endpoint, string secret, CancellationToken cancellation)
        {
            var paired = await execute(new[] { "pair", endpoint, secret }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (paired.ExitCode != 0 || paired.Combined.IndexOf("Successfully paired", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException(Localization.Text("Сопряжение не завершено. Проверьте адрес и код на телефоне и повторите попытку."));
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
                var phone = services == null ? null : services.Where(s => s.Type == "_adb-tls-pairing._tcp" &&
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
