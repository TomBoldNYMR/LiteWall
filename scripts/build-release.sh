#!/usr/bin/env bash
# Builds LiteWall.exe and the MSI installer, plus latest.json for the auto-updater.
# Runs on Linux (GitHub Actions uses it for every release). Needs: mono-mcs, wixl (msitools).
#
#   bash scripts/build-release.sh
#
# Output goes to dist/:  LiteWall-<version>.msi  and  latest.json
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION=$(grep -oP 'AssemblyVersion\("\K[0-9]+\.[0-9]+\.[0-9]+' LiteWall.cs)
REPO="${GITHUB_REPOSITORY:-}"

# A release tag must match the version in LiteWall.cs (tag v1.3.0 <-> AssemblyVersion 1.3.0.0).
if [ -n "${GITHUB_REF_NAME:-}" ] && [ "${GITHUB_REF_TYPE:-}" = "tag" ] && [ "$GITHUB_REF_NAME" != "v$VERSION" ]; then
  echo "Tag $GITHUB_REF_NAME doesn't match the version in LiteWall.cs ($VERSION)." >&2
  exit 1
fi

rm -rf build dist
mkdir -p build dist

if [ -n "${PREBUILT_EXE:-}" ]; then
  # Releases: LiteWall.exe was compiled on Windows with the .NET Framework compiler
  # (the same one build.bat uses), with the repository already baked in.
  cp "$PREBUILT_EXE" build/LiteWall.exe
else
  # Local test builds on Linux use Mono's compiler.
  # Bake the GitHub repository into the updater so this build knows where to look for updates.
  if [ -n "$REPO" ]; then
    sed "s#__GITHUB_REPO__#$REPO#" LiteWall.cs > build/LiteWall.cs
  else
    echo "Note: GITHUB_REPOSITORY isn't set, so this build's auto-updater stays off." >&2
    cp LiteWall.cs build/LiteWall.cs
  fi
  mcs -langversion:5 -target:winexe -optimize+ -win32icon:LiteWall.ico -out:build/LiteWall.exe \
      -r:System.dll -r:System.Core.dll -r:System.Drawing.dll -r:System.Windows.Forms.dll \
      build/LiteWall.cs
fi

# Never publish an exe that doesn't know where to look for updates.
if [ -n "$REPO" ]; then
  # (Write the strings to a file first: "strings | grep -q" can trip pipefail when grep stops early.)
  strings -el build/LiteWall.exe > build/strings.txt
  if ! grep -qF "$REPO" build/strings.txt; then
    echo "ERROR: build/LiteWall.exe doesn't contain '$REPO', so its auto-updater would be off. Not publishing." >&2
    exit 1
  fi
  echo "Checked: LiteWall.exe contains $REPO"
fi

cp LiteWall.ico build/
cp installer/LiteWall.nsi build/
# The C++ video player, built on Windows with Visual C++ (releases only).
if [ -n "${PREBUILT_PLAYER:-}" ]; then
  cp "$PREBUILT_PLAYER" build/LiteWallPlayer.exe
  echo "Including LiteWallPlayer.exe"
fi
SETUP="LiteWall-$VERSION-setup.exe"
(cd build && makensis -DVERSION="$VERSION" -DREPO="$REPO" LiteWall.nsi)

SHA=$(sha256sum "dist/$SETUP" | cut -d' ' -f1)
if [ -n "$REPO" ]; then
  URL="https://github.com/$REPO/releases/download/v$VERSION/$SETUP"
else
  URL=""
fi
# latest.json, including this version's notes from CHANGELOG.md for the "update available" box.
python3 - "$VERSION" "$URL" "$SHA" > dist/latest.json <<'PY'
import json, sys
version, url, sha = sys.argv[1:4]
notes, take = [], False
with open("CHANGELOG.md", encoding="utf-8") as f:
    for line in f:
        if line.startswith("## "):
            take = line.strip() == "## " + version
            continue
        if take:
            notes.append(line.rstrip("\n"))
print(json.dumps({"version": version, "installer": url, "sha256": sha, "notes": "\n".join(notes).strip()},
                 indent=2, ensure_ascii=True))
PY

echo "Built dist/$SETUP (sha256 $SHA)"
