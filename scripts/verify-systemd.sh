#!/usr/bin/env bash
set -Eeuo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
command -v systemd-analyze >/dev/null || { echo "systemd-analyze required" >&2; exit 2; }
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
units=()
dotnet_path="${DOTNET_EXECUTABLE:-$(command -v dotnet || true)}"
[[ "$dotnet_path" == /* && -x "$dotnet_path" ]] || { echo "Native dotnet executable required" >&2; exit 2; }
tmpfiles="$root/deploy/drift-bottle.tmpfiles.conf"
for rule in \
    'd /var/lib/drift-bottle 2770 root drift-bottle -' \
    'f /var/lib/drift-bottle/drift-bottle.db 0660 drift-bottle-api drift-bottle -' \
    'z /var/lib/drift-bottle/drift-bottle.db-wal 0660 - drift-bottle -' \
    'z /var/lib/drift-bottle/drift-bottle.db-shm 0660 - drift-bottle -' \
    'd /var/lib/drift-bottle-admin 0700 drift-bottle-api drift-bottle -' \
    'd /var/lib/drift-bottle-admin/keyring 0700 drift-bottle-api drift-bottle -'; do
    grep -Fxq "$rule" "$tmpfiles" || { echo "Missing tmpfiles permission rule: $rule" >&2; exit 1; }
done
for file in "$root"/deploy/*.service "$root"/deploy/*.timer; do
    name="${file##*/}"
    install -m 644 -- "$file" "$work/$name"
    case "$name" in
        drift-bottle-api.service|drift-bottle-bot.service|drift-bottle-backup.service|drift-bottle-healthcheck.service)
            # systemd accepts unknown keys with a warning; require the alert in Unit.
            awk '
                /^\[/ { section=$0 }
                section=="[Unit]" && $0=="OnFailure=drift-bottle-alert@%n.service" { found=1 }
                END { exit !found }
            ' "$work/$name" || { echo "Missing Unit OnFailure in $name" >&2; exit 1; }
            ;;
    esac
    # Verify executable availability without requiring the production install path in CI.
    if [[ "$name" == drift-bottle-api.service || "$name" == drift-bottle-bot.service ]]; then
        sed -i "s|^ExecStart=/usr/bin/dotnet |ExecStart=$dotnet_path |" "$work/$name"
    fi
    units+=("$work/$name")
done
for unit in drift-bottle-healthcheck.service drift-bottle-backup.service; do
    awk '
        /^\[/ { section=$0 }
        section=="[Unit]" && $0=="OnSuccess=drift-bottle-recovered@%n.service" { found=1 }
        END { exit !found }
    ' "$work/$unit" || { echo "Missing recovery notification in $unit" >&2; exit 1; }
done
[[ -f "$work/drift-bottle-recovered@.service" ]] || { echo "Missing recovery notification unit" >&2; exit 1; }
for unit in drift-bottle-backup.service drift-bottle-healthcheck.service; do
    grep -Eq '^TimeoutStartSec=[1-9][0-9]*(s|min|h)$' "$work/$unit" &&
        grep -Eq '^TimeoutStopSec=[1-9][0-9]*(s|min|h)$' "$work/$unit" \
        || { echo "Missing bounded timeout in $unit" >&2; exit 1; }
done
for spec in 'drift-bottle-api.service:drift-bottle-api' 'drift-bottle-bot.service:drift-bottle' 'drift-bottle-backup.service:drift-bottle-api'; do
    unit="${spec%%:*}"
    user="${spec#*:}"
    grep -Fxq "User=$user" "$work/$unit" || { echo "Unexpected service user in $unit" >&2; exit 1; }
done
for unit in drift-bottle-api.service drift-bottle-bot.service; do
    grep -Fxq 'UMask=0007' "$work/$unit" || { echo "Shared database umask missing in $unit" >&2; exit 1; }
    for setting in MemoryHigh MemoryMax TasksMax; do
        grep -Eq "^${setting}=[1-9][0-9]*[MKG]?$" "$work/$unit" \
            || { echo "Missing or invalid $setting in $unit" >&2; exit 1; }
    done
done
if ! systemd-analyze verify "${units[@]}" >"$work/verify.log" 2>&1; then
    cat "$work/verify.log" >&2
    exit 1
fi
# Ignore diagnostics from distribution-provided units, not our staged units.
grep -v -E '^/(usr/)?lib/systemd/system/' "$work/verify.log" > "$work/verify.filtered" || true
if [[ -s "$work/verify.filtered" ]]; then
    cat "$work/verify.filtered" >&2
    exit 1
fi
echo "Systemd unit verification passed."
