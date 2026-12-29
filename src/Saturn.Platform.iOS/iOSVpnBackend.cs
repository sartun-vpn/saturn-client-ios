using System.Net;
using System.Text.Json;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.Routing;
using Saturn.Core.Toml;

namespace Saturn.Platform.iOS;

/// <summary>IPC payload passed to the <c>NEPacketTunnelProvider</c> extension via <c>NETunnelProviderProtocol.ProviderConfiguration</c>.</summary>
public sealed class iOSPacketTunnelConfig
{
    public string ProfileId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public string Sni { get; set; } = "";
    public List<string> Addresses { get; set; } = [];
    public List<string> ServerIps { get; set; } = [];
    public string PinSha256 { get; set; } = "";
    public string DevicePrivateKey { get; set; } = "";
    public string EnrollGrant { get; set; } = "";
    public string Transport { get; set; } = "auto";
    public bool Stealth { get; set; } = true;
    public bool Padding { get; set; } = true;
    public int Mtu { get; set; } = 1280;
    public bool AllowIpv6 { get; set; } = true;
    public bool KillSwitch { get; set; }
    public List<string> DnsUpstreams { get; set; } = [];
    public List<string> IncludedRoutes { get; set; } = [];
    public List<string> ExcludedRoutes { get; set; } = [];
    public string VpnMode { get; set; } = "general";
    public List<string> Exclusions { get; set; } = [];
    public string ConfigJson { get; set; } = "";
    public string Toml { get; set; } = "";

    public static iOSPacketTunnelConfig FromRequest(VpnSessionRequest request)
    {
        var plan = RoutingCompiler.Compile(request.Rules, request.Routing);
        var settings = request.Settings.Clone();
        settings.TunMtu = Math.Clamp(settings.TunMtu, 576, 1400);
        var engine = ClientConfigWriter.Build(request.Profile, settings, ConnectionMode.Tun, 10809,
            plan.VpnMode, plan.Exclusions, includeDeviceKey: true);

        var (includedRoutes, excludedRoutes, dnsServers) = ExtractTunRoutingFromJson(engine.Json);
        if (dnsServers.Count == 0)
        {
            dnsServers = request.Profile.Endpoint.DnsUpstreams.Count > 0
                ? [.. request.Profile.Endpoint.DnsUpstreams]
                : ["1.1.1.1", "1.0.0.1"];
        }

        return new iOSPacketTunnelConfig
        {
            ProfileId = request.Profile.Id.ToString(),
            ProfileName = request.Profile.Name,
            Sni = request.Profile.Endpoint.EffectiveSni,
            Addresses = [.. request.Profile.Endpoint.Addresses],
            ServerIps = ExtractServerIps(request.Profile.Endpoint.Addresses),
            PinSha256 = request.Profile.Endpoint.PinSha256,
            DevicePrivateKey = request.Profile.Endpoint.DevicePrivateKey,
            EnrollGrant = request.Profile.Endpoint.EnrollGrant,
            Transport = request.Profile.Endpoint.Transport.ToConfigValue(),
            Stealth = request.Profile.Endpoint.Stealth && settings.StealthMode,
            Padding = request.Profile.Endpoint.Padding,
            Mtu = settings.TunMtu,
            AllowIpv6 = settings.TunAllowIpv6 && request.Profile.Endpoint.HasIpv6,
            KillSwitch = settings.KillSwitch,
            DnsUpstreams = dnsServers,
            IncludedRoutes = includedRoutes,
            ExcludedRoutes = excludedRoutes,
            VpnMode = plan.VpnMode,
            Exclusions = [.. plan.Exclusions],
            ConfigJson = engine.Json,
            Toml = engine.Toml,
        };
    }

    public static List<string> ExtractServerIps(IEnumerable<string> addresses)
    {
        var result = new List<string>();
        foreach (var raw in addresses)
        {
            var host = StripPort(raw);
            if (IPAddress.TryParse(host, out var ip))
            {
                var normalized = ip.ToString();
                if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    result.Add(normalized);
            }
        }
        return result;
    }

