#!/usr/bin/env bash
set -Eeuo pipefail

if [[ $# -ne 1 || ! -f "$1/Bot.dll" ]]; then
    echo "Usage: $0 EXISTING_BOT_PUBLISH_DIRECTORY" >&2
    exit 2
fi

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
output="$1"
install -d "$output/scripts" "$output/deploy" "$output/docs"
for script in backup-sqlite restore-sqlite verify-restored-db backup-keyring restore-keyring rehearse-restore run-backup-drill prune-verified-backups health-check notify-webhook check-storage-permissions verify-systemd; do
    install -m 644 "$root/scripts/$script.sh" "$output/scripts/$script.sh"
    bash -n "$output/scripts/$script.sh"
done
install -m 644 "$root/scripts/check-service-config.ps1" "$output/scripts/"
install -m 644 "$root"/deploy/*.service "$root"/deploy/*.timer "$root"/deploy/*.example "$output/deploy/"
install -m 644 "$root/deploy/drift-bottle.tmpfiles.conf" "$output/deploy/"
install -m 644 "$root/docs/production-release-sop.md" "$root/docs/release-handoff.md" \
    "$root/docs/route-acceptance-matrix.md" "$root/docs/goal-acceptance.md" "$output/docs/"

[[ -f "$output/deploy/drift-bottle-recovered@.service" && -f "$output/scripts/notify-webhook.sh" ]] \
    || { echo "Recovery notification files missing from package" >&2; exit 1; }
grep -Fxq 'OnSuccess=drift-bottle-recovered@%n.service' "$output/deploy/drift-bottle-healthcheck.service" \
    || { echo "Packaged health recovery notification missing" >&2; exit 1; }

for unit in "$output"/deploy/*.service; do
    while IFS= read -r script; do
        [[ -f "$output/scripts/$script" ]] || { echo "Missing packaged script: $script" >&2; exit 1; }
    done < <(sed -n 's|.* /opt/drift-bottle-bot/scripts/\([^ ]*\).*|\1|p' "$unit")
done
echo "Operations files packaged and checked."
