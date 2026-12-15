#!/usr/bin/env bash
# Builds the Social Extensions server for Linux and packs it with the installer:
#   deploy/out/socialext-server-<arch>.tar.gz
# Copy that file to the Debian LXC, then:  tar xzf socialext-server-*.tar.gz && sudo ./socialext-server/install.sh
# Usage: deploy/build-release.sh [linux-x64|linux-arm64]   (default linux-x64)
set -euo pipefail
rid="${1:-linux-x64}"
case "$rid" in linux-x64|linux-arm64) ;; *) echo "Unsupported runtime '$rid' (use linux-x64 or linux-arm64)" >&2; exit 2;; esac

root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/deploy/out"
stage="$out/stage/socialext-server"
rm -rf "$out/stage"
mkdir -p "$stage/app"

echo "== Running server tests"
dotnet test "$root/Server.Tests" --nologo -v q

echo "== Publishing ($rid, self-contained: the LXC doesn't need .NET installed)"
dotnet publish "$root/Server/SocialExtensions.Server.csproj" -c Release -r "$rid" --self-contained true \
    -p:DebugType=None -p:DebugSymbols=false --nologo -v q -o "$stage/app"
rm -f "$stage/app/appsettings.Development.json"
# Optional LTTng tracing hook: needs liblttng-ust, which Debian doesn't install; .NET runs fine without it.
rm -f "$stage/app/libcoreclrtraceptprovider.so"

cp "$root/deploy/install.sh" "$stage/install.sh"
chmod 755 "$stage/install.sh" "$stage/app/SocialExtensions.Server"
echo "$rid" > "$stage/app/.rid"

tarball="$out/socialext-server-${rid#linux-}.tar.gz"
tar -C "$out/stage" -czf "$tarball" socialext-server
rm -rf "$out/stage"
echo "== Built $tarball ($(du -h "$tarball" | cut -f1))"
