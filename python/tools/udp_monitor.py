"""udp_monitor.py
Checks on a PC, without Unity, that messages from the block board (ESP32) arrive over Wi-Fi.
Sends subscribe requests to the ESP32 and prints what it receives in a readable form.

Run
  python udp_monitor.py                        # subscribe on the whole local network
  python udp_monitor.py --esp 192.168.0.23     # if you know the ESP32's IP (shown on its serial monitor)
  python udp_monitor.py --raw                  # also print the raw JSON

Note: this uses the same port as Unity (5005). Close it before pressing Play in Unity.
"""

import argparse
import json
import socket
import time

ROWS, COLS = 6, 4


def local_broadcasts():
    """x.x.x.255 for each IPv4 address of this PC (most routers, ESP32 AP) + 255.255.255.255"""
    out = {"255.255.255.255"}
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if not ip.startswith("127."):
                out.add(ip.rsplit(".", 1)[0] + ".255")
    except OSError:
        pass
    return sorted(out)


def main():
    ap = argparse.ArgumentParser(description="Check block board Wi-Fi messages")
    ap.add_argument("--esp", default="", help="ESP32 IP address (leave empty if unknown)")
    ap.add_argument("--port", type=int, default=5005, help="port to listen on (default 5005)")
    ap.add_argument("--ctrl", type=int, default=5006, help="ESP32 subscribe port (default 5006)")
    ap.add_argument("--raw", action="store_true", help="print raw JSON")
    ap.add_argument("--seconds", type=float, default=0, help="stop after this many seconds (0 = run forever)")
    args = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    try:
        sock.bind(("0.0.0.0", args.port))
    except OSError as e:
        print(f"Cannot open port {args.port}. Is Unity or another program using it? ({e})")
        return
    sock.settimeout(0.2)

    targets = ([args.esp] if args.esp else []) + local_broadcasts()
    sub = json.dumps({"type": "subscribe", "port": args.port}).encode()
    print(f"Listening on UDP {args.port}. Subscribe requests → {', '.join(targets)} :{args.ctrl}   (Ctrl+C to stop)")

    cells = [""] * (ROWS * COLS)
    last_sub = 0.0
    last_msg = 0.0
    connected = False
    last_seq, last_ms, stale = -1, -1, 0
    start = time.time()
    try:
        while True:
            now = time.time()
            if args.seconds and now - start > args.seconds:
                break
            if now - last_sub > 2.0:
                last_sub = now
                for t in targets:
                    try:
                        sock.sendto(sub, (t, args.ctrl))
                    except OSError:
                        pass
            if connected and now - last_msg > 3.0:
                connected = False
                print("-- board disconnected (no message for 3 s)")
            try:
                data, addr = sock.recvfrom(2048)
            except socket.timeout:
                continue
            except ConnectionResetError:
                continue
            last_msg = time.time()
            if not connected:
                connected = True
                print(f"-- board connected: {addr[0]}")
            text = data.decode("utf-8", "replace")
            if args.raw:
                print(text)
            try:
                m = json.loads(text)
            except json.JSONDecodeError:
                continue
            t = m.get("type")
            seq, ms = m.get("seq", 0), m.get("ms", 0)
            if t == "hello":
                last_seq, last_ms = -1, -1
            elif last_seq >= 0 and seq <= last_seq:
                stale += 1  # duplicate or late packet; 3 in a row = the ESP32 restarted
                if not (ms + 2000 < last_ms or stale >= 3):
                    continue
            stale = 0
            last_seq, last_ms = seq, ms
            stamp = f"[{m.get('ms', 0) / 1000:8.1f} s]"
            if t == "hello":
                print(f"{stamp} hello from board {m.get('board')}, {m.get('rows')}x{m.get('cols')}")
            elif t == "place":
                print(f"{stamp} placed   {m.get('cell')}  {m.get('id')}  {m.get('mv')} mV")
            elif t == "remove":
                print(f"{stamp} removed  {m.get('cell')}  {m.get('id')}")
            elif t == "unknown":
                print(f"{stamp} unknown  {m.get('cell')}  {m.get('mv')} mV")
            elif t == "state":
                new = m.get("cells") or []
                if new != cells:
                    cells = list(new)
                    rows, cols = m.get("rows", ROWS), m.get("cols", COLS)
                    print(f"{stamp} board state (R6 at the top, R1 nearest the user):")
                    for r in range(rows - 1, -1, -1):
                        print(f"    R{r + 1} " + "".join(f" {(cells[r * cols + c] or '.'):<6}" for c in range(cols)))
    except KeyboardInterrupt:
        pass
    finally:
        try:
            unsub = json.dumps({"type": "unsubscribe", "port": args.port}).encode()
            for t in targets:
                sock.sendto(unsub, (t, args.ctrl))
        except OSError:
            pass
        sock.close()


if __name__ == "__main__":
    main()
