#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

: "${BACKUP_DIR:?Set BACKUP_DIR}"
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE}"
: "${DATABASE_PATH:?Set DATABASE_PATH}"
: "${KEYRING_PATH:?Set KEYRING_PATH}"
[[ -f "$DATABASE_PATH" && -d "$KEYRING_PATH" && -s "$BACKUP_PASSPHRASE_FILE" ]] \
    || { echo "Database, key ring or passphrase missing; backup not started" >&2; exit 2; }
api_dll="${ADMIN_API_DLL:-/opt/drift-bottle-api/Api.dll}"
[[ -f "$api_dll" && -r "$api_dll" ]] || { echo 'Admin API verifier unavailable; backup not started' >&2; exit 2; }
shopt -s nullglob
key_files=("$KEYRING_PATH"/key-*.xml)
(( ${#key_files[@]} > 0 )) || { echo 'Key ring has no keys; backup not started' >&2; exit 2; }
for key in "${key_files[@]}"; do
    [[ -f "$key" && ! -L "$key" && -r "$key" ]] || { echo 'Unsafe or unreadable key; backup not started' >&2; exit 2; }
done
for command in sqlite3 gpg tar sha256sum realpath flock dotnet; do
    command -v "$command" >/dev/null || { echo "Missing required command: $command" >&2; exit 2; }
done
require_mount="${BACKUP_REQUIRE_MOUNT:-true}"
[[ "$require_mount" == true || "$require_mount" == false ]] || exit 2
if [[ "$require_mount" == true ]]; then
    mountpoint -q -- "$BACKUP_DIR" || { echo 'Backup mount missing' >&2; exit 2; }
else
    mkdir -p -- "$BACKUP_DIR"
fi
# Lock the directory inode, so different paths to the same mount share the lock.
exec 9< "$BACKUP_DIR"
flock -n 9 || { echo 'Another backup drill is already running' >&2; exit 1; }
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
export BACKUP_RUN_STAMP="$(date -u +%Y%m%dT%H%M%SZ)"

# Do not let tools or their background agents inherit the lock descriptor.
bash "$root/backup-sqlite.sh" 9<&-
bash "$root/backup-keyring.sh" 9<&-
bash "$root/rehearse-restore.sh" \
    "$BACKUP_DIR/drift-bottle-$BACKUP_RUN_STAMP.sqlite.gpg" \
    "$BACKUP_DIR/drift-keyring-$BACKUP_RUN_STAMP.tar.gpg" 9<&-
(
    set -o noclobber
    printf '%s\n' "$BACKUP_RUN_STAMP" > "$BACKUP_DIR/drift-verified-$BACKUP_RUN_STAMP"
)
bash "$root/prune-verified-backups.sh" --lock-held
echo "Backup pair and isolated restore verified: $BACKUP_RUN_STAMP"
