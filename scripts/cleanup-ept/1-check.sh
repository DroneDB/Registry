#!/bin/bash
# Step 1. Checks every legacy EPT folder. Deletes nothing.
# Writes report.tsv (all folders) and safe.txt (the ones 2-delete.sh deletes) beside this script.
#
#   ./1-check.sh [datasets folder]

. "$(dirname "${BASH_SOURCE[0]}")/common.sh"
set -o pipefail
[[ -d $DATASETS ]] || { echo "No such folder: $DATASETS" >&2; exit 1; }
REPORT=$HERE/report.tsv
rm -f -- "$SAFE_LIST"

export -f number copc_points ept_status
echo "Checking the EPT folders in $DATASETS (a few minutes)..."
printf '%s\0' "$DATASETS"/*/*/.ddb/build \
    | xargs -0 sh -c 'find "$@" -mindepth 2 -maxdepth 2 -type d -name ept -print0 2>/dev/null; true' _ \
    | xargs -0 -r -n 50 -P 4 nice bash -c 'for ept; do ept_status "$ept"; done' _ \
    | sort -t $'\t' -k 3 > "$REPORT" || { echo "The check failed: no list was written" >&2; exit 1; }

awk -F '\t' '$1 == "safe" { print $3 }' "$REPORT" > "$SAFE_LIST"
echo "$(wc -l < "$REPORT") EPT folders:"
cut -f 1 "$REPORT" | sort | uniq -c
if grep -qv '^safe' "$REPORT"; then
    echo "Not safe, so they will be kept (first 20):"
    grep -v '^safe' "$REPORT" | head -n 20
fi
echo "Report: $REPORT"
echo "Next:   sudo $HERE/2-delete.sh"
