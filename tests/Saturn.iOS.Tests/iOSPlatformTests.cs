using System.Security.Cryptography;
using Saturn.Core.Crypto;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.State;
using Saturn.Platform.iOS;
using Xunit;

namespace Saturn.iOS.Tests;

public class iOSPlatformTests
{
    private sealed class FakeIosTunnelBridge : IIosTunnelBridge
    {
        public iOSPacketTunnelConfig? LastConfig { get; private set; }
        public bool Stopped { get; private set; }
        public Exception? StartException { get; set; }
        public VpnTrafficCounters Counters { get; set; } = new() { BytesDown = 4096, BytesUp = 2048 };

        public event Action<VpnSessionState, string?>? TunnelStateChanged;

        public Task StartTunnelAsync(iOSPacketTunnelConfig config, CancellationToken cancellationToken)
        {
            LastConfig = config;
            if (StartException != null) throw StartException;
            TunnelStateChanged?.Invoke(VpnSessionState.Connected, null);
            return Task.CompletedTask;
        }

        public Task StopTunnelAsync(TimeSpan timeout)
        {
            Stopped = true;
            TunnelStateChanged?.Invoke(VpnSessionState.Stopped, null);
            return Task.CompletedTask;
        }

        public void EmitState(VpnSessionState state, string? error = null) =>
            TunnelStateChanged?.Invoke(state, error);

        public VpnTrafficCounters ReadCounters() => Counters;
    }

    private sealed class FaultyKeychainBridge : IIosKeychainBridge
    {
        public string? StoredValue { get; set; }
        public bool ThrowOnLoad { get; set; }
        public bool ThrowOnSave { get; set; }
        public int SaveCalls { get; private set; }

        public string? Load(string service, string account, string accessGroup)
        {
            if (ThrowOnLoad) throw new InvalidOperationException("Keychain locked");
            return StoredValue;
        }

        public void Save(string service, string account, string accessGroup, string value)
        {
            SaveCalls++;
            if (ThrowOnSave) throw new InvalidOperationException("Keychain write error");
            StoredValue = value;
        }
    }

    [Fact]
    public void iOSSecretProtector_RoundTripsAesGcmAndReadsLegacyPlain1()
    {
        var protector = new iOSSecretProtector();
        var encrypted = protector.Protect("ios-vpn-secret");
        Assert.StartsWith(iOSSecretProtector.Prefix, encrypted);
        Assert.DoesNotContain("ios-vpn-secret", encrypted);
        Assert.Equal("ios-vpn-secret", protector.Unprotect(encrypted));

        var legacy = "plain1:" + Convert.ToBase64String("legacy-ios"u8.ToArray());
        Assert.Equal("legacy-ios", protector.Unprotect(legacy));
    }

    [Fact]
    public void iOSSecretProtector_FailsClosedAndNeverOverwritesCorruptOrLockedKeychain()
    {
        var locked = new FaultyKeychainBridge { ThrowOnLoad = true };
        var protector1 = new iOSSecretProtector(locked);
        Assert.Throws<InvalidOperationException>(() => protector1.Protect("secret"));
        Assert.Equal(0, locked.SaveCalls);

        var writeFail = new FaultyKeychainBridge { ThrowOnSave = true };
        var protector2 = new iOSSecretProtector(writeFail);
        Assert.Throws<InvalidOperationException>(() => protector2.Protect("secret"));

        var corrupt = new FaultyKeychainBridge { StoredValue = "not-valid-base64!!!" };
        var protector3 = new iOSSecretProtector(corrupt);
        Assert.Throws<CryptographicException>(() => protector3.Protect("secret"));
        Assert.Equal(0, corrupt.SaveCalls);

        var wrongLen = new FaultyKeychainBridge { StoredValue = Convert.ToBase64String(new byte[16]) };
        var protector4 = new iOSSecretProtector(wrongLen);
        Assert.Throws<CryptographicException>(() => protector4.Protect("secret"));
        Assert.Equal(0, wrongLen.SaveCalls);
    }

