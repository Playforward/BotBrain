#!/usr/bin/env bash
# Packs the brain for people who have no .NET: one folder with the Host, the map tool, the viewer and the quickstart.
#
#   tools/package-release.sh <rid> <version> [out-dir]     rid: win-x64, linux-x64 or osx-arm64; out-dir: dist
#   tools/package-release.sh --check <unpacked folder>     whether what is in it runs here, .NET or not
#
# Writes botbrain-<version>-<rid>.zip (Windows) or .tar.gz, and SHA256SUMS.txt over every bundle in out-dir. Pack a
# system's bundle on that system when it is for other people: a program for macOS has to be signed there to start.
set -euo pipefail

die() { echo "package-release: $*" >&2; exit 1; }
usage() { sed -n '2,8s/^# \{0,1\}//p' "$0"; }

check() {
    local at tmp ext="" pid="" waited
    at=$(cd "$1" 2>/dev/null && pwd) || die "no such folder: $1"
    [ -f "$at/BotBrain.Host.exe" ] && ext=.exe
    tmp=$(mktemp -d)
    # shellcheck disable=SC2064
    trap "rm -rf '$tmp'" EXIT
    # Without .NET: a runtime installed here must not be what makes it work.
    export DOTNET_ROOT="$tmp/none" DOTNET_MULTILEVEL_LOOKUP=0

    "$at/BotBrain.Host$ext" --help > "$tmp/help.txt" || die "BotBrain.Host --help failed"
    grep -q -- '--maps' "$tmp/help.txt" || die "BotBrain.Host --help says nothing of --maps"

    # The map tool, by making something of a road: a ring of 40 samples, 100 m across.
    awk 'BEGIN { print "x,y,z,width_left,width_right"; for (i = 0; i < 40; i++) printf "%.2f,%.2f,0,5,5\n", 50 * cos(i * 0.15708), 50 * sin(i * 0.15708) }' > "$tmp/ring.csv"
    "$at/BotBrain.MapTool$ext" track "$(native "$tmp/ring.csv")" "$(native "$tmp/tracks")" --closed > "$tmp/track.txt" 2>&1 || { cat "$tmp/track.txt" >&2; die "BotBrain.MapTool made no track"; }
    ls "$tmp"/tracks/ring-*.bbtrack > /dev/null || die "BotBrain.MapTool wrote no track"

    # The Host itself: it opens a roster (SQLite's own library has to load for that), and serves the viewer.
    mkdir "$tmp/maps"
    : > "$tmp/host.txt"
    "$at/BotBrain.Host$ext" --port 0 --inspect 0 --maps "$(native "$tmp/maps")" --roster "$(native "$tmp/roster.db")" --no-warmup > "$tmp/host.txt" 2>&1 &
    pid=$!
    for ((waited = 0; waited < 150; waited++)); do
        grep -q 'brain listening' "$tmp/host.txt" && break
        kill -0 "$pid" 2>/dev/null || break
        sleep 0.2
    done
    grep -q 'brain listening' "$tmp/host.txt" || { kill "$pid" 2>/dev/null || true; cat "$tmp/host.txt" >&2; die "BotBrain.Host did not start"; }
    local page
    page=$(sed -n 's/.*open \(http[^ ]*\).*/\1/p' "$tmp/host.txt" | head -1)
    { curl -fsS -o "$tmp/page.html" "$page" && grep -qi '<!doctype' "$tmp/page.html"; } || { kill "$pid" 2>/dev/null || true; die "the viewer is not served at ${page:-any address}"; }
    kill "$pid"
    # Windows has no signal to ask with, so only elsewhere does the end say anything.
    if ! wait "$pid" && [ -z "$ext" ]; then
        cat "$tmp/host.txt" >&2
        die "BotBrain.Host did not stop well"
    fi
    [ -s "$tmp/roster.db" ] || die "BotBrain.Host made no roster"
    echo "$(basename "$at"): the Host, its roster, its viewer and the map tool work here"
}

# A path as the program under test reads it: Git Bash says /tmp where Windows says C:\...
native() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else echo "$1"; fi; }

sums() { if command -v sha256sum > /dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }

