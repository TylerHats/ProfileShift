# Hat's ProfileShift

<div align="center">
  <img src="docs/logo.png" alt="ProfileShift Logo" width="170" />

  <h3>Portable, Single-File Windows User Profile, Settings &amp; Encrypted Credential Migration Utility</h3>

  <p>
    <a href="https://github.com/TylerHats/ProfileShift/releases/latest"><img src="https://img.shields.io/github/v/release/TylerHats/ProfileShift?style=flat-square&labelColor=11161F&label=Release&color=10B981&logo=github" alt="Latest release" /></a>
    <a href="https://github.com/TylerHats/ProfileShift/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/TylerHats/ProfileShift/build.yml?branch=main&style=flat-square&labelColor=11161F&label=Build&logo=github" alt="Build status" /></a>
    <a href="LICENSE"><img src="https://img.shields.io/github/license/TylerHats/ProfileShift?style=flat-square&labelColor=11161F&label=License&color=F59E0B" alt="License" /></a>
    <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-2563EB?style=flat-square&labelColor=11161F&logo=windows" alt="Windows 10 / 11 x64" />
    <img src="https://img.shields.io/badge/Runtime-.NET%208%20WPF%20Single--File-38BDF8?style=flat-square&labelColor=11161F&logo=dotnet" alt=".NET 8 WPF Single-File" />
  </p>
</div>

---

## Overview

**ProfileShift** is a standalone, portable Windows user-profile migration utility built for IT administrators, MSP technicians, and power users. Compiled as a zero-dependency single-file `.exe`, it pairs a dark-theme WPF desktop interface with a fully scriptable silent CLI to back up, verify, transport, and restore user profiles across domain-joined, Entra ID, workgroup, and local Windows 10/11 machines—leaving **zero persistent background footprint** once the migration completes.

---

## 📸 Interface Tour

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/backup-main.png" alt="Backup Tab — Destination, Users &amp; Browsers" width="380" /><br />
      <sub><strong>Backup (Export)</strong> — Destination detection, user profiles &amp; per-browser checkboxes</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/backup-advanced.png" alt="Backup Tab — Settings, Power Apps &amp; Engine" width="380" /><br />
      <sub><strong>Backup Options</strong> — Settings, Power Apps, Security Vault, VSS, compression &amp; drivers</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/restore-tab.png" alt="Restore Tab — Source, Mapping &amp; Action" width="380" /><br />
      <sub><strong>Restore (Import)</strong> — Folder or <code>.zip</code> import, username mapping &amp; staged/active restore</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/folder-picker.png" alt="Subfolder Tree Picker" width="380" /><br />
      <sub><strong>Subfolder Tree Picker</strong> — Lazy async expansion with tri-state folder exclusions</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/log-viewer.png" alt="Log Viewer Modal" width="420" /><br />
      <sub><strong>Searchable Log Viewer</strong> — Filterable <code>All</code> / <code>Info</code> / <code>Success</code> / <code>Warning</code> / <code>Error</code> trace &amp; export</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/summary-report.png" alt="Desktop HTML Summary Report" width="420" /><br />
      <sub><strong>Desktop HTML Summary</strong> — Dark-themed migration report with Power Apps &amp; missing-software diff</sub>
    </td>
  </tr>
</table>

---

## 🛠️ High-Level Architecture

```mermaid
flowchart LR
    UI["WPF Dark GUI / Silent CLI"] --> BE["Backup Engine (Robocopy + WMI VSS)"]
    UI -->|UNC Share Auth| SMB["SMB / Network Storage"]
    BE -->|"Portable Vault (AES-256-GCM)"| Vault["CredentialManager + Vault + Passwords + Wi-Fi + SSH"]
    BE -->|"Files + Settings + Manifest.sha256"| Dest["Backup Folder or .zip Archive"]
    Dest --> RE["Restore Engine (Active User or Staged Logon)"]
    RE -->|"Immediate Session / Interactive Logon Overlay"| Target["Target Windows Profile + Shell Refresh"]
    Target -->|"Ordered Pin Restore + Self-Destruct Cleanup"| Clean["Zero Residual Footprint + Desktop Summary"]
```

