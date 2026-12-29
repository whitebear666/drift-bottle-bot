#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p -- "$work/bin" "$work/data" "$work/backup"
cat > "$work/bin/curl" <<'EOF'
#!/usr/bin/env bash
printf '200'
EOF
cat > "$work/bin/df" <<'EOF'
#!/usr/bin/env bash
printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\n'
printf 'test 100 20 80 %s%% /test\n' "${TEST_DISK_USAGE:-20}"
EOF
cat > "$work/bin/mountpoint" <<'EOF'
#!/usr/bin/env bash
[[ "${TEST_MOUNTED:-true}" == true ]]
EOF
cat > "$work/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
case "$2" in
    --property=ActiveState) printf '%s\n' "${TEST_SERVICE_STATE:-active}" ;;
    --property=NRestarts) printf '%s\n' "${TEST_RESTARTS:-0}" ;;
    *) exit 1 ;;
esac
EOF
chmod +x -- "$work/bin/"*
export PATH="$work/bin:$PATH" HEALTH_DATA_PATH="$work/data" HEALTH_BACKUP_PATH="$work/backup"
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
db="$work/backup/drift-bottle-$stamp.sqlite.gpg"
keys="$work/backup/drift-keyring-$stamp.tar.gpg"
marker="$work/backup/drift-verified-$stamp"
for file in "$db" "$keys" "$marker"; do
    printf 'test' > "$file"
done
sha256sum -- "$db" > "$db.sha256"
sha256sum -- "$keys" > "$keys.sha256"
printf '%s\n' "$stamp" > "$marker"
bash "$root/scripts/health-check.sh"
if TEST_SERVICE_STATE=inactive bash "$root/scripts/health-check.sh"; then
    echo "Inactive service was accepted" >&2; exit 1
fi
if TEST_SERVICE_STATE=unknown bash "$root/scripts/health-check.sh"; then
    echo "Unknown service state was accepted" >&2; exit 1
fi
if TEST_RESTARTS=5 bash "$root/scripts/health-check.sh"; then
    echo "Restart threshold was not enforced" >&2; exit 1
fi
if TEST_RESTARTS=unknown bash "$root/scripts/health-check.sh"; then
    echo "Unavailable restart count was accepted" >&2; exit 1
fi
mkdir -m 700 -- "$work/cache"
real_sha="$(command -v sha256sum)"
export REAL_SHA="$real_sha" HASH_LOG="$work/hash-log" HEALTH_CHECKSUM_CACHE_DIR="$work/cache"
cat > "$work/bin/sha256sum" <<'EOF'
#!/usr/bin/env bash
printf 'hash\n' >> "$HASH_LOG"
exec "$REAL_SHA" "$@"
EOF
chmod +x -- "$work/bin/sha256sum"
bash "$root/scripts/health-check.sh"
[[ "$(wc -l < "$HASH_LOG")" == 2 ]] || { echo "Initial checksums not computed" >&2; exit 1; }
bash "$root/scripts/health-check.sh"
[[ "$(wc -l < "$HASH_LOG")" == 2 ]] || { echo "Unchanged backups were rehashed" >&2; exit 1; }
chmod 755 -- "$work/cache"
bash "$root/scripts/health-check.sh"
[[ "$(wc -l < "$HASH_LOG")" == 4 ]] || { echo "Insecure cache was trusted" >&2; exit 1; }
chmod 700 -- "$work/cache"
printf 'corrupted' >> "$db"
if bash "$root/scripts/health-check.sh"; then
    echo "Corrupted database backup was accepted" >&2; exit 1
fi
[[ "$(wc -l < "$HASH_LOG")" == 5 ]] || { echo "Changed backup was not rehashed" >&2; exit 1; }
unset HEALTH_CHECKSUM_CACHE_DIR
printf 'test' > "$db"
printf 'corrupted' >> "$keys"
if bash "$root/scripts/health-check.sh"; then
    echo "Corrupted key ring backup was accepted" >&2; exit 1
