#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

if [[ $# -ne 2 ]]; then
    echo "Usage: BACKUP_PASSPHRASE_FILE=/secure/passphrase $0 BACKUP.sqlite.gpg NEW_DATABASE_PATH" >&2
    exit 2
fi
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE to the backup passphrase file}"
backup="$1"
target="$2"
for command in gpg sqlite3 sha256sum od; do
    command -v "$command" >/dev/null || { echo "Missing required command: $command" >&2; exit 2; }
done
[[ -f "$backup" && -s "$BACKUP_PASSPHRASE_FILE" ]] || { echo "Backup or passphrase file is missing" >&2; exit 2; }
[[ -f "$backup.sha256" ]] || { echo "Backup checksum file is missing: $backup.sha256" >&2; exit 2; }
expected="$(awk 'NR == 1 { print $1; exit }' "$backup.sha256")"
actual="$(sha256sum -- "$backup" | awk '{ print $1; exit }')"
[[ "$expected" =~ ^[[:xdigit:]]{64}$ && "$expected" == "$actual" ]] \
    || { echo "Backup checksum mismatch: $backup" >&2; exit 1; }
[[ ! -e "$target" && ! -L "$target" ]] || { echo "Refusing to overwrite existing target: $target" >&2; exit 2; }
mkdir -p -- "$(dirname -- "$target")"
work="$(mktemp -d "$(dirname -- "$target")/.restore.XXXXXX")"
gpg_home=""
cleanup() {
    if [[ -n "$gpg_home" ]]; then rm -rf -- "$gpg_home"; fi
    rm -rf -- "$work"
}
trap cleanup EXIT
gpg_home="$(mktemp -d "${TMPDIR:-/tmp}/drift-gpg.XXXXXX")"
plain="$work/restored.sqlite"
gpg --homedir "$gpg_home" --batch --yes --pinentry-mode loopback --passphrase-file "$BACKUP_PASSPHRASE_FILE" \
    --decrypt --output "$plain" "$backup"
header="$(od -An -tx1 -N16 -- "$plain" | tr -d ' \n')"
[[ "$header" == "53514c69746520666f726d6174203300" ]] \
    || { echo "Decrypted file is not a SQLite database" >&2; exit 1; }
integrity="$(sqlite3 -readonly "$plain" 'PRAGMA integrity_check;')"
[[ "$integrity" == "ok" ]] || { echo "Restored database integrity check failed: $integrity" >&2; exit 1; }
chmod 600 -- "$plain"
mv -nT -- "$plain" "$target"
[[ ! -e "$plain" ]] || { echo "Restore target appeared during restore; refusing to overwrite: $target" >&2; exit 2; }
echo "Restore verified at new path: $target"
