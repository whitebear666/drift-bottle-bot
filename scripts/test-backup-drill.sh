#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p -- "$work/scripts" "$work/backups"
cp -- "$root/run-backup-drill.sh" "$work/scripts/"
cp -- "$root/prune-verified-backups.sh" "$work/scripts/"
export BACKUP_DIR="$work/backups" BACKUP_PASSPHRASE_FILE="$work/pass"
export BACKUP_REQUIRE_MOUNT=false
export DATABASE_PATH="$work/live.sqlite" KEYRING_PATH="$work/keys"
touch "$DATABASE_PATH" "$BACKUP_PASSPHRASE_FILE"
printf 'test-only\n' > "$BACKUP_PASSPHRASE_FILE"
mkdir "$KEYRING_PATH"
printf '<key>fixture</key>\n' > "$KEYRING_PATH/key-test.xml"
export ADMIN_API_DLL="$work/Api.dll"
touch "$ADMIN_API_DLL"
# The orchestration test stubs the backup stages, so sqlite3 need not be installed.
mkdir "$work/bin"
printf '#!/bin/sh\nexit 0\n' > "$work/bin/sqlite3"
chmod +x "$work/bin/sqlite3"
printf '#!/bin/sh\nexit 0\n' > "$work/bin/dotnet"
chmod +x "$work/bin/dotnet"
export PATH="$work/bin:$PATH"
export TEST_LOG="$work/log" TEST_FAIL=""
old_stamp=20000101T000000Z
touch "$BACKUP_DIR/drift-verified-$old_stamp" \
    "$BACKUP_DIR/drift-bottle-$old_stamp.sqlite.gpg" "$BACKUP_DIR/drift-bottle-$old_stamp.sqlite.gpg.sha256" \
    "$BACKUP_DIR/drift-keyring-$old_stamp.tar.gpg" "$BACKUP_DIR/drift-keyring-$old_stamp.tar.gpg.sha256"
printf '%s\n' "$old_stamp" > "$BACKUP_DIR/drift-verified-$old_stamp"
touch -d '40 days ago' "$BACKUP_DIR/drift-verified-$old_stamp"

for stage in backup-sqlite backup-keyring rehearse-restore; do
    cat > "$work/scripts/$stage.sh" <<'EOF'
#!/usr/bin/env bash
set -Eeuo pipefail
stage="$(basename -- "$0" .sh)"
[[ ! -e /proc/$$/fd/9 ]] || { echo 'Lock descriptor leaked to child' >&2; exit 1; }
printf '%s\n' "$stage" >> "$TEST_LOG"
[[ "$TEST_FAIL" != "$stage" ]] || exit 1
case "$stage" in
    backup-sqlite) file="$BACKUP_DIR/drift-bottle-$BACKUP_RUN_STAMP.sqlite.gpg"; printf 'database' > "$file"; sha256sum "$file" > "$file.sha256" ;;
    backup-keyring) file="$BACKUP_DIR/drift-keyring-$BACKUP_RUN_STAMP.tar.gpg"; printf 'keys' > "$file"; sha256sum "$file" > "$file.sha256" ;;
    rehearse-restore)
        [[ "$1" == "$BACKUP_DIR/drift-bottle-$BACKUP_RUN_STAMP.sqlite.gpg" && -f "$1" ]]
        [[ "$2" == "$BACKUP_DIR/drift-keyring-$BACKUP_RUN_STAMP.tar.gpg" && -f "$2" ]] ;;
esac
EOF
done
: > "$TEST_LOG"
if KEYRING_PATH="$work/missing" bash "$work/scripts/run-backup-drill.sh"; then
    echo "Missing key ring was accepted" >&2; exit 1
fi
[[ ! -s "$TEST_LOG" ]] || { echo "Backup started before preflight" >&2; exit 1; }
if ADMIN_API_DLL="$work/missing.dll" bash "$work/scripts/run-backup-drill.sh"; then
    echo 'Missing API verifier was accepted' >&2; exit 1
fi
mv "$KEYRING_PATH/key-test.xml" "$work/key-test.xml"
if bash "$work/scripts/run-backup-drill.sh"; then
    echo 'Empty key ring was accepted' >&2; exit 1
fi
ln -s "$work/key-test.xml" "$KEYRING_PATH/key-test.xml"
if bash "$work/scripts/run-backup-drill.sh"; then
    echo 'Linked key was accepted' >&2; exit 1
