#!/usr/bin/env python3
"""server_test.py - step-by-step TCP client for robot_server.py (standard library only).

Sends exactly the Maintenance messages Unity sends and checks each result itself: every step ends in PASS / FAIL
(with the server's own reason) and a summary table is printed at the end. Use it FIRST against the simulator, then
against the real arm, BEFORE trying the Quest app - if a step fails here, Unity is not the problem.

    python robot_server.py --sim                     (terminal 1: simulated MG400, same server code)
    python server_test.py --auto                     (terminal 2: runs every step, no questions)

    python robot_server.py --arm                     (terminal 1: REAL arm - keep a hand on the hardware E-stop)
    python server_test.py                            (terminal 2: asks y/N before every step that moves or toggles)

    --host 192.168.1.20 --port 5005                  another server address

Steps (in order - the same order as the Quest flow: connect, move to start, then control):
  1 connect            TCP connect + get_config (prints version, mode sim/armed, speeds, boundary, start pose)
  2 get_pose           the reply is fresh (age_ms < 200) and arrives within 50 ms
  3 move_to_start      the arm goes to the FIXED start pose (robot_config.json maintenance.start_pose): first
                       straight up to safe_z at the current xy, then across at safe_z, then the start z and r.
                       PASS if the server reports at_start AND a fresh pose read afterwards shows the arm stopped
                       within 1 mm (1 deg) of the start pose, and the arm never moved sideways below safe_z
  4 grip on / off      grip_state on, wait the server's grip_cooldown_s, grip_state off; a too-early toggle must be
                       refused with "Wait"
  5 teleop z           holds teleop for 3 s moving z DOWN 50 mm, then 3 s back UP 50 mm (the arm is at the start
                       pose, z = safe_z, the top limit); PASS if each leg MOVED >= 40 mm; prints a (t, z) table
  5z zjog              jogs z DOWN then UP via zjog for 2 s each at 20 mm/s (x/y/r locked, no teleop target) - the
                       server-side stand-in for the Quest thumbstick; PASS if each leg moved >= 20 mm
  6 teleop x lag       slides the target 100 mm in x (or y) over 2 s at 10 Hz; prints target / actual / lag;
                       PASS if the arm ends within 5 mm of the target and teleop ran continuously
  7 boundary           holds a target far outside the boundary for 2 s: PASS if the server answers
                       "Limit reached", its clamped point is inside the inset boundary and the arm never leaves the
                       taught boundary; the arm stops on the inset edge (the boundary is still the one you taught)
  8 estop / reset      E-STOP while following: the arm stops, teleop and grip are refused while latched,
                       estop_reset, then a short teleop works again
Afterwards: move_to_start again (back to the start pose).
"""

from __future__ import annotations

import argparse
import json
import math
import queue
import socket
import sys
import threading
import time
from datetime import datetime


def ts() -> str:
    return datetime.now().strftime("%H:%M:%S.%f")[:-3]


