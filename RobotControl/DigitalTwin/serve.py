#!/usr/bin/env python3
"""serve.py - serve the Digital Twin page (DigitalTwin/web) on http://localhost:8080 . Standard library only, works offline.

    python DigitalTwin/serve.py [--port 8080] [--host 127.0.0.1]

The page connects to the robot server's read-only state stream (ws://localhost:8765 by default; ?ws=ws://host:port to change
it, ?demo=1 for a scripted demo without any robot server). This script never talks to the robot: it only serves files.
GET /api/demo_hello builds a demo "hello" from robot_config.json (read only) for ?demo=1.
"""
import argparse
import functools
import http.server
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
WEB = os.path.join(HERE, "web")
sys.path.insert(0, os.path.dirname(HERE))


def demo_hello() -> dict:
    import gem_picker as gp
    cfg = gp.load_config(os.path.join(os.path.dirname(HERE), "robot_config.json"))
    pts = {n: {"pose": [round(v, 2) for v in p.pose], "joints": [round(v, 2) for v in p.joints]} for n, p in cfg.flow.points.items()}
    return {"type": "hello", "version": "demo", "mode": "demo", "read_only": True,
            "slots": {str(n): [round(v, 2) for v in p] for n, p in sorted(cfg.picks.items())},
            "drop": [round(v, 2) for v in cfg.drop], "points": pts, "bow": {k: pts[k] for k in ("bow_ready", "bow_pick", "bow_preplace", "bow_place")},
            "tray": {"slots": {str(n): "present" for n in cfg.picks}, "bow": "present", "gems_left": 9}}


class Handler(http.server.SimpleHTTPRequestHandler):
    extensions_map = {**http.server.SimpleHTTPRequestHandler.extensions_map, ".js": "text/javascript", ".mjs": "text/javascript",
                      ".glb": "model/gltf-binary", ".json": "application/json", ".wasm": "application/wasm"}

    def do_GET(self):
        if self.path.split("?")[0] == "/api/demo_hello":
            try:
                body = json.dumps(demo_hello()).encode()
            except Exception as exc:        # noqa: BLE001
                self.send_error(500, f"demo hello failed: {exc}")
                return
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        super().do_GET()

    def do_POST(self):
        self.send_error(405, "read-only")

    do_PUT = do_DELETE = do_PATCH = do_POST

    def end_headers(self):
        self.send_header("Cache-Control", "no-cache")
        super().end_headers()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--port", type=int, default=8080)
    ap.add_argument("--host", default="127.0.0.1", help="use 0.0.0.0 to open the page from another machine")
    args = ap.parse_args()
    if not os.path.isfile(os.path.join(WEB, "vendor", "three.module.js")):
        print("note: web/vendor/three.module.js is missing - the 3D view will not load (see DigitalTwin/README.md)")
    server = http.server.ThreadingHTTPServer((args.host, args.port), functools.partial(Handler, directory=WEB))
    print(f"Digital Twin page: http://localhost:{args.port}   (state stream expected at ws://localhost:8765)")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
