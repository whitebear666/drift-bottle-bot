#!/usr/bin/env bash
set -Eeuo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/etc"
printf 'root:x:0:0:root:/root:/bin/sh\ndrift-bottle-api:x:2001:2000:api:/:/usr/sbin/nologin\n' > "$work/etc/passwd"
printf 'root:x:0:\ndrift-bottle:x:2000:\n' > "$work/etc/group"
config="$root/deploy/drift-bottle.tmpfiles.conf"
systemd-tmpfiles --root="$work" --create "$config"
db="$work/var/lib/drift-bottle/drift-bottle.db"
[[ "$(stat -c '%a:%u:%g' "$db")" == '660:2001:2000' ]]
[[ "$(stat -c '%a:%u:%g' "$(dirname "$db")")" == '2770:0:2000' ]]
[[ "$(stat -c '%a:%u:%g' "$work/var/lib/drift-bottle-admin/keyring")" == '700:2001:2000' ]]
printf 'preserve database contents\n' > "$db"
chmod 600 "$db"
systemd-tmpfiles --root="$work" --create "$config"
[[ "$(cat "$db")" == 'preserve database contents' ]]
[[ "$(stat -c '%a:%u:%g' "$db")" == '660:2001:2000' ]]
command -v setpriv >/dev/null || { echo 'setpriv required for identity tests' >&2; exit 2; }
# Permit traversal of the temporary root, not the protected key ring directory.
chmod 755 -- "$work"
keys="$work/var/lib/drift-bottle-admin/keyring"
printf '<key>fixture</key>\n' > "$keys/key-test.xml"
chown 2001:2000 "$keys/key-test.xml"
chmod 600 "$keys/key-test.xml"
setpriv --reuid=2001 --regid=2000 --clear-groups test -r "$keys/key-test.xml"
if setpriv --reuid=2002 --regid=2000 --clear-groups test -r "$keys/key-test.xml"; then
    echo 'Bot identity could read API key ring' >&2; exit 1
fi
for uid in 2001 2002; do
    setpriv --reuid="$uid" --regid=2000 --clear-groups test -w "$db"
done
echo 'Isolated tmpfiles permissions and database preservation passed.'
