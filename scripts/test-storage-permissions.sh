#!/usr/bin/env bash
set -Eeuo pipefail
[[ $EUID == 0 ]] || { echo 'Root required for isolated identity test' >&2; exit 2; }
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
chmod 755 "$work"
mkdir "$work/data" "$work/keys" "$work/backup"
touch "$work/data/test.db" "$work/pass"
printf 'test\n' > "$work/pass"
chown daemon:daemon "$work/data" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"
chmod 777 "$work/data"
chmod 666 "$work/data/test.db"
chmod 700 "$work/keys" "$work/backup"
chmod 600 "$work/pass"
printf '<key>fixture</key>\n' > "$work/keys/key-test.xml"
chown daemon:daemon "$work/keys/key-test.xml"
chmod 600 "$work/keys/key-test.xml"
export API_SERVICE_USER=daemon BOT_SERVICE_USER=nobody SERVICE_GROUP=daemon CHECK_BACKUP_MOUNT=false
bash "$root/check-storage-permissions.sh" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"
chmod 644 "$work/pass"
if bash "$root/check-storage-permissions.sh" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"; then
    echo 'World-readable passphrase was accepted' >&2; exit 1
fi
chmod 600 "$work/pass"
chmod 755 "$work/keys"
if bash "$root/check-storage-permissions.sh" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"; then
    echo 'World-readable key directory was accepted' >&2; exit 1
fi
chmod 700 "$work/keys"
chmod 000 "$work/keys/key-test.xml"
if bash "$root/check-storage-permissions.sh" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"; then
    echo 'Unreadable key file was accepted' >&2; exit 1
fi
rm -- "$work/keys/key-test.xml"
ln -s "$work/pass" "$work/keys/key-test.xml"
if bash "$root/check-storage-permissions.sh" "$work/data/test.db" "$work/keys" "$work/backup" "$work/pass"; then
    echo 'Symlink key file was accepted' >&2; exit 1
fi
echo 'Isolated storage permission tests passed.'