fi
printf 'test' > "$keys"
previous="$(date -u -d '5 minutes ago' +%Y%m%dT%H%M%SZ)"
cp -- "$db" "$work/backup/drift-bottle-$previous.sqlite.gpg"
cp -- "$keys" "$work/backup/drift-keyring-$previous.tar.gpg"
(cd -- "$work/backup"; sha256sum "drift-bottle-$previous.sqlite.gpg" > "drift-bottle-$previous.sqlite.gpg.sha256";
    sha256sum "drift-keyring-$previous.tar.gpg" > "drift-keyring-$previous.tar.gpg.sha256")
printf '%s\n' "$previous" > "$work/backup/drift-verified-$previous"
printf 'corrupted' >> "$db"
if bash "$root/scripts/health-check.sh"; then
    echo "Older valid batch masked a damaged latest batch" >&2; exit 1
fi
printf 'test' > "$db"
rm -- "$work/backup/drift-verified-$previous"
printf 'wrong-batch\n' > "$marker"
if bash "$root/scripts/health-check.sh"; then
    echo "Mismatched verification marker was accepted" >&2; exit 1
fi
printf '%s\n' "$stamp" > "$marker"
old_stamp="$(date -u -d '40 days ago' +%Y%m%dT%H%M%SZ)"
for suffix in sqlite.gpg sqlite.gpg.sha256; do cp "$db" "$work/backup/drift-bottle-$old_stamp.$suffix"; done
for suffix in tar.gpg tar.gpg.sha256; do cp "$keys" "$work/backup/drift-keyring-$old_stamp.$suffix"; done
printf '%s\n' "$old_stamp" > "$work/backup/drift-verified-$old_stamp"
mv "$marker" "$work/valid-marker"
if bash "$root/scripts/health-check.sh"; then
    echo "Copied stale batch was accepted" >&2; exit 1
fi
mv "$work/valid-marker" "$marker"
for invalid_stamp in "$(date -u -d '2 days' +%Y%m%dT%H%M%SZ)" 20261399T999999Z; do
    for file in "drift-bottle-$invalid_stamp.sqlite.gpg" "drift-bottle-$invalid_stamp.sqlite.gpg.sha256" \
        "drift-keyring-$invalid_stamp.tar.gpg" "drift-keyring-$invalid_stamp.tar.gpg.sha256"; do
        printf 'test' > "$work/backup/$file"
    done
    printf '%s\n' "$invalid_stamp" > "$work/backup/drift-verified-$invalid_stamp"
    mv "$marker" "$work/valid-marker"
    if bash "$root/scripts/health-check.sh"; then
        echo "Invalid or future batch was accepted" >&2; exit 1
    fi
    mv "$work/valid-marker" "$marker"
    rm -- "$work/backup/drift-verified-$invalid_stamp" \
        "$work/backup/drift-bottle-$invalid_stamp.sqlite.gpg" "$work/backup/drift-bottle-$invalid_stamp.sqlite.gpg.sha256" \
        "$work/backup/drift-keyring-$invalid_stamp.tar.gpg" "$work/backup/drift-keyring-$invalid_stamp.tar.gpg.sha256"
done
touch -d '2 days ago' "$marker"
if bash "$root/scripts/health-check.sh"; then
    echo "Stale key ring backup was accepted" >&2
    exit 1
fi
touch -d '1 day' "$marker"
if bash "$root/scripts/health-check.sh"; then
    echo "Future-dated backup was accepted" >&2
    exit 1
fi
touch "$marker"
rm -- "$db.sha256"
if bash "$root/scripts/health-check.sh"; then
    echo "Backup without checksum was accepted" >&2
    exit 1
fi
sha256sum -- "$db" > "$db.sha256"
rm -- "$marker"
if bash "$root/scripts/health-check.sh"; then
    echo "Unverified backup pair was accepted" >&2
    exit 1
fi
printf 'verified' > "$marker"
if TEST_DISK_USAGE=85 bash "$root/scripts/health-check.sh"; then
    echo "High disk usage was accepted" >&2
    exit 1
fi
if TEST_MOUNTED=false bash "$root/scripts/health-check.sh"; then
    echo "Unmounted backup path was accepted" >&2
    exit 1
fi
if HEALTH_MAX_DISK_USED_PERCENT=invalid bash "$root/scripts/health-check.sh"; then
    echo "Invalid disk threshold was accepted" >&2
    exit 1
fi
echo "Health-check gate tests passed."
