#!/usr/bin/env bash
set -euo pipefail

# Extracts a curated release section from CHANGELOG.md, validates it is present
# and non-empty, and renders the full GitHub Release title or body.
#
# Usage:
#   ./scripts/build-release-notes.sh --validate <version> [--changelog CHANGELOG.md]
#   ./scripts/build-release-notes.sh --title <version> [--changelog CHANGELOG.md]
#   ./scripts/build-release-notes.sh --body <version> [--changelog CHANGELOG.md] [--checksums SHA256SUMS.txt]

MODE=""
RAW_VER=""
CHANGELOG_FILE="CHANGELOG.md"
CHECKSUMS_FILE=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --validate|--title|--body)
      MODE="$1"
      RAW_VER="${2:?Version argument required for $1}"
      shift 2
      ;;
    --changelog)
      CHANGELOG_FILE="${2:?Path required for --changelog}"
      shift 2
      ;;
    --checksums)
      CHECKSUMS_FILE="${2:?Path required for --checksums}"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ -z "$MODE" || -z "$RAW_VER" ]]; then
  echo "Usage: $0 (--validate|--title|--body) <version> [--changelog CHANGELOG.md] [--checksums SHA256SUMS.txt]" >&2
  exit 2
fi

VER="${RAW_VER#v}"
TAG="v${VER}"

if [[ ! -f "$CHANGELOG_FILE" ]]; then
  echo "::error::Changelog file not found: $CHANGELOG_FILE" >&2
  exit 1
fi

