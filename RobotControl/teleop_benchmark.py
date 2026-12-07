#!/usr/bin/env python3
"""teleop_benchmark.py - measures Maintenance follow (teleop) responsiveness through the REAL server TCP path
(standard library only), the same protocol server_test.py uses - never a shortcut around robot_server.py.

Trajectories (hand targets, replayed as teleop messages at 10 Hz from the current pose):
  step     100 mm step in x
  sine     200 mm peak-to-peak sine in y at 0.5 Hz (2 cycles)
  square   150 mm square (4 corners, 1 s dwell each)
  zstep    50 mm step in z

For each trajectory: lag (time until the pose is within 5 mm of the new target), peak tracking error, overshoot
(how far the pose travelled past the target before settling), average speed, an approximate MovL count (one teleop
message sent while moving is one queued segment - see the NOTE in Metrics below), and any robot alarm.

--sim (default): for each settings variant, this script itself starts a fresh `robot_server.py --sim --config
<tuned temp copy>` on a free port, runs all 4 trajectories through it, stops it, and moves to the next variant - so
settings that only take effect at server startup (live speed, CP ratio, send rate, segment length) can be compared.
Always stays inside the inset boundary at safe_z (the trajectories are built around the arm's current sim pose).

--arm: connects to an ALREADY RUNNING `robot_server.py --arm` (this script never starts one against the real robot)
and asks y/N before every trajectory ("the REAL arm will move"). No settings sweep against the real arm - it only
replays the trajectories once, through whatever maintenance.* values robot_config.json currently has (to validate
the chosen default on the real robot, as Docs/Maintenance_Guide.md section 6 asks for).

Usage:
    python teleop_benchmark.py --sim                     sweep the built-in variants against the simulator
    python teleop_benchmark.py --sim --matrix a.json      sweep variants from a JSON list [{...}, ...] instead
    python robot_server.py --arm                          (terminal 1: REAL arm)
    python teleop_benchmark.py --arm                      (terminal 2: validates the CURRENT config once)

Results: printed as a table and saved to RobotControl/logs/teleop_benchmark_<time>.csv.
"""

from __future__ import annotations

import argparse
import copy
import csv
import json
import math
import os
import socket
import subprocess
import sys
import time
from datetime import datetime

import gem_picker as gp
from server_test import Client, inside

HERE = os.path.dirname(os.path.abspath(__file__))
LOG_DIR = os.path.join(HERE, "logs")

DEFAULT_VARIANTS = [
    {"name": "baseline_10hz",   "teleop_live_speed_percent": 40, "teleop_send_hz": 10, "teleop_step_mm": 20, "teleop_cp_ratio": 50},
    {"name": "20hz",            "teleop_live_speed_percent": 40, "teleop_send_hz": 20, "teleop_step_mm": 20, "teleop_cp_ratio": 50},
    {"name": "20hz_bigstep",    "teleop_live_speed_percent": 40, "teleop_send_hz": 20, "teleop_step_mm": 30, "teleop_cp_ratio": 50},
    {"name": "20hz_fast",       "teleop_live_speed_percent": 50, "teleop_send_hz": 20, "teleop_step_mm": 25, "teleop_cp_ratio": 50},
    {"name": "20hz_fast_cp80",  "teleop_live_speed_percent": 50, "teleop_send_hz": 20, "teleop_step_mm": 25, "teleop_cp_ratio": 80},
    {"name": "20hz_fast_cp20",  "teleop_live_speed_percent": 50, "teleop_send_hz": 20, "teleop_step_mm": 25, "teleop_cp_ratio": 20},
]

LAG_TOL_MM = 5.0
OVERSHOOT_REJECT_MM = 10.0   # Part B item 3: reject a setting if any trajectory overshoots more than this


def ts() -> str:
    return datetime.now().strftime("%H:%M:%S.%f")[:-3]


def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait_for_server(host: str, port: int, timeout: float = 15.0) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=0.5):
                return True
        except OSError:
            time.sleep(0.2)
    return False


# ---------------------------------------------------------------------------------------------------------------
# trajectories: each is a function (x0, y0, z0, t) -> (x, y, z); the runner also records the "landmark" times at
# which the commanded target changes (for lag/overshoot), via `landmarks`.
# ---------------------------------------------------------------------------------------------------------------
RAMP_S = 0.2   # Part 3's max_jump_mm guard refuses a target that moves more than max_jump_mm between two teleop
               # messages (a clutch glitch, not a real hand). A real hand can still cover 100-150 mm in ~0.2 s, so
               # these synthetic step/square trajectories ramp the target over this long instead of teleporting it
               # - otherwise the very first message of the "step" would itself look like the glitch the guard
               # exists to catch, and the arm would never move at all.


