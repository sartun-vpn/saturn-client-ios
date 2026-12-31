<p align="center">
  <img src="https://raw.githubusercontent.com/saturn-vpn/.github/main/assets/banners/saturn-client-ios.svg" alt="Saturn for iOS" width="100%" />
</p>

<p align="center">
  <a href="https://github.com/saturn-vpn/saturn-client-ios/actions/workflows/ci.yml"><img src="https://github.com/saturn-vpn/saturn-client-ios/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://github.com/saturn-vpn/saturn-client-ios/releases/latest"><img src="https://img.shields.io/github/v/release/saturn-vpn/saturn-client-ios?color=5B8DEF&label=release" alt="Latest Release" /></a>
  <a href="https://saturn-vpn.github.io/clients/ios"><img src="https://img.shields.io/badge/docs-saturn--vpn.github.io-8B5CF6" alt="Docs" /></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10" />
  <img src="https://img.shields.io/badge/iOS-15%2B-0B0F1A" alt="iOS 15+" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-10D99B" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="https://saturn-vpn.github.io/">Website</a> ·
  <a href="https://saturn-vpn.github.io/clients/ios">Docs</a> ·
  <a href="https://github.com/saturn-vpn/saturn-panel">Panel</a> ·
  <a href="https://github.com/saturn-vpn/saturn">Protocol</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-windows">Windows</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-macos">macOS</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-android">Android</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-shared">Shared Core</a>
</p>

# Saturn for iOS

An open-source native iOS VPN client, version **2.0.1**, built with **.NET 10 for iOS (UIKit)**, `NEPacketTunnelProvider`, and the shared portable [saturn-client-shared](https://github.com/saturn-vpn/saturn-client-shared) core (`shared/` submodule). Powered by the native **SATURN v1.0.1** Rust core through the C ABI/FFI: the Swift packet-tunnel extension imports `SaturnCore` from `SaturnCore.xcframework`, built from the upstream `saturn/crates/saturn-ffi` on top of `saturn-core`/`saturn-node` (MIT). The XCFramework is built at build time by `scripts/build-ffi.sh` into `third_party/saturn/SaturnCore.xcframework` and is not committed to this repository (it is git-ignored).

## What's included

- **`src/Saturn.Platform.iOS`** (`net10.0`) — portable, unit-tested iOS adapters:
  - `iOSAppPaths` — app container and App Group (`group.org.saturn.ui`) paths;
  - `iOSSecretProtector` — AES-256-GCM envelope encryption backed by `IIosKeychainBridge` (App Group Keychain Sharing + legacy `plain1:` compatibility);
  - `iOSVpnBackend` (`SupportsProxyMode = false`) — `NEPacketTunnelProvider` session state machine, MTU clamping (`576..1400`), and split-tunneling route compiler;
  - `iOSEmbeddedEngineManager` — status-only manager reporting the embedded `SaturnCore.xcframework` as SATURN engine v1.0.1 (no runtime download).
- **`src/Saturn.iOS.App`** (`net10.0-ios`) — native UIKit app head featuring:
  - 5-tab UI (`Home`, `Servers`, `Routing`, `Logs`, `Settings`) with VoiceOver labels, animated orbital shield (`CADisplayLink` paused in background), haptic feedback, dark/light themes, swipe-to-delete servers, Kill Switch (On-Demand rule), and `saturn://` deep-link import;
  - `IosKeychainBridge` — persistent `SecKeyChain` storage with safe unsigned Simulator fallback;
  - `NetworkExtensionBridge` — `NEVpnConnection.StatusDidChangeNotification` observer, fail-fast error handling, proper disconnect wait, and App Group configuration;
  - `Assets.xcassets` (`AppIcon.appiconset`, `LaunchLogo.imageset`) and `LaunchScreen.storyboard`.
- **`PacketTunnelExtension/`** — Swift `NEPacketTunnelProvider` linking the SATURN v1.0.1 `SaturnCore.xcframework` (C ABI/FFI from `saturn/crates/saturn-ffi`) with App Group and Keychain Sharing entitlements; `build-extension.sh` reports a missing XCFramework and asks you to build it from `saturn/crates/saturn-ffi` first.
- **`scripts/build-extension.sh`** — builds `SaturnTunnel.appex`, syncs bundle version from `Saturn.app`, and embeds the frameworks into `Saturn.app/PlugIns`.
- **`tests/Saturn.iOS.Tests`** — unit tests for iOS adapters and packet tunnel configuration.

## Installation

- `saturn-client-ios-simulator-arm64.zip` — Simulator bundle (`Saturn.app`) for Apple Silicon iOS Simulator.
- `saturn-client-ios-unsigned.ipa` — **unsigned** IPA bundle. iOS requires re-signing with an Apple Developer certificate and provisioning profile (App Group `group.org.saturn.ui`, Network Extension `packet-tunnel-provider`, and Keychain Sharing) before installing on a physical device.

## Build and test

Portable adapters & tests (any OS):

```bash
git clone --recursive https://github.com/saturn-vpn/saturn-client-ios.git
cd saturn-client-ios

python3 shared/scripts/check-ui-contract.py --repo .
dotnet build Saturn.iOS.slnx -c Release
dotnet test Saturn.iOS.slnx -c Release --no-build
```

### Build the native SATURN engine (`SaturnCore.xcframework`, macOS only)

`PacketTunnelExtension/project.yml` links `../third_party/saturn/SaturnCore.xcframework`. Build it on macOS with Xcode from `saturn/crates/saturn-ffi` (SATURN v1.0.1) before building the packet-tunnel extension:

```bash
# sibling saturn checkout next to this repo, or set SATURN_SRC=/path/to/saturn
git clone https://github.com/saturn-vpn/saturn.git ../saturn

rustup target add aarch64-apple-ios aarch64-apple-ios-sim x86_64-apple-ios
bash scripts/build-ffi.sh
```

The script builds `cargo build --locked --release -p saturn-ffi` for device `aarch64-apple-ios`, simulator `aarch64-apple-ios-sim`, and (when available) simulator `x86_64-apple-ios`, lipo-combines the simulator libraries, copies the upstream `saturn_ffi.h` and `module.modulemap`, and runs `xcodebuild -create-xcframework` (device arm64 slice + simulator arm64/x86_64 fat slice). The result is `third_party/saturn/SaturnCore.xcframework` with headers in both slices. CI checks out `saturn-vpn/saturn` at `v1.0.1` into `.saturn-src`, installs the Rust iOS targets, and runs `scripts/build-ffi.sh` before `scripts/build-extension.sh`.

### Build the native iOS app (`net10.0-ios`, macOS + Xcode + `xcodegen` + `.NET` iOS workload)

```bash
dotnet workload install ios
dotnet build src/Saturn.iOS.App/Saturn.iOS.App.csproj -c Release
```

Full documentation is available at [https://saturn-vpn.github.io/clients/ios](https://saturn-vpn.github.io/clients/ios).

## Attribution & License

Application code is licensed under the **MIT License** ([LICENSE](LICENSE)). The upstream Saturn engine sources (`saturn/crates`, Saturn Contributors) and `SaturnCore.xcframework` built from them are licensed under **MIT**; see [third_party/saturn/LICENSE](third_party/saturn/LICENSE).
