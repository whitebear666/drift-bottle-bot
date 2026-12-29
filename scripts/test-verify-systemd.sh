#!/usr/bin/env bash
set -Eeuo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/scripts" "$work/deploy"
cp -- "$root/scripts/verify-systemd.sh" "$work/scripts/"
cp -- "$root"/deploy/*.service "$root"/deploy/*.timer "$work/deploy/"
cp -- "$root/deploy/drift-bottle.tmpfiles.conf" "$work/deploy/"
bash "$work/scripts/verify-systemd.sh"
sed -i '/^f \/var\/lib\/drift-bottle\/drift-bottle.db /d' "$work/deploy/drift-bottle.tmpfiles.conf"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Missing shared database permission rule was accepted" >&2
    exit 1
fi
cp -- "$root/deploy/drift-bottle.tmpfiles.conf" "$work/deploy/"
sed -i '/^OnFailure=/d' "$work/deploy/drift-bottle-api.service"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Missing API alert was accepted" >&2
    exit 1
fi
echo "Systemd alert regression test passed."
cp -- "$root/deploy/drift-bottle-api.service" "$work/deploy/"
sed -i 's/^User=drift-bottle-api$/User=drift-bottle/' "$work/deploy/drift-bottle-api.service"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Shared API and Bot identity was accepted" >&2
    exit 1
fi
echo "Service identity regression test passed."
cp -- "$root/deploy/drift-bottle-api.service" "$work/deploy/"
sed -i '/^MemoryMax=/d' "$work/deploy/drift-bottle-api.service"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Missing memory limit was accepted" >&2
    exit 1
fi
echo "Service resource limit regression test passed."
cp -- "$root/deploy/drift-bottle-api.service" "$work/deploy/"
sed -i '/^OnSuccess=/d' "$work/deploy/drift-bottle-healthcheck.service"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Missing health recovery notification was accepted" >&2
    exit 1
fi
echo "Health recovery notification regression test passed."
cp -- "$root/deploy/drift-bottle-healthcheck.service" "$work/deploy/"
sed -i '/^TimeoutStartSec=/d' "$work/deploy/drift-bottle-backup.service"
if bash "$work/scripts/verify-systemd.sh"; then
    echo "Unbounded backup service was accepted" >&2
    exit 1
fi
echo "Backup timeout regression test passed."