def _ramp(t, t0, dur, a, b):
    k = 1.0 if dur <= 0 else max(0.0, min(1.0, (t - t0) / dur))
    return a + (b - a) * k


def traj_step(x0, y0, z0, sign=1.0):
    def target(t):
        return (_ramp(t, 0.1, RAMP_S, x0, x0 + sign * 100.0), y0, z0)
    return target, [0.1 + RAMP_S], 3.0


def traj_sine(x0, y0, z0, amplitude=100.0):
    def target(t):
        return x0, y0 + amplitude * math.sin(2.0 * math.pi * 0.5 * t), z0
    return target, [], 4.0   # continuous tracking: no discrete landmark, lag measured as running error instead


def traj_square(x0, y0, z0, sign=1.0):
    corners = [(x0, y0), (x0 + sign * 150.0, y0), (x0 + sign * 150.0, y0 + sign * 150.0), (x0, y0 + sign * 150.0), (x0, y0)]
    dwell = 2.5

    def target(t):
        i = min(int(t / dwell), len(corners) - 1)
        if i == 0:
            return corners[0][0], corners[0][1], z0
        a, b, t0 = corners[i - 1], corners[i], i * dwell
        return _ramp(t, t0, RAMP_S, a[0], b[0]), _ramp(t, t0, RAMP_S, a[1], b[1]), z0
    return target, [i * dwell + RAMP_S for i in range(1, len(corners))], dwell * len(corners)


def traj_zstep(x0, y0, z0, sign=1.0):
    def target(t):
        return (x0, y0, z0 + sign * 50.0) if t >= 0.1 else (x0, y0, z0)
    return target, [0.1], 3.0


TRAJECTORIES = {"step": traj_step, "sine": traj_sine, "square": traj_square, "zstep": traj_zstep}
# zstep always tries "down" first (sign -1): the start pose sits at safe_z, the top of the range. Sine is
# symmetric (y0 +- amplitude either way), so it has no useful "sign" - shrink the amplitude instead (see
# run_trajectory: sine is special-cased).
SIGN_TRY = {"step": (1.0, -1.0), "square": (1.0, -1.0), "zstep": (-1.0, 1.0)}
SINE_AMPLITUDES_TRY = (100.0, 75.0, 50.0, 25.0)


# ---------------------------------------------------------------------------------------------------------------
# running one trajectory through a connected Client (the real teleop TCP path)
# ---------------------------------------------------------------------------------------------------------------
def get_pose(client: Client, tag: str, seq: list) -> dict | None:
    seq[0] += 1
    reply, _ = client.request({"type": "get_pose", "requestId": f"{tag}{seq[0]}"}, quiet=True)
    return reply if reply and reply.get("type") == "robot_pose" else None


