#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

: "${DATABASE_PATH:?Set DATABASE_PATH to the Bot/API SQLite file}"
: "${BACKUP_DIR:?Set BACKUP_DIR to a private off-host backup mount}"
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE to a root/service-readable file}"
BACKUP_RETENTION_DAYS="${BACKUP_RETENTION_DAYS:-30}"
BACKUP_REQUIRE_MOUNT="${BACKUP_REQUIRE_MOUNT:-true}"
[[ "$BACKUP_RETENTION_DAYS" =~ ^[0-9]+$ ]] && (( BACKUP_RETENTION_DAYS >= 1 && BACKUP_RETENTION_DAYS <= 3650 )) \
    || { echo "BACKUP_RETENTION_DAYS must be between 1 and 3650" >&2; exit 2; }
[[ "$BACKUP_REQUIRE_MOUNT" == true || "$BACKUP_REQUIRE_MOUNT" == false ]] \
    || { echo "BACKUP_REQUIRE_MOUNT must be true or false" >&2; exit 2; }

for command in sqlite3 gpg sha256sum realpath; do
    command -v "$command" >/dev/null || { echo "Missing required command: $command" >&2; exit 2; }
done
if [[ "$BACKUP_REQUIRE_MOUNT" == true ]]; then
    command -v mountpoint >/dev/null || { echo "Missing required command: mountpoint" >&2; exit 2; }
    [[ -d "$BACKUP_DIR" ]] && mountpoint -q -- "$BACKUP_DIR" \
        || { echo "Backup directory is not a mounted filesystem: $BACKUP_DIR" >&2; exit 2; }
else
    mkdir -p -- "$BACKUP_DIR"
fi
[[ -f "$DATABASE_PATH" ]] || { echo "Database not found: $DATABASE_PATH" >&2; exit 2; }
database="$(realpath -e -- "$DATABASE_PATH")"
data_dir="$(dirname -- "$database")"
[[ -s "$BACKUP_PASSPHRASE_FILE" ]] || { echo "Backup passphrase file is missing or empty" >&2; exit 2; }
destination="$(realpath -e -- "$BACKUP_DIR")"
passphrase="$(realpath -e -- "$BACKUP_PASSPHRASE_FILE")"
[[ "$destination" != / && "$database" != "$destination" && "$database" != "$destination/"* ]] \
    || { echo "Backup directory must not be root or contain the live database" >&2; exit 2; }
[[ "$destination" != "$data_dir" && "$destination" != "$data_dir/"* ]] \
    || { echo "Backup directory must be outside the live database directory" >&2; exit 2; }
[[ "$passphrase" != "$destination" && "$passphrase" != "$destination/"* ]] \
    || { echo "Backup directory must not contain the backup passphrase" >&2; exit 2; }
chmod 700 -- "$destination"
BACKUP_DIR="$destination"

stamp="${BACKUP_RUN_STAMP:-$(date -u +%Y%m%dT%H%M%SZ)}"
[[ "$stamp" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || { echo "Invalid backup run stamp" >&2; exit 2; }
name="drift-bottle-${stamp}.sqlite"
work="$(mktemp -d "${BACKUP_DIR%/}/.backup.XXXXXX")"
gpg_home=""
local_work=""
cleanup() {
    if [[ -n "$gpg_home" ]]; then rm -rf -- "$gpg_home"; fi
    if [[ -n "$local_work" ]]; then rm -rf -- "$local_work"; fi
    rm -rf -- "$work"
}
trap cleanup EXIT
gpg_home="$(mktemp -d "${TMPDIR:-/tmp}/drift-gpg.XXXXXX")"
local_work="$(mktemp -d "${TMPDIR:-/tmp}/drift-snapshot.XXXXXX")"
plain="$local_work/$name"
encrypted_tmp="$work/$name.gpg"
encrypted="$BACKUP_DIR/$name.gpg"
[[ ! -e "$encrypted" && ! -L "$encrypted" && ! -e "$encrypted.sha256" && ! -L "$encrypted.sha256" ]] \
    || { echo "Refusing to overwrite existing backup: $encrypted" >&2; exit 1; }

(
    cd -- "$local_work"
    sqlite3 -readonly "$database" ".timeout 10000" ".backup $name"
)
integrity="$(sqlite3 "$plain" 'PRAGMA integrity_check;')"
[[ "$integrity" == "ok" ]] || { echo "Backup integrity check failed: $integrity" >&2; exit 1; }
gpg --homedir "$gpg_home" --batch --yes --pinentry-mode loopback --passphrase-file "$BACKUP_PASSPHRASE_FILE" \
    --symmetric --cipher-algo AES256 --output "$encrypted_tmp" "$plain"
mv -nT -- "$encrypted_tmp" "$encrypted"
[[ ! -e "$encrypted_tmp" ]] || { echo "Backup appeared during encryption: $encrypted" >&2; exit 1; }
 (
    cd -- "$BACKUP_DIR"
    set -o noclobber
    sha256sum -- "$name.gpg" > "$name.gpg.sha256"
)
chmod 600 -- "$encrypted" "$encrypted.sha256"
echo "Backup verified and encrypted: $encrypted"