class Client:
    """One TCP connection. A reader thread prints every message except the 10 Hz robot_pose stream (only kept as
    `latest_pose`), and hands replies to whoever waits for their requestId."""

    def __init__(self, host: str, port: int, connect_timeout: float = 5.0, verbose: bool = True):
        self.sock = socket.create_connection((host, port), timeout=connect_timeout)
        self.sock.settimeout(None)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.verbose = verbose
        self._send_lock = threading.Lock()
        self._waiters: dict = {}
        self._lock = threading.Lock()
        self.latest_pose: dict | None = None
        self.pose_count = 0
        self.events: list = []                     # (monotonic time, message) of every non-pose message
        self._running = True
        self.closed = False
        self._thread = threading.Thread(target=self._read_loop, name="reader", daemon=True)
        self._thread.start()

    def send(self, obj: dict, quiet: bool = False) -> None:
        line = json.dumps(obj, separators=(",", ":"))
        if self.verbose and not quiet:
            print(f"{ts()} -> {line}")
        with self._send_lock:
            self.sock.sendall((line + "\n").encode("utf-8"))

    def request(self, obj: dict, timeout: float = 3.0, quiet: bool = False):
        """Sends obj (with its requestId) and returns (reply or None, seconds)."""
        q: "queue.Queue" = queue.Queue()
        with self._lock:
            self._waiters[obj["requestId"]] = q
        t0 = time.perf_counter()
        try:
            self.send(obj, quiet)
            return q.get(timeout=timeout), time.perf_counter() - t0
        except queue.Empty:
            return None, time.perf_counter() - t0
        finally:
            with self._lock:
                self._waiters.pop(obj["requestId"], None)

    def events_since(self, t0: float, kind: str | None = None) -> list:
        with self._lock:
            return [m for t, m in self.events if t >= t0 and (kind is None or m.get("type") == kind)]

    def _read_loop(self) -> None:
        buf = b""
        while self._running:
            try:
                data = self.sock.recv(65536)
            except OSError:
                break
            if not data:
                print(f"{ts()} !! the server closed the connection")
                break
            buf += data
            while b"\n" in buf:
                raw, buf = buf.split(b"\n", 1)
                try:
                    msg = json.loads(raw)
                except json.JSONDecodeError:
                    continue
                if not isinstance(msg, dict):
                    continue
                rid = msg.get("requestId")
                with self._lock:
                    waiter = self._waiters.get(rid) if rid else None
                if msg.get("type") == "robot_pose":
                    with self._lock:
                        self.latest_pose = msg
                        self.pose_count += 1
                    if waiter is not None:
                        waiter.put(msg)
                    continue
                if msg.get("type") == "ping":
                    self.send({"type": "pong"}, quiet=True)
                    continue
                with self._lock:
                    self.events.append((time.monotonic(), msg))
                if self.verbose:
                    print(f"{ts()} <- {json.dumps(msg, separators=(',', ':'))}")
                if waiter is not None:
                    waiter.put(msg)
        self._running = False
        self.closed = True

    def close(self) -> None:
        self._running = False
        try:
            self.sock.close()
        except OSError:
            pass


# -- geometry (same rules as maintenance.py, for checking the server's answers) ------------------------------------
def _on_segment(ax, ay, bx, by, x, y, tol) -> bool:
    dx, dy = bx - ax, by - ay
    length_sq = dx * dx + dy * dy
    t = 0.0 if length_sq < 1e-12 else max(0.0, min(1.0, ((x - ax) * dx + (y - ay) * dy) / length_sq))
    return math.hypot(ax + dx * t - x, ay + dy * t - y) <= tol


def inside(poly, x, y, tol=0.05) -> bool:
    n = len(poly)
    if any(_on_segment(*poly[i], *poly[(i + 1) % n], x, y, tol) for i in range(n)):
        return True
    hit, j = False, n - 1
    for i in range(n):
        (xi, yi), (xj, yj) = poly[i], poly[j]
        if (yi > y) != (yj > y) and x < xi + (xj - xi) * (y - yi) / (yj - yi):
            hit = not hit
        j = i
    return hit