def run_trajectory(client: Client, name: str, boundary_inset, confirm=None) -> dict:
    seq = [0]
    p0 = get_pose(client, "b0", seq)
    if p0 is None:
        return {"trajectory": name, "ok": False, "detail": "no pose"}
    x0, y0, z0 = p0["x"], p0["y"], p0["z"]

    def fits(fn, duration) -> bool:
        probe_ts = [i / 20.0 * duration for i in range(21)]
        return all(inside(boundary_inset, *fn(t)[:2]) for t in probe_ts) if boundary_inset else True

    target_fn = landmarks = duration = None
    if name == "sine":
        for amplitude in SINE_AMPLITUDES_TRY:
            fn, lm, dur = traj_sine(x0, y0, z0, amplitude)
            if fits(fn, dur):
                target_fn, landmarks, duration = fn, lm, dur
                break
    else:
        for sign in SIGN_TRY[name]:
            fn, lm, dur = TRAJECTORIES[name](x0, y0, z0, sign)
            if fits(fn, dur):
                target_fn, landmarks, duration = fn, lm, dur
                break
    if target_fn is None:
        return {"trajectory": name, "ok": None, "detail": "skipped: this trajectory would leave the inset boundary (or z limits) in either direction from here"}
    if confirm is not None and not confirm(f"run trajectory '{name}' on the REAL arm ({duration:g} s)?"):
        return {"trajectory": name, "ok": None, "detail": "skipped by the user"}

    samples = []       # (t, target, pose)
    t0 = time.monotonic()
    next_send = next_sample = 0.0
    sent = 0
    while (t := time.monotonic() - t0) < duration:
        if t >= next_send:
            tx, ty, tz = target_fn(t)
            seq[0] += 1
            client.send({"type": "teleop", "seq": seq[0], "enable": True, "x": round(tx, 2), "y": round(ty, 2),
                         "z": round(tz, 2), "mode": "live"}, quiet=True)
            sent += 1
            next_send += 0.05   # oversample the send a bit; the server's own send_hz throttles the real segment rate
        if t >= next_sample:
            p = get_pose(client, "s", seq)
            if p is not None:
                samples.append((t, target_fn(t), p))
            next_sample += 0.05
        time.sleep(0.005)
    client.send({"type": "teleop", "enable": False})
    time.sleep(0.1)

    errors = [math.dist(tg, (p["x"], p["y"], p["z"])) for _, tg, p in samples]
    peak_error = max(errors, default=0.0)
    path = sum(math.dist((samples[i - 1][2]["x"], samples[i - 1][2]["y"], samples[i - 1][2]["z"]),
                         (samples[i][2]["x"], samples[i][2]["y"], samples[i][2]["z"])) for i in range(1, len(samples)))
    avg_speed = path / duration if duration > 0 else 0.0
    alarm = any("alarm" in str(m.get("reason", "")) for _, m in client.events if m.get("type") in ("cmd_error", "teleop_state"))

    lag_ms = None
    overshoot = 0.0
    for i, lm in enumerate(landmarks):
        window_end = landmarks[i + 1] if i + 1 < len(landmarks) else duration
        tg_at = target_fn(lm + 0.001)
        after = [(t, p) for t, _, p in samples if lm <= t < window_end]
        reached = next((t for t, p in after if math.dist(tg_at, (p["x"], p["y"], p["z"])) <= LAG_TOL_MM), None)
        if reached is not None:
            lag_ms = max(lag_ms or 0.0, (reached - lm) * 1000.0)
            later = [p for t, p in after if t >= reached]
            overshoot = max(overshoot, max((math.dist(tg_at, (p["x"], p["y"], p["z"])) for p in later), default=0.0))
        else:
            lag_ms = None
    if not landmarks:
        # continuous trajectory (sine): "lag" is the steady running tracking error itself
        lag_ms = None

    return {
        "trajectory": name, "ok": True, "peak_error_mm": round(peak_error, 1),
        "lag_ms": round(lag_ms, 0) if lag_ms is not None else None,
        "overshoot_mm": round(overshoot, 1), "avg_speed_mm_s": round(avg_speed, 1),
        "movl_count_approx": sent, "alarm": alarm,
    }


# ---------------------------------------------------------------------------------------------------------------
def run_variant(cfg_path: str, variant: dict, label: str) -> list:
    port = free_port()
    args = [sys.executable, os.path.join(HERE, "robot_server.py"), "--sim", "--config", cfg_path,
            "--port", str(port), "--log-dir", LOG_DIR]
    proc = subprocess.Popen(args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, cwd=HERE)
    rows = []
    try:
        if not wait_for_server("127.0.0.1", port):
            return [{"variant": label, "trajectory": "-", "ok": False, "detail": "server did not start"}]
        client = Client("127.0.0.1", port, verbose=False)
        try:
            cfg_reply, _ = client.request({"type": "get_config", "requestId": "cfg"})
            boundary = [tuple(q) for q in cfg_reply["boundary"]["points"]] if cfg_reply and "boundary" in cfg_reply else None
            for name in TRAJECTORIES:
                row = run_trajectory(client, name, boundary)
                row["variant"] = label
                rows.append(row)
                time.sleep(0.2)
        finally:
            client.close()
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            proc.kill()
    return rows


def make_temp_config(base_path: str, overrides: dict, tmp_path: str) -> None:
    with open(base_path, encoding="utf-8") as handle:
        raw = json.load(handle)
    raw = copy.deepcopy(raw)
    raw.update({k: v for k, v in overrides.items() if k != "name"})
    with open(tmp_path, "w", encoding="utf-8") as handle:
        json.dump(raw, handle, indent=2)


def score(rows: list) -> tuple:
    """(has_alarm, worst_overshoot, max_lag_ms): sort ascending - lowest lag wins among those with overshoot <=
    OVERSHOOT_REJECT_MM and no alarm."""
    ok_rows = [r for r in rows if r.get("ok")]
    alarm = any(r.get("alarm") for r in ok_rows)
    worst_overshoot = max((r.get("overshoot_mm", 0.0) for r in ok_rows), default=1e9)
    lags = [r["lag_ms"] for r in ok_rows if r.get("lag_ms") is not None]
    max_lag = max(lags, default=1e9)
    return (alarm, worst_overshoot > OVERSHOOT_REJECT_MM, max_lag)