fi
rm "$KEYRING_PATH/key-test.xml"
mv "$work/key-test.xml" "$KEYRING_PATH/key-test.xml"
[[ ! -s "$TEST_LOG" ]] || { echo 'Backup started before verifier checks' >&2; exit 1; }
(
    exec 9< "$BACKUP_DIR"
    flock -n 9
    if bash "$work/scripts/run-backup-drill.sh"; then
        echo 'Concurrent backup was accepted' >&2; exit 1
    fi
    [[ ! -s "$TEST_LOG" ]] || { echo 'Concurrent backup started work' >&2; exit 1; }
)
bash "$work/scripts/run-backup-drill.sh"
[[ "$(cat "$TEST_LOG")" == $'backup-sqlite\nbackup-keyring\nrehearse-restore' ]]
[[ ! -e "$BACKUP_DIR/drift-verified-$old_stamp" ]]
touch "$BACKUP_DIR/drift-verified-$old_stamp"
printf '%s\n' "$old_stamp" > "$BACKUP_DIR/drift-verified-$old_stamp"
touch -d '40 days ago' "$BACKUP_DIR/drift-verified-$old_stamp"
for TEST_FAIL in backup-sqlite backup-keyring rehearse-restore; do
    export TEST_FAIL
    : > "$TEST_LOG"
    if bash "$work/scripts/run-backup-drill.sh"; then
        echo "Failure in $TEST_FAIL was ignored" >&2
        exit 1
    fi
    [[ "$(tail -n 1 "$TEST_LOG")" == "$TEST_FAIL" ]]
    [[ -f "$BACKUP_DIR/drift-verified-$old_stamp" ]]
done
[[ -n "$(find "$BACKUP_DIR" -maxdepth 1 -name 'drift-verified-*' ! -name "drift-verified-$old_stamp" -print -quit)" ]]
current_marker="$(find "$BACKUP_DIR" -maxdepth 1 -name 'drift-verified-*' ! -name "drift-verified-$old_stamp" -print -quit)"
current_stamp="${current_marker##*/drift-verified-}"

(
    exec 9< "$BACKUP_DIR"
    flock -n 9
    if BACKUP_RUN_STAMP="$current_stamp" bash "$work/scripts/prune-verified-backups.sh"; then
        echo 'Concurrent standalone cleanup was accepted' >&2; exit 1
    fi
    [[ -f "$BACKUP_DIR/drift-verified-$old_stamp" ]]
)

future_stamp=99990101T000000Z
printf '%s\n' "$future_stamp" > "$BACKUP_DIR/drift-verified-$future_stamp"
touch "$BACKUP_DIR/drift-bottle-$future_stamp.sqlite.gpg" "$BACKUP_DIR/drift-bottle-$future_stamp.sqlite.gpg.sha256" \
    "$BACKUP_DIR/drift-keyring-$future_stamp.tar.gpg" "$BACKUP_DIR/drift-keyring-$future_stamp.tar.gpg.sha256"
touch -d '40 days ago' "$BACKUP_DIR/drift-verified-$future_stamp"
BACKUP_RUN_STAMP="$current_stamp" bash "$work/scripts/prune-verified-backups.sh"
[[ -f "$BACKUP_DIR/drift-verified-$future_stamp" ]]
printf 'invalid-marker\n' > "$BACKUP_DIR/drift-verified-$old_stamp"
touch -d '40 days ago' "$BACKUP_DIR/drift-verified-$old_stamp"
BACKUP_RUN_STAMP="$current_stamp" bash "$work/scripts/prune-verified-backups.sh"
[[ -f "$BACKUP_DIR/drift-verified-$old_stamp" ]]
touch "$BACKUP_DIR/drift-bottle-$old_stamp.sqlite.gpg" "$BACKUP_DIR/drift-bottle-$old_stamp.sqlite.gpg.sha256" \
    "$BACKUP_DIR/drift-keyring-$old_stamp.tar.gpg" "$BACKUP_DIR/drift-keyring-$old_stamp.tar.gpg.sha256"
printf 'corrupt' >> "$BACKUP_DIR/drift-bottle-$current_stamp.sqlite.gpg"
if BACKUP_RUN_STAMP="$current_stamp" bash "$work/scripts/prune-verified-backups.sh"; then
    echo 'Corrupt current backup allowed pruning' >&2; exit 1
fi
[[ -f "$BACKUP_DIR/drift-verified-$old_stamp" ]] || { echo 'Old recovery point was removed' >&2; exit 1; }
echo "Backup drill orchestration tests passed."
