#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -m 700 -- "$work/keys" "$work/backups"
printf '<key>fixture</key>\n' > "$work/keys/key-1234.xml"
printf 'test-only-passphrase\n' > "$work/pass"
export KEYRING_PATH="$work/keys" BACKUP_DIR="$work/backups" BACKUP_PASSPHRASE_FILE="$work/pass" BACKUP_REQUIRE_MOUNT=false
bash "$root/scripts/backup-keyring.sh"
backup="$(find "$work/backups" -name 'drift-keyring-*.tar.gpg' -type f -print -quit)"
[[ -n "$backup" ]]
# A broken default GPG home must not affect isolated backup recovery.
GNUPGHOME="$work/nonexistent-default-gpg" bash "$root/scripts/restore-keyring.sh" "$backup" "$work/restored"
[[ ! -e "$work/nonexistent-default-gpg" ]] || { echo "Restore used the default GPG home" >&2; exit 1; }
cmp -- "$work/keys/key-1234.xml" "$work/restored/key-1234.xml"
mkdir -m 755 -- "$work/pass-dir"
cp -- "$work/pass" "$work/pass-dir/pass"
if (chmod() { touch "$work/chmod-called"; return 1; }; export -f chmod
    BACKUP_DIR="$work/pass-dir" BACKUP_PASSPHRASE_FILE="$work/pass-dir/pass" bash "$root/scripts/backup-keyring.sh"); then
    echo "Key ring backup accepted a directory containing the passphrase" >&2
    exit 1
fi
[[ ! -e "$work/chmod-called" ]] || { echo "Unsafe key ring backup attempted chmod" >&2; exit 1; }
if bash "$root/scripts/restore-keyring.sh" "$backup" "$work/restored"; then exit 1; fi
ln -s -- "$work/pass" "$work/keys/key-evil.xml"
if [[ -L "$work/keys/key-evil.xml" ]]; then
    if bash "$root/scripts/backup-keyring.sh"; then exit 1; fi
else
    echo "Symlink check requires native filesystem symlink support."
fi
echo "Key ring backup and restore test passed."
