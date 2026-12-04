"""bridge.py: block board over USB cable (ESP32 serial) → Unity (UDP)

Fallback for when Wi-Fi is not available. Reads the JSON lines the ESP32 prints on its
serial port and forwards each one to Unity over UDP (default 127.0.0.1:5005).
BlockBoardReceiver.cs in Unity works unchanged.

Setup:  pip install pyserial
        In the firmware set SERIAL_HUMAN to 0 (Wi-Fi version) so the serial port carries JSON.
Run:    python bridge.py --port COM5
Note:   close the Arduino IDE Serial Monitor first, otherwise the port is busy.
        To work without any board, use fake_board.py instead.
"""

import argparse
import json
import socket

DEFAULT_UDP_HOST = "127.0.0.1"
DEFAULT_UDP_PORT = 5005


def describe(msg):
    """One readable line per message."""
    kind = msg.get("type")
    where = msg.get("cell") or f"({msg.get('row')},{msg.get('col')})"
    if kind == "place":
        return f"placed   {where}  {msg.get('id')}  {msg.get('mv', '')} mV"
    if kind == "remove":
        return f"removed  {where}  {msg.get('id', '')}"
    if kind == "unknown":
        return f"unknown  {where}  {msg.get('mv')} mV  (add this voltage to the firmware's BLOCKS table)"
    if kind == "hello":
        return f"board started: {msg.get('rows')} rows x {msg.get('cols')} cols"
    if kind == "error":
        return f"board error: {msg.get('msg')}"
    return None  # state messages are forwarded silently


def forward(line, sock, addr, quiet=False):
    """Check one JSON line and send it over UDP. Returns the parsed message."""
    line = line.strip()
    if not line.startswith("{"):
        # Boot messages etc. are dropped. Warn once if the board prints the human-readable view.
        if ("블럭 보드" in line or "보기 편한 모드" in line) and not getattr(forward, "warned", False):
            forward.warned = True
            print("Warning: the ESP32 prints the human-readable view on serial, so there is nothing to forward.\n"
                  "         Set SERIAL_HUMAN to 0 in block_scanner_wifi.ino (HUMAN_OUTPUT 0 in v3) and upload again.")
        return None
    try:
        msg = json.loads(line)
    except json.JSONDecodeError:
        return None
    sock.sendto(line.encode("utf-8"), addr)
    if not quiet:
        text = describe(msg)
        if text:
            print(text)
    return msg


def main():
    p = argparse.ArgumentParser(description="ESP32 block board (USB serial) → Unity (UDP) bridge")
    p.add_argument("--port", default="COM5", help="ESP32 serial port (default COM5)")
    p.add_argument("--baud", type=int, default=115200)
    p.add_argument("--udp-host", default=DEFAULT_UDP_HOST)
    p.add_argument("--udp-port", type=int, default=DEFAULT_UDP_PORT)
    args = p.parse_args()

    addr = (args.udp_host, args.udp_port)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        import serial  # pyserial

        print(f"Opening {args.port}... forwarding to {addr[0]}:{addr[1]}. Press Ctrl+C to stop.")
        with serial.Serial(args.port, args.baud, timeout=1) as ser:
            while True:
                raw = ser.readline()
                if raw:
                    forward(raw.decode("utf-8", errors="ignore"), sock, addr)
    except KeyboardInterrupt:
        pass
    except Exception as e:  # port problems etc.
        print(f"Error: {e}")
        print("Close the Arduino Serial Monitor if it is open, and check the --port value.")
    finally:
        sock.close()


if __name__ == "__main__":
    main()
