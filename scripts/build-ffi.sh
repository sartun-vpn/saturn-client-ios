#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: scripts/build-ffi.sh

Builds crates/saturn-ffi from the SATURN v1.0.1 Rust source for iOS and creates
third_party/saturn/SaturnCore.xcframework (static library + saturn_ffi.h + module.modulemap).

Slices:
  - ios-arm64 (device, aarch64-apple-ios)
  - ios simulator: arm64 (aarch64-apple-ios-sim) + x86_64 (x86_64-apple-ios) lipo fat when available

Environment:
  SATURN_SRC   Path to the saturn checkout (default: ../saturn next to this repo)

Requirements:
  macOS with Xcode command line tools (xcodebuild, xcrun, lipo)
  rustup + cargo; missing Rust iOS targets are installed with rustup target add

The generated XCFramework is ignored by git and must be built before scripts/build-extension.sh.
EOF
}

fail() {
  echo "error: $*" >&2
  exit 1
}

case "${1:-}" in
  "") ;;
  -h|--help) usage; exit 0 ;;
  *) echo "error: unknown argument: $1" >&2; usage >&2; exit 2 ;;
esac

if [[ "$(uname -s)" != "Darwin" ]]; then
  fail "build-ffi.sh must run on macOS with Xcode (current OS: $(uname -s))."
fi

for tool in xcodebuild xcrun lipo cargo rustc rustup; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    fail "$tool is required to build SaturnCore.xcframework."
  fi
done

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SATURN_SRC="${SATURN_SRC:-$ROOT/../saturn}"
OUT_DIR="$ROOT/third_party/saturn"
XCFRAMEWORK="$OUT_DIR/SaturnCore.xcframework"

if [[ ! -d "$SATURN_SRC" ]]; then
  fail "SATURN_SRC does not exist: $SATURN_SRC (clone saturn-vpn/saturn next to this repo or set SATURN_SRC)."
fi
SATURN_SRC="$(cd "$SATURN_SRC" && pwd)"
if [[ ! -f "$SATURN_SRC/Cargo.toml" || ! -f "$SATURN_SRC/crates/saturn-ffi/Cargo.toml" ]]; then
  fail "$SATURN_SRC is not a saturn checkout (missing Cargo.toml or crates/saturn-ffi/Cargo.toml)."
fi
if [[ ! -f "$SATURN_SRC/Cargo.lock" ]]; then
  fail "$SATURN_SRC/Cargo.lock is missing; a complete saturn source checkout is required."
fi

HEADERS_SRC="$SATURN_SRC/crates/saturn-ffi/include"
if [[ ! -f "$HEADERS_SRC/saturn_ffi.h" ]]; then
  fail "missing $HEADERS_SRC/saturn_ffi.h (expected upstream saturn-ffi header)."
fi

echo "Using SATURN source: $SATURN_SRC"
echo "Xcode: $(xcodebuild -version | tr '\n' ' ')"

ensure_target() {
  local target="$1"
  local required="$2"
  if rustup target list --installed | grep -qx "$target"; then
    return 0
  fi
  echo "Installing Rust target $target..."
  if rustup target add "$target"; then
    return 0
  fi
  if [[ "$required" == "1" ]]; then
    fail "could not install required Rust target $target."
  fi
  echo "warning: optional Rust target $target is unavailable; continuing without it." >&2
  return 1
}

ensure_target aarch64-apple-ios 1
ensure_target aarch64-apple-ios-sim 1
BUILD_X64_SIM=1
if ! ensure_target x86_64-apple-ios 0; then
  BUILD_X64_SIM=0
fi

echo "Building saturn-ffi (release) for aarch64-apple-ios..."
(cd "$SATURN_SRC" && cargo build --locked --release -p saturn-ffi --target aarch64-apple-ios)
DEVICE_LIB="$SATURN_SRC/target/aarch64-apple-ios/release/libsaturn_ffi.a"
if [[ ! -s "$DEVICE_LIB" ]]; then
  fail "device static library was not produced: $DEVICE_LIB"
fi