---

## ✨ Key Capabilities

| Area | Capabilities |
| :--- | :--- |
| **Portable Single-File & Dual UI** | Self-contained .NET 8 WPF executable (`ProfileShift.exe`) with dark DWM title bars, animated collapsible accordion sections, in-app GitHub release downloader, searchable Log Viewer modal, and a silent headless CLI (`--backup`, `--restore`, `--restore-now`, `--config`, `--silent`). |
| **Granular Folder & Browser Engine** | Multi-user detection via `ProfileList`, non-standard `%SystemDrive%` root scanner, async lazy-loaded tri-state subfolder tree picker, infinite recursion & reparse-point guards (`/XJ` + dynamic `/XD` + Robocopy `.rcj` job fallback), live size estimator, and per-browser selection across Chrome, Edge, Firefox, Opera, Opera GX, Brave, Vivaldi, Arc, Zen, Floorp, and Thunderbird. |
| **Zero-AV-Risk & Native Credential Vault** | Exports Windows Credential Manager (`CredEnumerateW`/`CredWriteW`, lossless Base64 generic blobs), Windows Vault (`Windows.Security.Credentials.PasswordVault`), Chromium browser passwords (Native DPAPI/AES-GCM with `v20` App-Bound warning + Browser-Assisted RFC-4180 CSV workflow), Wi-Fi profiles (`netsh wlan`), and `.ssh` keys. When a passphrase is supplied, all exported secrets (including Wi-Fi PSKs and `.ssh` private keys) are encrypted with versioned **AES-256-GCM** (`PBKDF2-SHA256`, 600k iterations, AAD header) and memory zeroing; without a passphrase, plaintext Wi-Fi PSKs and `.ssh` private keys are skipped. |
| **Personalization, Taskbar & Shell** | Per-user `NTUSER.DAT` offline/online hive reads (`RegistryHiveHelper`), themes, wallpaper image copy & live apply, desktop icon positions (`Bags\1\Desktop`), Start Menu (`LayoutModification.xml`, `start.bin`, `start2.bin`), user environment variables (`REG_EXPAND_SZ`-preserving), DISM app associations, deduplicated TCP/IP & UNC printer restoration, and instant `ShellRefreshHelper`. |
| **Ordered Windows 11 Taskbar Pin Restore** | Captures exact left-to-right taskbar pins via `IPinnedList3::EnumObjects` + `.lnk` backup. On restore, unpins unwanted default icons first, attempts direct pin, and falls back on Win11 24H2+ to Windows' native `TaskbarManager.RequestPinAppListEntryAsync` Yes/No confirmation prompts in exact saved order—without leaving any background app running. |
| **Power Apps, Drivers & Diagnostics** | Toggleable IT/MSP pack (`.rdp` shortcuts & MRU history, `rasphone.pbk` VPN phonebooks, PuTTY/WinSCP sessions, Windows Terminal, PowerShell profiles & history, VS Code settings & extensions list, Outlook signatures/AutoComplete/PST audit, Sticky Notes, user fonts), optional 3rd-party `pnputil` driver export/install, `winget` package manifest export (`winget_apps.json`, with a ready-to-run `winget import` command in the HTML summary report), and HTML desktop summary with missing-software diff. |
| **Performance, Reliability & Safety** | Live Robocopy byte/speed/ETA streaming, `/XO /FFT` differential backups, WMI `Win32_ShadowCopy` locked-file snapshots (single-shadow cleanup), streaming Zip compression (with Zip-Slip guard), SHA-256 `Manifest.sha256` integrity checks, `--dry-run` previews, UNC `WNetAddConnection2` share login modal, smart split-process UAC elevation, and direct `ArgumentList` invocation for core Windows tools. |

---

## 🚀 Quick Start

### 1. Graphical User Interface (GUI)
Launch `ProfileShift.exe` on any Windows 10 or Windows 11 x64 system:

