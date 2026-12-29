#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
[[ $# == 2 ]] || { echo "Usage: $0 BACKUP.tar.gpg NEW_KEYRING_DIRECTORY" >&2; exit 2; }
: "${BACKUP_PASSPHRASE_FILE:?Set BACKUP_PASSPHRASE_FILE}"
backup="$1"
target="$2"
for cmd in gpg tar sha256sum; do command -v "$cmd" >/dev/null || exit 2; done
[[ -f "$backup" && -f "$backup.sha256" && -s "$BACKUP_PASSPHRASE_FILE" ]] || exit 2
expected="$(awk 'NR==1 {print $1; exit}' "$backup.sha256")"
actual="$(sha256sum -- "$backup" | awk '{print $1}')"
[[ "$expected" =~ ^[[:xdigit:]]{64}$ && "$expected" == "$actual" ]] || { echo "Checksum mismatch" >&2; exit 1; }
[[ ! -e "$target" && ! -L "$target" ]] || { echo "Target exists" >&2; exit 2; }
mkdir -p -- "$(dirname -- "$target")"
work="$(mktemp -d "$(dirname -- "$target")/.restore-keyring.XXXXXX")"
trap 'rm -rf -- "$work"' EXIT
mkdir -m 700 -- "$work/keys" "$work/gpg"
gpg --homedir "$work/gpg" --batch --yes --pinentry-mode loopback --passphrase-file "$BACKUP_PASSPHRASE_FILE" \
    --decrypt --output "$work/keys.tar" "$backup"
tar -tf "$work/keys.tar" > "$work/list"
tar -tvf "$work/keys.tar" > "$work/types"
[[ -s "$work/list" ]] || exit 1
while IFS= read -r name; do
    [[ "$name" =~ ^(key|revocation)-[a-zA-Z0-9-]+\.xml$ ]] || { echo "Unsafe archive entry" >&2; exit 1; }
done < "$work/list"
while IFS= read -r entry; do
    [[ "$entry" == -* ]] || { echo "Non-regular archive entry" >&2; exit 1; }
done < "$work/types"
while IFS= read -r name; do
    [[ ! -e "$work/keys/$name" ]] || exit 1
    tar -xOf "$work/keys.tar" -- "$name" > "$work/keys/$name"
    chmod 600 -- "$work/keys/$name"
done < "$work/list"
mv -nT -- "$work/keys" "$target"
[[ ! -e "$work/keys" ]] || { echo "Target appeared during restore" >&2; exit 1; }
echo "Key ring restored to new directory: $target"
