using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace WindowsAgent
{
    public record DiscoveredPeer(string Ip, string Name, string Platform, string DeviceId, bool IsHotspot);

    /// <summary>
    /// Monitors network changes and dynamically discovers Android or Windows DeviceSync peers
    /// on any local network (Home Wi-Fi, Hotspot, USB Tethering) using:
    ///  1. Dynamic Gateway Resolution
    ///  2. UDP Broadcast Beacon
    ///  3. Fast Parallel Probing with deterministic Windows-Windows tie-breaker
    ///  4. Persistent Last-Known IP and Direct Manual IP / Device Picker fallback
    /// </summary>
    public class NetworkMonitor
    {
        public const int SignalingPort = 7777;

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(3)
        };

        private readonly ClipboardSyncEngine _syncEngine;
        private Timer? _retryTimer;
        private bool _probing = false;
        private string? _lastConnectedIp = null;
        private volatile bool _manuallyDisconnected = false;
        private int _tieDeferCycles = 0;

        public event Action<string>? StatusChanged;

        public NetworkMonitor(ClipboardSyncEngine syncEngine)
        {
            _syncEngine = syncEngine;
            _lastConnectedIp = App.StorageSettings?.LastConnectedIp;
        }

        public void SetManualDisconnect(bool value)
        {
            _manuallyDisconnected = value;
            _tieDeferCycles = 0;
        }

        public void Start()
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            Debug.WriteLine("NetworkMonitor: Started — scanning for peers.");
            StatusChanged?.Invoke("Scanning for peers...");

            _ = ProbeAndConnectAsync();

            _retryTimer = new Timer(
                _ => _ = ProbeAndConnectAsync(),
                null,
                TimeSpan.FromSeconds(6),
                TimeSpan.FromSeconds(6));

            _ = RunUdpPingResponderAsync();
        }

        public void Stop()
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            _retryTimer?.Dispose();
            _udpResponderCts?.Cancel();
        }

        private void OnNetworkChanged(object? sender, EventArgs e)
        {
            Debug.WriteLine("NetworkMonitor: Network address changed — re-scanning.");
            _manuallyDisconnected = false;
            _tieDeferCycles = 0;
            _syncEngine.ResetRejectionState();
            _ = ProbeAndConnectAsync();
        }

        public async Task ProbeAndConnectAsync()
        {
            if (_probing || _syncEngine.IsConnected || _manuallyDisconnected) return;
            if (App.PeerServer != null && App.PeerServer.ConnectedClientsCount > 0) return;

            if (_syncEngine.WasRejectedByPeer)
            {
                StatusChanged?.Invoke("Connection declined on peer (use Direct IP or Discover to retry)");
                return;
            }

            _probing = true;
            try
            {
                StatusChanged?.Invoke("Scanning for peers...");

                var candidates = await BuildCandidateListAsync();
                string? foundIp = await ProbeCandidateListAsync(candidates, timeoutMs: 2000);

                if (string.IsNullOrEmpty(foundIp))
                {
                    var subnetCandidates = BuildLocalSubnetCandidates(candidates);
                    if (subnetCandidates.Count > 0)
                    {
                        foundIp = await ProbeCandidateListAsync(subnetCandidates, timeoutMs: 550, maxConcurrency: 32);
                    }
                }

                if (!string.IsNullOrEmpty(foundIp))
                {
                    var peer = await FetchPeerMetaAsync(foundIp, 1500, CancellationToken.None);
                    if (peer != null &&
                        peer.Platform == "windows" &&
                        !string.IsNullOrEmpty(peer.DeviceId) &&
                        string.CompareOrdinal(App.StorageSettings.DeviceId, peer.DeviceId) > 0 &&
                        _tieDeferCycles < 1)
                    {
                        // Give smaller deviceId peer 1 cycle to initiate to our PeerServer cleanly; fallback on next cycle if blocked
                        _tieDeferCycles++;
                        StatusChanged?.Invoke($"Waiting for {peer.Name}...");
                        return;
                    }

                    _tieDeferCycles = 0;
                    await ConnectToAgentAsync(foundIp, peer);
                }
                else
                {
                    _tieDeferCycles = 0;
                    if (App.PeerServer == null || App.PeerServer.ConnectedClientsCount == 0)
                        StatusChanged?.Invoke("No peer connected. Waiting...");
                }
            }
            finally
            {
                _probing = false;
            }
        }

        /// <summary>
        /// Discovers all reachable peers on the local network (Android or Windows) for manual selection.
        /// </summary>
        public async Task<List<DiscoveredPeer>> DiscoverPeersAsync()
        {
            var results = new ConcurrentDictionary<string, DiscoveredPeer>();
            var candidateIps = new HashSet<string>();

            // 1. Fast UDP beacon discovery
            var udpIps = await DiscoverViaUdpAsync(timeoutMs: 1000);
            foreach (var ip in udpIps) candidateIps.Add(ip);

            // 2. Include OS gateways + last IP + fallback hotspot gateways
            foreach (var ip in await BuildQuickGatewayCandidatesAsync()) candidateIps.Add(ip);

            // 3. Also sweep local subnets quickly if few candidates were found
            if (udpIps.Count == 0)
            {
                foreach (var ip in BuildLocalSubnetCandidates(candidateIps))
                    candidateIps.Add(ip);
            }

            using var sem = new SemaphoreSlim(32);
            var tasks = candidateIps
                .Where(ip => !IsLocalIpString(ip))
                .Select(async ip =>
                {
                    await sem.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var peer = await FetchPeerMetaAsync(ip, 650, CancellationToken.None).ConfigureAwait(false);
                        if (peer != null && peer.DeviceId != App.StorageSettings.DeviceId)
                            results[ip] = peer;
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToList();

            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            return results.Values.OrderBy(p => p.Name).ToList();
        }

        public async Task<bool> ConnectDirectAsync(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return false;
            ip = ip.Trim();

            _manuallyDisconnected = false;
            _tieDeferCycles = 0;
            _syncEngine.ResetRejectionState();
            StatusChanged?.Invoke($"Connecting to {ip}...");

            var peer = await FetchPeerMetaAsync(ip, 2000, CancellationToken.None);
            if (peer != null)
            {
                return await ConnectToAgentAsync(ip, peer);
            }

            StatusChanged?.Invoke($"Failed to reach agent at {ip}");
            return false;
        }

        private async Task<string?> ProbeCandidateListAsync(List<string> ips, int timeoutMs, int maxConcurrency = 16)
        {
            if (ips.Count == 0) return null;

            using var cts = new CancellationTokenSource();
            using var sem = new SemaphoreSlim(maxConcurrency);

            var tasks = ips.Select(async ip =>
            {
                try { await sem.WaitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }

                try { return await ProbeIpAsync(ip, timeoutMs, cts.Token).ConfigureAwait(false); }
                finally { sem.Release(); }
            }).ToList();

            string? foundIp = null;
            var pending = new List<Task<string?>>(tasks);

            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                try
                {
                    var ip = await finished.ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(ip))
                    {
                        foundIp = ip;
                        cts.Cancel();
                        break;
                    }
                }
                catch { }
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            return foundIp;
        }

        private static List<string> BuildLocalSubnetCandidates(ICollection<string> alreadyProbed)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(alreadyProbed, StringComparer.Ordinal);
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    continue;

                foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null) continue;
                    if (!PeerServer.IsPrivateRfc1918Ipv4(unicast.Address)) continue;

                    foreach (var candidate in EnumerateSubnetHosts(unicast.Address, unicast.IPv4Mask, maxHosts: 512))
                    {
                        if (seen.Add(candidate)) list.Add(candidate);
                    }
                }
            }
            return list;
        }

        internal static List<string> EnumerateSubnetHosts(IPAddress address, IPAddress mask, int maxHosts = 512)
        {
            var result = new List<string>();
            var ipBytes = address.GetAddressBytes();
            var maskBytes = mask.GetAddressBytes();
            if (ipBytes.Length != 4 || maskBytes.Length != 4) return result;

            uint ipUint = (uint)((ipBytes[0] << 24) | (ipBytes[1] << 16) | (ipBytes[2] << 8) | ipBytes[3]);
            uint maskUint = (uint)((maskBytes[0] << 24) | (maskBytes[1] << 16) | (maskBytes[2] << 8) | maskBytes[3]);
            uint net = ipUint & maskUint;
            uint bcast = net | ~maskUint;
            if (bcast <= net + 1) return result;

            uint first = net + 1;
            uint last = bcast - 1;
            ulong span = (ulong)last - first + 1;
            if (span > (ulong)maxHosts)
            {
                uint blockBase = ipUint & 0xFFFFFF00u;
                first = blockBase + 1;
                last = blockBase + 254;
            }

            for (uint cur = first; cur <= last; cur++)
            {
                if (cur == ipUint) continue;
                result.Add($"{(cur >> 24) & 0xFF}.{(cur >> 16) & 0xFF}.{(cur >> 8) & 0xFF}.{cur & 0xFF}");
            }
            return result;
        }

        private async Task<List<string>> BuildCandidateListAsync()
        {
            var candidates = new List<string>();

            var lastIp = _lastConnectedIp ?? App.StorageSettings?.LastConnectedIp;
            if (!string.IsNullOrWhiteSpace(lastIp) && !IsLocalIpString(lastIp) && !candidates.Contains(lastIp))
                candidates.Add(lastIp);

            var udpDiscovered = await DiscoverViaUdpAsync(timeoutMs: 900);
            foreach (var ip in udpDiscovered)
            {
                if (!IsLocalIpString(ip) && !candidates.Contains(ip))
                    candidates.Add(ip);
            }

            foreach (var gwIp in await BuildQuickGatewayCandidatesAsync())
            {
                if (!IsLocalIpString(gwIp) && !candidates.Contains(gwIp))
                    candidates.Add(gwIp);
            }

            return candidates;
        }

        private async Task<List<string>> BuildQuickGatewayCandidatesAsync()
        {
            var candidates = new List<string>();
            var lastIp = _lastConnectedIp ?? App.StorageSettings?.LastConnectedIp;
            if (!string.IsNullOrWhiteSpace(lastIp) && !IsLocalIpString(lastIp))
                candidates.Add(lastIp);

            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    continue;

                var ipProps = iface.GetIPProperties();
                foreach (var gw in ipProps.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var gwIp = gw.Address.ToString();
                    if (!string.IsNullOrWhiteSpace(gwIp) && gwIp != "0.0.0.0" && !IsLocalIpString(gwIp) && !candidates.Contains(gwIp))
                        candidates.Add(gwIp);
                }

                foreach (var dhcp in ipProps.DhcpServerAddresses)
                {
                    if (dhcp.AddressFamily != AddressFamily.InterNetwork) continue;
                    var dhcpIp = dhcp.ToString();
                    if (!string.IsNullOrWhiteSpace(dhcpIp) && dhcpIp != "0.0.0.0" && !IsLocalIpString(dhcpIp) && !candidates.Contains(dhcpIp))
                        candidates.Add(dhcpIp);
                }
            }
            return await Task.FromResult(candidates);
        }

        private async Task<List<string>> DiscoverViaUdpAsync(int timeoutMs)
        {
            var discovered = new List<string>();
            try
            {
                using var udp = new UdpClient();
                udp.EnableBroadcast = true;
                var pingBytes = Encoding.UTF8.GetBytes("{\"type\":\"devicesync_ping\"}");
                await udp.SendAsync(pingBytes, pingBytes.Length, new IPEndPoint(IPAddress.Broadcast, SignalingPort));

                foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (iface.OperationalStatus != OperationalStatus.Up || iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.IPv4Mask != null)
                        {
                            var subnetBroadcast = GetSubnetBroadcastAddress(unicast.Address, unicast.IPv4Mask);
                            try { await udp.SendAsync(pingBytes, pingBytes.Length, new IPEndPoint(subnetBroadcast, SignalingPort)); }
                            catch { }
                        }
                    }
                }

                using var cts = new CancellationTokenSource(timeoutMs);
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var res = await udp.ReceiveAsync(cts.Token);
                        var ip = res.RemoteEndPoint.Address.ToString();
                        if (!discovered.Contains(ip) && !IPAddress.IsLoopback(res.RemoteEndPoint.Address) && !IsLocalMachineAddress(res.RemoteEndPoint.Address))
                        {
                            Debug.WriteLine($"NetworkMonitor: UDP beacon found peer at {ip}");
                            discovered.Add(ip);
                        }
                    }
                    catch { break; }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"NetworkMonitor: UDP discovery exception: {ex.Message}");
            }
            return discovered;
        }

        private static IPAddress GetSubnetBroadcastAddress(IPAddress address, IPAddress mask)
        {
            var ipBytes = address.GetAddressBytes();
            var maskBytes = mask.GetAddressBytes();
            var broadcast = new byte[ipBytes.Length];
            for (int i = 0; i < ipBytes.Length; i++)
                broadcast[i] = (byte)(ipBytes[i] | (maskBytes[i] ^ 255));
            return new IPAddress(broadcast);
        }

        private async Task<string?> ProbeIpAsync(string ip, int timeoutMs, CancellationToken ct)
        {
            var meta = await FetchPeerMetaAsync(ip, timeoutMs, ct).ConfigureAwait(false);
            return meta != null ? ip : null;
        }

        private async Task<DiscoveredPeer?> FetchPeerMetaAsync(string ip, int timeoutMs, CancellationToken ct)
        {
            if (IsLocalIpString(ip)) return null;
            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

                using var response = await _httpClient.GetAsync($"http://{ip}:{SignalingPort}/hello", linkedCts.Token);
                if (!response.IsSuccessStatusCode) return null;

                var body = await response.Content.ReadAsStringAsync(linkedCts.Token);
                if (!body.Contains("protocol") && !body.Contains("device")) return null;

                try
                {
                    var obj = JObject.Parse(body);
                    var deviceId = obj["deviceId"]?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(deviceId) && deviceId == App.StorageSettings.DeviceId)
                        return null;
                    var name = obj["device"]?.ToString() ?? ip;
                    var platform = obj["platform"]?.ToString() ?? "android";
                    var netMode = obj["networkMode"]?.ToString() ?? "";
                    bool isHotspot = netMode == "HOTSPOT_DIRECT" || PeerServer.IsHotspotIp(ip);
                    return new DiscoveredPeer(ip, name, platform, deviceId, isHotspot);
                }
                catch
                {
                    return new DiscoveredPeer(ip, ip, "android", "", false);
                }
            }
            catch { return null; }
        }

        private async Task<bool> ConnectToAgentAsync(string ip, DiscoveredPeer? peer = null)
        {
            try
            {
                StatusChanged?.Invoke($"Peer found at {ip} — connecting...");

                _syncEngine.UpdateEndpoint(ip, SignalingPort);
                _syncEngine.UpdateExpectedPeerMeta(peer?.DeviceId, peer?.Name, peer?.Platform);
                App.FileDownloader.UpdateEndpoint(ip, SignalingPort);
                App.FileUploader.UpdateEndpoint(ip, SignalingPort);
                _lastConnectedIp = ip;

                if (App.StorageSettings != null)
                    App.StorageSettings.LastConnectedIp = ip;

                await _syncEngine.ConnectAsync();

                if (_syncEngine.IsConnected)
                {
                    var label = !string.IsNullOrEmpty(peer?.Name) ? $"{peer.Name} ({ip})" : ip;
                    StatusChanged?.Invoke($"Connected ✓ ({label})");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"NetworkMonitor: Error connecting to {ip}: {ex.Message}");
            }
            return false;
        }

        private static CancellationTokenSource? _udpResponderCts;

        private static async Task RunUdpPingResponderAsync()
        {
            _udpResponderCts?.Cancel();
            var cts = new CancellationTokenSource();
            _udpResponderCts = cts;
            try
            {
                using var udp = new UdpClient();
                udp.EnableBroadcast = true;
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, SignalingPort));
                Debug.WriteLine("NetworkMonitor: UDP ping responder listening on port " + SignalingPort);

                while (!cts.Token.IsCancellationRequested)
                {
                    UdpReceiveResult result;
                    try { result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false); }
                    catch { break; }

                    var msg = Encoding.UTF8.GetString(result.Buffer);
                    if (msg.Contains("devicesync_ping", StringComparison.Ordinal) || msg.Contains("discover", StringComparison.Ordinal))
                    {
                        var remoteIp = result.RemoteEndPoint.Address;
                        if (IPAddress.IsLoopback(remoteIp) || IsLocalMachineAddress(remoteIp)) continue;
                        var name = App.StorageSettings?.DisplayName ?? Environment.MachineName;
                        var deviceId = App.StorageSettings?.DeviceId ?? "";
                        var pong = JsonSerializer.Serialize(new
                        {
                            type = "devicesync_pong",
                            device = name,
                            deviceId,
                            platform = "windows",
                            port = SignalingPort
                        });
                        var pongBytes = Encoding.UTF8.GetBytes(pong);
                        try { await udp.SendAsync(pongBytes, pongBytes.Length, result.RemoteEndPoint).ConfigureAwait(false); }
                        catch { }
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine("UDP responder error: " + ex.Message); }
        }

        private static bool IsLocalIpString(string ip) =>
            IPAddress.TryParse(ip, out var addr) && (IPAddress.IsLoopback(addr) || IsLocalMachineAddress(addr));

        private static bool IsLocalMachineAddress(IPAddress addr)
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in iface.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.Equals(addr)) return true;
                }
            }
            return false;
        }
    }
}
