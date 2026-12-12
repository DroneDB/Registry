#!/usr/bin/env bash
# Checks that a built Registry image carries the .NET runtime of the servicing train the packages
# use (DotNetPackagesVersion in Directory.Packages.props).
#
# The image publishes Registry self-contained (docker/FolderProfile.xml): the ASP.NET Core and .NET
# runtimes inside it are the ones of the SDK that built it, the SDK named in global.json, whatever
# the NuGet packages say. An SDK left behind ships a runtime without the security fixes of the
# packages' release (an SDK 10.0.100 ships runtime 10.0.0).
#
#   scripts/check-dotnet-runtime.sh <image>
#
# The versions come from the dependency manifest that the single-file binary embeds
# (runtimepack.Microsoft.NETCore.App.Runtime.linux-x64/<version>, and the AspNetCore one).
set -euo pipefail

image="${1:?usage: $0 <image>}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

expected="$(sed -n 's:.*<DotNetPackagesVersion>\([^<]*\)</DotNetPackagesVersion>.*:\1:p' "$root/Directory.Packages.props")"
[ -n "$expected" ] || { echo "DotNetPackagesVersion not found in Directory.Packages.props" >&2; exit 2; }

work="$(mktemp -d)"
container=""
cleanup() {
    [ -n "$container" ] && docker rm -f "$container" > /dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT

container="$(docker create "$image")"
docker cp "$container:/Registry/Registry.Web" "$work/Registry.Web" > /dev/null

found="$(grep -aoE 'runtimepack\.Microsoft\.(NETCore|AspNetCore)\.App\.Runtime\.linux-x64/[0-9]+\.[0-9]+\.[0-9]+' "$work/Registry.Web" | sort -u)"
[ -n "$found" ] || { echo "No runtime pack found in /Registry/Registry.Web of $image" >&2; exit 2; }

echo "Runtimes in $image (expected $expected):"
echo "$found" | sed 's/^/  /'

status=0
for framework in NETCore AspNetCore; do
    versions="$(grep -F "Microsoft.$framework.App.Runtime" <<< "$found" | sed 's:.*/::')"
    if [ "$versions" != "$expected" ]; then
        echo "Microsoft.$framework.App runtime is '${versions:-missing}', not $expected: move the SDK in global.json to the one that carries runtime $expected" >&2
        status=1
    fi
done
exit "$status"