1. **Backup (Export) Tab**:
   - Select a local, USB, or authenticated SMB/UNC destination folder (media type & USB warnings display automatically).
   - Pick target users, per-browser selections, OS settings/printers, Power Apps, optional VSS/Compression/Differential/Integrity/Driver toggles, or open **Customize Subfolders (Tree View)**.
   - Click **Dry Run** to preview transfers without writing files, or **Start Backup** (in the GUI, a passphrase prompt appears when **Credential Manager & Windows Vault** or **Browser Saved Passwords** is checked, and that passphrase also encrypts Wi-Fi profiles and `.ssh` private keys; if omitted, plaintext Wi-Fi PSKs and `.ssh` private keys are skipped and only non-secret `.ssh` files like `config`, `known_hosts`, and `*.pub` are copied).
2. **Restore (Import) Tab**:
   - Browse to a `ProfileShift_Backup_YYYYMMDD_HHMMSS` directory or compressed `.zip` backup archive (`Migration.json` / `Migration.yaml` is inspected directly inside `.zip` archives to populate users and backup metadata).
   - Select which backed-up users to restore and optionally map each source username to a different target account.
   - Choose **Restore Now (Active User)** for an instant in-session migration without logging out, or **Stage for First Logon** for accounts that haven't signed in yet.

### 2. Silent Command-Line Interface (CLI)

> [!TIP]
> For automated scripts, provide the vault passphrase via `--passphrase-stdin` or the `PROFILESHIFT_PASSPHRASE` environment variable so secrets never appear in process command lines.

#### Automated Backup (JSON or YAML Config)
```cmd
set PROFILESHIFT_PASSPHRASE=YourStrongPassphrase
ProfileShift.exe --backup --dest "E:\Backups" --config "C:\Configs\profile.yaml" --verify-integrity --silent
```

#### Immediate Active-User Restore or Staged First-Logon Restore
```cmd
echo YourStrongPassphrase | ProfileShift.exe --restore --src "E:\Backups\ProfileShift_Backup_20261208_170000" --restore-now --passphrase-stdin --silent
```

#### Supported CLI Flags
| Flag | Description |
|---|---|
| `--backup` / `--restore` / `--restore-now` | Select backup, staged first-logon restore, or immediate active-user restore |
| `--dest <path>` / `--src <path>` | Backup destination folder or source backup folder / `.zip` archive |
| `--config <file.yaml\|json>` | Apply full `MigrationConfig` selections, exclusions, thread count, and toggles |
| `--map-user "old=new"` | Map a source backup username to a target local/domain/Entra account (repeatable) |
| `--differential` / `--compress` | Reuse existing backup folder (`/XO /FFT`) or package output as a `.zip` archive |
| `--vss` / `--include-drivers` | Snapshot locked files via WMI `Win32_ShadowCopy` / export or install 3rd-party drivers |
| `--verify-integrity` / `--dry-run` | Generate/verify `Manifest.sha256` or simulate backup with Robocopy `/L` |
| `--export-credentials` / `--export-browser-passwords` | Export Credential Manager/Vault and native Chromium passwords in CLI mode (requires a passphrase) |
| `--passphrase-stdin` / `PROFILESHIFT_PASSPHRASE` | Supply vault passphrase securely without exposing it in CLI arguments (also encrypts Wi-Fi profiles and `.ssh` private keys) |
| `--passphrase <value>` | Also accepted, but discouraged: the passphrase is visible in the process command line (a warning is printed) |
| `--allow-hooks` | Explicitly authorize running `preBackupHookScript` / `postRestoreHookScript` |
| `--silent` | Run non-interactively in headless mode |

---

## ⚙️ Configuration Schema Example (YAML)

```yaml
robocopyThreads: 16
robocopyInterPacketGapMs: 0
includeRootData: true
includeUserProfiles: true
includeBrowsers: true
includeSettings: true
includeSoftwareInventory: true
includePowerApps: true
exportWingetList: true
verifyIntegrity: true
differentialMode: false
compressBackup: false
useVss: false
includeDrivers: false
preBackupHookScript: ""
postRestoreHookScript: ""
selectedUsers:
  - tylerhats
selectedRootFolders:
  - "C:\\Tools"
excludedRootFolders: []
userSelections:
  tylerhats:
    folders:
      - "C:\\Users\\tylerhats\\Desktop"
      - "C:\\Users\\tylerhats\\Documents"
    excludedFolders:
      - "C:\\Users\\tylerhats\\Documents\\LargeVM"
    browsers:
      - "AppData\\Local\\Google\\Chrome\\User Data"
      - "AppData\\Local\\Microsoft\\Edge\\User Data"
```

