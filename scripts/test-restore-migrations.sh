#!/usr/bin/env bash
set -Eeuo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# Compare the migration declarations with the restore verifier's required list.
sed -n 's/^[[:space:]]*("\([0-9]\{8\}_[a-z0-9_]*\)".*/\1/p' \
    "$root/src/Infrastructure/Sqlite/SqliteStore.cs" | sort > "$work/source"
sed -n '/^required_migrations=(/,/^)/p' "$root/scripts/verify-restored-db.sh" \
    | sed -n 's/^[[:space:]]*\([0-9]\{8\}_[a-z0-9_]*\)[[:space:]]*$/\1/p' | sort > "$work/restore"
[[ -s "$work/source" && -s "$work/restore" ]] || { echo 'Empty migration list' >&2; exit 1; }
if ! diff -u "$work/source" "$work/restore"; then
    echo 'Restore verifier migrations differ from source declarations' >&2
    exit 1
fi
echo 'Restore migration coverage verified.'
