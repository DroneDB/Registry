# Shared by 1-check.sh and 2-delete.sh: decides whether one legacy EPT folder can be deleted.
#
# An EPT folder is <datasets>/<org>/<dataset>/.ddb/build/<key>/ept. DroneDB serves it only while
# <key>/copc/cloud.copc.laz is missing, so with a good COPC beside it nothing reads it any more.

DATASETS=${1:-/data/Registry-Deploy/data/App_Data/datasets}
DATASETS=${DATASETS%/}
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
SAFE_LIST=$HERE/safe.txt

# number <file> <offset> <od type> <bytes>: one little-endian number; nothing when outside the file
number() { od -An -v -t "$3" -j "$2" -N "$4" -- "$1" 2>/dev/null | tr -d ' \n'; }

# copc_points <file>: the number of points of a complete COPC, or the problem and exit code 1.
# Complete: LAS 1.4 with a COPC record; the chunk table and every node of the hierarchy inside the
# file; the points of the nodes add up to the header. The points are not decompressed.
copc_points() {
    local f=$1 size blocks block data table points evlr count i id length sum
    read -r size blocks block < <(stat -c '%s %b %B' -- "$f")
    [[ $size -gt 589 ]] || { echo "COPC empty or cut"; return 1; }
    [[ $((blocks * block)) -ge $((size / 100 * 99)) ]] || { echo "COPC has holes"; return 1; }
    [[ $(head -c 4 -- "$f" | tr -d '\0') == LASF && $(number "$f" 24 u2 2) == 1025 \
        && $(number "$f" 94 u2 2) == 375 ]] || { echo "COPC is not a LAS 1.4 file"; return 1; }
    # "copc" and the record id 1 of the first record, right after the header
    [[ $(number "$f" 377 x4 4) == 63706f63 && $(number "$f" 393 u2 2) == 1 ]] \
        || { echo "COPC has no COPC record"; return 1; }

    data=$(number "$f" 96 u4 4)
    points=$(number "$f" 247 u8 8)
    table=$(number "$f" "$data" d8 8)
    [[ -n $table && $table -gt $data && $table -le $((size - 8)) ]] \
        || { echo "COPC cut: no chunk table"; return 1; }

    # The hierarchy is the extended record "copc" 1000: a 60 byte header, then nodes of 32 bytes
    evlr=$(number "$f" 235 u8 8)
    count=$(number "$f" 243 u4 4)
    for ((i = 0; i < count; i++)); do
        id=$(number "$f" $((evlr + 2)) x4 4)/$(number "$f" $((evlr + 18)) u2 2)
        length=$(number "$f" $((evlr + 20)) u8 8)
        [[ -n $length && $length -ge 0 && $((evlr + 60 + length)) -le $size ]] \
            || { echo "COPC cut: a record is outside the file"; return 1; }
        [[ $id == 63706f63/1000 ]] && break
        evlr=$((evlr + 60 + length))
    done
    [[ $i -lt $count && $length -gt 0 && $((length % 32)) -eq 0 ]] \
        || { echo "COPC has no valid hierarchy"; return 1; }

    # Columns: level, x, y, z, offset (low, high), byte size, points (-1: a link to another page)
    sum=$(od -An -v -w32 -t d4 -j $((evlr + 60)) -N "$length" -- "$f" | awk -v data="$data" -v size="$size" '
        $8 == -1 || $8 == 0 { next }
        { low = $5 < 0 ? $5 + 4294967296 : $5; at = low + $6 * 4294967296 }
        $8 < 0 || $7 <= 0 || at < data || at + $7 > size { bad = 1 }
        { total += $8 }
        END { if (bad) print "bad"; else printf "%.0f\n", total }')
    [[ $sum == "$points" && $points -gt 0 ]] \
        || { echo "COPC hierarchy does not match: $sum points, header $points"; return 1; }
    echo "$points"
}

# ept_status <ept folder>: prints "<status> TAB <reason or points> TAB <folder>". The status is
#   safe     the COPC is complete and has as many points as the EPT
#   review   something is not as expected: look at the reason
#   in-use   there is no COPC, the EPT is what the viewer shows: never delete it
#   busy     a build of the COPC is running, or left its lock
ept_status() {
    local ept=$1 build=${1%/ept} copc=${1%/ept}/copc/cloud.copc.laz extra points expected
    result() { printf '%s\t%s\t%s\n' "$1" "$2" "$ept"; }

    if [[ -e $build/copc.building ]] || compgen -G "$build/copc-temp-*" >/dev/null; then
        result busy "a build is running or left its lock"; return
    fi
    [[ -e $copc ]] || { result in-use "no COPC file"; return; }
    [[ ! -L $ept && ! -L $build/copc && ! -L $copc ]] || { result review "a link"; return; }
    extra=$(ls -A -- "$ept" | grep -vxE 'ept\.json|ept-data|ept-hierarchy' | head -n 1)
    [[ -z $extra ]] || { result review "EPT folder holds something else: $extra"; return; }
    points=$(copc_points "$copc") || { result review "$points"; return; }
    expected=$(grep -oE '"points": *[0-9]+' -- "$ept/ept.json" 2>/dev/null | head -n 1 | grep -oE '[0-9]+$')
    [[ $points == "$expected" ]] || { result review "COPC has $points points, EPT ${expected:-unknown}"; return; }
    result safe "$points"
}