# Extract heading line and section body for ## [<VER>]
HEADING_LINE=$(awk -v ver="$VER" '
  BEGIN { prefix = "## [" ver "]" }
  substr($0, 1, length(prefix)) == prefix {
    rest = substr($0, length(prefix) + 1)
    if (rest == "" || substr(rest, 1, 1) == " ") {
      print $0
      exit
    }
  }
' "$CHANGELOG_FILE")

if [[ -z "$HEADING_LINE" ]]; then
  echo "::error::Missing CHANGELOG.md section for version ${VER} (expected heading starting with '## [${VER}]')." >&2
  exit 1
fi

SECTION_BODY=$(awk -v ver="$VER" '
  BEGIN { prefix = "## [" ver "]"; in_section = 0 }
  {
    if (in_section == 0) {
      if (substr($0, 1, length(prefix)) == prefix) {
        rest = substr($0, length(prefix) + 1)
        if (rest == "" || substr(rest, 1, 1) == " ") {
          in_section = 1
          next
        }
      }
    } else {
      if ($0 ~ /^## \[/) {
        exit
      }
      if ($0 ~ /^\[[0-9]+\.[0-9]+\.[0-9]+.*\]:[[:space:]]*https?:\/\//) {
        exit
      }
      print $0
    }
  }
' "$CHANGELOG_FILE")

# Trim leading/trailing blank lines and trailing horizontal rule separators (---)
TRIMMED_BODY=$(printf '%s\n' "$SECTION_BODY" | awk '
  { lines[NR] = $0 }
  END {
    start = 1
    while (start <= NR && lines[start] ~ /^[[:space:]]*$/) start++
    end = NR
    while (end >= start && (lines[end] ~ /^[[:space:]]*$/ || lines[end] ~ /^[[:space:]]*---+[[:space:]]*$/)) end--
    for (i = start; i <= end; i++) print lines[i]
  }
')

if [[ -z "${TRIMMED_BODY//[[:space:]]/}" ]]; then
  echo "::error::CHANGELOG.md section for version ${VER} is empty." >&2
  exit 1
fi

# Compute curated release title from heading subtitle (ignoring bare dates like 2026-12-08)
RAW_SUBTITLE=$(printf '%s\n' "$HEADING_LINE" | sed -E "s/^## \[[0-9]+\.[0-9]+\.[0-9]+[^]]*\][[:space:]]*([—–-][[:space:]]*)?//")
if [[ -n "$RAW_SUBTITLE" && ! "$RAW_SUBTITLE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]]; then
  RELEASE_TITLE="Huawei HR Overlay ${TAG} — ${RAW_SUBTITLE}"
else
  RELEASE_TITLE="Huawei HR Overlay ${TAG}"
fi

case "$MODE" in
  --validate)
    echo "Validated CHANGELOG.md section for ${TAG}: ${RELEASE_TITLE}"
    ;;
  --title)
    printf '%s\n' "$RELEASE_TITLE"
    ;;
  --body)
    cat <<EOF
${TRIMMED_BODY}

---

## Downloads for ${TAG}

| Platform | Package | Runtime & Installation |
|----------|---------|------------------------|
| **Windows 10/11 (Recommended)** | \`HuaweiHROverlay-${TAG}-win-x64.exe\` | Self-contained single EXE (bundles .NET 10 runtime) — download and run |
| **Windows 10/11 (Lite)** | \`HuaweiHROverlay-${TAG}-win-x64-lite.exe\` | Framework-dependent EXE — requires [.NET 10 Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) |
| **Debian / Ubuntu / Mint** | \`HuaweiHROverlay-${TAG}-linux-x64.deb\` | Self-contained (.NET 10 bundled; requires \`bluez\`, \`libfontconfig1\`, \`libx11-6\`) — \`sudo apt install ./HuaweiHROverlay-${TAG}-linux-x64.deb\` |
| **Fedora / RHEL / Nobara** | \`HuaweiHROverlay-${TAG}-linux-x64.rpm\` | Self-contained (.NET 10 bundled; requires \`bluez\`, \`fontconfig\`, \`libX11\`) — \`sudo dnf install ./HuaweiHROverlay-${TAG}-linux-x64.rpm\` |
| **Arch Linux / Portable Linux** | \`HuaweiHROverlay-${TAG}-linux-x64.tar.gz\` & \`PKGBUILD\` | Self-contained (.NET 10 bundled) — extract & run \`./install.sh\`, or \`makepkg -si\` with \`PKGBUILD\` |
| **macOS (Apple Silicon M1–M4)** | \`HuaweiHROverlay-${TAG}-macos-arm64.dmg\` | Self-contained (.NET 10 bundled; min macOS unverified — .NET 10 supports macOS 15+, Avalonia targets 14+) — drag \`Huawei HR Overlay.app\` to Applications |
| **macOS (Intel)** | \`HuaweiHROverlay-${TAG}-macos-x64.dmg\` | Self-contained (.NET 10 bundled; min macOS unverified — .NET 10 supports macOS 15+, Avalonia targets 14+) — drag \`Huawei HR Overlay.app\` to Applications |

> **macOS Gatekeeper Note:** Release builds are open-source and ad-hoc signed without a paid Apple Developer ID or Apple notarization, so macOS Gatekeeper quarantines downloaded apps on first launch.
> 1. Verify the downloaded \`.dmg\` SHA-256 checksum against \`SHA256SUMS.txt\` first.
> 2. Open the app in Finder using **Control-click → Open → Open** (or **System Settings → Privacy & Security → Open Anyway**).
> 3. Only if a terminal command is needed after verifying the checksum, remove solely the quarantine attribute (do not clear all extended attributes):
>    \`\`\`bash
>    xattr -d com.apple.quarantine "/Applications/Huawei HR Overlay.app"
>    \`\`\`

## SHA-256 Checksum Verification

Verify your downloaded release package against \`SHA256SUMS.txt\` before running:

- **Linux:** \`sha256sum -c SHA256SUMS.txt --ignore-missing\`
- **macOS:** \`shasum -a 256 -c SHA256SUMS.txt --ignore-missing\`
- **Windows (PowerShell):** \`Get-FileHash .\HuaweiHROverlay-${TAG}-win-x64.exe -Algorithm SHA256\`
EOF
    if [[ -n "$CHECKSUMS_FILE" && -s "$CHECKSUMS_FILE" ]]; then
      printf '\n```text\n'
      cat "$CHECKSUMS_FILE"
      printf '```\n'
    fi
    ;;
esac
