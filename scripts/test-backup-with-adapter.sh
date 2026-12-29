#!/usr/bin/env bash
set -Eeuo pipefail

# Local testing only; production and Linux CI must use the native sqlite3 CLI.
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
tmp="$(mktemp -d)"
cleanup() {
    rm -f -- "$tmp/sqlite3"
    rmdir -- "$tmp"
}
trap cleanup EXIT
ln -s -- "$root/tests/support/sqlite3_test_adapter.py" "$tmp/sqlite3"
PATH="$tmp:$PATH" bash "$root/scripts/test-backup-restore.sh"