pack() {
    local rid=$1 version=$2 out=$3 root tmp name project packages notices file
    case $rid in win-x64 | linux-x64 | osx-arm64) ;; *) die "no bundle for $rid (win-x64, linux-x64 or osx-arm64)" ;; esac
    [[ $version =~ ^[0-9A-Za-z][0-9A-Za-z.+-]*$ ]] || die "not a version: $version"
    root=$(cd "$(dirname "$0")/.." && pwd)
    mkdir -p "$out"
    out=$(cd "$out" && pwd)
    name=botbrain-$version-$rid
    tmp=$(mktemp -d "$out/.pack-XXXXXX")
    # shellcheck disable=SC2064
    trap "rm -rf '$tmp'" EXIT

    # Built away from bin/ and obj/, so that packing leaves the working copy as it was.
    for project in BotBrain.Host BotBrain.MapTool; do
        dotnet publish "$(native "$root/$project/$project.csproj")" -c Release -r "$rid" --self-contained true --artifacts-path "$(native "$tmp/build")" \
            -o "$(native "$tmp/$name")" -p:DebugType=none -p:DebugSymbols=false -p:InformationalVersion="$version" -nologo -v quiet
    done
    mkdir -p "$tmp/$name/viewer" "$tmp/$name/docs" "$tmp/$name/maps"
    cp "$root/viewer/index.html" "$root/viewer/3d.html" "$tmp/$name/viewer/"
    # By name: a working copy may hold notes in docs/ that are nobody else's business.
    cp "$root/docs/ADDING-A-GAME.md" "$root/docs/ATTACH-PROTOCOL.md" "$tmp/$name/docs/"
    cp "$root/QUICKSTART.md" "$tmp/$name/"
    # Whoever gets a copy gets the terms with it, ours and those of what is inside.
    cp "$root/LICENSE.txt" "$root/LICENSING.md" "$root/THIRD-PARTY-NOTICES.md" "$tmp/$name/"
    packages=$(dotnet nuget locals global-packages --list | sed 's/^[^:]*: *//' | tr -d '\r')
    notices=$(find "$packages/microsoft.netcore.app.runtime.$rid" -maxdepth 2 -iname 'third-party-notices.txt' 2>/dev/null | sort | tail -1)
    [ -n "$notices" ] || die "the .NET runtime's notices are not in $packages"
    cp "$notices" "$tmp/$name/dotnet-third-party-notices.txt"
    case $rid in win-x64) file=e_sqlite3.dll ;; osx-arm64) file=libe_sqlite3.dylib ;; *) file=libe_sqlite3.so ;; esac
    [ -f "$tmp/$name/$file" ] || die "SQLite's library ($file) is not in the bundle"

    if [ "$rid" = win-x64 ]; then
        name=$name.zip
        rm -f "${out:?}/$name"
        if command -v zip > /dev/null; then (cd "$tmp" && zip -qr "$out/$name" "${name%.zip}")
        elif command -v 7z > /dev/null; then (cd "$tmp" && 7z a -tzip -bso0 -bsp0 "$(native "$out/$name")" "${name%.zip}")
        else die "neither zip nor 7z is here"; fi
    else
        name=$name.tar.gz
        chmod +x "$tmp/${name%.tar.gz}/BotBrain.Host" "$tmp/${name%.tar.gz}/BotBrain.MapTool"
        # COPYFILE_DISABLE: or macOS adds ._ files.
        COPYFILE_DISABLE=1 tar -C "$tmp" -czf "$out/$name" "${name%.tar.gz}"
    fi
    (cd "$out" && sums botbrain-*.zip botbrain-*.tar.gz 2>/dev/null > "$tmp/sums" || true)
    [ -s "$tmp/sums" ] || die "nothing was packed"
    mv "$tmp/sums" "$out/SHA256SUMS.txt"
    echo "$out/$name"
}

case ${1:-} in
    -h | --help) usage ;;
    --check) [ $# -eq 2 ] || { usage >&2; exit 2; }; check "$2" ;;
    *) [ $# -eq 2 ] || [ $# -eq 3 ] || { usage >&2; exit 2; }; pack "$1" "$2" "${3:-dist}" ;;
esac
