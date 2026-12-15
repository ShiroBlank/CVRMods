#!/usr/bin/env bash
# Builds every mod (and the Social Extensions server bundle) into dist/, one folder per release tag,
# ready to attach to GitHub releases. Needs the .NET 8 SDK and a ChilloutVR install with MelonLoader
# (override its location with CVR_PATH=/path/to/ChilloutVR).
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
cvr="${CVR_PATH:-$HOME/.local/share/Steam/steamapps/common/ChilloutVR}"
rm -rf "$root/dist"

version_of() { # <file> <regex with one capture group>
    sed -nE "s/$2/\1/p" "$1" | head -n1
}

build_mod() { # <name> <project dir> <version>
    local name="$1" dir="$2" ver="$3" out="$root/dist/$1-v$3"
    [[ -n "$ver" ]] || { echo "Couldn't read $name's version" >&2; exit 1; }
    echo "== $name $ver"
    dotnet build "$root/$dir" -c Release -p:CVRPath="$cvr" -o "$root/$dir/bin/release-out" >/dev/null
    mkdir -p "$out"
    cp "$root/$dir/bin/release-out/$name.dll" "$out/"
}

build_mod AnisotropicFiltering AnisotropicFiltering \
    "$(version_of "$root/AnisotropicFiltering/Mod.cs" '.*MelonInfo\(.*"AnisotropicFiltering", "([0-9.]+)".*')"
build_mod YtDlpVersion YtDlpVersion \
    "$(version_of "$root/YtDlpVersion/Mod.cs" '.*MelonInfo\(.*"YtDlpVersion", "([0-9.]+)".*')"
sx_ver="$(version_of "$root/SocialExtensions/Client/Mod.cs" '.*const string Version = "([0-9.]+)".*')"
build_mod SocialExtensions SocialExtensions/Client "$sx_ver"

echo "== Social Extensions server (runs the tests first)"
"$root/SocialExtensions/deploy/build-release.sh" >/dev/null
cp "$root/SocialExtensions/deploy/out/socialext-server-x64.tar.gz" "$root/dist/SocialExtensions-v$sx_ver/"

echo
echo "Built into dist/:"
(cd "$root/dist" && find . -type f | sort && echo && echo "SHA-256:" && find . -type f -exec sha256sum {} + | sort -k2)
