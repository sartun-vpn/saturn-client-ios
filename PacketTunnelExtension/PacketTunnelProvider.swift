import Darwin
import Foundation
import NetworkExtension

/// Native iOS NetworkExtension Packet Tunnel powered by SATURN v1.0 Rust core (`SaturnCore.xcframework`).
final class PacketTunnelProvider: NEPacketTunnelProvider {
    private static let stateDisconnected: Int32 = 0
    private static let stateConnecting: Int32 = 1
    private static let stateConnected: Int32 = 2
    private static let stateReconnecting: Int32 = 3
    private static let stateFailed: Int32 = 4

    private let stateLock = NSLock()
    private let ffiGroup = DispatchGroup()
    private let lifecycleQueue = DispatchQueue(label: "org.saturn.ios.tunnel.lifecycle")

    private var handle: OpaquePointer?
    private var retainedCtx: Unmanaged<PacketTunnelProvider>?
    private var isRunning = false
    private var isStopping = false
    private var pendingStartCompletion: ((Error?) -> Void)?
    private var startTimeoutWorkItem: DispatchWorkItem?
    private var pathObserver: NSKeyValueObservation?
    private var appGroupId: String = "group.org.saturn.ui"
    private var recentLogs: [String] = []

    override func startTunnel(options: [String: NSObject]?, completionHandler: @escaping (Error?) -> Void) {
        guard
            let proto = protocolConfiguration as? NETunnelProviderProtocol,
            let configDict = proto.providerConfiguration,
            let configJson = configDict["config_json"] as? String
        else {
            completionHandler(makeError(1, "Missing Saturn config_json"))
            return
        }

        let groupId = (configDict["appGroup"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? "group.org.saturn.ui"
        stateLock.lock()
        appGroupId = groupId
        isStopping = false
        isRunning = false
        stateLock.unlock()
        setUserStoppedFlag(false, appGroup: groupId)

        let parsedJson = (try? JSONSerialization.jsonObject(with: Data(configJson.utf8))) as? [String: Any]
        let tunJson = (parsedJson?["listener"] as? [String: Any])?["tun"] as? [String: Any]
        let serverJson = parsedJson?["server"] as? [String: Any]

        let mtu = (configDict["mtu"] as? NSNumber)?.intValue
            ?? (tunJson?["mtu"] as? NSNumber)?.intValue
            ?? 1280

        let rawDns = (configDict["dns"] as? [String])
            ?? (tunJson?["dns"] as? [String])
            ?? ["1.1.1.1", "1.0.0.1"]
        let dnsServers = Self.normalizeDnsServers(rawDns)

        let allowIpv6 = (configDict["allow_ipv6"] as? NSNumber)?.boolValue
            ?? (tunJson?["ipv6"] is String)

        let includedCidrs = (configDict["included_routes"] as? [String])
            ?? (tunJson?["included_routes"] as? [String])
            ?? []
        let excludedCidrs = (configDict["excluded_routes"] as? [String])
            ?? (tunJson?["excluded_routes"] as? [String])
            ?? []

        var serverIps = (configDict["server_ips"] as? [String]) ?? []
        if serverIps.isEmpty, let addresses = serverJson?["addresses"] as? [String] {
            serverIps = Self.extractServerIps(from: addresses)
        }

        let settings = NEPacketTunnelNetworkSettings(tunnelRemoteAddress: "172.20.2.1")
        let ipv4 = NEIPv4Settings(addresses: ["172.20.2.13"], subnetMasks: ["255.255.255.255"])

        var v4Included = includedCidrs.compactMap { Self.parseIPv4Route($0) }
        if v4Included.isEmpty && includedCidrs.isEmpty {
            v4Included = [NEIPv4Route.default()]
        }
        var v4Excluded = excludedCidrs.compactMap { Self.parseIPv4Route($0) }
        for ip in serverIps where Self.isIPv4(ip) {
            v4Excluded.append(NEIPv4Route(destinationAddress: ip, subnetMask: "255.255.255.255"))
        }
        ipv4.includedRoutes = v4Included
        ipv4.excludedRoutes = v4Excluded
        settings.ipv4Settings = ipv4

        var v6Excluded = excludedCidrs.compactMap { Self.parseIPv6Route($0) }
        for ip in serverIps where Self.isIPv6(ip) {
            v6Excluded.append(NEIPv6Route(destinationAddress: ip, networkPrefixLength: 128))
        }
        if allowIpv6 {
            let ipv6 = NEIPv6Settings(addresses: ["fdfd:29::2"], networkPrefixLengths: [64])
            var v6Included = includedCidrs.compactMap { Self.parseIPv6Route($0) }
            if v6Included.isEmpty {
                v6Included = [NEIPv6Route.default()]
            }
            ipv6.includedRoutes = v6Included
            ipv6.excludedRoutes = v6Excluded
            settings.ipv6Settings = ipv6
        } else {
            // Capture IPv6 into the tunnel (while excluding server IPv6 endpoints) so IPv6 never leaks in cleartext.
            let ipv6 = NEIPv6Settings(addresses: ["fd00::2"], networkPrefixLengths: [128])
            ipv6.includedRoutes = [NEIPv6Route.default()]
            ipv6.excludedRoutes = v6Excluded
            settings.ipv6Settings = ipv6
        }

        let dns = NEDNSSettings(servers: dnsServers.isEmpty ? ["1.1.1.1", "1.0.0.1"] : dnsServers)
        dns.matchDomains = [""]
        settings.dnsSettings = dns
        settings.mtu = NSNumber(value: max(576, min(1400, mtu)))

        setTunnelNetworkSettings(settings) { [weak self] err in
            guard let self else {
                completionHandler(err ?? NSError(domain: "org.saturn.ios", code: 1, userInfo: [NSLocalizedDescriptionKey: "Tunnel provider deallocated"]))
                return
            }
            if let err {
                completionHandler(err)
                return
            }

            let retained = Unmanaged.passRetained(self)
            let callbacks = SaturnCallbacks(
                ctx: retained.toOpaque(),
                on_state: { rawCtx, state, detail in
                    guard let rawCtx else { return }
                    let me = Unmanaged<PacketTunnelProvider>.fromOpaque(rawCtx).takeUnretainedValue()
                    let text = detail.map { String(cString: $0) } ?? ""
                    me.handleStateCallback(state: state, detail: text)
                },
                on_log: { rawCtx, level, msg in
                    guard let rawCtx, let msg else { return }
                    let me = Unmanaged<PacketTunnelProvider>.fromOpaque(rawCtx).takeUnretainedValue()
                    me.appendLog("[\(level)] \(String(cString: msg))")
                },
                protect_socket: nil,
                on_packet_out: { rawCtx, dataPtr, len in
                    guard let rawCtx, let dataPtr, len > 0 else { return }
                    let me = Unmanaged<PacketTunnelProvider>.fromOpaque(rawCtx).takeUnretainedValue()
                    me.writeOutboundPacket(dataPtr: dataPtr, len: len)
                }
            )

            self.stateLock.lock()
            if self.isStopping {
                self.stateLock.unlock()
                retained.release()
                completionHandler(self.makeError(2, "Tunnel stopped before startup completed"))
                return
            }
            let created = configJson.withCString { saturn_client_create($0, callbacks) }
            guard let created else {
                self.stateLock.unlock()
                retained.release()
                completionHandler(self.makeError(2, "saturn_client_create failed"))
                return
            }
            self.handle = created
            self.retainedCtx = retained
            self.isRunning = true
            self.pendingStartCompletion = completionHandler

            let timeoutItem = DispatchWorkItem { [weak self] in
                self?.handleStartTimeout()
            }
            self.startTimeoutWorkItem = timeoutItem
            self.lifecycleQueue.asyncAfter(deadline: .now() + 35, execute: timeoutItem)
            self.stateLock.unlock()

            let rc = saturn_client_start_packet_io(created)
            if rc != 0 {
                let pending = self.consumePendingStartCompletion()
                self.teardownEngine()
                pending?(self.makeError(3, "saturn_client_start_packet_io failed (\(rc))"))
                return
            }

            self.startPathObserver()
            self.pumpInboundPackets()
        }
    }

    private func startPathObserver() {
        stateLock.lock()
        pathObserver?.invalidate()
        pathObserver = observe(\.defaultPath, options: [.new]) { [weak self] _, change in
            guard let self else { return }
            let newPath = change.newValue ?? self.defaultPath
            let available = newPath?.status == .satisfied
            self.appendLog("network_change available=\(available)")
            _ = self.withActiveHandle { h in
                saturn_client_notify_network_change(h, available)
            }
        }
        stateLock.unlock()
    }

    private func handleStartTimeout() {
        guard let pending = consumePendingStartCompletion() else { return }
        appendLog("startTunnel timed out waiting for Saturn connection")
        lifecycleQueue.async { [weak self] in
            self?.teardownEngine()
            pending(self?.makeError(4, "Timed out connecting to Saturn server"))
        }
    }

    private func handleStateCallback(state: Int32, detail: String) {
        appendLog("state=\(state) \(detail)")

        switch state {
        case Self.stateConnected:
            if let pending = consumePendingStartCompletion() {
                pending(nil)
            }
        case Self.stateFailed:
            let message = detail.isEmpty ? "Saturn tunnel failed" : detail
            let err = makeError(5, message)
            if let pending = consumePendingStartCompletion() {
                lifecycleQueue.async { [weak self] in
                    self?.teardownEngine()
                    pending(err)
                }
            } else {
                lifecycleQueue.async { [weak self] in
                    guard let self else { return }
                    self.stateLock.lock()
                    let stopping = self.isStopping
                    self.stateLock.unlock()
                    if !stopping {
                        self.teardownEngine()
                        self.cancelTunnelWithError(err)
                    }
                }
            }
        case Self.stateDisconnected:
            let message = detail.isEmpty ? "Saturn tunnel disconnected" : detail
            let err = makeError(6, message)
            if let pending = consumePendingStartCompletion() {
                lifecycleQueue.async { [weak self] in
                    self?.teardownEngine()
                    pending(err)
                }
            } else {
                lifecycleQueue.async { [weak self] in
                    guard let self else { return }
                    self.stateLock.lock()
                    let stopping = self.isStopping
                    self.stateLock.unlock()
                    if !stopping {
                        self.teardownEngine()
                        self.cancelTunnelWithError(err)
                    }
                }
            }
        default:
            break
        }
    }

    private func consumePendingStartCompletion() -> ((Error?) -> Void)? {
        stateLock.lock()
        let pending = pendingStartCompletion
        pendingStartCompletion = nil
        let timeout = startTimeoutWorkItem
        startTimeoutWorkItem = nil
        stateLock.unlock()
        timeout?.cancel()
        return pending
    }

    private func writeOutboundPacket(dataPtr: UnsafePointer<UInt8>, len: Int) {
        stateLock.lock()
        let active = isRunning && !isStopping
        stateLock.unlock()
        guard active else { return }

        let packet = Data(bytes: dataPtr, count: len)
        let af: NSNumber = (packet.first ?? 0) >> 4 == 6 ? NSNumber(value: AF_INET6) : NSNumber(value: AF_INET)
        packetFlow.writePackets([packet], withProtocols: [af])
    }

    private func withActiveHandle<T>(_ body: (OpaquePointer) -> T) -> T? {
        stateLock.lock()
        guard !isStopping, isRunning, let h = handle else {
            stateLock.unlock()
            return nil
        }
        ffiGroup.enter()
        stateLock.unlock()
        defer { ffiGroup.leave() }
        return body(h)
    }

    private func pumpInboundPackets() {
        stateLock.lock()
        let active = isRunning && !isStopping && handle != nil
        stateLock.unlock()
        guard active else { return }

        packetFlow.readPackets { [weak self] packets, _ in
            guard let self else { return }
            let pushed = self.withActiveHandle { h -> Bool in
                for pkt in packets {
                    pkt.withUnsafeBytes { raw in
                        if let base = raw.baseAddress?.assumingMemoryBound(to: UInt8.self) {
                            _ = saturn_client_push_packet(h, base, pkt.count)
                        }
                    }
                }
                return true
            }
            if pushed == true {
                self.pumpInboundPackets()
            }
        }
    }

    private func teardownEngine() {
        stateLock.lock()
        isStopping = true
        isRunning = false
        let h = handle
        handle = nil
        let ctx = retainedCtx
        retainedCtx = nil
        let observer = pathObserver
        pathObserver = nil
        let timeout = startTimeoutWorkItem
        startTimeoutWorkItem = nil
        stateLock.unlock()

        timeout?.cancel()
        observer?.invalidate()
        ffiGroup.wait()

        if let h {
            saturn_client_stop(h)
            saturn_client_destroy(h)
        }
        ctx?.release()
    }

    override func stopTunnel(with reason: NEProviderStopReason, completionHandler: @escaping () -> Void) {
        stateLock.lock()
        let groupId = appGroupId
        stateLock.unlock()

        if reason == .userInitiated || reason == .providerDisabled {
            setUserStoppedFlag(true, appGroup: groupId)
        }

        let pending = consumePendingStartCompletion()
        teardownEngine()
        pending?(makeError(7, "Tunnel stopped"))
        completionHandler()
    }

    override func sleep(completionHandler: @escaping () -> Void) {
        _ = withActiveHandle { h in
            saturn_client_notify_sleep(h)
        }
        completionHandler()
    }

    override func wake() {
        _ = withActiveHandle { h in
            saturn_client_notify_wake(h)
        }
    }

    override func handleAppMessage(_ messageData: Data, completionHandler: ((Data?) -> Void)?) {
        let cmd = String(data: messageData, encoding: .utf8) ?? "stats"
        if cmd == "logs" {
            stateLock.lock()
            let payload = recentLogs.joined(separator: "\n")
            stateLock.unlock()
            completionHandler?(payload.data(using: .utf8))
            return
        }

        var stats = SaturnStats()
        _ = withActiveHandle { h in
            saturn_client_get_stats(h, &stats)
        }
        let dict: [String: Any] = [
            "bytes_up": stats.bytes_up,
            "bytes_down": stats.bytes_down,
            "active_streams": stats.active_streams,
            "rtt_ms": stats.rtt_ms,
            "state": stats.state,
            "transport": stats.transport == 1 ? "quic" : stats.transport == 2 ? "tcp" : ""
        ]
        completionHandler?(try? JSONSerialization.data(withJSONObject: dict))
    }

    private func appendLog(_ line: String) {
        stateLock.lock()
        recentLogs.append(line)
        if recentLogs.count > 200 {
            recentLogs.removeFirst(recentLogs.count - 200)
        }
        stateLock.unlock()
    }

    private func setUserStoppedFlag(_ stopped: Bool, appGroup: String) {
        if let defaults = UserDefaults(suiteName: appGroup) {
            defaults.set(stopped, forKey: "saturn_user_stopped")
        }
    }

    private func makeError(_ code: Int, _ message: String) -> NSError {
        NSError(domain: "org.saturn.ios", code: code, userInfo: [NSLocalizedDescriptionKey: message])
    }

    private static func normalizeDnsServers(_ raw: [String]) -> [String] {
        var result: [String] = []
        for entry in raw {
            let trimmed = entry.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            let host = stripPort(trimmed)
            if isIPv4(host) || isIPv6(host) {
                if !result.contains(host) {
                    result.append(host)
                }
            }
        }
        return result.isEmpty ? ["1.1.1.1", "1.0.0.1"] : result
    }

    private static func extractServerIps(from addresses: [String]) -> [String] {
        var ips: [String] = []
        for addr in addresses {
            let host = stripPort(addr.trimmingCharacters(in: .whitespacesAndNewlines))
            guard !host.isEmpty else { continue }
            if isIPv4(host) || isIPv6(host) {
                if !ips.contains(host) { ips.append(host) }
                continue
            }
            var hints = addrinfo(
                ai_flags: 0,
                ai_family: AF_UNSPEC,
                ai_socktype: SOCK_STREAM,
                ai_protocol: 0,
                ai_addrlen: 0,
                ai_canonname: nil,
                ai_addr: nil,
                ai_next: nil
            )
            var res: UnsafeMutablePointer<addrinfo>?
            if getaddrinfo(host, nil, &hints, &res) == 0, let head = res {
                defer { freeaddrinfo(head) }
                var cur: UnsafeMutablePointer<addrinfo>? = head
                while let node = cur {
                    if let sa = node.pointee.ai_addr {
                        var hostBuf = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                        if getnameinfo(sa, socklen_t(node.pointee.ai_addrlen), &hostBuf, socklen_t(hostBuf.count), nil, 0, NI_NUMERICHOST) == 0 {
                            let ip = String(cString: hostBuf)
                            if !ip.isEmpty && !ips.contains(ip) {
                                ips.append(ip)
                            }
                        }
                    }
                    cur = node.pointee.ai_next
                }
            }
        }
        return ips
    }

    private static func stripPort(_ value: String) -> String {
        if value.hasPrefix("[") {
            if let closeIdx = value.firstIndex(of: "]") {
                return String(value[value.index(after: value.startIndex)..<closeIdx])
            }
            return value
        }
        if isIPv6(value) {
            return value
        }
        if let colonIdx = value.lastIndex(of: ":") {
            let prefix = String(value[..<colonIdx])
            let portPart = String(value[value.index(after: colonIdx)...])
            if Int(portPart) != nil {
                return prefix
            }
        }
        return value
    }

    private static func isIPv4(_ value: String) -> Bool {
        var addr = in_addr()
        return value.withCString { inet_pton(AF_INET, $0, &addr) == 1 }
    }

    private static func isIPv6(_ value: String) -> Bool {
        var addr = in6_addr()
        return value.withCString { inet_pton(AF_INET6, $0, &addr) == 1 }
    }

    private static func parseIPv4Route(_ cidrOrIp: String) -> NEIPv4Route? {
        let trimmed = cidrOrIp.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let parts = trimmed.split(separator: "/", maxSplits: 1, omittingEmptySubsequences: false)
        let ip = String(parts[0])
        guard isIPv4(ip) else { return nil }
        let prefix: Int
        if parts.count == 2 {
            guard let parsed = Int(parts[1]), parsed >= 0, parsed <= 32 else { return nil }
            prefix = parsed
        } else {
            prefix = 32
        }
        let maskInt: UInt32 = prefix == 0 ? 0 : (0xFFFF_FFFF << UInt32(32 - prefix))
        let mask = "\((maskInt >> 24) & 0xFF).\((maskInt >> 16) & 0xFF).\((maskInt >> 8) & 0xFF).\(maskInt & 0xFF)"
        return NEIPv4Route(destinationAddress: ip, subnetMask: mask)
    }

    private static func parseIPv6Route(_ cidrOrIp: String) -> NEIPv6Route? {
        let trimmed = cidrOrIp.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let parts = trimmed.split(separator: "/", maxSplits: 1, omittingEmptySubsequences: false)
        let ip = String(parts[0])
        guard isIPv6(ip) else { return nil }
        let prefix: Int
        if parts.count == 2 {
            guard let parsed = Int(parts[1]), parsed >= 0, parsed <= 128 else { return nil }
            prefix = parsed
        } else {
            prefix = 128
        }
        return NEIPv6Route(destinationAddress: ip, networkPrefixLength: NSNumber(value: prefix))
    }
}
