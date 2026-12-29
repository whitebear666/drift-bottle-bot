#!/usr/bin/env python3
import http.server
import os
import pathlib
import shutil
import ssl
import subprocess
import tempfile
import threading


def main():
    script = pathlib.Path(__file__).resolve().with_name("notify-webhook.sh")
    bash = shutil.which("bash")
    if not bash:
        raise RuntimeError("Bash is required")
    received = []

    class LeakHandler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            received.append("leaked:" + self.path)
            self.send_response(200)
            self.end_headers()

        do_POST = do_GET

        def log_message(self, *args):
            pass

    class Handler(http.server.BaseHTTPRequestHandler):
        def do_POST(self):
            received.append(self.path)
            body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
            if self.path == "/recover":
                import json
                assert "recovered" in json.loads(body)["text"]
            if self.path == "/redirect":
                self.send_response(302)
                self.send_header("Location", f"http://127.0.0.1:{leak.server_port}/leak")
            elif self.path == "/fail":
                self.send_response(503)
            else:
                self.send_response(204)
            self.end_headers()

        def do_GET(self):
            received.append(self.path)
            self.send_response(200)
            self.end_headers()

        def log_message(self, *args):
            pass

    with tempfile.TemporaryDirectory() as tmp:
        cert = os.path.join(tmp, "cert.pem")
        key = os.path.join(tmp, "key.pem")
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
             "-keyout", key, "-out", cert, "-days", "1", "-subj", "/CN=localhost",
             "-addext", "subjectAltName=DNS:localhost"],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        leak = http.server.ThreadingHTTPServer(("127.0.0.1", 0), LeakHandler)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(cert, key)
        server.socket = context.wrap_socket(server.socket, server_side=True)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        leak_thread = threading.Thread(target=leak.serve_forever, daemon=True)
        leak_thread.start()
        try:
            env = dict(os.environ, SSL_CERT_FILE=cert, NO_PROXY="localhost,127.0.0.1",
                       ALERT_STATE_DIR=os.path.join(tmp, "state"))
            missing_env = dict(env)
            missing_env.pop("ALERT_WEBHOOK_URL", None)
            missing = subprocess.run([bash, "./notify-webhook.sh", "test.service"],
                                     cwd=script.parent, env=missing_env, capture_output=True,
                                     text=True, timeout=20)
            assert missing.returncode != 0 and "not configured" in missing.stderr
            for url in ("http://localhost/notify", "https://replace-with-alert-receiver.example/notify",
                        "https://example.com/notify", "https://user@localhost/notify", "https://localhost/notify#fragment"):
                invalid = subprocess.run([bash, "./notify-webhook.sh", "test.service"], cwd=script.parent,
                                         env=dict(env, ALERT_WEBHOOK_URL=url), capture_output=True,
                                         text=True, timeout=20)
                assert invalid.returncode != 0
            assert not received
            base = f"https://localhost:{server.server_port}"
            def run(path, recovered=False):
                return subprocess.run(
                    [bash, "./notify-webhook.sh", "test.service"] + (["recovered"] if recovered else []), cwd=script.parent,
                    env=dict(env, ALERT_WEBHOOK_URL=base + path),
                    capture_output=True, text=True, timeout=20,
                )
            redirect = run("/redirect")
            assert redirect.returncode != 0
            assert received == ["/redirect"], (received, redirect.stderr)
            success = run("/ok")
            assert success.returncode == 0, success.stderr
            assert run("/ok").returncode == 0
            assert received == ["/redirect", "/ok"], received
            assert run("/fail", recovered=True).returncode != 0
            assert run("/recover", recovered=True).returncode == 0
            assert run("/recover", recovered=True).returncode == 0
            assert run("/ok").returncode == 0
            assert received == ["/redirect", "/ok", "/fail", "/recover", "/ok"], received
        finally:
            server.shutdown()
            server.server_close()
            thread.join()
            leak.shutdown()
            leak.server_close()
            leak_thread.join()
    print("Webhook HTTPS, redirect rejection and throttling tests passed.")


if __name__ == "__main__":
    main()
