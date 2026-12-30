#!/usr/bin/env bash
set -Eeuo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
for tool in nginx openssl python3 curl; do
    command -v "$tool" >/dev/null || { echo "$tool required" >&2; exit 2; }
done
work="$(mktemp -d)"
backend_pid=""
nginx_pid=""
cleanup() {
    local status=$?
    if (( status != 0 )) && [[ -f "$work/error.log" ]]; then
        echo "Nginx error log:" >&2
        cat "$work/error.log" >&2
    fi
    if [[ -n "$nginx_pid" ]]; then kill "$nginx_pid" 2>/dev/null || true; wait "$nginx_pid" 2>/dev/null || true; fi
    if [[ -n "$backend_pid" ]]; then kill "$backend_pid" 2>/dev/null || true; wait "$backend_pid" 2>/dev/null || true; fi
    rm -rf -- "$work"
}
trap cleanup EXIT

# Bind temporary ports on loopback only; never use production certificates.
read -r http_port https_port backend_port < <(python3 - <<'PY'
import socket
sockets = [socket.socket() for _ in range(3)]
for sock in sockets:
    sock.bind(("127.0.0.1", 0))
print(*(sock.getsockname()[1] for sock in sockets))
PY
)
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=admin.example.invalid \
    -keyout "$work/key.pem" -out "$work/cert.pem" >/dev/null 2>&1
for name in admin participant; do
    sed -E \
        -e "s|listen 80;|listen 127.0.0.1:$http_port;|" \
        -e "s|listen 443 ssl( http2)?;|listen 127.0.0.1:$https_port ssl;|" \
        -e "s|/etc/letsencrypt/live/[^;]+/fullchain.pem|$work/cert.pem|" \
        -e "s|/etc/letsencrypt/live/[^;]+/privkey.pem|$work/key.pem|" \
        -e "s|127.0.0.1:5080|127.0.0.1:$backend_port|g" \
        -e 's|allow 198.51.100.10/32;|allow 127.0.0.1/32;|' \
        "$root/deploy/drift-bottle-$name.nginx.example" > "$work/$name.conf"
done
cat > "$work/nginx.conf" <<EOF
pid $work/nginx.pid;
error_log $work/error.log;
events { worker_connections 64; }
http {
    access_log off;
    client_body_temp_path $work/client-body;
    proxy_temp_path $work/proxy;
    fastcgi_temp_path $work/fastcgi;
    uwsgi_temp_path $work/uwsgi;
    scgi_temp_path $work/scgi;
    include $work/admin.conf;
    include $work/participant.conf;
}
EOF
python3 - "$backend_port" <<'PY' &
from http.server import BaseHTTPRequestHandler, HTTPServer
import sys
class Handler(BaseHTTPRequestHandler):
    def respond(self):
        self.send_response(200)
        self.end_headers()
        self.wfile.write((self.command + " " + self.path + " " +
                          self.headers.get("X-Forwarded-Proto", "")).encode())
    do_GET = do_POST = respond
    def log_message(self, *args):
        pass
HTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
PY
backend_pid=$!
nginx -t -e stderr -p "$work/" -c "$work/nginx.conf"
nginx -e stderr -p "$work/" -c "$work/nginx.conf" -g 'daemon off;' &
nginx_pid=$!
admin="https://admin.example.invalid:$https_port"
portal="https://exchange.example.com:$https_port"
request() {
    local host="$1" url="$2"; shift 2
    curl --noproxy '*' --silent --show-error --insecure --max-time 3 \
        --resolve "$host:$https_port:127.0.0.1" "$@" "$url"
}
# Wait for the backend separately: a running nginx can still return 502.
ready=false
for _ in {1..50}; do
    if curl --noproxy '*' --fail --silent --max-time 1 "http://127.0.0.1:$backend_port/ready" >/dev/null 2>&1; then
        ready=true; break
    fi
    if ! kill -0 "$backend_pid" 2>/dev/null; then break; fi
    sleep 0.1
done
[[ "$ready" == true ]] || { echo "Backend failed to become ready" >&2; exit 1; }
ready=false
for _ in {1..50}; do
    if actual=$(request admin.example.invalid "$admin/admin" --fail 2>/dev/null) && [[ "$actual" == "GET /admin https" ]]; then
        ready=true; break
    fi
    if ! kill -0 "$nginx_pid" 2>/dev/null; then break; fi
    sleep 0.1
done
[[ "$ready" == true ]] || { printf 'Nginx readiness failed; last response: <%s>\n' "${actual:-}" >&2; exit 1; }
assert_request() {
    local expected="$1" actual status; shift
    if actual=$(request "$@"); then status=0; else status=$?; fi
    if (( status != 0 )) || [[ "$actual" != "$expected" ]]; then
        printf 'Request failed: %s %s\nExpected: <%s>\nActual: <%s> (curl exit %s)\n' \
            "$1" "$2" "$expected" "$actual" "$status" >&2
        exit 1
    fi
}
assert_request "GET /admin https" admin.example.invalid "$admin/admin"
assert_request "403" admin.example.invalid "$admin/admin" --interface 127.0.0.2 --write-out '%{http_code}' --output /dev/null
assert_request "GET /exchange https" exchange.example.com "$portal/exchange"
photo="/exchange/photo/12345678-1234-1234-1234-123456789abc"
assert_request "POST $photo https" exchange.example.com "$portal$photo" --request POST
assert_request "403" exchange.example.com "$portal$photo" --write-out '%{http_code}' --output /dev/null
assert_request "404" exchange.example.com "$portal/admin" --write-out '%{http_code}' --output /dev/null
assert_request "404" admin.example.invalid "$admin/health/ready" --write-out '%{http_code}' --output /dev/null
echo "Nginx TLS routing and isolation smoke passed."
