#!/bin/bash
# Step 2. PERMANENTLY deletes the EPT folders of safe.txt. Each one is checked again just before it
# goes, and kept if it is not safe any more. Can be stopped with Ctrl+C and started again.
#
#   sudo ./2-delete.sh [datasets folder]
#   sudo PAUSE=1 ./2-delete.sh      a longer pause between folders (default 0.2 s), if the Hub is slow

. "$(dirname "${BASH_SOURCE[0]}")/common.sh"
PAUSE=${PAUSE:-0.2}
LOG=$HERE/deleted.log
[[ $EUID -eq 0 ]] || { echo "Run it with sudo: the files belong to the user of the container" >&2; exit 1; }
[[ -s $SAFE_LIST ]] || { echo "No folders in $SAFE_LIST: run 1-check.sh first" >&2; exit 1; }
renice -n 19 $$ >/dev/null

total=$(wc -l < "$SAFE_LIST")
echo "This permanently deletes $total EPT folders in $DATASETS. They are not in the backups."
read -r -p "Type DELETE to go on: " answer
[[ $answer == DELETE ]] || { echo "Nothing deleted"; exit 1; }

done_=0 deleted=0 gone=0 kept=0
summary() { echo "$deleted deleted, $gone already gone, $kept kept, of $total. Log: $LOG"; }
trap 'echo; echo "Stopped."; summary; exit 130' INT TERM

while IFS= read -r ept <&3; do
    done_=$((done_ + 1))
    rest=${ept#"$DATASETS"/}
    if [[ $ept != "$DATASETS"/* || ! $rest =~ ^[^/]+/[^/]+/\.ddb/build/[^/]+/ept$ ]]; then
        echo "Kept, not an EPT build folder: $ept"; kept=$((kept + 1))
    elif [[ ! -e $ept ]]; then
        gone=$((gone + 1))
    else
        status=$(ept_status "$ept")
        if [[ $status != safe$'\t'* ]]; then
            echo "Kept: $status"; kept=$((kept + 1))
        elif rm -rf --one-file-system -- "$ept"; then
            echo "$(date '+%F %T') $ept" >> "$LOG"; deleted=$((deleted + 1))
            sleep "$PAUSE"
        else
            echo "Could not delete: $ept"; kept=$((kept + 1))
        fi
    fi
    ((done_ % 100)) || echo "$(date +%T) $done_ of $total"
done 3< "$SAFE_LIST"
echo "Finished."
summary