    [Fact]
    public void iOSSecretProtector_UnprotectPreservesSecretsOnMissingLockedAndCorruptKeychain()
    {
        var realKeychain = new FaultyKeychainBridge();
        var writer = new iOSSecretProtector(realKeychain);
        var encrypted = writer.Protect("device-private-secret");
        Assert.StartsWith(iOSSecretProtector.Prefix, encrypted);
        Assert.Equal(1, realKeychain.SaveCalls);

        // Missing Keychain item: Unprotect must NOT call Save or wipe record.
        var emptyKeychain = new FaultyKeychainBridge { StoredValue = null };
        var missingProtector = new iOSSecretProtector(emptyKeychain);
        Assert.Equal(encrypted, missingProtector.Unprotect(encrypted));
        Assert.Equal(0, emptyKeychain.SaveCalls);
        Assert.True(missingProtector.HasUnprotectFailures);
        Assert.Equal(1, missingProtector.UndecryptableCount);
        Assert.Equal(encrypted, missingProtector.Protect(encrypted));
        Assert.Equal(0, emptyKeychain.SaveCalls);

        // Locked / throwing Keychain: Unprotect must preserve record verbatim.
        var lockedKeychain = new FaultyKeychainBridge { StoredValue = realKeychain.StoredValue, ThrowOnLoad = true };
        var lockedProtector = new iOSSecretProtector(lockedKeychain);
        Assert.Equal(encrypted, lockedProtector.Unprotect(encrypted));
        Assert.Equal(0, lockedKeychain.SaveCalls);
        Assert.True(lockedProtector.HasUnprotectFailures);
        Assert.Equal(encrypted, lockedProtector.Protect(encrypted));

        // Corrupt ciphertext, truncated payload, malformed base64, and wrong key must all preserve verbatim.
        var malformed = "ios1:not-valid-base64!!!";
        var truncated = "ios1:" + Convert.ToBase64String(new byte[10]);
        var wrongKeyProtector = new iOSSecretProtector(new FaultyKeychainBridge());
        Assert.Equal(malformed, writer.Unprotect(malformed));
        Assert.Equal(truncated, writer.Unprotect(truncated));
        Assert.Equal(encrypted, wrongKeyProtector.Unprotect(encrypted));
        Assert.Equal(malformed, writer.Protect(malformed));
        Assert.Equal(truncated, writer.Protect(truncated));
        Assert.Equal(encrypted, wrongKeyProtector.Protect(encrypted));
    }

    [Fact]
    public void AppState_SaveProfilesAndSettings_PreservesSecretsAcrossLockedKeychain()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "saturn-ios-secrets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = iOSAppPaths.Create(tempRoot);
            paths.EnsureRoot();
            var keychain = new FaultyKeychainBridge();
            var (priv, _) = Ed25519.GenerateKeyPair();

            // 1. Save profile + settings with unlocked Keychain.
            var unlockedState = new AppState(paths, new iOSSecretProtector(keychain));
            unlockedState.Settings.RouterPassword = "router-pass-123";
            unlockedState.SaveSettings();
            unlockedState.AddProfile(new Profile
            {
                Name = "Zurich",
                Endpoint = new EndpointConfig
                {
                    CustomSni = "ch.example.com",
                    Addresses = ["198.51.100.44:443"],
                    DevicePrivateKey = priv,
                    EnrollGrant = "grant-secret-xyz",
                    SubscriptionUrl = "https://panel.example.com/s/secret-token",
                },
            });

            // 2. Simulate locked Keychain on launch followed by SaveProfiles() / SaveSettings().
            keychain.ThrowOnLoad = true;
            var lockedState = new AppState(paths, new iOSSecretProtector(keychain));
            lockedState.SaveProfiles();
            lockedState.SaveSettings();
            Assert.Equal(0, keychain.SaveCalls - 1); // No extra Keychain writes occurred.

