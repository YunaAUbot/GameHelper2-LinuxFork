#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
SOURCE="$ROOT/renderer-src/gamehelper2-gpu-overlay.c"
BINARY="$(mktemp /tmp/gamehelper2-gpu-heartbeat.XXXXXX)"
HEARTBEAT="$(mktemp /tmp/gamehelper2-heartbeat-file.XXXXXX)"
TOKEN=0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF
PORT=$((42000 + $$ % 18000))

cleanup() { rm -f -- "$BINARY" "$HEARTBEAT"; }
trap cleanup EXIT
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }

[[ -f "$SOURCE" ]] || fail "native GPU renderer source is missing"
command -v Xvfb >/dev/null 2>&1 || { printf 'SKIP: Xvfb is required for heartbeat lifecycle smoke\n'; exit 0; }
read -r -a cflags <<< "$(pkg-config --cflags x11 xext xrender gl)"
read -r -a libs <<< "$(pkg-config --libs x11 xext xrender gl)"
cc -Wall -Wextra -Werror -O2 "$SOURCE" "${cflags[@]}" "${libs[@]}" -lm -o "$BINARY"

# Validate the clean-cutover CLI before touching X11.
python3 - "$BINARY" "$HEARTBEAT" "$PORT" "$TOKEN" <<'PY'
import subprocess
import sys
helper, heartbeat, port, token = sys.argv[1:]
args = [helper, "0", "0", "800", "600", "0", heartbeat, port, token]
for suffix in ([], ["-1"], ["1x"], ["+1"], ["2147483648"], ["0", "extra"]):
    assert subprocess.run(args + suffix, capture_output=True).returncode == 2, suffix
owner = subprocess.Popen(["sleep", "60"])
owner.kill()
owner.wait()
assert subprocess.run(args + [str(owner.pid)], capture_output=True).returncode == 2
PY
printf '%s 0 0 0 800 600\n' "$(date +%s%3N)" > "$HEARTBEAT"

# The single-quoted body is an intentionally isolated child shell script.
# shellcheck disable=SC2016
xvfb-run -a -s '-screen 0 1280x720x24 +extension GLX +render -noreset' bash -c '
  set -euo pipefail
  helper=$1 heartbeat=$2 port=$3 token=$4
  "$helper" 0 0 800 600 30 "$heartbeat" "$port" "$token" 0 >/dev/null 2>&1 &
  pid=$!
  trap "kill $pid 2>/dev/null || true; wait $pid 2>/dev/null || true" EXIT
  for _ in {1..100}; do kill -0 "$pid" 2>/dev/null && break; sleep 0.01; done

  # Managed File.WriteAllText truncates before writing. A single read in that
  # tiny window must not classify the live owner as orphaned.
  : > "$heartbeat"
  sleep 0.2
  kill -0 "$pid" 2>/dev/null || exit 41
  printf "%s 0 0 0 800 600\n" "$(date +%s%3N)" > "$heartbeat"
  sleep 0.2
  kill -0 "$pid" 2>/dev/null || exit 42

  # A genuinely stale, well-formed heartbeat must still terminate promptly.
  printf "1 0 0 0 800 600\n" > "$heartbeat"
  for _ in {1..100}; do
    kill -0 "$pid" 2>/dev/null || { wait "$pid" 2>/dev/null || true; exit 0; }
    sleep 0.02
  done
  exit 43
' bash "$BINARY" "$HEARTBEAT" "$PORT" "$TOKEN" || fail "renderer did not tolerate a torn heartbeat and expire a stale owner"

# A suspended managed process can stop every CLR thread during an alt-tab while
# its authenticated loopback connection remains alive.  The native compositor
# must retain that live connection despite a stale file, then exit promptly once
# the connection actually closes and the owner remains stale.
printf '%s 0 0 0 800 600\n' "$(date +%s%3N)" > "$HEARTBEAT"
PORT=$((PORT + 1))
xvfb-run -a -s '-screen 0 1280x720x24 +extension GLX +render -noreset' bash -c '
  set -euo pipefail
  helper=$1 heartbeat=$2 port=$3 token=$4
  "$helper" 0 0 800 600 30 "$heartbeat" "$port" "$token" 0 >/dev/null 2>&1 &
  pid=$!
  trap "kill $pid 2>/dev/null || true; wait $pid 2>/dev/null || true" EXIT
  python3 - "$heartbeat" "$port" "$token" "$pid" <<"PY"
import os
import socket
import struct
import sys
import time

