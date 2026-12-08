"""fake_board.py
A fake block board for working on Unity without the real hardware. It sends exactly the same
UDP messages as the ESP32 (see docs/PROTOCOL.md and esp32/block_scanner_wifi/block_scanner_wifi.ino), on the same ports.

Run
  python python/tools/fake_board.py            # type commands yourself
  python python/tools/fake_board.py --demo     # place or remove a random block every 1.5 s

Commands (type, then Enter)
  p 1 3 R10k   place R10k on R1C3        (row 1-6, col 1-4: the numbers printed on the board)
  r 1 3        remove the block on R1C3
  u 2 2 1700   unknown block (1700 mV) on R2C2
  c            clear the board
  s            print the current board
  q            quit

When Unity (BlockBoardReceiver) is in Play mode it sends subscribe requests, and the fake board
sends to that PC. With no subscriber it sends to 127.0.0.1:5005 and to the broadcast address.
"""

import argparse
import json
import random
import socket
import sys
import threading
import time

ROWS, COLS = 6, 4
# The final 8 blocks and their voltages, same as the BLOCKS table in the firmware
BLOCKS = {"R3k3": 2101, "R4k7": 1878, "R6k8": 1647, "R10k": 1387, "R15k": 1113, "R22k": 873, "R47k": 495, "R100k": 259}
DATA_PORT, CTRL_PORT = 5005, 5006
SUB_TIMEOUT = 10.0


class FakeBoard:
    def __init__(self, board_id="board1"):
        self.board_id = board_id
        self.cells = [["" for _ in range(COLS)] for _ in range(ROWS)]
        self.seq = 0
        self.t0 = time.time()
        self.subs = {}  # (ip, port) -> last_seen
        self.lock = threading.Lock()
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        self.sock.bind(("0.0.0.0", CTRL_PORT))
        self.sock.settimeout(0.05)

    # ---------------------------------------------------------------- sending
    def _base(self, msg):
        msg["seq"] = self.seq
        msg["ms"] = int((time.time() - self.t0) * 1000)
        self.seq += 1
        return json.dumps(msg, ensure_ascii=False, separators=(",", ":"))

    def _send(self, text, target=None):
        data = text.encode("utf-8")
        if target is not None:
            self.sock.sendto(data, target)
            return
        if self.subs:
            for t in list(self.subs):
                self.sock.sendto(data, t)
        else:
            for t in (("127.0.0.1", DATA_PORT), ("255.255.255.255", DATA_PORT)):
                try:
                    self.sock.sendto(data, t)
                except OSError:
                    pass

    def hello(self, target=None):
        self._send(self._base({"type": "hello", "proto": 1, "board": self.board_id, "rows": ROWS, "cols": COLS}), target)

    def state(self, target=None):
        flat = [self.cells[r][c] for r in range(ROWS) for c in range(COLS)]
        self._send(self._base({"type": "state", "board": self.board_id, "rows": ROWS, "cols": COLS, "cells": flat}), target)

    def set_cell(self, r, c, new, mv=None):
        old = self.cells[r][c]
        if old == new:
            return
        self.cells[r][c] = new
        cell = f"R{r + 1}C{c + 1}"
        if new == "":
            self._send(self._base({"type": "remove", "row": r, "col": c, "cell": cell, "id": old}))
            print(f"  removed  {cell} {old}")
        elif new == "?":
            self._send(self._base({"type": "unknown", "row": r, "col": c, "cell": cell, "mv": mv or 1700}))
            print(f"  unknown  {cell} {mv or 1700} mV")
        else:
            # The real board sends only "place" when a block is swapped; do the same.
            self._send(self._base({"type": "place", "row": r, "col": c, "cell": cell, "id": new,
                                   "mv": BLOCKS.get(new, 1387) + random.randint(-12, 12)}))
            print(f"  placed   {cell} {new}")
        self.state()

    # ---------------------------------------------------------------- subscriptions
    def poll_control(self):
        while True:
            try:
                data, addr = self.sock.recvfrom(512)
            except (socket.timeout, BlockingIOError):
                return
            except OSError:
                return
            text = data.decode("utf-8", "replace")
            try:
                msg = json.loads(text)
            except json.JSONDecodeError:
                msg = {"type": text.strip()}
            port = int(msg.get("port", DATA_PORT))
            key = (addr[0], port)
            kind = msg.get("type", "")
            with self.lock:
                if kind == "unsubscribe":
                    self.subs.pop(key, None)
                    print(f"  unsubscribed: {key[0]}:{key[1]}")
                elif kind == "subscribe":
                    new = key not in self.subs
                    self.subs[key] = time.time()
                    if new:
                        print(f"  Unity connected: {key[0]}:{key[1]}")
                        self.hello(key)
                        self.state(key)
                elif kind == "sync":
                    self.state()

    def expire(self):
        now = time.time()
        with self.lock:
            for k, t in list(self.subs.items()):
                if now - t > SUB_TIMEOUT:
                    del self.subs[k]
                    print(f"  Unity disconnected: {k[0]}:{k[1]}")

    def print_board(self):
        print("        C1      C2      C3      C4      (R6 at the top, R1 nearest the user)")
        for r in range(ROWS - 1, -1, -1):
            print(f"  R{r + 1}  " + "".join(f" {(self.cells[r][c] or '.'):<7}" for c in range(COLS)))


