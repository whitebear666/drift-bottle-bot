#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

if [[ $# -lt 1 || $# -gt 2 || ( $# -eq 2 && "$2" != recovered ) ]]; then
    echo "Usage: $0 SYSTEMD_UNIT [recovered]" >&2
    exit 2
fi
unit="$1"
mode="${2:-failed}"
state_dir="${ALERT_STATE_DIR:-/var/lib/drift-bottle-alert}"
mkdir -p -- "$state_dir"
key="$(printf '%s' "$unit" | sha256sum | cut -d' ' -f1)"
state_file="$state_dir/$key"
exec 9>"$state_dir/$key.lock"
flock -x 9
now="$(date +%s)"
if [[ "$mode" == recovered && ! -f "$state_file" ]]; then
    echo "No delivered failure alert to resolve for $unit"
    exit 0
fi
if [[ -z "${ALERT_WEBHOOK_URL:-}" ]]; then
    echo "ALERT_WEBHOOK_URL is not configured; external alert was not delivered" >&2
    exit 2
fi
if [[ "$ALERT_WEBHOOK_URL" != https://* ]]; then
    echo "ALERT_WEBHOOK_URL must use HTTPS" >&2
    exit 2
fi
if [[ "$mode" == failed && -f "$state_file" ]]; then
    last="$(cat -- "$state_file")"
    if [[ "$last" =~ ^[0-9]{1,12}$ ]] && (( 10#$last <= now && now - 10#$last < 900 )); then
        echo "Failure alert throttled for $unit"
        exit 0
    fi
fi

host="$(hostname -f 2>/dev/null || hostname)"
payload="$(python3 -c 'import json,sys; print(json.dumps({"text": f"Drift Bottle alert: {sys.argv[1]} {sys.argv[4]} on {sys.argv[2]} at {sys.argv[3]} UTC"}))' "$unit" "$host" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$mode")"
if ! python3 -c '
import os,sys,urllib.request,urllib.parse
url = os.environ["ALERT_WEBHOOK_URL"]
parsed = urllib.parse.urlsplit(url)
host = (parsed.hostname or "").lower().rstrip(".")
reserved = ("example.com", "example.org", "example.net", "example", "invalid")
if (parsed.scheme != "https" or not host or parsed.username or parsed.password or parsed.fragment
        or any(host == suffix or host.endswith("." + suffix) for suffix in reserved)):
    print("Invalid HTTPS webhook URL", file=sys.stderr)
    raise SystemExit(1)
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None
opener = urllib.request.build_opener(NoRedirect())
request = urllib.request.Request(url, data=sys.stdin.buffer.read(), headers={"Content-Type":"application/json"}, method="POST")
try:
    with opener.open(request, timeout=10) as response:
        if not 200 <= response.status < 300:
            raise RuntimeError("unexpected HTTP status")
except Exception as error:
    print("Webhook delivery failed (" + type(error).__name__ + ")", file=sys.stderr)
    raise SystemExit(1)
' <<<"$payload"; then
    exit 1
fi
if [[ "$mode" == recovered ]]; then
    rm -f -- "$state_file"
else
    printf '%s\n' "$now" > "$state_file.tmp"
    mv -f -- "$state_file.tmp" "$state_file"
fi
echo "$mode alert delivered for $unit"