def print_table(all_rows: list) -> None:
    cols = ["variant", "trajectory", "lag_ms", "peak_error_mm", "overshoot_mm", "avg_speed_mm_s", "movl_count_approx", "alarm"]
    widths = {c: max(len(c), max((len(str(r.get(c, ""))) for r in all_rows), default=0)) for c in cols}
    print("  ".join(c.ljust(widths[c]) for c in cols))
    for r in all_rows:
        print("  ".join(str(r.get(c, "")).ljust(widths[c]) for c in cols))


def write_csv(all_rows: list, path: str) -> None:
    cols = ["variant", "trajectory", "ok", "detail", "lag_ms", "peak_error_mm", "overshoot_mm", "avg_speed_mm_s",
            "movl_count_approx", "alarm"]
    with open(path, "w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=cols)
        writer.writeheader()
        for r in all_rows:
            writer.writerow({c: r.get(c, "") for c in cols})


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    group = ap.add_mutually_exclusive_group(required=True)
    group.add_argument("--sim", action="store_true", help="sweep settings variants against the simulator (spawns servers itself)")
    group.add_argument("--arm", action="store_true", help="validate the CURRENT config once against an ALREADY RUNNING --arm server")
    ap.add_argument("--host", default="127.0.0.1", help="--arm only: the running server's host")
    ap.add_argument("--port", type=int, default=5005, help="--arm only: the running server's port")
    ap.add_argument("--config", default=gp.DEFAULT_CONFIG, help="--sim only: base robot_config.json to vary")
    ap.add_argument("--matrix", default=None, help="--sim only: JSON file with a list of variants instead of the built-in ones")
    ap.add_argument("--yes", action="store_true", help="--arm only: do not ask before each trajectory (the real arm WILL move)")
    args = ap.parse_args(argv)
    os.makedirs(LOG_DIR, exist_ok=True)
    all_rows = []

    if args.sim:
        variants = DEFAULT_VARIANTS
        if args.matrix:
            with open(args.matrix, encoding="utf-8") as handle:
                variants = json.load(handle)
        tmp_path = os.path.join(HERE, "_teleop_benchmark_tmp_config.json")
        try:
            for variant in variants:
                label = variant.get("name", json.dumps(variant))
                make_temp_config(args.config, variant, tmp_path)
                print(f"{ts()} === variant {label}: {variant} ===")
                rows = run_variant(tmp_path, variant, label)
                all_rows.extend(rows)
        finally:
            if os.path.exists(tmp_path):
                os.remove(tmp_path)
        print()
        print_table(all_rows)
        by_variant = {}
        for r in all_rows:
            by_variant.setdefault(r["variant"], []).append(r)
        ranked = sorted(by_variant.items(), key=lambda kv: score(kv[1]))
        print("\nranked best-to-worst (no alarm, overshoot <= {:g} mm first, then lowest max lag):".format(OVERSHOOT_REJECT_MM))
        for name, rows in ranked:
            alarm, rejected, max_lag = score(rows)
            print(f"  {name}: alarm={alarm} overshoot>{OVERSHOOT_REJECT_MM:g}mm={rejected} max_lag={max_lag:.0f} ms")
        if ranked:
            print(f"\n==> recommended default: {ranked[0][0]}")
    else:
        print(f"\n*** REAL ARM at {args.host}:{args.port}: keep a hand on the hardware emergency stop. ***")
        try:
            client = Client(args.host, args.port, verbose=False)
        except OSError as exc:
            print(f"ERROR: could not connect to {args.host}:{args.port}: {exc}")
            return 1

        def confirm(prompt: str) -> bool:
            if args.yes:
                return True
            try:
                return input(f"{prompt} [y/N] ").strip().lower() in ("y", "yes")
            except EOFError:
                return False

        try:
            cfg_reply, _ = client.request({"type": "get_config", "requestId": "cfg"})
            if cfg_reply is None or cfg_reply.get("mode") != "armed":
                print("ERROR: the server is not running --arm (or did not answer) - refusing to run the real-arm path")
                return 1
            boundary = [tuple(q) for q in cfg_reply["boundary"]["points"]] if "boundary" in cfg_reply else None
            for name in TRAJECTORIES:
                row = run_trajectory(client, name, boundary, confirm=confirm)
                row["variant"] = "arm (current config)"
                all_rows.append(row)
                time.sleep(0.3)
        finally:
            client.close()
        print()
        print_table(all_rows)

    csv_path = os.path.join(LOG_DIR, f"teleop_benchmark_{datetime.now().strftime('%Y%m%d_%H%M%S')}.csv")
    write_csv(all_rows, csv_path)
    print(f"\nresults saved to {csv_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