def command_thread(cmds):
    for line in sys.stdin:
        cmds.append(line.strip())
        if line.strip() == "q":
            return


def run_command(board, line):
    parts = line.split()
    if not parts:
        return True
    try:
        if parts[0] == "q":
            return False
        if parts[0] == "p":
            r, c = int(parts[1]) - 1, int(parts[2]) - 1
            board.set_cell(r, c, parts[3] if len(parts) > 3 else "R10k")
        elif parts[0] == "r":
            board.set_cell(int(parts[1]) - 1, int(parts[2]) - 1, "")
        elif parts[0] == "u":
            board.set_cell(int(parts[1]) - 1, int(parts[2]) - 1, "?", int(parts[3]) if len(parts) > 3 else 1700)
        elif parts[0] == "c":
            for r in range(ROWS):
                for c in range(COLS):
                    board.set_cell(r, c, "")
        elif parts[0] == "s":
            board.print_board()
        else:
            print("  commands: p row col id / r row col / u row col mV / c / s / q")
    except (IndexError, ValueError):
        print("  example: p 1 3 R10k  (row 1-6, col 1-4)")
    return True


def main():
    ap = argparse.ArgumentParser(description="Simulates the block board's messages without an ESP32")
    ap.add_argument("--demo", action="store_true", help="place or remove a random block every 1.5 s")
    ap.add_argument("--seconds", type=float, default=0, help="stop after this many seconds (0 = run forever)")
    args = ap.parse_args()

    board = FakeBoard()
    print(f"Fake board started: data → UDP {DATA_PORT}, subscribe ← UDP {CTRL_PORT}. Type q or press Ctrl+C to stop.")
    board.hello()

    cmds = []
    if not args.demo:
        threading.Thread(target=command_thread, args=(cmds,), daemon=True).start()
        print("Commands: p 1 3 R10k (place) / r 1 3 (remove) / u 2 2 1700 (unknown) / c (clear) / s (show) / q (quit)")

    start = last_state = last_demo = time.time()
    try:
        while True:
            board.poll_control()
            board.expire()
            now = time.time()
            if args.seconds and now - start > args.seconds:
                break
            while cmds:
                if not run_command(board, cmds.pop(0)):
                    return
            if args.demo and now - last_demo > 1.5:
                last_demo = now
                r, c = random.randrange(ROWS), random.randrange(COLS)
                if board.cells[r][c]:
                    board.set_cell(r, c, "")
                else:
                    board.set_cell(r, c, random.choice(list(BLOCKS)))
                last_state = now
            if now - last_state > 1.0:
                last_state = now
                board.state()
    except KeyboardInterrupt:
        pass
    print("stopped")


if __name__ == "__main__":
    main()
