#!/usr/bin/env bash
set -Eeuo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
touch "$work/Bot.dll"
bash "$root/scripts/package-ops.sh" "$work"
[[ -f "$work/deploy/drift-bottle-recovered@.service" && -f "$work/scripts/notify-webhook.sh" ]]
[[ -f "$work/scripts/verify-systemd.sh" && -f "$work/deploy/drift-bottle.tmpfiles.conf" ]]
for doc in production-release-sop release-handoff route-acceptance-matrix goal-acceptance; do
    cmp -s "$root/docs/$doc.md" "$work/docs/$doc.md" || { echo "Missing or changed packaged document: $doc" >&2; exit 1; }
done
grep -Fxq 'OnSuccess=drift-bottle-recovered@%n.service' "$work/deploy/drift-bottle-healthcheck.service"
echo "Operations package recovery files verified."