heartbeat, port, token, pid = sys.argv[1], int(sys.argv[2]), bytes.fromhex(sys.argv[3]), int(sys.argv[4])
deadline = time.time() + 5
while True:
    # Xvfb/GLX startup may take longer than the heartbeat expiry. Keep the
    # fixture owner live until authentication, just as the managed timer does.
    with open(heartbeat, "w", encoding="utf-8") as stream:
        stream.write(f"{time.time_ns() // 1_000_000} 0 0 0 800 600\n")
    try:
        client = socket.create_connection(("127.0.0.1", port), 0.2)
        break
    except OSError:
        if time.time() >= deadline:
            raise
        time.sleep(0.02)

auth = struct.pack("<I", 0x31485541) + token
client.sendall(struct.pack("<I", len(auth)) + auth)
assert client.recv(4) == struct.pack("<I", 0x31594452)
with open(heartbeat, "w", encoding="utf-8") as stream:
    stream.write("1 0 0 0 800 600\n")

time.sleep(3.5)
os.kill(pid, 0)
client.close()
time.sleep(2)
os.kill(pid, 0)
with open(heartbeat, "w", encoding="utf-8") as stream:
    stream.write("-1 0 0 0 0 0\n")
deadline = time.time() + 0.5
while time.time() < deadline:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        break
    time.sleep(0.01)
else:
    raise AssertionError("explicit stop heartbeat did not bypass reconnect grace")
PY
' bash "$BINARY" "$HEARTBEAT" "$PORT" "$TOKEN" || fail "authenticated reconnect grace did not retain the compositor"


# A launcher owner is a Linux process, independent of the authenticated client.
# Keep both client and heartbeat live while killing only our fixture owner.
PORT=$((PORT + 1))
xvfb-run -a -s '-screen 0 1280x720x24 +extension GLX +render -noreset' \
  python3 - "$BINARY" "$HEARTBEAT" "$PORT" "$TOKEN" <<'PY'
import os
import socket
import struct
import subprocess
import sys
import time

helper, heartbeat, port, token = sys.argv[1], sys.argv[2], int(sys.argv[3]), bytes.fromhex(sys.argv[4])
def beat():
    with open(heartbeat, "w", encoding="utf-8") as stream:
        stream.write(f"{time.time_ns() // 1_000_000} 0 0 0 800 600\n")
def connect():
    deadline = time.monotonic() + 5
    while True:
        try:
            client = socket.create_connection(("127.0.0.1", port), 0.2)
            break
        except OSError:
            assert overlay.poll() is None, "overlay exited with a live owner"
            if time.monotonic() >= deadline:
                raise
            beat()
            time.sleep(0.02)
    auth = struct.pack("<I", 0x31485541) + token
    client.sendall(struct.pack("<I", len(auth)) + auth)
    assert client.recv(4) == struct.pack("<I", 0x31594452)
    return client

for disconnected in (False, True):
    owner = subprocess.Popen(["sleep", "60"])
    overlay = None
    client = None
    try:
        beat()
        overlay = subprocess.Popen([helper, "0", "0", "800", "600", "0", heartbeat,
                                    str(port), token.hex(), str(owner.pid)])
        # A hostile unauthenticated shutdown packet cannot kill either process.
        deadline = time.monotonic() + 5
        while True:
            try:
                hostile = socket.create_connection(("127.0.0.1", port), 0.2)
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                beat()
                time.sleep(0.02)
        with hostile:
            hostile.sendall(struct.pack("<II", 4, 0x31545845))
        client = connect()
        assert owner.poll() is None
        # Simulate a suspended managed heartbeat with a still-live owner/client.
        with open(heartbeat, "w", encoding="utf-8") as stream:
            stream.write("1 0 0 0 800 600\n")
        time.sleep(3.5)
        assert overlay.poll() is None, "live owner/client was classified as orphaned"
        if disconnected:
            client.close()
            client = None
            time.sleep(0.2)
        beat()
        owner.kill()
        owner.wait(timeout=1)
        deadline = time.monotonic() + 1.5
        while overlay.poll() is None and time.monotonic() < deadline:
            beat()
            time.sleep(0.01)
        assert overlay.poll() == 0, "owner death did not bypass client/reconnect grace"
    finally:
        if client is not None:
            client.close()
        if overlay is not None and overlay.poll() is None:
            overlay.kill()
            overlay.wait()
        if owner.poll() is None:
            owner.kill()
            owner.wait()
    port += 1
PY

printf 'PASS: torn heartbeat, authenticated reconnect, explicit stop, and Linux owner death lifecycle\n'
