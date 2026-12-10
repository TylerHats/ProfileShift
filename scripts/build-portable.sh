#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

if [[ -x "$HOME/.dotnet/dotnet" ]]; then
    export DOTNET_ROOT="$HOME/.dotnet"
    export PATH="$HOME/.dotnet:$PATH"
fi

DOTNET_BIN="${DOTNET_BIN:-$(command -v dotnet)}"
echo "[*] Using dotnet: $DOTNET_BIN ($("$DOTNET_BIN" --version))"

cd "$REPO_ROOT"
mkdir -p "$REPO_ROOT/dist"

echo "[*] Cleaning and publishing single-file win-x64 Release executable..."
"$DOTNET_BIN" clean ProfileShift.csproj -c Release --nologo >/dev/null
"$DOTNET_BIN" publish ProfileShift.csproj \
    -c Release \
    -r win-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    --nologo

PUB_EXE="$REPO_ROOT/bin/Release/net8.0-windows10.0.19041.0/win-x64/publish/ProfileShift.exe"
DIST_EXE="$REPO_ROOT/dist/ProfileShift.exe"

if [[ ! -f "$PUB_EXE" ]]; then
    echo "[!] Expected published executable not found: $PUB_EXE" >&2
    exit 1
fi

cp -f "$PUB_EXE" "$DIST_EXE"

echo "[*] Verifying PE resources & metadata..."
python3 - "$DIST_EXE" <<'PYEOF'
import sys, struct, re

exe = sys.argv[1]
data = open(exe, "rb").read()
pe_off = struct.unpack_from("<I", data, 0x3C)[0]
assert data[pe_off:pe_off+4] == b"PE\x00\x00", "Invalid PE signature"
mach, nsec, ts, _, _, opt_sz, chars = struct.unpack_from("<HHIIIHH", data, pe_off + 4)
assert mach == 0x8664, f"Expected x64 (0x8664), got 0x{mach:x}"
opt_off = pe_off + 24
subsys = struct.unpack_from("<H", data, opt_off + 68)[0]
assert subsys == 2, f"Expected Windows GUI subsystem (2), got {subsys}"

sec_off = opt_off + opt_sz
rsrc = b""
rsrc_vaddr = 0
for i in range(nsec):
    s = data[sec_off + i * 40 : sec_off + (i + 1) * 40]
    name = s[:8].rstrip(b"\x00").decode("ascii", "replace")
    vsz, vaddr, rsz, rptr = struct.unpack_from("<IIII", s, 8)
    if name == ".rsrc":
        rsrc = data[rptr : rptr + rsz]
        rsrc_vaddr = vaddr
        break

assert rsrc, "Missing .rsrc section"

def read_dir(offset):
    _, _, _, _, n_named, n_id = struct.unpack_from("<IIHHHH", rsrc, offset)
    entries = []
    pos = offset + 16
    for _ in range(n_named + n_id):
        eid, eoff = struct.unpack_from("<II", rsrc, pos)
        entries.append((eid, eoff))
        pos += 8
    return entries

def get_leaves(type_id):
    leaves = []
    for eid, eoff in read_dir(0):
        if eid == type_id and (eoff & 0x80000000):
            for _, l2_off in read_dir(eoff & 0x7FFFFFFF):
                if l2_off & 0x80000000:
                    for _, l3_off in read_dir(l2_off & 0x7FFFFFFF):
                        if not (l3_off & 0x80000000):
                            data_rva, data_sz, _, _ = struct.unpack_from("<IIII", rsrc, l3_off)
                            raw_start = data_rva - rsrc_vaddr
                            leaves.append(rsrc[raw_start : raw_start + data_sz])
    return leaves

manifests = get_leaves(24)
versions = get_leaves(16)
icon_groups = get_leaves(14)

assert manifests, "Missing RT_MANIFEST"
manifest_txt = manifests[0].decode("utf-8", "replace")
assert "TylerHats.ProfileShift" in manifest_txt, "Missing custom assemblyIdentity in manifest"
assert "PerMonitorV2" in manifest_txt, "Missing PerMonitorV2 DPI awareness in manifest"
assert "longPathAware" in manifest_txt, "Missing longPathAware in manifest"
assert 'level="asInvoker"' in manifest_txt, "Expected asInvoker execution level"

assert versions, "Missing RT_VERSION"
ver_txt = versions[0].decode("utf-16le", "ignore")
for required in ("TylerHats", "Hat's ProfileShift", "Portable Windows User Profile Migration Utility", "1.5.1"):
    assert required in ver_txt, f"Missing '{required}' in RT_VERSION"

assert icon_groups, "Missing RT_GROUP_ICON"
assert b"\x89PNG" in rsrc, "Missing high-DPI 256px PNG icon layer in .rsrc"

print(f"    Size        : {len(data) / (1024 * 1024):.2f} MB ({len(data):,} bytes)")
print(f"    Manifest    : Verified (TylerHats.ProfileShift, asInvoker, PerMonitorV2, longPathAware)")
print(f"    VersionInfo : Verified (TylerHats / Hat's ProfileShift v1.5.1)")
print(f"    Icon Layers : Verified (RT_GROUP_ICON + 256x256 PNG present)")
PYEOF

sha256sum "$DIST_EXE"
echo "[+] Portable build ready at: $DIST_EXE"
