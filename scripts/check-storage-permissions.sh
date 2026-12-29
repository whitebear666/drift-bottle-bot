#!/usr/bin/env bash
set -Eeuo pipefail

if [[ $# != 4 || $EUID != 0 ]]; then
    echo "Usage (root): $0 DATABASE KEYRING BACKUP_DIR PASSPHRASE_FILE" >&2
    exit 2
fi
for cmd in realpath setpriv id getent cut mountpoint; do command -v "$cmd" >/dev/null || exit 2; done
db="$1" keys="$2" backup="$3" pass="$4"
api="${API_SERVICE_USER:-drift-bottle-api}"
bot="${BOT_SERVICE_USER:-drift-bottle}"
api_uid="$(id -u "$api")" bot_uid="$(id -u "$bot")"
shared_gid="$(getent group "${SERVICE_GROUP:-drift-bottle}" | cut -d: -f3)"
[[ "$shared_gid" =~ ^[0-9]+$ ]] || { echo 'Shared service group missing' >&2; exit 2; }
[[ "$api_uid" != 0 && "$bot_uid" != 0 && "$api_uid" != "$bot_uid" ]] \
    || { echo 'Distinct non-root service identities required' >&2; exit 1; }

# Reject symlinks in configured paths rather than validating a different location.
for path in "$db" "$keys" "$backup" "$pass"; do
    [[ "$path" == /* && "$(realpath -e -- "$path")" == "$(realpath -ms -- "$path")" ]] \
        || { echo 'Paths must exist and not resolve through symlinks' >&2; exit 1; }
done
[[ -f "$db" && -d "$keys" && -d "$backup" && -s "$pass" && -f "$pass" ]] || exit 1
db_dir="$(dirname -- "$db")"
[[ "$keys" != "$db_dir" && "$keys" != "$db_dir/"* && "$db" != "$keys/"* &&
   "$backup" != "$db_dir" && "$backup" != "$db_dir/"* && "$db" != "$backup/"* &&
   "$pass" != "$backup/"* && "$backup" != "$keys" && "$backup" != "$keys/"* &&
   "$keys" != "$backup/"* && "$pass" != "$keys/"* ]] \
    || { echo 'Shared data, key ring and backup paths must be isolated' >&2; exit 1; }
if [[ "${CHECK_BACKUP_MOUNT:-true}" == true ]]; then
    mountpoint -q -- "$backup" || { echo 'Backup mount missing' >&2; exit 1; }
elif [[ "${CHECK_BACKUP_MOUNT:-true}" != false ]]; then
    echo 'Invalid CHECK_BACKUP_MOUNT' >&2; exit 2
fi
as_api() { setpriv --reuid="$api_uid" --regid="$shared_gid" --init-groups -- "$@"; }
as_bot() { setpriv --reuid="$bot_uid" --regid="$shared_gid" --init-groups -- "$@"; }
for identity in as_api as_bot; do
    "$identity" test -r "$db" && "$identity" test -w "$db" && "$identity" test -w "$db_dir" && "$identity" test -x "$db_dir" \
        || { echo "$identity cannot access database and sidecar directory" >&2; exit 1; }
    for file in "$db-wal" "$db-shm"; do
        if [[ -e "$file" ]]; then
            "$identity" test -r "$file" && "$identity" test -w "$file" \
                || { echo "$identity cannot access SQLite sidecar" >&2; exit 1; }
        fi
    done
done
as_api test -r "$keys" && as_api test -w "$keys" && as_api test -x "$keys" &&
    as_api test -r "$pass" && as_api test -w "$backup" && as_api test -x "$backup" \
    || { echo 'API cannot access backup or key ring resources' >&2; exit 1; }
shopt -s nullglob
key_files=("$keys"/*.xml)
(( ${#key_files[@]} > 0 )) || { echo 'Key ring has no XML files' >&2; exit 1; }
for file in "${key_files[@]}"; do
    [[ -f "$file" && ! -L "$file" && "${file##*/}" =~ ^(key|revocation)-[a-zA-Z0-9-]+\.xml$ ]] \
        || { echo 'Unsafe key ring entry' >&2; exit 1; }
    as_api test -r "$file" || { echo 'API cannot read key ring file' >&2; exit 1; }
    if as_bot test -r "$file"; then echo 'Bot can read a key ring file' >&2; exit 1; fi
done
for path in "$keys" "$pass" "$backup"; do
    if as_bot test -r "$path"; then echo 'Bot can read a protected resource' >&2; exit 1; fi
done
for path in "$keys" "$backup"; do
    if as_bot test -x "$path"; then echo 'Bot can traverse a protected directory' >&2; exit 1; fi
done
echo 'Storage permission checks passed for both service identities.'