---

## 🔒 Security & Zero-Footprint Design

- **Portable AES-256-GCM Vault**: Credentials, Windows Vault entries, browser passwords, Wi-Fi PSKs, and `.ssh` private keys are encrypted using `PSV2` format (`PBKDF2-SHA256`, 600,000 iterations, 128-bit random salt, 96-bit nonce, header AAD) with sensitive buffers zeroed via `CryptographicOperations.ZeroMemory` and temporary plaintext files shredded after encryption or import. When no passphrase is supplied (default when Credential Manager & Browser Passwords are unchecked in the GUI), plaintext Wi-Fi PSKs (`key=clear`) and `.ssh` private keys are skipped.
- **Direct Process Invocation**: Core Windows tools (`robocopy.exe`, `netsh.exe`, `dism.exe`, `reg.exe`, `net.exe`, `schtasks.exe`, `icacls.exe`, `pnputil.exe`, `winget.exe`) run directly with `ArgumentList` and canonicalized path-traversal guards. `cmd.exe /c` (still passed via `ArgumentList`) is only used for VS Code's `code.cmd` shim in `PowerAppsMigrator` and explicitly authorized `.bat`/`.cmd` hook scripts in `ScriptHookEngine`.
- **Interactive Least-Privilege Staging & Auto-Cleanup**: Staged restores copy `ProfileShift.exe` locally into `C:\System_ProfileShift_Staging`, restrict `StagedFiles` and per-user asset directories (including `WinSCP_Sessions.reg` and PowerShell `ConsoleHost_history.txt`) with per-user NTFS ACLs rather than world-readable/writable `Builtin\Users` permissions, run per user interactively (`S-1-5-32-545`) via a compact foreground status window, preserve remaining users' data until each finishes, and trigger the `SYSTEM` cleanup task (`--cleanup-staging`, granted read/execute-only `FRFX` to `Builtin\Users`) to remove both the staging folder and scheduled tasks once the final user completes—leaving zero persistent services or tray processes behind.

---

## 🏗️ Building from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) *(cross-compilation from Linux/macOS targets `net8.0-windows10.0.19041.0` directly using `EnableWindowsTargeting=true`)*.

### Recommended Build Scripts

Both helper scripts perform a clean Release single-file publish with native extraction, stripped PDBs, embedded PE resources/manifest, and output verification into `dist/ProfileShift.exe`:

```bash
# Linux / macOS cross-compile (also verifies PE/x64 headers, GUI subsystem, and version info)
./scripts/build-portable.sh
```

```powershell
# Windows PowerShell (add -Uncompressed if preferred over single-file compression)
.\scripts\build-portable.ps1
```

### Manual `dotnet publish`

```bash
# Clone the repository
git clone https://github.com/TylerHats/ProfileShift.git
cd ProfileShift

# Restore dependencies
dotnet restore ProfileShift.csproj

# Publish Portable Single-File Binary (Windows x64)
dotnet publish ProfileShift.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=none -p:DebugSymbols=false
```

Published binary path: `bin/Release/net8.0-windows10.0.19041.0/win-x64/publish/ProfileShift.exe` (copied to `dist/ProfileShift.exe` when using the build scripts).

---

## 📄 License

Copyright (C) 2026 Tyler Hatfield.

Licensed under the [GNU General Public License v3.0 or later (`GPL-3.0-or-later`)](LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for bundled library licenses.

---

### How this project is built:
_I'm not a classically trained developer. I'm more of a project architect and manager. I work with several AI agents to build out code bases, fix bugs and maintain my projects. I take great care in their design, testing and hardening, though my lack of a traditional software background may show from time to time, so I appreciate all feedback! Everything I post in issues, PRs, emails or chat messages is written directly by me, never an agent._
