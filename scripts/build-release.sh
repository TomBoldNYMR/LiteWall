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
  if ! strings -el build/LiteWall.exe | grep -qF "$REPO"; then
    echo "ERROR: build/LiteWall.exe doesn't contain '$REPO', so its auto-updater would be off. Not publishing." >&2
    exit 1
  fi
  echo "Checked: LiteWall.exe contains $REPO"
fi

cp LiteWall.ico build/
cp installer/LiteWall.nsi build/
SETUP="LiteWall-$VERSION-setup.exe"
(cd build && makensis -DVERSION="$VERSION" -DREPO="$REPO" LiteWall.nsi)

SHA=$(sha256sum "dist/$SETUP" | cut -d' ' -f1)
if [ -n "$REPO" ]; then
  URL="https://github.com/$REPO/releases/download/v$VERSION/$SETUP"
else
  URL=""
fi
cat > dist/latest.json <<JSON
{
  "version": "$VERSION",
  "installer": "$URL",
  "sha256": "$SHA"
}
JSON

echo "Built dist/$SETUP (sha256 $SHA)"
