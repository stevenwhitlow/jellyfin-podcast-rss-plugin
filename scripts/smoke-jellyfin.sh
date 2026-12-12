#!/usr/bin/env bash
set -euo pipefail

if (( $# < 2 )) || [[ ! -f $1 ]]; then
    echo "Usage: $0 existing-plugin.zip version [version ...]" >&2
    exit 2
fi
archive=$1
shift
for version in "$@"; do
    if [[ ! $version =~ ^[0-9]+\.[0-9]+(\.[0-9]+)?$ ]]; then
        echo "Invalid Jellyfin version: $version" >&2
        exit 2
    fi
done

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
for version in "$@"; do
    echo "Testing $archive on Jellyfin $version"
    server_dir="$work/$version"
    mkdir "$server_dir"
    curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
        "https://repo.jellyfin.org/files/server/linux/stable/v${version}/amd64/jellyfin_${version}-amd64.tar.xz" |
        tar -xJ -C "$server_dir"
    host=$(find "$server_dir" -type f -name jellyfin -print -quit)
    if [[ ! -x $host ]]; then
        echo "Missing executable for Jellyfin $version" >&2
        exit 1
    fi
    expected=$version
    if [[ $version != *.*.* ]]; then expected+=.0; fi
    python3 tests/integration/smoke.py "$host" --archive "$archive" --expect-version "$expected"
done