    private static string StripPort(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            return close > 1 ? trimmed[1..close] : trimmed;
        }
        if (IPAddress.TryParse(trimmed, out _)) return trimmed;
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > 0 && int.TryParse(trimmed[(lastColon + 1)..], out _))
            return trimmed[..lastColon];
        return trimmed;
    }

    private static (List<string> Included, List<string> Excluded, List<string> Dns) ExtractTunRoutingFromJson(string json)
    {
        var included = new List<string>();
        var excluded = new List<string>();
        var dns = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return (included, excluded, dns);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("listener", out var listener) &&
                listener.TryGetProperty("tun", out var tun))
            {
                ReadStringArray(tun, "included_routes", included);
                ReadStringArray(tun, "excluded_routes", excluded);
                ReadStringArray(tun, "dns", dns);
            }
        }
        catch
        {
            // Fall back to empty route lists if JSON parsing fails.
        }
        return (included, excluded, dns);
    }

    private static void ReadStringArray(JsonElement parent, string propertyName, List<string> target)
    {
        if (!parent.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var val = item.GetString();
            if (!string.IsNullOrWhiteSpace(val)) target.Add(val);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this);
}

public static class iOSTunnelStatsParser
{
    public static VpnTrafficCounters Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new VpnTrafficCounters();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new VpnTrafficCounters();

            return new VpnTrafficCounters
            {
                BytesUp = ReadInt64(root, "bytes_up"),
                BytesDown = ReadInt64(root, "bytes_down"),
                ActiveConnections = (int)Math.Clamp(ReadInt64(root, "active_streams"), 0, int.MaxValue),
                RttMs = (int)Math.Clamp(ReadInt64(root, "rtt_ms"), 0, int.MaxValue),
            };
        }
        catch
        {
            return new VpnTrafficCounters();
        }
    }

    private static long ReadInt64(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)) return Math.Max(0, val);
        return 0;
    }
}

public interface IIosTunnelBridge
{
    event Action<VpnSessionState, string?>? TunnelStateChanged;
    Task StartTunnelAsync(iOSPacketTunnelConfig config, CancellationToken cancellationToken);
    Task StopTunnelAsync(TimeSpan timeout);
    VpnTrafficCounters ReadCounters();
}

public sealed class iOSVpnBackend(IIosTunnelBridge bridge) : IVpnBackend
{
    public bool SupportsProxyMode => false;

    public IVpnSession CreateSession(VpnSessionRequest request) => new iOSVpnSession(bridge, request);

    public void RecoverStaleProcesses(AppSettings settings) { }
}

public sealed class iOSVpnSession : IVpnSession
{
    private readonly IIosTunnelBridge _bridge;
    private readonly VpnSessionRequest _request;
    private VpnSessionState _state = VpnSessionState.Stopped;
    private string? _lastError;
    private readonly List<string> _warnings = [];

    public iOSVpnSession(IIosTunnelBridge bridge, VpnSessionRequest request)
    {
        _bridge = bridge;
        _request = request;
        _bridge.TunnelStateChanged += OnBridgeStateChanged;
    }

    public VpnSessionState State => _state;
    public string? LastError => _lastError;
    public int ProcessId => 0;
    public string? ConfigPath => null;
    public IReadOnlyList<string> Warnings => _warnings;
    public VpnTrafficCounters Traffic => _bridge.ReadCounters();

    public event Action<VpnSessionState>? StateChanged;
    public event Action<int>? ProcessExited;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var config = iOSPacketTunnelConfig.FromRequest(_request);
        var plan = RoutingCompiler.Compile(_request.Rules, _request.Routing);
        _warnings.Clear();
        _warnings.AddRange(plan.Warnings);

        SetState(VpnSessionState.Starting, null);
        SetState(VpnSessionState.Connecting, null);
        try
        {
            await _bridge.StartTunnelAsync(config, cancellationToken).ConfigureAwait(false);
            if (_state != VpnSessionState.Connected)
                SetState(VpnSessionState.Connected, null);
        }
        catch (Exception ex)
        {
            SetState(VpnSessionState.Failed, ex.Message);
            throw new VpnSessionException("Failed to start iOS packet tunnel: " + ex.Message, ex);
        }
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        if (_state == VpnSessionState.Stopped) return;
        SetState(VpnSessionState.Stopping, null);
        await _bridge.StopTunnelAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        SetState(VpnSessionState.Stopped, null);
    }

    public async ValueTask DisposeAsync()
    {
        _bridge.TunnelStateChanged -= OnBridgeStateChanged;
        await StopAsync().ConfigureAwait(false);
    }

    private void OnBridgeStateChanged(VpnSessionState state, string? error)
    {
        SetState(state, error);
        if (state == VpnSessionState.Stopped) ProcessExited?.Invoke(0);
    }

    private void SetState(VpnSessionState state, string? error)
    {
        _state = state;
        _lastError = error;
        StateChanged?.Invoke(state);
    }
}
