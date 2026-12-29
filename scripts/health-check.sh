#!/usr/bin/env bash
set -Eeuo pipefail

api_url="${API_HEALTH_URL:-http://127.0.0.1:5080/health/ready}"
bot_url="${BOT_HEALTH_URL:-http://127.0.0.1:5061/health/ready}"
result=0
data_path="${HEALTH_DATA_PATH:-/var/lib/drift-bottle}"
backup_path="${HEALTH_BACKUP_PATH:-/mnt/offsite/drift-bottle}"
max_used="${HEALTH_MAX_DISK_USED_PERCENT:-85}"
backup_max_age_hours="${HEALTH_BACKUP_MAX_AGE_HOURS:-30}"
max_restarts="${HEALTH_MAX_SERVICE_RESTARTS:-5}"
checksum_cache_dir="${HEALTH_CHECKSUM_CACHE_DIR:-}"

if [[ ! "$max_used" =~ ^[0-9]{1,2}$ ]] || (( 10#$max_used < 1 || 10#$max_used > 99 )); then
    echo "HEALTH_MAX_DISK_USED_PERCENT must be between 1 and 99" >&2
    exit 2
fi
if [[ ! "$backup_max_age_hours" =~ ^[0-9]{1,3}$ ]] || (( 10#$backup_max_age_hours < 1 )); then
    echo "HEALTH_BACKUP_MAX_AGE_HOURS must be between 1 and 999" >&2
    exit 2
fi
if [[ ! "$max_restarts" =~ ^[0-9]{1,3}$ ]] || (( 10#$max_restarts < 1 )); then
    echo "HEALTH_MAX_SERVICE_RESTARTS must be between 1 and 999" >&2
    exit 2
fi

check_service() {
    local unit="$1" count state
    if ! state="$(systemctl show --property=ActiveState --value -- "$unit")" || [[ "$state" != active ]]; then
        echo "$unit is not active or its state is unavailable" >&2
        return 1
    fi
    if ! count="$(systemctl show --property=NRestarts --value -- "$unit")" || [[ ! "$count" =~ ^[0-9]{1,9}$ ]]; then
        echo "$unit restart count unavailable" >&2
        return 1
    fi
    if (( 10#$count >= 10#$max_restarts )); then
        echo "$unit restart count $count exceeds threshold; inspect service logs" >&2
        return 1
    fi
    printf '%s automatic restarts %s\n' "$unit" "$count"
}

check_disk() {
    local label="$1" path="$2" usage
    if [[ ! -d "$path" ]] || ! usage="$(LC_ALL=C df -P -- "$path" | awk 'NR==2 {gsub(/%/,"",$5); print $5}')"; then
        echo "$label disk usage unavailable" >&2
        return 1
    fi
    if [[ ! "$usage" =~ ^[0-9]{1,3}$ ]] || (( 10#$usage >= 10#$max_used )); then
        echo "$label disk usage exceeds threshold or is invalid" >&2
        return 1
    fi
    printf '%s disk usage %s%%\n' "$label" "$usage"
}

check_backup_freshness() {
    local marker stamp db keys modified now file recorded stamp_time expected actual latest=""
    now="$(date +%s)"
    while IFS= read -r -d '' marker; do
        stamp="${marker##*/drift-verified-}"
        [[ "$stamp" =~ ^[0-9]{8}T[0-9]{6}Z$ && ! -L "$marker" ]] || continue
        [[ "$stamp" > "$latest" ]] && latest="$stamp"
    done < <(find "$backup_path" -maxdepth 1 -type f -name 'drift-verified-*' -print0)
    # A damaged newest batch must not be masked by an older healthy one.
    [[ -n "$latest" ]] || { echo "No verified backup batch" >&2; return 1; }
    stamp="$latest"
    marker="$backup_path/drift-verified-$stamp"
    IFS= read -r recorded < "$marker" && [[ "$recorded" == "$stamp" ]] || { echo "Latest backup marker is invalid" >&2; return 1; }
    stamp_time="$(date -u -d "${stamp:0:4}-${stamp:4:2}-${stamp:6:2} ${stamp:9:2}:${stamp:11:2}:${stamp:13:2} UTC" +%s 2>/dev/null)" || { echo "Latest backup timestamp is invalid" >&2; return 1; }
    (( stamp_time <= now && now - stamp_time <= 10#$backup_max_age_hours * 3600 )) || { echo "Latest backup is stale or future-dated" >&2; return 1; }
    db="$backup_path/drift-bottle-$stamp.sqlite.gpg"
    keys="$backup_path/drift-keyring-$stamp.tar.gpg"
    for file in "$db" "$db.sha256" "$keys" "$keys.sha256"; do
        [[ -f "$file" && ! -L "$file" && -s "$file" ]] || { echo "Latest backup file missing or unsafe: ${file##*/}" >&2; return 1; }
    done
    for file in "$db" "$keys"; do
        expected="$(awk 'NR==1 {print $1; exit}' "$file.sha256")"
        [[ "$expected" =~ ^[[:xdigit:]]{64}$ ]] || { echo "Invalid backup checksum: ${file##*/}" >&2; return 1; }
        actual="$(backup_checksum "$file")" || { echo "Cannot hash backup: ${file##*/}" >&2; return 1; }
        [[ "$actual" == "$expected" ]] || { echo "Latest backup checksum mismatch" >&2; return 1; }
    done
    modified="$(stat -c %Y -- "$marker")" || return 1
    (( modified <= now && now - modified <= 10#$backup_max_age_hours * 3600 )) || { echo "Latest backup marker is stale or future-dated" >&2; return 1; }
    echo "Verified backup pair is recent: $stamp"
}

# Cache only when explicitly configured with a private service-owned directory.
# Include nanosecond timestamps and inode identity to invalidate replaced files.
backup_checksum() {
    local file="$1" signature cache saved digest tmp
    if [[ -z "$checksum_cache_dir" || ! -d "$checksum_cache_dir" || -L "$checksum_cache_dir" ]] ||
       [[ "$(stat -c '%u:%a' -- "$checksum_cache_dir")" != "$(id -u):700" ]]; then
        sha256sum -- "$file" | awk '{print $1}'
        return
    fi
    signature="$(stat -c '%d:%i:%s:%y:%z' -- "$file")" || return 1
    case "${file##*/}" in
        drift-bottle-*) cache="$checksum_cache_dir/database.sha256-cache" ;;
        drift-keyring-*) cache="$checksum_cache_dir/keyring.sha256-cache" ;;
        *) return 1 ;;
    esac
    if [[ -f "$cache" && ! -L "$cache" ]]; then
        IFS= read -r saved < "$cache" || saved=""
        if [[ "$saved" == "$signature" ]]; then
            digest="$(sed -n '2p' -- "$cache")"
            if [[ "$digest" =~ ^[[:xdigit:]]{64}$ ]]; then printf '%s\n' "$digest"; return 0; fi
        fi
    fi
    digest="$(sha256sum -- "$file" | awk '{print $1}')" || return 1
    # Do not cache a file modified while it was being read.
    [[ "$signature" == "$(stat -c '%d:%i:%s:%y:%z' -- "$file")" ]] || return 1
    if tmp="$(mktemp "$checksum_cache_dir/.checksum.XXXXXX")"; then
        if printf '%s\n%s\n' "$signature" "$digest" > "$tmp"; then
            mv -fT -- "$tmp" "$cache" || rm -f -- "$tmp"
        else
            rm -f -- "$tmp"
        fi
    fi
    printf '%s\n' "$digest"
}

probe() {
    local service="$1" url="$2" status
    if ! status="$(curl --silent --show-error --max-time 5 --output /dev/null --write-out '%{http_code}' "$url")"; then
        printf '%s health request failed\n' "$service" >&2
        return 1
    fi
    if [[ "$status" != 200 ]]; then
        printf '%s health returned HTTP %s\n' "$service" "$status" >&2
        return 1
    fi
    printf '%s ready\n' "$service"
}

probe api "$api_url" || result=1
probe bot "$bot_url" || result=1
check_service drift-bottle-api.service || result=1
check_service drift-bottle-bot.service || result=1
check_disk data "$data_path" || result=1
if ! mountpoint -q -- "$backup_path"; then
    echo "backup path is not a mounted filesystem" >&2
    result=1
else
    check_disk backup "$backup_path" || result=1
    check_backup_freshness || result=1
fi
exit "$result"
