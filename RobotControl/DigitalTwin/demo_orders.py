#!/usr/bin/env python3
"""demo_orders.py - send an order to robot_server.py without Unity and print the status messages.

    python DigitalTwin/demo_orders.py 1 9              one order with the gem slots 1 and 9
    python DigitalTwin/demo_orders.py 5 --port 5016    another server port (the --sim demo uses 5016)
    python DigitalTwin/demo_orders.py 1 --no-wait      send and return after the "queued"/"error" answer

It connects like Unity (one JSON object per line, Docs/Robot_TCP_Interface.md), announces itself as a tool (so it never
resets the tray the way a new Unity app session does), and prints ack and every status (queued / picking / packing /
delivering / done / error "failed: <step>"). Exit code 0 = done (or queued with --no-wait), 1 = rejected / failed.
It never talks to the robot and never touches the Digital Twin.
"""

from __future__ import annotations

import argparse
import json
import socket
import sys
import time

DEFAULT_PORT = 5005


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("slots", type=int, nargs="+", help="gem slots 1..9 of ONE order")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"robot_server.py port (default {DEFAULT_PORT})")
    ap.add_argument("--order-id", default=None)
    ap.add_argument("--no-wait", action="store_true", help="return after queued / error instead of waiting for done")
    ap.add_argument("--timeout", type=float, default=300.0, help="give up waiting after this many seconds")
    args = ap.parse_args(argv)
    order_id = args.order_id or time.strftime("DEMO-%H%M%S")
    order = {"type": "order", "orderId": order_id, "createdAt": time.time(),
             "items": [{"gemId": f"demo-gem-{n}", "slot": n} for n in args.slots]}
    try:
        sock = socket.create_connection((args.host, args.port), timeout=5.0)
    except OSError as exc:
        print(f"ERROR: cannot connect to {args.host}:{args.port}: {exc}")
        return 1
    stamp = lambda: time.strftime("%H:%M:%S")          # noqa: E731
    with sock:
        sock.settimeout(1.0)
        sock.sendall((json.dumps({"type": "client_hello", "role": "demo"}) + "\n"
                      + json.dumps(order) + "\n").encode())
        print(f"{stamp()} sent order {order_id}: slots {args.slots}")
        buf, deadline, code = b"", time.monotonic() + args.timeout, 1
        while time.monotonic() < deadline:
            try:
                data = sock.recv(4096)
            except socket.timeout:
                continue
            if not data:
                print(f"{stamp()} the server closed the connection")
                return 1
            buf += data
            *lines, buf = buf.split(b"\n")
            for line in lines:
                try:
                    msg = json.loads(line.decode("utf-8"))
                except ValueError:
                    continue
                if msg.get("orderId") not in (None, order_id):
                    continue                         # status of another order
                if msg.get("type") == "ack":
                    print(f"{stamp()} ack {order_id}")
                elif msg.get("type") == "status":
                    status = msg.get("status")
                    print(f"{stamp()} {status}: {msg.get('message', '')}")
                    if status == "error":
                        return 1
                    if status == "done":
                        return 0
                    if status == "queued" and args.no_wait:
                        return 0
    print(f"{stamp()} timeout after {args.timeout:g} s without a final status")
    return code


if __name__ == "__main__":
    sys.exit(main())
