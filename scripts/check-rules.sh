#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)

failed=0
python3 "$script_dir/check-secrets.py" || failed=$?

check_source() {
    local rule=$1 pattern=$2 description=$3 matches status file line content
    shift 3
    if matches=$(git grep --no-column -nIE -e "$pattern" -- ':(glob)src/**/*.cs' "$@"); then
        while IFS=: read -r file line content; do
            if [[ $content =~ ^[[:space:]]*(//|\*) ]]; then
                continue
            fi
            printf '%s:%s: %s: %s\n' "$file" "$line" "$rule" "$description" >&2
            failed=1
        done <<< "$matches"
    else
        status=$?
        if [[ $status != 1 ]]; then
            exit "$status"
        fi
    fi
}

check_source utc '\b(DateTime[[:space:]]*\.[[:space:]]*(Now|Today)|DateTimeOffset[[:space:]]*\.[[:space:]]*Now)\b' \
    'use the shared UTC clock, not local server time'
check_source guid-v7 '\bGuid[[:space:]]*\.[[:space:]]*NewGuid[[:space:]]*\(' \
    'use shared-kernel GUID v7 identifiers for entities'
check_source csv '\bCsvWriter\b' 'use the shared CSV writer' \
    ':(exclude,glob)src/AccessQr.SharedKernel/Csv/**'
exit "$failed"
