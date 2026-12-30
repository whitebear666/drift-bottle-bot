"""Scan reachable Git blobs and working files; never print matched values."""
import re
import subprocess
from pathlib import Path


def git(*args):
    return subprocess.check_output(["git", *args])


PATTERNS = {
    "telegram-token": re.compile(rb"\b\d{8,12}:[A-Za-z0-9_-]{35}\b"),
    "github-token": re.compile(rb"\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b"),
    "openai-key": re.compile(rb"\bsk-(?:proj-)?[A-Za-z0-9_-]{32,}\b"),
    "aws-key": re.compile(rb"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b"),
    "private-key": re.compile(rb"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----"),
    "credential-assignment": re.compile(
        rb'''(?im)["']?(?:bot.?token|api.?key|password|passwd|client.?secret)["']?\s*[:=]\s*["']([^"'\r\n]{12,})["']'''
    ),
}
PLACEHOLDER = re.compile(rb"(?i)(?:example|placeholder|your-|test|temporary|change.?me|use-a-|<|\$|\{|\[)")


def scan(data, location):
    found = False
    for kind, pattern in PATTERNS.items():
        for match in pattern.finditer(data):
            if kind == "credential-assignment" and PLACEHOLDER.search(match.group(1)):
                continue
            line = data.count(b"\n", 0, match.start()) + 1
            print(f"{location}:{line}: {kind} (value redacted)")
            found = True
    return found


def main():
    found = False
    objects = git("rev-list", "--objects", "--all").splitlines()
    with subprocess.Popen(["git", "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        for entry in objects:
            oid, _, path = entry.partition(b" ")
            if not path:
                continue
            proc.stdin.write(oid + b"\n")
            proc.stdin.flush()
            header = proc.stdout.readline().split()
            if len(header) != 3:
                raise RuntimeError("Unexpected git object header")
            data = proc.stdout.read(int(header[2]))
            proc.stdout.read(1)
            if header[1] == b"blob" and b"\0" not in data:
                found |= scan(data, f"git:{oid.decode()}:{path.decode(errors='replace')}")
        proc.stdin.close()
        if proc.wait() != 0:
            raise RuntimeError("git cat-file failed")
    for name in git("ls-files", "-z", "--cached", "--others", "--exclude-standard").split(b"\0"):
        if not name:
            continue
        path = Path(name.decode(errors="surrogateescape"))
        if path.is_file():
            data = path.read_bytes()
            if b"\0" not in data:
                found |= scan(data, f"worktree:{path}")
    print("Potential credentials require review." if found else "No matching credentials found in reachable history or working files.")
    return int(found)


if __name__ == "__main__":
    raise SystemExit(main())
