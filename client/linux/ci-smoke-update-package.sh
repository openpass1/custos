#!/bin/bash
# Check the real ZIP builder with small stand-ins for the Linux release assets.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

version=1.5.0
out="$work/release output"
desktop="$work/desktop packages"
zip="$out/custos-linux-$version.zip"
descriptor=linux-desktop-packages.json
archives=(custos-linux-x64.tar.gz custos-linux-arm64.tar.gz)
packages=(
  "custos-desktop_${version}_amd64.deb"
  "custos-desktop_${version}_arm64.deb"
  "custos-desktop-$version-1.x86_64.rpm"
  "custos-desktop-$version-1.aarch64.rpm"
)

mkdir -p "$out" "$desktop"
cp "$here/install.sh" "$work/install.sh"
# --help exits after parsing the preceding options, before any installation.
bash "$work/install.sh" --workspace-root "$work" --workspace-helper --workspace-database --workspace-cloud --help > /dev/null
bash "$work/install.sh" --workspace-off --help > /dev/null
for name in "${archives[@]}"; do
  # Only the ELF class, byte order and machine are needed by the package verifier.
  python3 - "$work/custos-snapshot-parser" "$name" <<'PYTHON'
import struct
import sys
from pathlib import Path
Path(sys.argv[1]).write_bytes(b"\x7fELF\x02\x01" + bytes(12) + struct.pack("<H", 62 if "x64" in sys.argv[2] else 183))
PYTHON
  chmod 755 "$work/custos-snapshot-parser"
  tar --owner=0 --group=0 --numeric-owner -czf "$out/$name" -C "$work" ./custos-snapshot-parser ./install.sh
done
for name in "${packages[@]}" "custos-linux-desktop-$version-x64.tar.gz" 7z.so; do
  printf 'Release test asset %s\n' "$name" > "$desktop/$name"
done

verify_manifest() {
  local names=("$@") name sha
  python3 "$here/../tests/check-update-package.py" linux "$version" "$zip"
  unzip -p "$zip" manifest.json > "$work/manifest.json"
  jq -e --arg version "$version" --argjson count "${#names[@]}" '
    .version == $version and .edition == "linux" and .min_protocol == 1 and (.files | length) == $count
  ' "$work/manifest.json" > /dev/null
  for name in "${names[@]}"; do
    sha=$(unzip -p "$zip" "$name" | sha256sum)
    jq -e --arg name "$name" --arg sha "${sha%% *}" '
      .files | any(.path == $name and .sha256 == $sha)
    ' "$work/manifest.json" > /dev/null
  done
}

bash "$here/build-linux.sh" package "$version" "$out" "$desktop"
diff -u <(printf '%s\n' manifest.json "${archives[@]}" "$descriptor") <(unzip -Z1 "$zip")
verify_manifest "${archives[@]}" "$descriptor"
jq -e '.workspace_install == 1' "$work/manifest.json" > /dev/null
unzip -p "$zip" "$descriptor" > "$work/descriptor.json"
jq -e --arg version "$version" '.version == $version and (.packages | length) == 4' "$work/descriptor.json" > /dev/null
for name in "${packages[@]}"; do
  sha=$(sha256sum < "$desktop/$name")
  size=$(stat -c %s "$desktop/$name")
  jq -e --arg name "$name" --arg sha "${sha%% *}" --argjson size "$size" '
    .packages[$name].sha256 == $sha and .packages[$name].size == $size
  ' "$work/descriptor.json" > /dev/null
done

archive_sha=$(sha256sum < "$zip")
rm -- "$desktop/${packages[0]}"
if bash "$here/build-linux.sh" package "$version" "$out" "$desktop"; then
  echo "The builder accepted an incomplete desktop release." >&2
  exit 1
fi
test "$(sha256sum < "$zip")" = "$archive_sha"

bash "$here/build-linux.sh" package "$version" "$out"
diff -u <(printf '%s\n' manifest.json "${archives[@]}") <(unzip -Z1 "$zip")
verify_manifest "${archives[@]}"
jq -e '.workspace_install == 1' "$work/manifest.json" > /dev/null
# An older installer on just one architecture rules out workspace options, even at the same version.
printf '#!/bin/bash\nexit 1\n' > "$work/install.sh"
tar --owner=0 --group=0 --numeric-owner -czf "$out/${archives[1]}" -C "$work" ./custos-snapshot-parser ./install.sh
bash "$here/build-linux.sh" package "$version" "$out"
verify_manifest "${archives[@]}"
jq -e 'has("workspace_install") | not' "$work/manifest.json" > /dev/null
# A valid manifest cannot compensate for a reader that cannot run after the update.
chmod 644 "$work/custos-snapshot-parser"
tar --owner=0 --group=0 --numeric-owner -czf "$out/${archives[1]}" -C "$work" ./custos-snapshot-parser
bash "$here/build-linux.sh" package "$version" "$out"
if python3 "$here/../tests/check-update-package.py" linux "$version" "$zip" 2> "$work/error"; then
  echo "The checker accepted a non-executable snapshot reader." >&2
  exit 1
fi
grep -Fq 'invalid snapshot reader type, ownership or mode' "$work/error"
echo "Linux update ZIP smoke passed with and without the desktop descriptor."
