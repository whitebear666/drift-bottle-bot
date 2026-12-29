#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

[[ $# == 2 ]] || { echo "Usage: $0 DATABASE.sqlite.gpg KEYRING.tar.gpg" >&2; exit 2; }
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE}"
api_dll="${ADMIN_API_DLL:-/opt/drift-bottle-api/Api.dll}"
[[ -f "$api_dll" ]] && command -v dotnet >/dev/null || { echo 'Admin API verifier unavailable' >&2; exit 2; }
db_name="${1##*/}"
key_name="${2##*/}"
[[ "$db_name" =~ ^drift-bottle-([0-9]{8}T[0-9]{6}Z)\.sqlite\.gpg$ ]] \
    || { echo "Invalid database backup name" >&2; exit 2; }
stamp="${BASH_REMATCH[1]}"
[[ "$key_name" == "drift-keyring-$stamp.tar.gpg" ]] \
    || { echo "Database and key ring backup batches do not match" >&2; exit 2; }
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d "${TMPDIR:-/tmp}/drift-restore-drill.XXXXXX")"
trap 'rm -rf -- "$work"' EXIT

bash "$root/restore-sqlite.sh" "$1" "$work/database.sqlite"
bash "$root/restore-keyring.sh" "$2" "$work/keyring"
bash "$root/verify-restored-db.sh" "$work/database.sqlite"
[[ -n "$(find "$work/keyring" -maxdepth 1 -type f -name 'key-*.xml' -print -quit)" ]] \
    || { echo "Restored key ring contains no key files" >&2; exit 1; }
dotnet "$api_dll" verify-admin-keyring "$work/database.sqlite" "$work/keyring"
echo "Isolated database, key ring and protected probe verified; staging login still requires a live test."