echo "Building saturn-ffi (release) for aarch64-apple-ios-sim..."
(cd "$SATURN_SRC" && cargo build --locked --release -p saturn-ffi --target aarch64-apple-ios-sim)
SIM_ARM64_LIB="$SATURN_SRC/target/aarch64-apple-ios-sim/release/libsaturn_ffi.a"
if [[ ! -s "$SIM_ARM64_LIB" ]]; then
  fail "arm64 simulator static library was not produced: $SIM_ARM64_LIB"
fi

SIM_LIBS=("$SIM_ARM64_LIB")
SIM_ARCHS="arm64"
if [[ "$BUILD_X64_SIM" == "1" ]]; then
  echo "Building saturn-ffi (release) for x86_64-apple-ios..."
  if (cd "$SATURN_SRC" && cargo build --locked --release -p saturn-ffi --target x86_64-apple-ios); then
    SIM_X64_LIB="$SATURN_SRC/target/x86_64-apple-ios/release/libsaturn_ffi.a"
    if [[ -s "$SIM_X64_LIB" ]]; then
      SIM_LIBS+=("$SIM_X64_LIB")
      SIM_ARCHS="arm64+x86_64"
    else
      echo "warning: x86_64 simulator static library was not produced; continuing with arm64 simulator only." >&2
    fi
  else
    echo "warning: x86_64-apple-ios build failed; continuing with arm64 simulator only." >&2
  fi
fi

TMP="$(mktemp -d)"
cleanup() {
  rm -rf "$TMP"
}
trap cleanup EXIT

if [[ "${#SIM_LIBS[@]}" -gt 1 ]]; then
  echo "Creating fat simulator static library ($SIM_ARCHS)..."
  lipo -create "${SIM_LIBS[@]}" -output "$TMP/libsaturn_ffi_sim.a"
  SIM_LIB="$TMP/libsaturn_ffi_sim.a"
else
  SIM_LIB="${SIM_LIBS[0]}"
fi
if [[ ! -s "$SIM_LIB" ]]; then
  fail "simulator static library is missing or empty."
fi

mkdir -p "$TMP/headers"
cp "$HEADERS_SRC/saturn_ffi.h" "$TMP/headers/saturn_ffi.h"
cat > "$TMP/headers/module.modulemap" <<'EOF'
module SaturnCore {
    header "saturn_ffi.h"
    export *
}
EOF

echo "Creating SaturnCore.xcframework (device arm64 + simulator $SIM_ARCHS)..."
if ! xcodebuild -create-xcframework \
  -library "$DEVICE_LIB" -headers "$TMP/headers" \
  -library "$SIM_LIB" -headers "$TMP/headers" \
  -output "$TMP/SaturnCore.xcframework"; then
  fail "xcodebuild -create-xcframework failed."
fi

for required in Info.plist; do
  if [[ ! -f "$TMP/SaturnCore.xcframework/$required" ]]; then
    fail "SaturnCore.xcframework/$required is missing after creation."
  fi
done
count="$(find "$TMP/SaturnCore.xcframework" -type f -name saturn_ffi.h | wc -l | tr -d ' ')"
if [[ "$count" -lt 2 ]]; then
  fail "expected saturn_ffi.h in device and simulator slices, found $count copy(ies)."
fi
mm_count="$(find "$TMP/SaturnCore.xcframework" -type f -name module.modulemap | wc -l | tr -d ' ')"
if [[ "$mm_count" -lt 2 ]]; then
  fail "expected module.modulemap in device and simulator slices, found $mm_count copy(ies)."
fi

mkdir -p "$OUT_DIR"
rm -rf "$XCFRAMEWORK"
mv "$TMP/SaturnCore.xcframework" "$XCFRAMEWORK"
cp -f "$HEADERS_SRC/saturn_ffi.h" "$OUT_DIR/saturn_ffi.h"
cp -f "$TMP/headers/module.modulemap" "$OUT_DIR/module.modulemap"
echo "Built $XCFRAMEWORK"
echo "Device slice: aarch64-apple-ios; simulator slice: $SIM_ARCHS"
