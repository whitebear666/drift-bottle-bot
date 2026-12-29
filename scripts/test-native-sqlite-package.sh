#!/usr/bin/env bash
set -Eeuo pipefail

if [[ $# -lt 1 || $# -gt 2 || ! -f "$1" ]]; then
    echo "Usage: bash $0 TRUSTED_SQLITE3_DEB [WAL|DELETE]" >&2
    exit 2
fi
mode="${2:-WAL}"
[[ "$mode" == WAL || "$mode" == DELETE ]] || { echo 'Invalid journal mode' >&2; exit 2; }
command -v dpkg-deb >/dev/null || { echo 'Missing dpkg-deb' >&2; exit 2; }
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
package="$(realpath -e -- "$1")"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# Extract only; never install packages or change the host configuration.
dpkg-deb -x "$package" "$work/package"
export PATH="$work/package/usr/bin:$PATH"
sqlite3 --version
BACKUP_TEST_JOURNAL_MODE="$mode" bash "$root/scripts/test-backup-restore.sh"
bash "$root/scripts/test-keyring-backup.sh"
bash "$root/scripts/test-backup-drill.sh"