            // 3. Unlock Keychain and verify all secrets round-trip cleanly without data loss.
            keychain.ThrowOnLoad = false;
            var recoveredState = new AppState(paths, new iOSSecretProtector(keychain));
            Assert.Equal("router-pass-123", recoveredState.Settings.RouterPassword);
            var recovered = Assert.Single(recoveredState.Profiles);
            Assert.Equal(priv, recovered.Endpoint.DevicePrivateKey);
            Assert.Equal("grant-secret-xyz", recovered.Endpoint.EnrollGrant);
            Assert.Equal("https://panel.example.com/s/secret-token", recovered.Endpoint.SubscriptionUrl);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task iOSVpnBackend_BuildsPacketTunnelConfigAndDrivesLifecycle()
    {
        var bridge = new FakeIosTunnelBridge();
        var backend = new iOSVpnBackend(bridge);
        Assert.False(backend.SupportsProxyMode);
        var (priv, _) = Ed25519.GenerateKeyPair();
        var request = new VpnSessionRequest
        {
            Profile = new Profile
            {
                Name = "Helsinki",
                Endpoint = new EndpointConfig
                {
                    CustomSni = "fi.example.com",
                    Addresses = ["203.0.113.30:443", "[2001:db8::1]:443", "edge.example.com:443"],
                    DevicePrivateKey = priv,
                    PinSha256 = new string('b', 64),
                    DnsUpstreams = ["9.9.9.9", "1.1.1.1"],
                    HasIpv6 = true,
                },
            },
            Settings = new AppSettings { Mode = ConnectionMode.Tun, TunMtu = 1500, TunAllowIpv6 = true, KillSwitch = true },
            Mode = ConnectionMode.Tun,
            Rules =
            [
                new RoutingRule { Name = "Direct local", Target = RuleTargetType.DomainSuffix, Value = "local.test", Action = RuleAction.Direct, Enabled = true },
                new RoutingRule { Name = "Direct subnet", Target = RuleTargetType.IpCidr, Value = "198.51.100.0/24", Action = RuleAction.Direct, Enabled = true },
            ],
            Routing = new RoutingSettings { FinalAction = RuleAction.Proxy },
        };

        await using var session = backend.CreateSession(request);
        await session.StartAsync();

        Assert.Equal(VpnSessionState.Connected, session.State);
        Assert.NotNull(bridge.LastConfig);
        Assert.Equal("general", bridge.LastConfig!.VpnMode);
        Assert.Contains("local.test", bridge.LastConfig.Exclusions);
        Assert.Contains("198.51.100.0/24", bridge.LastConfig.ExcludedRoutes);
        Assert.NotEmpty(bridge.LastConfig.IncludedRoutes);
        Assert.Contains(bridge.LastConfig.IncludedRoutes, r => r.Contains(':'));
        Assert.Equal(["9.9.9.9", "1.1.1.1"], bridge.LastConfig.DnsUpstreams);
        Assert.Equal(["203.0.113.30", "2001:db8::1"], bridge.LastConfig.ServerIps);
        Assert.True(bridge.LastConfig.AllowIpv6);
        Assert.True(bridge.LastConfig.KillSwitch);
        Assert.Equal(1400, bridge.LastConfig.Mtu);
        Assert.Contains("[listener.tun]", bridge.LastConfig.Toml);
        Assert.Contains("sni = \"fi.example.com\"", bridge.LastConfig.Toml);
        Assert.Contains("addresses = [\"203.0.113.30:443\", \"[2001:db8::1]:443\", \"edge.example.com:443\"]", bridge.LastConfig.Toml);
        Assert.Contains("mtu = 1400", bridge.LastConfig.Toml);
        Assert.Contains("\"stealth\":true", bridge.LastConfig.ConfigJson);
        Assert.Equal(4096, session.Traffic.BytesDown);

        await session.StopAsync();
        Assert.True(bridge.Stopped);
        Assert.Equal(VpnSessionState.Stopped, session.State);
    }