class Tester:
    def __init__(self, client: Client, auto: bool):
        self.c = client
        self.auto = auto
        self.results: list = []          # (step, PASS/FAIL/SKIP, detail)
        self.cfg: dict = {}
        self.seq = 0

    # -- helpers --------------------------------------------------------------------------------------------------
    def ask(self, prompt: str) -> bool:
        if self.auto:
            return True
        try:
            return input(f"\n{prompt} [y/N] ").strip().lower() in ("y", "yes")
        except EOFError:
            return False

    def record(self, step: str, ok: bool | None, detail: str) -> bool:
        verdict = "SKIP" if ok is None else ("PASS" if ok else "FAIL")
        self.results.append((step, verdict, detail))
        print(f"   ==> {step}: {verdict} - {detail}")
        return bool(ok)

    def pose(self, tag: str = "p"):
        self.seq += 1
        reply, dt = self.c.request({"type": "get_pose", "requestId": f"{tag}{self.seq}"}, quiet=True)
        if reply is None or reply.get("type") != "robot_pose":
            return None, dt
        return reply, dt

    def teleop(self, x, y, z) -> None:
        self.seq += 1
        self.c.send({"type": "teleop", "seq": self.seq, "enable": True, "x": round(x, 2), "y": round(y, 2),
                     "z": round(z, 2), "mode": "live"}, quiet=True)

    def release(self) -> None:
        self.c.send({"type": "teleop", "enable": False})
        end = time.monotonic() + 3.0
        while time.monotonic() < end:
            p, _ = self.pose("rel")
            if p is not None and not p.get("following") and not p.get("moving"):
                return
            time.sleep(0.05)

    def zjog(self, vz: float) -> None:
        self.seq += 1
        self.c.send({"type": "zjog", "seq": self.seq, "vz": round(vz, 2)}, quiet=True)

    def hold_zjog(self, vz: float, seconds: float, sample_every: float = 0.2):
        """Sends zjog at 10 Hz like Unity (fixed vz mm/s), samples get_pose; returns [(t, pose)]."""
        samples = []
        t0 = time.monotonic()
        next_send = next_sample = 0.0
        while (t := time.monotonic() - t0) < seconds:
            if t >= next_send:
                self.zjog(vz)
                next_send += 0.1
            if t >= next_sample:
                p, _ = self.pose("hz")
                if p is not None:
                    samples.append((t, p))
                next_sample += sample_every
            time.sleep(0.01)
        return samples

    def hold(self, target_fn, seconds: float, sample_every: float = 0.2):
        """Sends teleop at 10 Hz like Unity (target_fn(t) -> x, y, z), samples get_pose; returns [(t, target, pose)]."""
        samples = []
        t0 = time.monotonic()
        next_send = next_sample = 0.0
        while (t := time.monotonic() - t0) < seconds:
            if t >= next_send:
                self.teleop(*target_fn(t))
                next_send += 0.1
            if t >= next_sample:
                p, _ = self.pose("h")
                if p is not None:
                    samples.append((t, target_fn(t), p))
                next_sample += sample_every
            time.sleep(0.01)
        return samples

    def reasons_since(self, t0: float) -> list:
        out = []
        for m in self.c.events_since(t0):
            if m.get("type") in ("teleop_state", "cmd_error") and m.get("reason"):
                out.append(m["reason"])
        return out

    # -- steps ------------------------------------------------------------------------------------------------------
    def step_connect(self) -> bool:
        reply, dt = self.c.request({"type": "get_config", "requestId": "cfg"}, timeout=3.0, quiet=False)
        if reply is None:
            return self.record("1 connect", False, "no config reply within 3 s")
        self.cfg = reply
        speed = reply.get("speed", {})
        print(f"   server {reply.get('version')} mode={reply.get('mode')} safe_z={reply.get('safe_z')} "
              f"z_low={reply.get('z_low')} speeds={speed} frames User {reply.get('user_frame')}/Tool {reply.get('tool_frame')} "
              f"start_pose={reply.get('start_pose')}")
        if "boundary" not in reply:
            return self.record("1 connect", False, "config has no maintenance boundary (server started --dry-run?)")
        if not isinstance(reply.get("start_pose"), list) or len(reply["start_pose"]) != 4:
            return self.record("1 connect", False, "config has no start_pose (robot_config.json maintenance.start_pose)")
        return self.record("1 connect", True, f"config in {dt * 1000:.0f} ms, mode {reply.get('mode')}")

    def step_get_pose(self) -> bool:
        times, ages, p = [], [], None
        for _ in range(10):
            p, dt = self.pose("gp")
            if p is None:
                return self.record("2 get_pose", False, "no robot_pose reply (see the server console for the reason)")
            times.append(dt)
            ages.append(p.get("age_ms", 9999))
            time.sleep(0.05)
        print(f"   pose ({p['x']}, {p['y']}, {p['z']}) mode {p['mode']}; reply {max(times) * 1000:.1f} ms max, "
              f"pose age {max(ages)} ms max")
        return self.record("2 get_pose", max(times) < 0.05 and max(ages) < 200,
                           f"slowest reply {max(times) * 1000:.1f} ms (< 50), oldest pose {max(ages)} ms (< 200)")

    def step_grip(self) -> bool:
        cooldown = float(self.cfg.get("grip_cooldown_s", 2.0))
        reply, _ = self.c.request({"type": "grip", "on": True, "requestId": "grip_on"}, timeout=6.0)
        if reply is None or reply.get("type") != "grip_state" or reply.get("on") is not True:
            return self.record("4 grip", False, f"grip on: {reply}")
        early, _ = self.c.request({"type": "grip", "on": False, "requestId": "grip_early"}, timeout=2.0)
        early_ok = early is not None and early.get("type") == "cmd_error" and "Wait" in early.get("reason", "")
        time.sleep(cooldown + 0.2)
        reply, _ = self.c.request({"type": "grip", "on": False, "requestId": "grip_off"}, timeout=6.0)
        off_ok = reply is not None and reply.get("type") == "grip_state" and reply.get("on") is False
        p, _ = self.pose("g")
        flag_ok = p is not None and p.get("grip") is False
        return self.record("4 grip", early_ok and off_ok and flag_ok,
                           f"on OK, early toggle refused={early_ok}, off={off_ok}, robot_pose grip flag off={flag_ok}")

    def step_move_to_start(self, name: str = "3 move_to_start") -> bool:
        before, _ = self.pose("m")
        safe_z = self.cfg.get("safe_z", 0.0)
        sx, sy, sz, sr = self.cfg["start_pose"]
        # watch the robot_pose stream while it moves: no sideways motion below safe_z (it must go straight up first)
        sideways = []
        watching = threading.Event()
        watching.set()

        def watch():
            while watching.is_set():
                q = self.c.latest_pose
                if q and before and q["z"] < safe_z - 0.5 and math.dist((q["x"], q["y"]), (before["x"], before["y"])) > 0.5:
                    sideways.append((q["x"], q["y"], q["z"]))
                time.sleep(0.05)
        watcher = threading.Thread(target=watch, daemon=True)
        watcher.start()
        try:
            reply, dt = self.c.request({"type": "move_to_start", "requestId": f"start{self.seq}"}, timeout=60.0)
        finally:
            watching.clear()
            watcher.join(1.0)
        if reply is None or reply.get("type") != "move_to_start_done":
            return self.record(name, False, f"{reply.get('reason') if reply else 'no reply within 60 s'}")
        time.sleep(0.15)
        after, _ = self.pose("m")      # a FRESH pose read after the reply
        def near(q):
            return (q is not None and abs(q["x"] - sx) <= 1.0 and abs(q["y"] - sy) <= 1.0 and abs(q["z"] - sz) <= 1.0
                    and abs((q["r"] - sr + 180.0) % 360.0 - 180.0) <= 1.0)
        fresh_ok = after is not None and after.get("age_ms", 9999) < 200 and not after.get("moving", True)
        ok = bool(reply.get("at_start")) and near(after) and fresh_ok and not sideways
        moved = "" if before is None else f" from ({before['x']}, {before['y']}, {before['z']})"
        got = "no pose" if after is None else f"({after['x']}, {after['y']}, {after['z']}, r {after['r']})"
        return self.record(name, ok, f"start pose ({sx}, {sy}, {sz}, r {sr}){moved} in {dt:.1f} s: server at_start="
                                     f"{reply.get('at_start')}, fresh still pose {got} within 1 mm={near(after)}, "
                                     f"sideways below safe_z={len(sideways)} samples")

    def step_teleop_z(self) -> bool:
        p, _ = self.pose("z")
        if p is None:
            return self.record("5 teleop z", False, "no pose")
        x, y, z0 = p["x"], p["y"], p["z"]
        low = self.cfg.get("z_low", -1e9)
        if z0 - 50.0 < low + 5.0:
            return self.record("5 teleop z", None, f"z {z0} too close to the table for -50 mm; run move_to_start")
        t0 = time.monotonic()
        down = self.hold(lambda t: (x, y, z0 - 50.0 * min(t / 3.0, 1.0)), 3.5)
        p_mid, _ = self.pose("z")
        up = self.hold(lambda t: (x, y, (z0 - 50.0) + 50.0 * min(t / 3.0, 1.0)), 3.5)
        self.release()
        p_end, _ = self.pose("z")
        print("   t(s)   target z   actual z")
        for t, target, q in down + up:
            print(f"   {t:5.1f}   {target[2]:8.1f}   {q['z']:8.1f}")
        if p_mid is None or p_end is None:
            return self.record("5 teleop z", False, "lost the pose")
        moved_down, moved_up = z0 - p_mid["z"], p_end["z"] - p_mid["z"]
        reasons = [r for r in self.reasons_since(t0) if r not in ("stopped", "enable=false (button released)")]
        ok = moved_down >= 40.0 and moved_up >= 40.0
        detail = f"down {moved_down:.1f} mm, up {moved_up:.1f} mm (each must be >= 40) - {'MOVED' if ok else 'NOT MOVED'}"
        if reasons:
            detail += f"; server said: {reasons[:3]}"
        return self.record("5 teleop z", ok, detail)

    def step_zjog(self) -> bool:
        p, _ = self.pose("zj")
        if p is None:
            return self.record("5z zjog", False, "no pose")
        z0 = p["z"]
        t0 = time.monotonic()
        down = self.hold_zjog(-20.0, 2.0)
        p_mid, _ = self.pose("zj")
        up = self.hold_zjog(20.0, 2.0)
        p_end, _ = self.pose("zj")
        if p_mid is None or p_end is None:
            return self.record("5z zjog", False, "lost the pose")
        moved_down, moved_up = z0 - p_mid["z"], p_end["z"] - p_mid["z"]
        reasons = [r for r in self.reasons_since(t0) if r not in ("stopped", "enable=false (button released)")]
        ok = moved_down >= 20.0 and moved_up >= 20.0
        detail = f"down {moved_down:.1f} mm, up {moved_up:.1f} mm (commanded 20 mm/s for 2 s = 40 mm each; each " \
                 f"must be >= 20) - {'MOVED' if ok else 'NOT MOVED'}"
        if reasons:
            detail += f"; server said: {reasons[:3]}"
        return self.record("5z zjog", ok, detail)

    def step_teleop_lag(self) -> bool:
        p, _ = self.pose("x")
        if p is None:
            return self.record("6 teleop lag", False, "no pose")
        x0, y0, z0 = p["x"], p["y"], p["z"]
        inset = [tuple(q) for q in self.cfg["boundary"]["points"]]
        direction = None
        for dx, dy in ((100, 0), (-100, 0), (0, 100), (0, -100)):
            if all(inside(inset, x0 + dx * k / 10, y0 + dy * k / 10) for k in range(11)):
                direction = (dx, dy)
                break
        if direction is None:
            return self.record("6 teleop lag", None, "no free 100 mm straight line from here inside the boundary")
        dx, dy = direction

        def target(t):
            k = min(t / 2.0, 1.0)
            return x0 + dx * k, y0 + dy * k, z0
        t0 = time.monotonic()
        samples = self.hold(target, 3.0, sample_every=0.1)
        self.release()
        end, _ = self.pose("x")
        print("   t(s)   target    actual    lag(mm)")
        lags = []
        for t, tg, q in samples:
            lag = math.hypot(tg[0] - q["x"], tg[1] - q["y"])
            lags.append(lag)
            print(f"   {t:5.2f}  ({tg[0]:7.1f},{tg[1]:7.1f})  ({q['x']:7.1f},{q['y']:7.1f})  {lag:6.1f}")
        final = math.hypot(x0 + dx - end["x"], y0 + dy - end["y"]) if end else 999.0
        errors = [r for r in self.reasons_since(t0) if r not in ("stopped", "enable=false (button released)")]
        ok = final <= 5.0 and not any("failed" in r or "did not start" in r or "watchdog" in r for r in errors)
        return self.record("6 teleop lag", ok, f"max lag {max(lags, default=0):.1f} mm, final error {final:.1f} mm"
                           + (f"; server said: {errors[:3]}" if errors else ""))

    def step_boundary(self) -> bool:
        raw = [tuple(q) for q in self.cfg["boundary_raw"]["points"]]
        inset = [tuple(q) for q in self.cfg["boundary"]["points"]]
        p, _ = self.pose("b")
        if p is None:
            return self.record("7 boundary", False, "no pose")
        cx = sum(q[0] for q in inset) / len(inset)
        cy = sum(q[1] for q in inset) / len(inset)
        ux, uy = p["x"] - cx, p["y"] - cy
        length = math.hypot(ux, uy) or 1.0
        far = (p["x"] + ux / length * 2000.0, p["y"] + uy / length * 2000.0)
        t0 = time.monotonic()
        samples = self.hold(lambda t: (far[0], far[1], p["z"]), 4.0, sample_every=0.1)
        self.release()
        states = [m for m in self.c.events_since(t0, "teleop_state") if m.get("clamped")]
        left = [(q["x"], q["y"]) for _, _, q in samples if not inside(raw, q["x"], q["y"], 1.0)]
        clamp_inside = bool(states) and all(inside(inset, m["x"], m["y"]) for m in states if "x" in m)
        said = bool(states) and "Limit reached" in states[0].get("reason", "")
        end, _ = self.pose("b")
        return self.record("7 boundary", said and clamp_inside and not left,
                           f"target ({far[0]:.0f}, {far[1]:.0f}) far outside: 'Limit reached'={said}, clamped point "
                           f"inside inset={clamp_inside}, arm left the taught boundary {len(left)} times, "
                           f"stopped at ({end['x'] if end else '?'}, {end['y'] if end else '?'})")

    def step_estop(self) -> bool:
        p, _ = self.pose("e")
        if p is None:
            return self.record("8 estop", False, "no pose")
        inset = [tuple(q) for q in self.cfg["boundary"]["points"]]
        cx = sum(q[0] for q in inset) / len(inset)
        cy = sum(q[1] for q in inset) / len(inset)
        d = math.hypot(cx - p["x"], cy - p["y"]) or 1.0
        goal = (p["x"] + (cx - p["x"]) / d * 80.0, p["y"] + (cy - p["y"]) / d * 80.0, p["z"])
        self.hold(lambda t: goal, 0.4)
        t0 = time.monotonic()
        self.c.send({"type": "estop"})
        time.sleep(0.6)
        a, _ = self.pose("e")
        time.sleep(0.5)
        b, _ = self.pose("e")
        stopped = a is not None and b is not None and math.dist((a["x"], a["y"], a["z"]), (b["x"], b["y"], b["z"])) < 0.5
        self.teleop(*goal)
        grip, _ = self.c.request({"type": "grip", "on": True, "requestId": "grip_estop"}, timeout=2.0)
        time.sleep(0.3)
        teleop_refused = any("E-STOP" in r for r in self.reasons_since(t0))
        grip_refused = grip is not None and grip.get("type") == "cmd_error" and "E-STOP" in grip.get("reason", "")
        latched = any(m.get("active") is True for m in self.c.events_since(t0, "estop_state"))
        self.c.send({"type": "teleop", "enable": False})
        self.c.send({"type": "estop_reset"})
        time.sleep(1.0)
        before, _ = self.pose("e")
        t1 = time.monotonic()
        self.hold(lambda t: (before["x"] + (cx - before["x"]) / d * 20.0, before["y"] + (cy - before["y"]) / d * 20.0,
                             before["z"]), 2.0)
        self.release()
        after, _ = self.pose("e")
        moved_again = after is not None and math.dist((before["x"], before["y"]), (after["x"], after["y"])) >= 10.0
        if not moved_again:
            print(f"   after reset the server said: {self.reasons_since(t1)[:3]}")
        ok = stopped and teleop_refused and grip_refused and latched and moved_again
        return self.record("8 estop", ok, f"arm stopped={stopped}, estop_state latched={latched}, teleop refused="
                                          f"{teleop_refused}, grip refused={grip_refused}, teleop after reset moved={moved_again}")

    def run(self) -> int:
        if not self.step_connect():
            return self.summary()
        self.step_get_pose()
        mode = self.cfg.get("mode")
        if mode == "armed":
            print("\n*** REAL ARM: keep a hand on the hardware emergency stop. Clear the area around the arm. ***")
        steps = [
            ("move_to_start: lift STRAIGHT UP to safe_z, across at safe_z to the start pose, then its z and r?",
             self.step_move_to_start),
            ("Toggle suction ON then OFF (valve pulses)?", self.step_grip),
            ("teleop z: hold 3 s moving 50 mm DOWN, then 3 s 50 mm back UP?", self.step_teleop_z),
            ("zjog: jog DOWN then UP for 2 s each (thumbstick stand-in)?", self.step_zjog),
            ("teleop lag: slide 100 mm sideways over 2 s?", self.step_teleop_lag),
            ("boundary: push the target far OUTSIDE the boundary for 4 s (the arm stops on the inset edge)?",
             self.step_boundary),
            ("estop: start a short teleop, E-STOP it, check the latch, reset, short teleop again?", self.step_estop),
            ("finish: move_to_start (back to the start pose)?", lambda: self.step_move_to_start("9 final move_to_start")),
        ]
        for prompt, step in steps:
            if self.c.closed:
                break
            if self.ask(prompt):
                try:
                    step()
                except KeyboardInterrupt:
                    raise
                except Exception as exc:       # noqa: BLE001 - report and continue with the next step
                    self.record(step.__name__ if hasattr(step, "__name__") else "step", False, f"crashed: {exc!r}")
            else:
                self.results.append((prompt.split(":")[0], "SKIP", "skipped"))
        return self.summary()

    def summary(self) -> int:
        print("\n=================== SUMMARY ===================")
        for step, verdict, detail in self.results:
            print(f"{verdict:4}  {step:22}  {detail}")
        failed = [r for r in self.results if r[1] == "FAIL"]
        print(f"{len(self.results) - len(failed)} ok/skipped, {len(failed)} failed")
        return 1 if failed else 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=5005)
    ap.add_argument("--auto", action="store_true", help="run every step without asking (use with --sim)")
    ap.add_argument("--quiet", action="store_true", help="do not print every message")
    args = ap.parse_args(argv)
    print(f"{ts()} connecting to {args.host}:{args.port} ...")
    try:
        client = Client(args.host, args.port, verbose=not args.quiet)
    except OSError as exc:
        print(f"ERROR: could not connect to {args.host}:{args.port}: {exc}")
        print("Check: robot_server.py is running, the host/port match, the firewall allows the port.")
        return 1
    tester = Tester(client, args.auto)
    try:
        return tester.run()
    except KeyboardInterrupt:
        print("\ninterrupted: sending teleop enable=false")
        try:
            client.send({"type": "teleop", "enable": False})
        except OSError:
            pass
        return tester.summary()
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
