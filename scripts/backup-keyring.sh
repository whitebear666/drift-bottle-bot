#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

: "${KEYRING_PATH:?Set KEYRING_PATH to the persistent Data Protection key directory}"
: "${BACKUP_DIR:?Set BACKUP_DIR to the private off-host mount}"
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE}"
for cmd in gpg tar sha256sum realpath; do
    command -v "$cmd" >/dev/null || { echo "Missing command: $cmd" >&2; exit 2; }
done
require_mount="${BACKUP_REQUIRE_MOUNT:-true}"
retention="${BACKUP_RETENTION_DAYS:-30}"
[[ "$retention" =~ ^[1-9][0-9]{0,3}$ ]] && (( retention <= 3650 )) || { echo "Invalid retention" >&2; exit 2; }
[[ "$require_mount" == true || "$require_mount" == false ]] || exit 2
if [[ "$require_mount" == true ]]; then
    mountpoint -q -- "$BACKUP_DIR" || { echo "Backup mount missing" >&2; exit 2; }
else
    mkdir -p -- "$BACKUP_DIR"
fi
[[ -d "$KEYRING_PATH" && -s "$BACKUP_PASSPHRASE_FILE" ]] || { echo "Key ring or passphrase missing" >&2; exit 2; }
keyring="$(realpath -e -- "$KEYRING_PATH")"
dest="$(realpath -e -- "$BACKUP_DIR")"
passphrase="$(realpath -e -- "$BACKUP_PASSPHRASE_FILE")"
[[ "$dest" != / && "$keyring" != "$dest" && "$keyring" != "$dest/"* ]] \
    || { echo "Backup directory must not be root or contain the live key ring" >&2; exit 2; }
[[ "$dest" != "$keyring" && "$dest" != "$keyring/"* ]] || { echo "Backup must be outside key ring" >&2; exit 2; }
[[ "$passphrase" != "$dest" && "$passphrase" != "$dest/"* ]] \
    || { echo "Backup directory must not contain the backup passphrase" >&2; exit 2; }
chmod 700 -- "$dest"
work="$(mktemp -d "${TMPDIR:-/tmp}/drift-keyring.XXXXXX")"
stage="$(mktemp -d "$dest/.keyring.XXXXXX")"
trap 'rm -rf -- "$work" "$stage"' EXIT
stamp="${BACKUP_RUN_STAMP:-$(date -u +%Y%m%dT%H%M%SZ)}"
[[ "$stamp" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || { echo "Invalid backup run stamp" >&2; exit 2; }
name="drift-keyring-$stamp.tar.gpg"
[[ ! -e "$dest/$name" && ! -L "$dest/$name" && ! -e "$dest/$name.sha256" && ! -L "$dest/$name.sha256" ]] || exit 1
# Include only regular XML key and revocation files, never symlinks.
files=()
for file in "$keyring"/*.xml; do
    [[ -e "$file" || -L "$file" ]] || continue
    [[ -f "$file" && ! -L "$file" ]] || { echo "Unsafe key ring entry" >&2; exit 1; }
    base="${file##*/}"
    [[ "$base" =~ ^(key|revocation)-[a-zA-Z0-9-]+\.xml$ ]] || { echo "Unexpected key file" >&2; exit 1; }
    files+=("$base")
done
(( ${#files[@]} > 0 )) || { echo "No key ring XML files" >&2; exit 2; }
tar -C "$keyring" -cf "$work/keys.tar" -- "${files[@]}"
gpg --homedir "$work" --batch --yes --pinentry-mode loopback --passphrase-file "$BACKUP_PASSPHRASE_FILE" \
    --symmetric --cipher-algo AES256 --output "$stage/$name" "$work/keys.tar"
(cd -- "$stage"; sha256sum -- "$name" > "$name.sha256")
chmod 600 -- "$stage/$name" "$stage/$name.sha256"
mv -nT -- "$stage/$name" "$dest/$name"
[[ ! -e "$stage/$name" ]] || exit 1
mv -nT -- "$stage/$name.sha256" "$dest/$name.sha256"
[[ ! -e "$stage/$name.sha256" ]] || exit 1
echo "Encrypted key ring backup: $dest/$name"
