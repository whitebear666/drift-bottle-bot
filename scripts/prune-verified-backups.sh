#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

: "${BACKUP_DIR:?Set BACKUP_DIR}"
retention="${BACKUP_RETENTION_DAYS:-30}"
require_mount="${BACKUP_REQUIRE_MOUNT:-true}"
[[ "$retention" =~ ^[1-9][0-9]{0,3}$ ]] && (( retention <= 3650 )) || exit 2
[[ "$require_mount" == true || "$require_mount" == false ]] || exit 2
if [[ "$require_mount" == true ]]; then
    mountpoint -q -- "$BACKUP_DIR" || { echo "Backup mount missing" >&2; exit 2; }
fi
dest="$(realpath -e -- "$BACKUP_DIR")"
[[ "$dest" != / && -d "$dest" && "$BACKUP_RUN_STAMP" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || exit 2
if [[ "${1:-}" == --lock-held ]]; then
    [[ /proc/$$/fd/9 -ef "$dest" ]] && flock -n 9 || { echo 'Invalid inherited backup lock' >&2; exit 1; }
else
    [[ $# == 0 ]] || exit 2
    exec 9< "$dest"
    flock -n 9 || { echo 'Another backup or cleanup is running' >&2; exit 1; }
fi
[[ -f "$dest/drift-verified-$BACKUP_RUN_STAMP" && ! -L "$dest/drift-verified-$BACKUP_RUN_STAMP" ]] || exit 2
IFS= read -r recorded < "$dest/drift-verified-$BACKUP_RUN_STAMP"
[[ "$recorded" == "$BACKUP_RUN_STAMP" ]] || { echo 'Invalid current verification marker' >&2; exit 1; }
# Never remove older recovery points if the current pair has since been damaged.
for current in "$dest/drift-bottle-$BACKUP_RUN_STAMP.sqlite.gpg" "$dest/drift-keyring-$BACKUP_RUN_STAMP.tar.gpg"; do
    [[ -f "$current" && ! -L "$current" && -s "$current" && -f "$current.sha256" && ! -L "$current.sha256" ]] \
        || { echo 'Current backup pair incomplete' >&2; exit 1; }
    expected="$(awk 'NR==1 {print $1; exit}' "$current.sha256")"
    actual="$(sha256sum -- "$current" | awk '{print $1}')"
    [[ "$expected" =~ ^[[:xdigit:]]{64}$ && "$expected" == "$actual" ]] \
        || { echo 'Current backup checksum mismatch; retaining older backups' >&2; exit 1; }
done

# Only delete complete, previously verified pairs. Never delete the current pair.
while IFS= read -r -d '' marker; do
    stamp="${marker##*/drift-verified-}"
    [[ "$stamp" =~ ^[0-9]{8}T[0-9]{6}Z$ && "$stamp" < "$BACKUP_RUN_STAMP" && ! -L "$marker" ]] || continue
    IFS= read -r recorded < "$marker" || continue
    [[ "$recorded" == "$stamp" ]] || continue
    db="$dest/drift-bottle-$stamp.sqlite.gpg"
    keys="$dest/drift-keyring-$stamp.tar.gpg"
    for file in "$db" "$db.sha256" "$keys" "$keys.sha256"; do
        [[ -f "$file" && ! -L "$file" ]] || continue 2
    done
    rm -f -- "$marker"
    rm -f -- "$db" "$db.sha256" "$keys" "$keys.sha256"
done < <(find "$dest" -maxdepth 1 -type f -name 'drift-verified-*' -mtime "+$((retention - 1))" -print0)