    [Fact]
    public void iOSPacketTunnelConfig_FiltersIpv6AndDefaultsDnsWhenDisabledOrUnset()
    {
        var cfg = iOSPacketTunnelConfig.FromRequest(new VpnSessionRequest
        {
            Profile = new Profile
            {
                Name = "IPv4Only",
                Endpoint = new EndpointConfig
                {
                    CustomSni = "v4.example.com",
                    Addresses = ["192.0.2.10:443"],
                    HasIpv6 = true,
                    Stealth = true,
                },
            },
            Settings = new AppSettings
            {
                TunAllowIpv6 = false,
                StealthMode = false,
                TunMtu = 200,
                TunIncludedRoutes = "0.0.0.0/0, 2000::/3",
                TunExcludedRoutes = "10.0.0.0/8, fd00::/8",
            },
            Mode = ConnectionMode.Tun,
            Rules = [],
            Routing = new RoutingSettings(),
        });

        Assert.False(cfg.AllowIpv6);
        Assert.False(cfg.Stealth);
        Assert.Equal(576, cfg.Mtu);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], cfg.DnsUpstreams);
        Assert.DoesNotContain(cfg.IncludedRoutes, r => r.Contains(':'));
        Assert.DoesNotContain(cfg.ExcludedRoutes, r => r.Contains(':'));
        Assert.Equal(["192.0.2.10"], cfg.ServerIps);
    }

    [Fact]
    public async Task iOSVpnSession_PropagatesStartErrorsAndExitNotifications()
    {
        var bridge = new FakeIosTunnelBridge
        {
            StartException = new InvalidOperationException("NE start refused"),
        };
        var backend = new iOSVpnBackend(bridge);
        var request = new VpnSessionRequest
        {
            Profile = new Profile { Name = "Fail", Endpoint = new EndpointConfig { CustomSni = "h.test", Addresses = ["1.2.3.4:443"] } },
            Settings = new AppSettings(),
            Mode = ConnectionMode.Tun,
            Rules = [],
            Routing = new RoutingSettings(),
        };

        await using var session = backend.CreateSession(request);
        var ex = await Assert.ThrowsAsync<VpnSessionException>(() => session.StartAsync());
        Assert.Contains("NE start refused", ex.Message);
        Assert.Equal(VpnSessionState.Failed, session.State);
        Assert.Equal("NE start refused", session.LastError);

        var exitObserved = false;
        session.ProcessExited += _ => exitObserved = true;
        bridge.EmitState(VpnSessionState.Stopped);
        Assert.True(exitObserved);
    }

    [Fact]
    public void iOSTunnelStatsParser_ParsesValidAndMalformedPayloads()
    {
        var parsed = iOSTunnelStatsParser.Parse("""
            {"bytes_up":12345,"bytes_down":67890,"active_streams":7,"rtt_ms":42,"state":2,"transport":"quic"}
            """);
        Assert.Equal(12345, parsed.BytesUp);
        Assert.Equal(67890, parsed.BytesDown);
        Assert.Equal(7, parsed.ActiveConnections);
        Assert.Equal(42, parsed.RttMs);

        var empty = iOSTunnelStatsParser.Parse(null);
        Assert.Equal(0, empty.BytesUp);
        Assert.Equal(0, empty.BytesDown);

        var invalid = iOSTunnelStatsParser.Parse("{not-json");
        Assert.Equal(0, invalid.BytesUp);
        Assert.Equal(0, invalid.ActiveConnections);
    }

    [Fact]
    public void iOSAdapters_ReportMobileCapabilities()
    {
        Assert.False(new iOSPrivilegeService().IsElevationSupported);
        Assert.False(new iOSStartupService().IsSupported);
        Assert.True(new iOSProtocolService().IsSupported);

        var engine = new iOSEmbeddedEngineManager("1.0.0").Find();
        Assert.NotNull(engine);
        Assert.True(engine!.IsBundled);
        Assert.Equal("SaturnCore.xcframework", new iOSEmbeddedEngineManager().ExecutableFileName);

        var meter = new iOSTrafficMeter(() => (900, 450));
        Assert.Equal(new AdapterCounters(900, 450), meter.Read("utun0"));
    }
}
