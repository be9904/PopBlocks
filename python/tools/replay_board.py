"""replay_board.py
Plays a scenario file over UDP exactly like the real board, so Unity's BlockBoardReceiver
(with Use Network on) receives it as if a board were connected. Works on one PC without Wi-Fi:
Unity and this tool talk over 127.0.0.1.

Run
  python python/tools/replay_board.py Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt
  python python/tools/replay_board.py <file> --speed 2      # twice as fast
  python python/tools/replay_board.py <file> --loop         # start again at the end

Scenario format: docs/SCENARIOS.md. Lines starting with # are comments and are printed as progress.
If you do not want any network at all, use BlockBoardReplay.cs inside Unity instead.
"""

import argparse
import json
import re
import socket
import time

DATA_PORT, CTRL_PORT = 5005, 5006
SUB_TIMEOUT = 10.0


def load(path):
    """Returns (header, steps). Each step = (ms, type, json_text, comments_before_it)."""
    header, steps, notes, first = {}, [], [], None
    with open(path, encoding="utf-8") as f:
        for raw in f:
            s = raw.strip()
            if not s:
                continue
            if s.startswith("#"):
                notes.append(s.lstrip("# ").rstrip())
                continue
            if not s.startswith("{"):
                continue
            m = json.loads(s)
            if m.get("type") == "scenario":
                header = m
                notes = []
                continue
            if first is None:
                first = m.get("ms", 0)
            steps.append((m.get("ms", 0) - first, m.get("type"), s, notes))
            notes = []
    return header, steps


class Sender:
    def __init__(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        self.sock.bind(("0.0.0.0", CTRL_PORT))
        self.sock.settimeout(0.02)
        self.subs = {}
        self.seq = 0
        self.t0 = time.time()
        self.last_state = None

    def fresh(self, text):
        # Fresh, increasing seq and ms so the receiver never sees duplicates (looping, re-sending)
        text = re.sub(r'"seq":\s*-?\d+', f'"seq":{self.seq}', text, count=1)
        text = re.sub(r'"ms":\s*-?\d+', f'"ms":{int((time.time() - self.t0) * 1000)}', text, count=1)
        self.seq += 1
        return text

    def send(self, text, target=None):
        data = self.fresh(text).encode("utf-8")
        targets = [target] if target else (list(self.subs) or [("127.0.0.1", DATA_PORT), ("255.255.255.255", DATA_PORT)])
        for t in targets:
            try:
                self.sock.sendto(data, t)
            except OSError:
                pass

    def poll(self, hello_text):
        while True:
            try:
                data, addr = self.sock.recvfrom(512)
            except (socket.timeout, BlockingIOError, OSError):
                break
            try:
                msg = json.loads(data.decode("utf-8", "replace"))
            except json.JSONDecodeError:
                continue
            key = (addr[0], int(msg.get("port", DATA_PORT)))
            kind = msg.get("type")
            if kind == "subscribe":
                if key not in self.subs:
                    print(f"  Unity connected: {key[0]}:{key[1]}")
                    if hello_text:
                        self.send(hello_text, key)
                    if self.last_state:
                        self.send(self.last_state, key)
                self.subs[key] = time.time()
            elif kind == "unsubscribe":
                self.subs.pop(key, None)
            elif kind == "sync" and self.last_state:
                self.send(self.last_state)
        now = time.time()
        for k, t in list(self.subs.items()):
            if now - t > SUB_TIMEOUT:
                del self.subs[k]
                print(f"  Unity disconnected: {k[0]}:{k[1]}")


def describe(m):
    t = m.get("type")
    if t == "place":
        return f"placed   {m['cell']}  {m['id']}"
    if t == "remove":
        return f"removed  {m['cell']}  {m['id']}"
    if t == "unknown":
        return f"unknown  {m['cell']}  {m.get('mv')} mV"
    if t == "prompt":
        return f'PROMPT   "{m.get("text")}"'
    return None


def main():
    ap = argparse.ArgumentParser(description="Replay a block board scenario file over UDP")
    ap.add_argument("file", help="scenario file (.txt, JSON Lines)")
    ap.add_argument("--speed", type=float, default=1.0, help="1 = real time, 2 = twice as fast")
    ap.add_argument("--loop", action="store_true", help="start again at the end")
    ap.add_argument("--wait", type=float, default=3.0, help="seconds to wait for Unity to subscribe before starting")
    args = ap.parse_args()

    header, steps = load(args.file)
    hello = next((s for _, t, s, _ in steps if t == "hello"), None)
    print(f'Scenario "{header.get("name", args.file)}"  prompt: "{header.get("prompt", "")}"  '
          f"({len(steps)} messages, {steps[-1][0] / 1000:.0f} s at speed 1)")
    snd = Sender()
    print(f"Sending to UDP {DATA_PORT} (subscribers, or 127.0.0.1 if none). Ctrl+C to stop.")

    try:
        start = time.time()
        while time.time() - start < args.wait and not snd.subs:
            snd.poll(hello)
        while True:
            t_start = time.time()
            next_state = 0.0
            for ms, kind, text, notes in steps:
                while (time.time() - t_start) * 1000 * args.speed < ms:
                    snd.poll(hello)
                    if snd.last_state and time.time() >= next_state:
                        next_state = time.time() + 1.0
                        snd.send(snd.last_state)
                    time.sleep(0.01)
                for n in notes:
                    print(f"  # {n}")
                if kind == "state":
                    snd.last_state = text
                snd.send(text)
                d = describe(json.loads(text))
                if d:
                    print(f"[{ms / 1000:6.1f} s] {d}")
            print("-- end of scenario")
            if not args.loop:
                break
        # keep the final state alive for a few seconds so Unity shows the end result
        end = time.time()
        while time.time() - end < 3.0:
            snd.poll(hello)
            if snd.last_state:
                snd.send(snd.last_state)
            time.sleep(1.0)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
