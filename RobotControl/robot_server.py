#!/usr/bin/env python3
"""robot_server.py - TCP server between the Unity app and the MG400 (our own code, no bridge).

    python robot_server.py --sim           SIMULATED MG400 (mg400_sim.py): same code path as --arm, no robot contact
    python robot_server.py --arm           ARMED: the real robot at robot_ip moves
    python robot_server.py --dry-run       orders are only logged and answered (no robot, no maintenance motion)
    options: --host 0.0.0.0 --port 5005 --config FILE --log-dir DIR --max-age S --order-speed P (1..100)
             --sim-latency 20,80 --sim-query-latency 3,10 --sim-start x,y,z,r --sim-fault-notstart N
Without --arm / --dry-run the server starts in --sim.

Protocol (one JSON object per line, UTF-8; Docs/Robot_TCP_Interface.md):
  orders       {"type":"order",...} -> ack + status queued|picking|packing|delivering|done|error. One order = one
               cycle: store flow per gem, bow, push, conveyor DO2 run. Orders wait in a FIFO queue. A failed
               step sends status error with message "failed: <step> ..." (+ field "step") and PAUSES the queue until
               {"type":"resume"} or estop_reset. Previously: status picking|packing|done|error      (unchanged; optional gift fields
               giftWrap, boxStyle, ribbonColor, message, giftPrice are logged and do not change the motion)
  maintenance  get_config, get_pose, teleop {enable,x,y,z,seq}, grip {on}, move_to_start, estop, estop_reset
  stream       robot_pose at 10 Hz (from the feedback cache, with age_ms)
Orders and maintenance never run together ("robot busy").

Threads (the design that fixes "watchdog fired although Unity was sending"):
  * one reader thread per client: parses lines, stamps the RECEIPT time, never waits for the robot
  * "robot": the ONE worker that sends robot commands (orders, teleop segments, move_to_start, grip pulses)
  * "feedback": polls GetPose + RobotMode as fast as allowed (target 25 Hz) into a cache with a timestamp
  * "pose": 10 Hz ticker - teleop watchdog (receipt time) + robot_pose broadcast from the cache
  * E-STOP robot I/O (ResetRobot / DO OFF) runs on a short-lived thread of its own

Teleop retargeting: the MG400 queues motion commands and has no "replace the running move" command. The follow loop
therefore streams SHORT MovL segments (<= teleop_step_mm) from the last commanded end point toward the newest clamped
target, keeping at most one segment queued ahead of the arm (next one is sent when the arm is within one segment of
the queued end), at most 10 Hz, with CP blending when the firmware accepts it. Every segment heads for the NEWEST
target, so a changed target takes effect after at most one queued segment. Release / watchdog / new command ->
ResetRobot (normal stop, clears the queue). A segment sent while the arm stands still must show RobotMode 7 or a pose
change within 0.5 s, otherwise the follow stops with "accepted but not started".
"""

from __future__ import annotations

import argparse
import dataclasses
import json
import logging
import math
import os
import queue
import socket
import sys
import threading
import time
from collections import OrderedDict, deque
from datetime import datetime

import gem_picker as gp
import maintenance as mt
import mg400
import state_publisher
import stock

SIM_FULL_SPEED_MM_S = 600.0    # advisory only (matches mg400_sim.py's modeled 100% speed): used purely to print an
                                # estimated Cartesian speed in the setup log line, never in any control/safety logic
MAX_ITEMS = 9
SLOT_MIN, SLOT_MAX = 1, 9
MAX_AGE_S = 600.0
MAX_QUEUE = 50
MAX_LINE = 1 << 20

SERVER_VERSION = "3.0 (single robot worker + feedback poller, queued-segment teleop, --sim)"
HANDLED_TYPES = ("ping", "pong", "order", "resume", "estop", "estop_reset", "teleop", "zjog", "grip", "move_to_start",
                 "get_config", "get_pose", "set_live_speed", "stock", "stock_reset", "client_hello", "hello")

POLL_HZ = 25.0                 # feedback poller target rate
STALE_POSE_S = 0.5             # a cached pose older than this is not used to start teleop
START_CHECK_S = 0.5            # a segment sent from standstill must visibly start within this time
SEND_PERIOD_S = 0.1            # teleop segments default (10 Hz): fallback when Maint has no send_hz (dry run)
CP_RATIO = 50                  # continuous-path blending default: fallback when Maint has no cp_ratio

slog = logging.getLogger("robot_server")


class Client:
    """One connected Unity app."""

    def __init__(self, sock: socket.socket, addr):
        self.sock, self.addr = sock, addr
        self.alive = True
        self.role = "app"                  # "tool" (demo_orders.py, gem_picker.py stock) announces itself with client_hello
        self.first_seen = False            # the first message decides whether this connection starts a new session
        self.idle_gap = 0.0                # seconds with no app client connected before this one connected
        self.others = 0                    # app clients that were already connected
        self.reset_checked = False
        self._lock = threading.Lock()

    def send(self, obj: dict) -> bool:
        data = (json.dumps(obj, separators=(",", ":")) + "\n").encode("utf-8")
        with self._lock:
            if not self.alive:
                return False
            try:
                self.sock.sendall(data)
                return True
            except OSError:
                self.alive = False
                return False

    def close(self) -> None:
        self.alive = False
        try:
            self.sock.close()
        except OSError:
            pass


GIFT_FIELDS = ("giftWrap", "boxStyle", "ribbonColor", "message", "giftPrice")


def gift_info(msg: dict) -> dict:
    """The optional gift fields of an order, for the log only (never used for motion). Unknown types are kept as
    their repr, long texts are cut, line breaks flattened."""
    gift = {}
    for key in GIFT_FIELDS:
        if key not in msg:
            continue
        value = msg[key]
        if isinstance(value, str):
            value = " ".join(value.split())
            value = value[:80] + ("..." if len(value) > 80 else "")
        elif not isinstance(value, (bool, int, float)) and value is not None:
            value = repr(value)[:80]
        gift[key] = value
    return gift


class Job:
    def __init__(self, order_id: str, picks: list, items: list, gift: dict | None = None):
        self.order_id, self.picks, self.items = order_id, picks, items
        self.gift = gift or {}


class GripPulse:
    """One suction toggle as timed DO steps, run by the robot worker without blocking it (so the arm keeps
    following during the pulse). on:  DO_blow OFF, DO_vac ON, wait pulse, DO_vac OFF.
    off: DO_vac OFF, DO_blow ON, wait pulse, DO_blow OFF. Never both ON."""

    def __init__(self, cfg: gp.Config, on: bool, request_id, client, now: float):
        self.on, self.request_id, self.client = on, request_id, client
        vac, blow = cfg.vacuum_do, cfg.blow_do
        if on:
            self.steps = [(blow, 0, 0.0), (vac, 1, cfg.vacuum_pulse_s), (vac, 0, 0.0)]
        else:
            self.steps = [(vac, 0, 0.0), (blow, 1, cfg.release_pulse_s), (blow, 0, 0.0)]
        self.index = 0
        self.due = now

    @property
    def done(self) -> bool:
        return self.index >= len(self.steps)


class Server:
    def __init__(self, cfg: gp.Config, robot=None, dry_delay: float = 0.3, max_age: float = MAX_AGE_S,
                 out=None, clock=time.time, sleep=time.sleep, maint: mt.Maint | None = None,
                 config_path: str | None = None, poll_hz: float = POLL_HZ):
        self.cfg, self.robot = cfg, robot
        self.maint = maint
        self.config_path = config_path
        self.dry_delay, self.max_age, self.clock, self.sleep = dry_delay, max_age, clock, sleep
        self.poll_hz = poll_hz
        self.out = out or (lambda text: print(text, flush=True))
        self.clients: list[Client] = []
        self.clients_lock = threading.Lock()
        self.jobs: queue.Queue = queue.Queue()
        self.work: queue.Queue = queue.Queue()        # maintenance items for the robot worker
        self.grip_q: queue.Queue = queue.Queue()
        self.seen: OrderedDict = OrderedDict()
        self.lock = threading.RLock()
        self._say_lock = threading.Lock()
        self.estopped = False
        self.abort = threading.Event()
        self.current: Job | None = None
        self.queue_paused = ""                        # reason; set after a failed cycle, cleared by resume / estop_reset
        self.running = True
        self.threads: list = []
        self._reconnect = False
        self._setup_key = None
        # maintenance state (claimed under self.lock)
        self.maint_owner = None                       # None | "follow" | "zjog" | "oneshot"
        self.following = False
        self.latest = None                            # newest teleop target (x, y, z), unclamped
        self.latest_seq = None
        self.last_teleop_receipt = 0.0                # self.clock() at RECEIPT of the newest teleop message
        self._follow_generation = 0
        self._clamped = False
        self._last_clamp_broadcast = 0.0
        self._last_teleop_refusal = None
        self._needs_release = ""                    # set after a teleop FAILURE: no restart until enable=false
        # z jog state (Part A), same pattern as teleop follow
        self.zjogging = False
        self.latest_vz = 0.0                          # newest zjog vz (mm/s), unclamped
        self.last_zjog_receipt = 0.0                  # self.clock() at RECEIPT of the newest zjog message
        self._zjog_generation = 0
        self._last_zjog_refusal = None
        self._zjog_clamped = False
        self._last_zjog_clamp_broadcast = 0.0
        # r jog: rides on the zjog stream as "vr" (deg/s) - same job, watchdog, E-STOP and busy checks
        self.latest_vr = 0.0                          # newest zjog vr (deg/s), unclamped; 0 = r holds still
        self._rjog_dir = 0                            # sign of the last LOGGED vr (-1/0/+1), for "<- rjog" lines
        self._rjog_clamped = False
        self._last_reject = {}
        self._rx_times: deque = deque(maxlen=64)
        self._invalid_json_count = 0                  # lines dropped since the last "invalid JSON" log line
        self._invalid_json_last_log = 0.0              # self.clock() of that last log line (at most once a second)
        self._grip: GripPulse | None = None
        self._last_grip_request = -1e9                # monotonic time of the last ACCEPTED grip toggle
        self.last_grip_on = False
        self.sim_pose = tuple(cfg.safe_pose)          # dry run only
        self.sim_grip = False
        # feedback cache: written ONLY by the feedback thread (and the dry run), read by everyone
        self._cache_lock = threading.Lock()
        self._cached_pose = tuple(cfg.safe_pose) if robot is None else None
        self._cached_mode = mg400.MODE_IDLE if robot is None else None
        self._cached_t = time.monotonic() if robot is None else 0.0
        self._cache_seq = 0
        self._poll_times: deque = deque(maxlen=100)
        self._poll_error = ""
        self.alarm_ids: list = []
        self._estop_thread: threading.Thread | None = None
        self.stats = {"segments": 0, "not_started": 0}
        # tray / stock (in memory only) and the read-only state stream for the Digital Twin
        self.tray = stock.Tray(log=self.say)
        self._bow_step = ""                 # "attach" / "skipped": what the current order does about the bow (for the twin)
        self.last_session = None           # last Unity hello session id (a different id = fresh app start = tray reset)
        self.publisher: state_publisher.StatePublisher | None = None
        self.faults: list = []                        # simulated faults: ("alarm17", step) / ("suction_fail", slot), each fires once
        self._last_client_gone = time.monotonic()     # when the last app client disconnected (server start counts)
        self._step = {"name": "idle", "label": "", "index": 0, "total": 0}
        self._latched = "off"                         # suction valve as last commanded: vacuum / release / off
        self._conveyor_on = False
        self.last_event = ""
        self._cached_joints = None
        self._joint_tick = 0
        self.tray.reset("server start")

    # -- output ------------------------------------------------------------------------------------------------
    def say(self, text: str, console: bool = True) -> None:
        if console:
            with self._say_lock:
                self.out(f"{datetime.now().strftime('%H:%M:%S.%f')[:-3]} {text}")
        slog.info(text)
        if text.startswith("!!"):
            self.last_event = text[2:].strip()

    def _log_throttled(self, key: str, text: str, seconds: float = 1.0) -> None:
        now = time.monotonic()
        if now - self._last_reject.get(("_log", key), -9.0) < seconds:
            slog.info(text)
            return
        self._last_reject[("_log", key)] = now
        self.say(text)

    def _note_invalid_json(self, line: bytes) -> None:
        """A line that failed json.loads (e.g. a client-side format-string bug leaking a literal placeholder into
        a number) is ALWAYS silently dropped - handle_message never sees it, so a client stuck sending the same
        broken line would otherwise flood this log forever. Logs at most once a second, with how many were
        dropped since the last line. Safety: if z jog was active, do not wait for the 0.5 s watchdog - a client
        that can no longer form valid JSON cannot be trusted to send a stop either, so stop immediately."""
        self._invalid_json_count += 1
        now = time.monotonic()
        if now - self._invalid_json_last_log >= 1.0:
            dropped = self._invalid_json_count
            self._invalid_json_count = 0
            self._invalid_json_last_log = now
            self.say(f"ignored {dropped} line(s) that are not valid JSON (last: {line[:80]!r})")
        else:
            slog.info(f"ignored a line that is not valid JSON: {line[:80]!r}")
        if self.zjogging:
            self._stop_zjog("invalid JSON received while z jog was active")

    def broadcast(self, obj: dict) -> None:
        with self.clients_lock:
            clients = list(self.clients)
        for client in clients:
            client.send(obj)

    def status(self, order_id: str, status: str, message: str = "", **extra) -> None:
        self.say(f"-> status {order_id} {status}" + (f": {message}" if message else ""))
        self.last_event = f"order {order_id} {status}" + (f": {message}" if message else "")
        self.broadcast({"type": "status", "orderId": order_id, "status": status, "message": message, **extra})

    # -- message handling (reader threads: never wait for the robot) -----------------------------------------------
    def handle_message(self, client: Client, msg) -> None:
        if not isinstance(msg, dict):
            return
        kind = msg.get("type")
        if kind == "teleop":
            self.last_teleop_receipt = self.clock()
            self._rx_times.append(time.monotonic())
        elif kind == "zjog":
            self.last_zjog_receipt = self.clock()
            self._rx_times.append(time.monotonic())
        if not getattr(client, "first_seen", True):
            client.first_seen = True
            if kind == "client_hello":
                client.role = "tool" if msg.get("role") in ("tool", "demo", "cli") else "app"
            if kind != "hello":
                self._maybe_reset_on_connect(client)
        if kind == "hello":
            self._on_hello(client, msg)
        elif kind == "client_hello":
            pass
        elif kind in ("stock", "get_stock"):
            self._on_stock(client, msg)
        elif kind == "stock_reset":
            self.tray.reset(f"stock_reset message from {client.addr[0]}:{client.addr[1]}")
            self._on_stock(client, msg)
        elif kind == "ping":
            client.send({"type": "pong"})
        elif kind == "pong":
            pass
        elif kind == "order":
            self._on_order(client, msg)
        elif kind == "estop":
            self.estop("Unity")
        elif kind == "estop_reset":
            self.estop_reset("Unity")
        elif kind == "resume":
            self.resume_queue("Unity")
        elif kind == "teleop":
            self._on_teleop(client, msg)
        elif kind == "zjog":
            self._on_zjog(client, msg)
        elif kind == "grip":
            self._on_grip(client, msg)
        elif kind == "move_to_start":
            self._on_move_to_start(client, msg)
        elif kind == "set_live_speed":
            self._on_set_live_speed(client, msg)
        elif kind == "get_config":
            client.send(self.config_message(msg.get("requestId")))
            self.say("<- get_config -> config sent")
        elif kind == "get_pose":
            pose = self.pose_message()
            if pose is None:
                self._reject(client, "get_pose", "the robot pose cannot be read yet" +
                             (f" ({self._poll_error})" if self._poll_error else ""), msg.get("requestId"))
            else:
                if msg.get("requestId"):
                    pose["requestId"] = msg["requestId"]
                client.send(pose)
                self._log_throttled("get_pose", f"<- get_pose -> x={pose['x']:.1f} y={pose['y']:.1f} z={pose['z']:.1f} "
                                                f"mode={pose['mode']} age={pose['age_ms']} ms")
        else:
            self._reject(client, kind or "(missing type)", f"unknown message type {kind!r}")

    def _on_stock(self, client: Client, msg: dict) -> None:
        reply = {"type": "stock", **self.tray.snapshot()}
        if msg.get("requestId"):
            reply["requestId"] = msg["requestId"]
        client.send(reply)
        self.say(f"<- {msg.get('type')} -> tray {self.tray.text()}")

    def _on_hello(self, client: Client, msg: dict) -> None:
        """Unity sends {"type":"hello","session":"<id made at app start>"} on every (re)connect. A NEW session id means
        a fresh app start: the tray is reset. The same id is a reconnect: the tray is kept."""
        client.reset_checked = True
        session = str(msg.get("session") or "")
        if not session:
            self.say("<- hello without a session id: tray kept")
        elif session != self.last_session:
            first = self.last_session is None
            self.last_session = session
            self.tray.reset(f"new Unity session {session}" + ("" if first else " (differs from the last one)"))
        else:
            self.say(f"tray kept: Unity reconnected with the same session {session}")

    def _maybe_reset_on_connect(self, client: Client) -> None:
        """A Unity client that starts a new app session resets the tray (Unity resets its own stock on every start).
        A reconnect after a short network drop must NOT: the rule is "no app client was connected for stock_reset_gap_s".
        Tools (demo_orders.py, gem_picker.py stock) never reset it."""
        if getattr(client, "role", "app") != "app" or getattr(client, "reset_checked", True):
            return
        client.reset_checked = True
        gap = self.cfg.stock_reset_gap_s
        if gap < 0:
            return
        if client.others == 0 and client.idle_gap >= gap:
            self.tray.reset(f"Unity client connected after {client.idle_gap:.0f} s without one")
        else:
            self.say(f"tray kept: Unity connected {client.idle_gap:.0f} s after the last client left (reset gap {gap:g} s)")

    def _reject(self, client, cmd: str, reason: str, request_id=None) -> None:
        now = time.monotonic()
        if cmd == "teleop" and now - self._last_reject.get((cmd, reason), -9.0) < 1.0:
            return
        self._last_reject[(cmd, reason)] = now
        self.say(f"!! {cmd} rejected: {reason}")
        message = {"type": "cmd_error", "cmd": cmd, "reason": reason}
        if request_id:
            message["requestId"] = request_id
        if client is not None:
            client.send(message)

    # -- config / pose messages ----------------------------------------------------------------------------------
    @staticmethod
    def _pts(area) -> list:
        return [[round(px, 2), round(py, 2)] for px, py in area]

    def config_message(self, request_id=None) -> dict:
        cfg = self.cfg
        message = {"type": "config", "version": SERVER_VERSION, "mode": self.mode_name(),
                   "safe_z": cfg.safe_z, "drop": [round(v, 2) for v in cfg.drop],
                   "user_frame": cfg.user_frame, "tool_frame": cfg.tool_frame}
        m = self.maint
        if m is not None:
            b = m.boundary
            message.update({
                "table_z": m.table_z, "z_low": mt.z_low(m), "hover_z": m.hover_z,
                "boundary": {"shape": "polygon", "points": self._pts(b.outer_allowed)},
                "boundary_raw": {"shape": "polygon", "points": self._pts(b.outer_raw)},
                "keepout": {"shape": "polygon", "points": self._pts(b.inner_allowed)},
                "keepout_raw": {"shape": "polygon", "points": self._pts(b.inner_raw)},
                "outer_margin_mm": b.outer_margin_mm, "inner_margin_mm": b.inner_margin_mm,
                "speed": {"setup": m.speed_percent, "live": m.live_speed_percent, "orders": cfg.order_speed_percent,
                          "setup_cap": mt.TELEOP_SPEED_CAP, "live_cap": m.live_speed_cap},
                "min_move_mm": m.min_move_mm, "timeout_s": m.timeout_s, "step_mm": m.step_mm,
                "grip_cooldown_s": m.grip_cooldown_s,
                "zjog_deadzone": m.zjog_deadzone, "zjog_max_speed_mm_s": m.zjog_max_speed_mm_s,
                "zjog_timeout_s": m.zjog_timeout_s,
                "rjog_deadzone": m.rjog_deadzone, "rjog_max_speed_deg_s": m.rjog_max_speed_deg_s,
                "rjog_r_min_deg": m.rjog_r_min_deg, "rjog_r_max_deg": m.rjog_r_max_deg})
            if m.start_pose is not None:
                message["start_pose"] = [round(v, 2) for v in m.start_pose]
        if request_id:
            message["requestId"] = request_id
        return message

    def mode_name(self) -> str:
        if self.robot is None:
            return "dry-run"
        return "sim" if getattr(self.robot, "simulated", False) else "armed"

    def _on_set_live_speed(self, client: Client, msg: dict) -> None:
        """Part 3: the Unity +/- speed buttons ask for a new live_speed_percent; the server is the final authority
        - it clamps to maint.live_speed_cap (never the Unity-side display value) and refuses out-of-range numbers.
        Takes effect on the NEXT follow/zjog setup (re-applies SpeedFactor/AccJ/AccL); does not touch a session
        already running (the arm does not change speed mid-move)."""
        request_id = msg.get("requestId")
        percent = msg.get("percent")
        if self.maint is None:
            self._reject(client, "set_live_speed", "dry run: no maintenance config loaded", request_id)
            return
        if not self._number(percent):
            self._reject(client, "set_live_speed", "percent must be a number", request_id)
            return
        percent = int(round(percent))
        if not 1 <= percent <= self.maint.live_speed_cap:
            self._reject(client, "set_live_speed",
                         f"percent {percent} refused (allowed 1..{self.maint.live_speed_cap}, the configured cap)",
                         request_id)
            return
        with self.lock:
            self.maint = dataclasses.replace(self.maint, live_speed_percent=percent)
            self._setup_key = None   # force the next _ensure_setup to re-apply SpeedFactor/AccJ/AccL at the new %
        self.say(f"<- set_live_speed {percent} % (cap {self.maint.live_speed_cap} %)")
        self.broadcast(self.config_message())

    def _cached(self):
        """(pose, mode, age_s, seq) from the feedback cache - instant, never touches the robot."""
        with self._cache_lock:
            pose, mode, t, seq = self._cached_pose, self._cached_mode, self._cached_t, self._cache_seq
        return pose, mode, (time.monotonic() - t) if t else float("inf"), seq

    def pose_message(self):
        pose, mode, age, _ = self._cached()
        if pose is None or mode is None:
            return None
        return {"type": "robot_pose", "x": round(pose[0], 2), "y": round(pose[1], 2), "z": round(pose[2], 2),
                "r": round(pose[3], 2), "mode": mode, "moving": mode == mg400.MODE_RUNNING,
                "grip": self.last_grip_on, "grip_busy": self._grip is not None or not self.grip_q.empty(),
                "following": self.following, "age_ms": int(min(age, 99.999) * 1000)}

    # -- read-only state stream for the Digital Twin ---------------------------------------------------------------
    def twin_hello(self) -> dict:
        cfg = self.cfg
        hello = {"type": "hello", "version": SERVER_VERSION, "mode": self.mode_name(), "read_only": True,
                 "slots": {str(n): [round(v, 2) for v in p] for n, p in sorted(cfg.picks.items())},
                 "drop": [round(v, 2) for v in cfg.drop], "conveyor_do": cfg.conveyor_do,
                 "conveyor_run_s": cfg.conveyor_run_s, "gem_approach_z": cfg.flow.gem_approach_z if cfg.flow else None,
                 "bow_once": cfg.bow_once}
        if cfg.flow is not None:
            hello["points"] = {n: {"pose": [round(v, 2) for v in p.pose], "joints": [round(v, 2) for v in p.joints]}
                               for n, p in cfg.flow.points.items()}
            hello["bow"] = {k: hello["points"][k] for k in ("bow_ready", "bow_pick", "bow_preplace", "bow_place")}
        if getattr(getattr(self.robot, "sim", None), "strict_reach", None) is not None:
            import sim_kinematics
            hello["sim_kinematics"] = sim_kinematics.SOURCE
        hello["tray"] = self.tray.snapshot()
        return hello

    def twin_state(self) -> dict:
        pose, mode, age, _ = self._cached()
        with self._cache_lock:
            joints = self._cached_joints
        sim = getattr(self.robot, "sim", None)
        if sim is not None:
            snap = sim.snapshot()
            do = {"conveyor": bool(snap["do"].get(self.cfg.conveyor_do, 0)), "do9": int(snap["do"].get(self.cfg.vacuum_do, 0)),
                  "do10": int(snap["do"].get(self.cfg.blow_do, 0))}
            latched = "vacuum" if snap["vacuum"] else ("release" if self._latched == "release" else "off")
        else:
            do = {"conveyor": self._conveyor_on, "do9": None, "do10": None}
            latched = self._latched
        job = self.current
        if self.maint_owner:
            run_mode = "maintenance"
        elif job is not None:
            run_mode = "order"
        else:
            run_mode = "idle"
        return {
            "type": "state", "t": round(time.time(), 3), "server_mode": self.mode_name(),
            "robot_mode": mode, "robot_mode_name": mg400.MODE_NAMES.get(mode, "unknown") if mode is not None else "unknown",
            "alarm_ids": list(self.alarm_ids), "joints": [round(v, 3) for v in joints] if joints else None,
            "tcp": [round(v, 3) for v in pose] if pose else None, "age_ms": int(min(age, 99.999) * 1000),
            "do": {**do, "valve": latched},
            "mode": run_mode, "order_id": job.order_id if job else None,
            "step": self._step["name"] if job else ("failed" if self._step["name"] == "failed" else "idle"),
            "step_label": self._step["label"], "step_index": self._step["index"], "step_total": self._step["total"],
            "queue": self.jobs.qsize(), "queue_paused": self.queue_paused, "estopped": self.estopped,
            "tray": self.tray.snapshot(), "bow_step": self._bow_step if job else "", "last_event": self.last_event}

    def poll_rate(self) -> float:
        times = list(self._poll_times)
        if len(times) < 2 or times[-1] - times[0] <= 0:
            return 0.0
        return (len(times) - 1) / (times[-1] - times[0])

    def teleop_rx_rate(self) -> float:
        now = time.monotonic()
        recent = [t for t in self._rx_times if now - t <= 1.0]
        return float(len(recent))

    # -- orders (unchanged behaviour) ----------------------------------------------------------------------------
    def _validate(self, msg: dict) -> tuple[list, str]:
        items = msg.get("items")
        if not isinstance(items, list) or not items:
            return [], "order has no items"
        if len(items) > MAX_ITEMS:
            return [], f"too many items ({len(items)}, max {MAX_ITEMS})"
        picks = []
        for index, item in enumerate(items, 1):
            slot = item.get("slot") if isinstance(item, dict) else None
            if isinstance(slot, bool) or not isinstance(slot, int):
                return [], f"item {index}: missing or non-integer slot ({slot!r})"
            if not SLOT_MIN <= slot <= SLOT_MAX or slot not in self.cfg.picks:
                return [], f"item {index}: unknown slot {slot} (valid {SLOT_MIN}..{SLOT_MAX})"
            if slot in picks:
                return [], f"item {index}: slot {slot} is requested twice (only one gem per slot)"
            picks.append(slot)
        return picks, ""

    def _on_order(self, client: Client, msg: dict) -> None:
        order_id = str(msg.get("orderId") or "").strip()
        if not order_id:
            self.say("order rejected: no orderId (not acked)")
            return
        client.send({"type": "ack", "orderId": order_id})
        items = msg.get("items") if isinstance(msg.get("items"), list) else []
        slots = [item.get("slot") if isinstance(item, dict) else None for item in items]
        with self.lock:
            if order_id in self.seen:
                self.say(f"<- order id={order_id}, slots={slots}")
                self.say(f"order rejected: {order_id} is a duplicate (acked again, not queued twice)")
                return
            self.seen[order_id] = self.clock()
            while len(self.seen) > 500:
                self.seen.popitem(last=False)
        self.say(f"<- order id={order_id}, slots={slots}")

        def reject(reason: str) -> None:
            reason = reason.removeprefix("order rejected: ")
            self.say(f"order rejected: {reason}")
            self.status(order_id, "error", f"order rejected: {reason}" if reason.startswith(("slot ", "refill")) else reason)

        created = msg.get("createdAt")
        if isinstance(created, (int, float)) and not isinstance(created, bool):
            age = self.clock() - float(created)
            if age > self.max_age:
                reject(f"order too old ({age / 60:.0f} min, limit {self.max_age / 60:.0f} min)")
                return
        if self.estopped:
            reject("E-STOP active: order rejected until estop_reset")
            return
        picks, error = self._validate(msg)
        if error:
            reject(error)
            return
        if self.maint_owner:
            reject("robot busy: a maintenance command is using the arm")
            return
        with self.lock:
            reserved = {n for job in list(self.jobs.queue) for n in job.picks}
            if self.current is not None:
                reserved |= {n for n in self.current.picks if self.tray.slots.get(n) == stock.PRESENT}
        problem = self.tray.check_order(picks, reserved)
        if problem:
            reject(problem)
            return
        if self.jobs.qsize() >= MAX_QUEUE:
            reject("order queue is full")
            return
        job = Job(order_id, picks, msg["items"], gift_info(msg))
        for index, (n, item) in enumerate(zip(picks, job.items), 1):
            self.say(f"   item {index}/{len(picks)}: slot {n} -> pick {n}  gem={item.get('gemId')}")
        if job.gift:
            self.say("   gift (logged only, no effect on the motion): "
                     + ", ".join(f"{k}={v!r}" for k, v in job.gift.items()))
        with self.lock:                  # "queued" goes out BEFORE the worker can see the job (status order)
            position = self.jobs.qsize() + 1 + (1 if self.current is not None else 0)
            note = f" (queue PAUSED: {self.queue_paused})" if self.queue_paused else ""
            self.status(order_id, "queued", f"position {position} in the queue{note}", position=position)
            self.jobs.put(job)
        self.say(f"order {order_id} queued ({self.jobs.qsize()} waiting)")

    def _run_job(self, job: Job) -> None:
        """One order = one cycle: store flow per gem, bow, push, conveyor.
        Any failure: normal stop, DO2 + suction OFF, status error "failed: <step>", queue paused."""
        n_items = len(job.picks)
        with self.lock:
            if self.estopped:
                self.status(job.order_id, "error", "cancelled by E-STOP")
                return
            if self.maint_owner:
                self.status(job.order_id, "error", "robot busy: a maintenance command is using the arm")
                return
            self.current = job
        self.say(f"== order {job.order_id}: cycle for picks {job.picks} ({self.mode_name()})")
        state = {"key": None, "step": "prepare", "bow_released": False}
        self._set_strict_reach(True)

        def on_step(index: int, total: int, step: gp.Step) -> None:
            state["step"] = step.label
            if self.abort.is_set():
                raise mg400.Aborted("stopped by E-STOP")
            self._track_step(job, state, index, total, step)
            key = (step.item, step.phase, step.part)
            if not step.phase or key == state["key"]:
                return
            state["key"] = key
            if step.phase == "picking":
                pick = job.picks[step.item - 1]
                self.status(job.order_id, "picking", f"gem {step.item}/{n_items}: pick {pick}, store it in the box")
            elif step.phase == "packing":
                self.status(job.order_id, "packing",
                            {"bow": "attaching the bow", "lid": "pushing the lid closed"}.get(step.part, "bow + lid"))
            elif step.phase == "delivering":
                self.status(job.order_id, "delivering",
                            f"conveyor DO{self.cfg.conveyor_do} {self.cfg.conveyor_run_s:g} s")

        t0 = time.monotonic()
        try:
            cur = self._prepare()
            with_bow = not (self.cfg.bow_once and self.tray.bow == stock.BOW_USED)
            self._bow_step = "attach" if with_bow else "skipped"
            if not with_bow:
                self.say(f"order {job.order_id}: Bow already used: skipping the bow step")
            plan = gp.build_cycle_plan(self.cfg, job.picks, cur, with_bow)
            for note in plan.notes:
                self.say(f"order {job.order_id}: note: {note}")
            _, estimate = gp.estimate_plan(self.cfg, plan)
            self.say(f"order {job.order_id}: {len(plan.steps)} steps, order speed {self.cfg.order_speed_percent} %, "
                     f"estimated ~{estimate:.1f} s")
            self._exec_plan(plan, job.order_id, on_step)
        except (mg400.MG400Error, gp.PickerError) as exc:
            self._set_strict_reach(False)
            self._fail_cycle(job, state["step"], exc)
            return
        self._set_strict_reach(False)
        if state["bow_released"]:
            self.tray.set_bow(stock.BOW_USED, "bow released")
        self._set_step("idle", "", 0, 0)
        self._conveyor_on = False
        self.say(f"order {job.order_id}: cycle time {time.monotonic() - t0:.1f} s for {n_items} gem(s)")
        self.status(job.order_id, "done", f"{n_items} gem(s) packed and delivered")
        self.say("Refill the bow and place an empty bag")

    def _set_strict_reach(self, on: bool) -> None:
        sim = getattr(self.robot, "sim", None)
        if sim is not None:
            sim.strict_reach = on                     # the sim reach check applies to the order flow only

    def _set_step(self, name: str, label: str, index: int, total: int) -> None:
        self._step = {"name": name, "label": label, "index": index, "total": total}

    @staticmethod
    def friendly_step(job: Job, step: gp.Step, bow_done: bool) -> str:
        """Short step name for the Digital Twin: "picking P5", "to drop", "bow pick", "bow push", "lid push", "conveyor"."""
        if step.phase == "picking":
            pick = job.picks[step.item - 1] if 0 < step.item <= len(job.picks) else "?"
            if step.name.startswith("P") or step.name == "gem_lift" or step.kind == "grip_on":
                return f"picking P{pick}"
            if step.kind == "grip_off":
                return f"release P{pick}"
            return "to drop" if step.name in ("rest", "drop") else f"returning (P{pick})"
        if step.phase == "packing":
            if step.part == "lid":
                return "lid push"
            if step.kind == "grip_off" or bow_done:
                return "bow release"
            if step.name in ("bow_preplace", "bow_place", "bow_ready") and step.kind != "grip_on" or step.name == "bow_lift":
                return "bow push"
            return "bow pick"
        if step.phase == "delivering":
            return "conveyor"
        return step.label

    def _track_step(self, job: Job, state: dict, index: int, total: int, step: gp.Step) -> None:
        """Called before every step of an order: tray states, the step name for the twin, valve / conveyor flags and
        the simulated faults. Never touches the robot."""
        prev_name = self._step["name"]
        # the move after the bow release proves the bow is released
        if state["bow_released"] and step.kind != "grip_off":
            self.tray.set_bow(stock.BOW_USED, "released")
        bow_done = state["bow_released"]
        # gem: picked only when the arm has left the slot (the move to the rest point is the one after the lift)
        if step.phase == "picking" and 0 < step.item <= len(job.picks):
            slot = job.picks[step.item - 1]
            if step.name == f"P{slot}_above":
                self.tray.set_slot(slot, stock.PICKING, f"order {job.order_id}: pick starts")
            elif step.name == "drop":
                self.tray.set_slot(slot, stock.PICKED, f"suction on and the arm left the slot (order {job.order_id})")
        name = self.friendly_step(job, step, bow_done)
        self._set_step(name, step.label, index, total)
        if step.kind == "grip_on":
            self._latched = "vacuum"
        elif step.kind == "grip_off":
            self._latched = "release"
            if step.part == "bow":
                state["bow_released"] = True
        self._conveyor_on = step.kind == "conveyor"
        if name != prev_name:
            self.last_event = f"order {job.order_id}: {name}"
        self._maybe_fault(job, index, step)

    def _maybe_fault(self, job: Job, index: int, step: gp.Step) -> None:
        """Simulated faults (--sim-fault): alarm17@<step number or text> and suction_fail@<slot>; each fires once."""
        for fault in list(self.faults):
            kind, arg = fault
            if kind == "alarm17":
                hit = (str(index) == arg) if arg.isdigit() else (arg.lower() in f"{step.name} {step.label}".lower())
                sim = getattr(self.robot, "sim", None)
                if hit and sim is not None:
                    self.faults.remove(fault)
                    self.say(f"SIM FAULT: alarm 17 injected before step {index} ({step.label})")
                    sim.inject_alarm(17)
            elif kind == "suction_fail" and step.kind == "grip_on" and step.phase == "picking" and job.picks[step.item - 1] == int(arg):
                self.faults.remove(fault)
                self.say(f"SIM FAULT: suction failure injected at slot {arg}")
                raise mg400.MG400Error(f"suction failed at slot {arg}: no vacuum (simulated fault)")

    def _fail_cycle(self, job: Job, step: str, exc: Exception) -> None:
        """Normal stop, DO2 + suction OFF, report "failed: <step>", pause the queue until resume / estop_reset."""
        estop = isinstance(exc, mg400.Aborted)
        hint = gp.explain_error(exc)
        text = f"{exc}" + (f" ({hint})" if hint else "")
        self.say(f"!! order {job.order_id} failed at '{step}': {text}")
        if isinstance(exc, mg400.LinkError):
            self._reconnect = True
        if self.robot is not None and not estop:
            gp.abort_safely(self.robot, self.cfg, self.say, "error: stopping")
        with self.lock:
            self.queue_paused = f"order {job.order_id} failed at '{step}'"
        self.tray.fail_unfinished(job.picks, f"order {job.order_id} failed at '{step}'")
        self._set_step("failed", step, 0, 0)
        self._conveyor_on = False
        self._latched = "off"
        waiting = self.jobs.qsize()
        self.status(job.order_id, "error", f"failed: {step} - {text}", step=step)
        self.say(f"!! queue PAUSED ({waiting} order(s) waiting): fix the cause, then send resume or estop_reset")

    def resume_queue(self, source: str) -> None:
        with self.lock:
            if self.estopped:
                self.say(f"resume ({source}) refused: E-STOP active, send estop_reset")
                return
            was, self.queue_paused = self.queue_paused, ""
        self.say(f"queue resumed ({source})" + (f" after: {was}" if was else " (was not paused)"))

    def conveyor_off(self, why: str) -> None:
        """DO<conveyor> OFF, never raising (server start / exit / maintenance / errors)."""
        if self.robot is None:
            return
        failures = self.robot.outputs_off([self.cfg.conveyor_do])
        self.say(f"DO{self.cfg.conveyor_do} (conveyor) OFF ({why})" if not failures else f"!! {failures[0]} ({why})")

    def _prepare(self) -> tuple:
        """Dry run: the arm is assumed parked. Otherwise: reconnect if needed, then the CLI's preflight."""
        if self.robot is None:
            return self.sim_pose
        if self._reconnect:
            self.robot.close()
            self.robot.connect()
            self._reconnect = False
        self.robot.motion_sent = False
        return gp.preflight(self.robot, self.cfg, self.say)

    def _line_out(self, prefix: str):
        buf = []

        def out(text: str = "", end: str = "\n") -> None:
            buf.append(text)
            if "\n" in end:
                self.say(f"{prefix} {''.join(buf)}".rstrip())
                buf.clear()
        return out

    def _dry_execute(self, plan: gp.Plan, on_step, out) -> None:
        total = len(plan.steps)
        for index, step in enumerate(plan.steps, 1):
            if on_step is not None:
                on_step(index, total, step)
            out(f"[{index}/{total}] {gp.step_text(step)} ... ", end="")
            self.sleep(self.dry_delay)
            if step.target is not None:
                self.sim_pose = tuple(step.target)
            elif step.kind == "grip_on":
                self.sim_grip = True
            elif step.kind == "grip_off":
                self.sim_grip = False
            out("DRY RUN (not sent)")

    def _exec_plan(self, plan: gp.Plan, tag: str, on_step=None) -> None:
        self._setup_key = None            # a plan sets its own speed: teleop must run its setup again afterwards
        out = self._line_out(f"[{tag}]")
        if self.robot is None:
            self._dry_execute(plan, on_step, out)
        else:
            gp.execute(self.robot, self.cfg, plan, False, None, out, self.sleep, on_step=on_step)

    # -- E-STOP (flags at once on the calling thread, robot I/O on its own thread) -------------------------------
    def estop(self, source: str) -> threading.Thread | None:
        with self.lock:
            repeat = self.estopped and self.current is None and self.maint_owner is None
            self.estopped = True
            self.abort.set()
            self.following = False
            self._follow_generation += 1
            if self.robot is not None:
                self.robot.abort.set()
            self._drain_work()
        self.broadcast({"type": "estop_state", "active": True, "source": source})
        if repeat:
            self.say(f"E-STOP ({source}): already stopped (latched)")
            return None
        self.say(f"!! E-STOP ({source}): stopping")
        cancelled = []
        while True:
            try:
                job = self.jobs.get_nowait()
            except queue.Empty:
                break
            cancelled.append(job)
            self.jobs.task_done()
        for job in cancelled:
            self.status(job.order_id, "error", "cancelled by E-STOP")
        self._send_teleop_state(reason="E-STOP")
        if self.robot is None:
            self.say("!! (dry run: no robot to stop)")
            return None
        thread = threading.Thread(target=self._estop_io, name="estop", daemon=True)
        self._estop_thread = thread
        thread.start()
        return thread

    def _estop_io(self) -> None:
        try:
            failures = self.robot.outputs_off([self.cfg.conveyor_do])       # conveyor first, before the stop wait
            text, latched = self.robot.stop_motion()
            self.say(f"!! {text}")
            failures += self.robot.outputs_off([self.cfg.vacuum_do, self.cfg.blow_do])
            for failure in failures:
                self.say(f"!! {failure}")
            if not failures:
                self.say(f"!! DO{self.cfg.conveyor_do} (conveyor), DO{self.cfg.vacuum_do} and DO{self.cfg.blow_do} are OFF")
            if self.robot.gem_possibly_held:
                self.say("!! WARNING: the gem may STILL BE HELD (the valve latches; DO10 was NOT pulsed). Move the arm "
                         "over a safe place and toggle the suction off.")
            if latched:
                self.say("!! EmergencyStop() was used: the robot is latched in an alarm (cleared on estop_reset)")
        except Exception as exc:        # noqa: BLE001 - the stop path must never raise
            self.say(f"!! stop failed: {exc} - use the robot's physical E-STOP")

    def estop_reset(self, source: str) -> None:
        with self.lock:
            self.estopped = False
            self.abort.clear()
            if self.robot is not None:
                self.robot.abort.clear()
            self._setup_key = None
            self.alarm_ids = []
            was, self.queue_paused = self.queue_paused, ""
        if was:
            self.say(f"queue resumed by estop_reset (was paused: {was})")
        self.say(f"E-STOP reset ({source}): accepted again; the next teleop press re-enables the arm")
        self.broadcast({"type": "estop_state", "active": False, "source": source})
        if self.robot is not None:
            self._reset_thread = threading.Thread(target=self._reset_io, name="estop-reset", daemon=True)
            self._reset_thread.start()

    def join_safety_io(self, timeout: float = 10.0) -> None:
        """Tests / shutdown: wait for the E-STOP stop and reset threads."""
        for thread in (self._estop_thread, getattr(self, "_reset_thread", None)):
            if thread is not None:
                thread.join(timeout)

    def _reset_io(self) -> None:
        if self._estop_thread is not None:
            self._estop_thread.join(10.0)
        try:
            self.robot.clear_error()
            self.say("ClearError() sent")
        except mg400.MG400Error as exc:
            self.say(f"ClearError() refused: {exc}")

    def _drain_work(self) -> None:
        """E-STOP (self.lock held): drop maintenance items that have not started. A RUNNING item clears
        maint_owner itself when it ends; a dropped one never runs, so it is cleared here."""
        dropped = False
        while True:
            try:
                self.work.get_nowait()
            except queue.Empty:
                break
            self.work.task_done()
            dropped = True
        while True:
            try:
                self.grip_q.get_nowait()
            except queue.Empty:
                break
        if dropped:
            self.maint_owner = None

    # -- threads -------------------------------------------------------------------------------------------------
    def start_worker(self, ticker: bool = False, poller: bool = True) -> None:
        self.threads = [threading.Thread(target=self._robot_loop, name="robot", daemon=True)]
        if poller:
            self.threads.append(threading.Thread(target=self._poll_loop, name="feedback", daemon=True))
        if ticker:
            self.threads.append(threading.Thread(target=self._ticker, name="pose", daemon=True))
        for thread in self.threads:
            thread.start()

    def stop(self) -> None:
        self.running = False

    def wait_idle(self, timeout: float = 30.0) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.jobs.unfinished_tasks == 0 and self.work.unfinished_tasks == 0 and self.maint_owner is None:
                return True
            time.sleep(0.01)
        return False

    def _robot_loop(self) -> None:
        """The ONE thread that sends robot commands (besides E-STOP's stop and the read-only feedback poller)."""
        while self.running:
            try:
                item = self.work.get_nowait()
            except queue.Empty:
                item = None
            if item is not None:
                try:
                    self.conveyor_off(f"before maintenance {item[0]}")
                    if item[0] == "follow":
                        self._follow(item[1])
                    elif item[0] == "zjog":
                        self._zjog(item[1])
                    elif item[0] == "move_to_start":
                        self._move_to_start(*item[1:])
                except Exception as exc:        # noqa: BLE001
                    self.say(f"!! unexpected maintenance error: {type(exc).__name__}: {exc}")
                finally:
                    self.work.task_done()
                continue
            self._service_grip()
            if self._grip is not None:
                time.sleep(0.01)
                continue
            if self.queue_paused:
                time.sleep(0.02)
                continue
            try:
                job = self.jobs.get(timeout=0.02)
            except queue.Empty:
                continue
            try:
                self._run_job(job)
            except Exception as exc:        # noqa: BLE001
                self.say(f"!! unexpected error in order {job.order_id}: {type(exc).__name__}: {exc}")
                self.conveyor_off("unexpected error")
                with self.lock:
                    self.queue_paused = f"order {job.order_id}: internal error"
                self.status(job.order_id, "error", f"failed: internal error - {exc}", step="internal error")
            finally:
                self.current = None
                self.jobs.task_done()

    def _poll_loop(self) -> None:
        """Feedback poller: keeps the pose/mode cache fresh. Read-only robot commands only."""
        period = 1.0 / self.poll_hz
        last_warn = 0.0
        while self.running:
            t0 = time.monotonic()
            if self.robot is None:
                with self._cache_lock:
                    self._cached_pose, self._cached_mode = self.sim_pose, mg400.MODE_IDLE
                    self._cached_t = t0
                    self._cache_seq += 1
            else:
                try:
                    pose = self.robot.get_pose()
                    mode = self.robot.robot_mode()
                except mg400.MG400Error as exc:
                    if str(exc) != self._poll_error:
                        self.say(f"!! feedback poll failed: {exc}")
                    self._poll_error = str(exc)
                    time.sleep(0.1)
                    continue
                self._poll_error = ""
                if mode == mg400.MODE_ERROR and not self.alarm_ids:
                    try:
                        self.alarm_ids = self.robot.error_ids() or [-1]
                        self.say(f"!! robot alarm: RobotMode 9, error ids {self.alarm_ids}")
                    except mg400.MG400Error:
                        self.alarm_ids = [-1]
                elif mode != mg400.MODE_ERROR:
                    self.alarm_ids = []
                joints = None
                pub = self.publisher
                if pub is not None and pub.has_clients:        # joints only while a Digital Twin is watching (GetAngle, 10 Hz)
                    self._joint_tick += 1
                    if self._joint_tick % 2 == 0:
                        try:
                            joints = self.robot.get_joints()
                        except mg400.MG400Error:
                            joints = None
                with self._cache_lock:
                    self._cached_pose, self._cached_mode = pose, mode
                    if joints is not None:
                        self._cached_joints = tuple(joints)
                    self._cached_t = time.monotonic()
                    self._cache_seq += 1
            self._poll_times.append(time.monotonic())
            rate = self.poll_rate()
            if self.robot is not None and len(self._poll_times) >= 50 and rate < 20.0 and time.monotonic() - last_warn > 10:
                last_warn = time.monotonic()
                self.say(f"!! feedback poller only reaches {rate:.1f} Hz (target >= 20 Hz): robot replies are slow")
            elapsed = time.monotonic() - t0
            if elapsed < period:
                time.sleep(period - elapsed)

    def _wait_fresh_pose(self, after_seq: int, timeout: float = 1.0):
        """Blocks (robot worker only) until the feedback cache has a pose newer than after_seq."""
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            pose, mode, age, seq = self._cached()
            if seq > after_seq and pose is not None:
                return pose, mode
            time.sleep(0.005)
        pose, mode, _, _ = self._cached()
        return pose, mode

    def tick(self) -> None:
        """10 Hz: teleop watchdog on RECEIPT time + robot_pose broadcast from the cache."""
        if self.following and self.maint is not None and self.clock() - self.last_teleop_receipt > self.maint.timeout_s:
            self._stop_follow(f"watchdog: no teleop message received for {self.maint.timeout_s:g} s")
        if self.zjogging and self.maint is not None and self.clock() - self.last_zjog_receipt > self.maint.zjog_timeout_s:
            self._stop_zjog(f"watchdog: no zjog message received for {self.maint.zjog_timeout_s:g} s")
        with self.clients_lock:
            has_clients = bool(self.clients)
        if has_clients:
            message = self.pose_message()
            if message is not None:
                self.broadcast(message)
        if self.following:
            self._log_throttled("teleop_rate", f"teleop rx {self.teleop_rx_rate():.0f} msg/s, last seq {self.latest_seq}, "
                                               f"feedback {self.poll_rate():.1f} Hz", 1.0)

    def _ticker(self) -> None:
        while self.running:
            try:
                self.tick()
            except Exception as exc:        # noqa: BLE001
                slog.warning("tick failed: %s", exc)
            time.sleep(0.1)

    # -- maintenance: shared ---------------------------------------------------------------------------------------
    def _busy_reason(self) -> str:
        if self.current is not None or (self.jobs.unfinished_tasks > 0 and not self.queue_paused):
            return "robot busy: a customer order is running"
        return ""

    def _send_teleop_state(self, clamped: bool = False, x=None, y=None, reason: str = "", z=None) -> None:
        message = {"type": "teleop_state", "following": self.following, "clamped": clamped}
        if x is not None:
            message["x"], message["y"] = round(x, 2), round(y, 2)
        if z is not None:
            message["z"] = round(z, 2)
        if reason:
            message["reason"] = reason
        self.broadcast(message)

    def _teleop_report(self, reason: str) -> None:
        if reason == self._last_teleop_refusal:
            return
        self._last_teleop_refusal = reason
        self._send_teleop_state(False, reason=reason)

    def _stop_follow(self, reason: str) -> None:
        with self.lock:
            if not self.following:
                return
            self.following = False
            self._follow_generation += 1
            if self.maint_owner == "follow":
                self.maint_owner = None
        self.say(f"teleop: stop ({reason})")
        self._send_teleop_state(reason=reason)

    def _prepare_with_backoff(self, speed: int, cap: int, attempts: int = 3) -> None:
        """_prepare() (reconnect if needed) + the CLI's setup (enable, frames, speed, accel), retried with backoff:
        ClearError() between attempts. Covers the reported first-start error -1 - the robot was still latched to
        DobotStudio's own dashboard session, which leaves it in an alarm/busy state the very first preflight check
        sees. Dry run / sim never retries (nothing to clear)."""
        if self.robot is None:
            self._prepare()
            gp._do_setup(self.robot, self.cfg, lambda *a, **k: None, speed, cap)
            return
        delay = 1.0
        last_exc: Exception | None = None
        for attempt in range(1, attempts + 1):
            try:
                self._prepare()
                gp._do_setup(self.robot, self.cfg, lambda *a, **k: None, speed, cap)
                return
            except (mg400.MG400Error, gp.PickerError) as exc:
                last_exc = exc
                if attempt == attempts:
                    break
                self.say(f"!! setup attempt {attempt}/{attempts} failed ({exc}); ClearError() then retry in {delay:g} s")
                try:
                    self.robot.clear_error()
                except Exception as clear_exc:    # noqa: BLE001
                    self.say(f"(ClearError() itself failed, continuing: {clear_exc})")
                self.sleep(delay)
                delay *= 2.0
        self.say(f"!! setup failed after {attempts} attempts ({last_exc}). "
                 f"Close DobotStudio / other programs using the MG400, then try again.")
        raise last_exc

    def _ensure_setup(self, speed: int, cap: int, cp: bool) -> None:
        """EnableRobot / frames / speed / accel (/ CP) - skipped when the arm is already set up like this and idle.
        cp=True means a LIVE teleop context (follow or zjog): accel there uses maint.live_accel_percent, never
        cfg.acc_percent (that one stays low on purpose for order-picking moves and must not slow teleop down)."""
        _, mode, _, _ = self._cached()
        key = (speed, cp)
        if self._setup_key == key and mode in (mg400.MODE_IDLE, mg400.MODE_RUNNING):
            return
        cp_ratio = self.maint.cp_ratio if self.maint is not None else CP_RATIO
        self._prepare_with_backoff(speed, cap)
        accel = speed
        if cp and self.maint is not None:
            accel = self.maint.live_accel_percent
            if not self.robot.set_acc(accel):
                self.say("(live teleop acceleration not accepted by the firmware, using its default) ")
        if cp:
            self.robot.set_cp(cp_ratio)
        self._setup_key = key
        expected_mm_s = SIM_FULL_SPEED_MM_S * speed / 100.0
        self.say(f"robot set up: enabled, User {self.cfg.user_frame} / Tool {self.cfg.tool_frame}, "
                 f"SpeedFactor({speed}), AccJ/AccL({accel})"
                 + (f", CP({cp_ratio})" if cp else "")
                 + f" -> expected Cartesian speed ~{expected_mm_s:.0f} mm/s "
                   f"(estimate: {SIM_FULL_SPEED_MM_S:g} mm/s modeled full speed x {speed}%, actual arm may differ)")

    def _send_period_s(self) -> float:
        return 1.0 / self.maint.send_hz if self.maint is not None else SEND_PERIOD_S

    def _normal_stop(self, why: str) -> None:
        if self.robot is None or self.estopped:
            return
        try:
            text, _ = self.robot.stop_motion()
            self.say(f"{why}: {text}")
        except Exception as exc:    # noqa: BLE001
            self.say(f"!! stop failed: {exc}")

    # -- maintenance: teleop ---------------------------------------------------------------------------------------
    @staticmethod
    def _number(value) -> bool:
        return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)

    def _on_teleop(self, client: Client, msg: dict) -> None:
        if msg.get("enable") is not True:
            if self.following:
                self.say("<- teleop enable=false")
                self._stop_follow("enable=false (button released)")
            self._last_teleop_refusal = None
            self._needs_release = ""
            return
        x, y = msg.get("x"), msg.get("y")
        z = msg.get("z", self.maint.hover_z if self.maint else None)
        if not (self._number(x) and self._number(y) and self._number(z)):
            self._reject(client, "teleop", "x, y and z must be numbers")
            self._teleop_report("x, y and z must be numbers")
            return
        slog.info(f"<- teleop seq={msg.get('seq')} x={x:.1f} y={y:.1f} z={z:.1f}")
        if self.zjogging:
            self._stop_zjog("A/X pressed: switching to follow")
        with self.lock:
            if self.estopped:
                reason = "E-STOP active (latched): send estop_reset first"
                self._reject(client, "teleop", reason)
                self._teleop_report(reason)
                return
            new_target = (float(x), float(y), float(z))
            if self.following and self.latest is not None and self.maint is not None:
                jump = math.dist(self.latest, new_target)
                if jump > self.maint.max_jump_mm:
                    reason = (f"target jumped {jump:.0f} mm (> {self.maint.max_jump_mm:g} mm) in one message "
                              f"- release A/X and press again")
                    self._stop_follow(reason)
                    self._needs_release = reason
                    self._teleop_report(reason)
                    return
            self.latest = new_target
            self.latest_seq = msg.get("seq")
            if self.following:
                return
            if self._needs_release:
                self._teleop_report(f"teleop stopped ({self._needs_release}) - release A/X and press again")
                return
            reason = ""
            if self.robot is None or self.maint is None:
                reason = "dry run: no robot - start robot_server.py with --sim or --arm"
            else:
                reason = self._busy_reason()
            if not reason and self.maint_owner:
                reason = f"robot busy: {self.maint_owner} is still running"
            if not reason:
                pose, mode, age, _ = self._cached()
                if pose is None:
                    reason = "the robot pose is not available yet" + (f" ({self._poll_error})" if self._poll_error else "")
                elif age > STALE_POSE_S:
                    reason = f"the robot pose is stale ({age * 1000:.0f} ms old, limit {STALE_POSE_S * 1000:.0f} ms)"
                elif mode == mg400.MODE_ERROR:
                    reason = f"the robot is in alarm (RobotMode 9, error ids {self.alarm_ids}) - E-STOP + Reset clears it"
                else:
                    reason = mt.start_problem(self.maint, self.cfg, pose)
            if reason:
                self._reject(client, "teleop", reason)
                self._teleop_report(reason)
                return
            self.maint_owner = "follow"
            self.following = True
            self._follow_generation += 1
            generation = self._follow_generation
            self.work.put(("follow", generation))
            self._send_teleop_state()
        self._last_teleop_refusal = None
        self.say(f"<- teleop seq={msg.get('seq')}: follow started (target {x:.1f}, {y:.1f}, {z:.1f})")

    def _note_clamp(self, reasons: list, x: float, y: float, z: float) -> None:
        clamped = bool(reasons)
        now = time.monotonic()
        if clamped != self._clamped:
            self._clamped = clamped
            self.say(f"teleop: target clamped ({', '.join(reasons)}) to ({x:.1f}, {y:.1f}, {z:.1f})" if clamped
                     else "teleop: target back inside the limits")
            self._last_clamp_broadcast = now
            self._send_teleop_state(clamped, x, y, ("Limit reached: " + ", ".join(reasons)) if clamped else "", z)
        elif clamped and now - self._last_clamp_broadcast >= 0.2:
            self._last_clamp_broadcast = now
            self._send_teleop_state(True, x, y, "Limit reached: " + ", ".join(reasons), z)

    def _follow_active(self, generation: int) -> bool:
        return self.running and self.following and not self.estopped and self._follow_generation == generation

    def _follow(self, generation: int) -> None:
        """Robot worker: stream queued MovL segments toward the newest target (see the module docstring)."""
        m = self.maint
        try:
            if not self._follow_active(generation):
                return
            self._ensure_setup(m.live_speed_percent, mt.LIVE_SPEED_CAP, cp=True)
            _, _, _, seq = self._cached()
            pose, mode = self._wait_fresh_pose(seq)
            cmd_end = tuple(pose[:3])
            r = pose[3]
            last_send = -1e9
            start_check = None
            send_period = self._send_period_s()
            self.say(f"teleop: following at {m.live_speed_percent} % from ({pose[0]:.1f}, {pose[1]:.1f}, {pose[2]:.1f}), "
                     f"segments <= {m.step_mm:g} mm, <= {1 / send_period:.0f} Hz")
            self._send_teleop_state()
            while self._follow_active(generation):
                self._service_grip()
                pose, mode, age, _ = self._cached()
                now = time.monotonic()
                if mode == mg400.MODE_ERROR:
                    raise mg400.MG400Error(f"robot alarm during teleop (RobotMode 9, error ids {self.alarm_ids})")
                if start_check is not None:
                    deadline, p0 = start_check
                    if mode == mg400.MODE_RUNNING or math.dist(pose[:3], p0[:3]) > mg400.MOVE_DETECT_MM:
                        self._log_throttled("start", f"teleop: motion started {1000 * (now - deadline + START_CHECK_S):.0f} ms "
                                                     f"after the segment was sent")
                        start_check = None
                    elif now > deadline:
                        self.stats["not_started"] += 1
                        raise mg400.MotionNotStarted(
                            f"MovL accepted (reply 0) but the arm did not start within {START_CHECK_S:g} s "
                            f"(RobotMode {mode}, pose {tuple(round(v, 1) for v in pose[:3])})")
                latest = self.latest
                if latest is None:
                    time.sleep(0.01)
                    continue
                x, y, z, reasons = mt.clamp_target(m, self.cfg, *latest)
                self._note_clamp(reasons, x, y, z)
                ratio = mt.follow_speed_ratio(m, self.cfg, cmd_end[0], cmd_end[1], cmd_end[2])
                seg = mt.next_segment(m, cmd_end, (x, y, z), step_scale=ratio)
                ahead = math.dist(pose[:3], cmd_end)
                # Part 2: keep the queue fed - send the next segment at every send_period tick instead of waiting
                # for the arm to catch up to the previous one (that wait, combined with a low accel, was why real
                # segments arrived only ~1/s). ahead is still bounded (2x long_step_mm) so a stalled/slow arm can't
                # accumulate an unbounded backlog of queued motion the operator no longer intends.
                if seg is None or ahead > 2 * m.long_step_mm or now - last_send < send_period:
                    time.sleep(0.01)
                    continue
                if not mt.region_segment_safe(m.boundary.outer_raw, m.boundary.inner_raw,
                                              cmd_end[0], cmd_end[1], seg[0], seg[1], tol=mt.XY_TOL_MM):
                    safe_x, safe_y = mt.region_safe_point_along(m.boundary.outer_raw, m.boundary.inner_raw,
                                                                 cmd_end[0], cmd_end[1], seg[0], seg[1])
                    if math.dist((safe_x, safe_y), (cmd_end[0], cmd_end[1])) < mt.XY_TOL_MM:
                        self._note_clamp(["path keep-out zone"], cmd_end[0], cmd_end[1], cmd_end[2])
                        time.sleep(0.02)
                        continue
                    seg = (safe_x, safe_y, seg[2])
                    self._note_clamp(["path keep-out zone"], safe_x, safe_y, seg[2])
                from_rest = mode == mg400.MODE_IDLE and ahead < 0.5
                reply = self.robot.mov_l_queued(seg[0], seg[1], seg[2], r)
                self.stats["segments"] += 1
                if from_rest and start_check is None:
                    start_check = (time.monotonic() + START_CHECK_S, pose)
                latency_ms = (self.clock() - self.last_teleop_receipt) * 1000.0
                self._log_throttled("seg", f"teleop seg seq={self.latest_seq} -> MovL({seg[0]:.1f}, {seg[1]:.1f}, {seg[2]:.1f}) "
                                           f"reply={reply!r}; actual ({pose[0]:.1f}, {pose[1]:.1f}, {pose[2]:.1f}) "
                                           f"target ({x:.1f}, {y:.1f}, {z:.1f}); last receipt -> sent {latency_ms:.0f} ms; "
                                           f"pose age {age * 1000:.0f} ms")
                cmd_end = seg
                last_send = time.monotonic()
        except mg400.Aborted:
            pass
        except (mg400.MG400Error, gp.PickerError) as exc:
            self.say(f"!! teleop failed: {exc}")
            self.broadcast({"type": "cmd_error", "cmd": "teleop", "reason": str(exc)})
            with self.lock:
                if self._follow_generation == generation:
                    self.following = False
                    self._follow_generation += 1
                self._needs_release = str(exc)
            self._teleop_report(str(exc))
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
            self._setup_key = None
        finally:
            with self.lock:
                if self._follow_generation == generation:
                    self.following = False
                if self.maint_owner == "follow" and not self.following:
                    self.maint_owner = None
            self._normal_stop("teleop stop")
            self._clamped = False
            if not self.following:
                self._send_teleop_state(reason="stopped")

    # -- maintenance: z jog (Part A) ------------------------------------------------------------------------------
    def _send_zjog_state(self, mode: str = "zjog", z=None, reason: str = "") -> None:
        message = {"type": "zjog_state", "zjogging": self.zjogging, "mode": mode}
        if z is not None:
            message["z"] = round(z, 2)
        if reason:
            message["reason"] = reason
        self.broadcast(message)

    def _zjog_report(self, reason: str) -> None:
        if reason == self._last_zjog_refusal:
            return
        self._last_zjog_refusal = reason
        self._send_zjog_state(reason=reason)

    def _note_zjog_clamp(self, reasons: list, z: float) -> None:
        clamped = bool(reasons)
        now = time.monotonic()
        if clamped != self._zjog_clamped:
            self._zjog_clamped = clamped
            self.say(f"zjog: z clamped ({', '.join(reasons)}) to {z:.1f}" if clamped else "zjog: z back inside the limits")
            self._last_zjog_clamp_broadcast = now
            self._send_zjog_state(z=z, reason=("Limit reached: " + ", ".join(reasons)) if clamped else "")
        elif clamped and now - self._last_zjog_clamp_broadcast >= 0.2:
            self._last_zjog_clamp_broadcast = now
            self._send_zjog_state(z=z, reason="Limit reached: " + ", ".join(reasons))

    def _stop_zjog(self, reason: str) -> None:
        with self.lock:
            if not self.zjogging:
                return
            self.zjogging = False
            self._zjog_generation += 1
            if self.maint_owner == "zjog":
                self.maint_owner = None
        self._rjog_dir = 0
        self.say(f"zjog: stop ({reason})")
        self._send_zjog_state(mode="stopped", reason=reason)

    def _reject_jog(self, client: Client, reason: str, vr: float) -> None:
        """A refused zjog message: the usual zjog rejection, plus a throttled "!! rjog rejected" line when the
        message also asked for an r rotation (so a refused stick-X push is visible in the log as such)."""
        self._reject(client, "zjog", reason)
        self._zjog_report(reason)
        if vr:
            self._log_throttled("rjog_reject:" + reason, f"!! rjog rejected: {reason}", 1.0)

    def _note_vr(self, vr: float) -> None:
        """Logs '<- rjog' only when the rotation direction changes (start +r / -r, release), not every 10 Hz message."""
        direction = (vr > 0) - (vr < 0)
        if direction == self._rjog_dir:
            return
        self._rjog_dir = direction
        if direction:
            self.say(f"<- rjog: {'+r' if direction > 0 else '-r'} (vr {vr:+.1f} deg/s)")
        else:
            self.say("<- rjog: released (vr 0) - r holds")

    def _on_zjog(self, client: Client, msg: dict) -> None:
        vz = msg.get("vz")
        vr = msg.get("vr", 0.0)
        if not self._number(vz):
            self._reject(client, "zjog", "vz must be a number")
            self._zjog_report("vz must be a number")
            return
        if not self._number(vr):
            self._reject_jog(client, "vr must be a number", 1.0)
            return
        vr = float(vr) if abs(vr) >= 0.01 else 0.0
        with self.lock:
            if self.estopped:
                self._reject_jog(client, "E-STOP active (latched): send estop_reset first", vr)
                return
            self.latest_vz = float(vz)
            self.latest_vr = vr
            if self.zjogging:
                self._note_vr(vr)
                return
            reason = ""
            if self.following:
                reason = "rejected: real-time follow is active - release the hold button first"
            elif self.robot is None or self.maint is None:
                reason = "dry run: no robot - start robot_server.py with --sim or --arm"
            else:
                reason = self._busy_reason()
            if not reason and self.maint_owner:
                reason = f"robot busy: {self.maint_owner} is still running"
            if not reason:
                pose, mode, age, _ = self._cached()
                if pose is None:
                    reason = "the robot pose is not available yet" + (f" ({self._poll_error})" if self._poll_error else "")
                elif age > STALE_POSE_S:
                    reason = f"the robot pose is stale ({age * 1000:.0f} ms old, limit {STALE_POSE_S * 1000:.0f} ms)"
                elif mode == mg400.MODE_ERROR:
                    reason = f"the robot is in alarm (RobotMode 9, error ids {self.alarm_ids}) - E-STOP + Reset clears it"
                else:
                    reason = mt.start_problem(self.maint, self.cfg, pose)
            if reason:
                self._reject_jog(client, reason, vr)
                return
            self.maint_owner = "zjog"
            self.zjogging = True
            self._zjog_generation += 1
            generation = self._zjog_generation
            self.work.put(("zjog", generation))
            self._send_zjog_state()
        self._last_zjog_refusal = None
        self.say(f"<- zjog: started (vz {vz:.1f} mm/s, vr {vr:.1f} deg/s)")
        self._rjog_dir = 0
        self._note_vr(vr)

    def _note_rjog_clamp(self, reasons: list, r: float) -> None:
        clamped = bool(reasons)
        if clamped != self._rjog_clamped:
            self._rjog_clamped = clamped
            self.say(f"rjog: r clamped ({', '.join(reasons)}) to {r:.1f}" if clamped else "rjog: r back inside the limits")
            if clamped:
                self._send_zjog_state(reason="Limit reached: " + ", ".join(reasons))

    def _zjog_active(self, generation: int) -> bool:
        return self.running and self.zjogging and not self.estopped and self._zjog_generation == generation

    def _zjog(self, generation: int) -> None:
        """Robot worker: locks x/y at the fresh pose when zjog starts, then streams queued MovL segments that
        move only z and r, integrating the newest vz (mm/s) and vr (deg/s) over time; cap/floor-slowdown/limits
        applied by mt.zjog_step / mt.rjog_step (vr == 0 -> r stays exactly where it was). Mirrors _follow's
        structure and failure handling."""
        m = self.maint
        try:
            if not self._zjog_active(generation):
                return
            self._ensure_setup(m.live_speed_percent, mt.LIVE_SPEED_CAP, cp=True)
            _, _, _, seq = self._cached()
            pose, mode = self._wait_fresh_pose(seq)
            x, y, r = pose[0], pose[1], pose[3]
            z = last_sent_z = pose[2]
            last_sent_r = r
            last_send = time.monotonic()
            send_period = self._send_period_s()
            self.say(f"zjog: start at z {z:.1f}, xy locked ({x:.1f}, {y:.1f}), r {r:.2f} (r jog "
                     f"[{m.rjog_r_min_deg:g} .. {m.rjog_r_max_deg:g}] deg, max {m.rjog_max_speed_deg_s:g} deg/s), "
                     f"max {m.zjog_max_speed_mm_s:g} mm/s, <= {1 / send_period:.0f} Hz")
            self._send_zjog_state(z=z)
            while self._zjog_active(generation):
                self._service_grip()
                cur_pose, mode, age, _ = self._cached()
                now = time.monotonic()
                if mode == mg400.MODE_ERROR:
                    raise mg400.MG400Error(f"robot alarm during zjog (RobotMode 9, error ids {self.alarm_ids})")
                if now - last_send < send_period:
                    time.sleep(0.01)
                    continue
                dt = now - last_send
                last_send = now
                vz = self.latest_vz
                vr = self.latest_vr
                nz, reasons = mt.zjog_step(m, self.cfg, z, vz, dt)
                nr, r_reasons = mt.rjog_step(m, r, vr, dt)
                if not mt.region_inside(m.boundary.outer_raw, m.boundary.inner_raw, x, y, tol=mt.XY_TOL_MM):
                    reasons = reasons + ["xy"]
                    nz, nr = z, r
                self._note_zjog_clamp(reasons, nz)
                self._note_rjog_clamp(r_reasons, nr)
                z = nz   # always integrate, even below the send threshold - a slow vz (e.g. 0.5 mm/s) must still
                         # accumulate tick over tick instead of losing every sub-threshold step forever
                r = nr
                if abs(nz - last_sent_z) < 0.05 and abs(nr - last_sent_r) < 0.05:
                    continue
                reply = self.robot.mov_l_queued(x, y, nz, nr)
                self.stats["segments"] += 1
                if abs(nz - last_sent_z) >= 0.05:
                    self._log_throttled("zjogseg", f"zjog vz={vz:.1f} -> MovL({x:.1f}, {y:.1f}, {nz:.1f}, r {nr:.2f}) "
                                                   f"reply={reply!r}; pose age {age * 1000:.0f} ms")
                if abs(nr - last_sent_r) >= 0.05:
                    self._log_throttled("rjogseg", f"rjog vr={vr:+.1f} -> MovL({x:.1f}, {y:.1f}, {nz:.1f}, r {nr:.2f}) "
                                                   f"reply={reply!r}; pose age {age * 1000:.0f} ms")
                last_sent_z = nz
                last_sent_r = nr
        except mg400.Aborted:
            pass
        except (mg400.MG400Error, gp.PickerError) as exc:
            self.say(f"!! zjog failed: {exc}")
            self.broadcast({"type": "cmd_error", "cmd": "zjog", "reason": str(exc)})
            with self.lock:
                if self._zjog_generation == generation:
                    self.zjogging = False
                    self._zjog_generation += 1
            self._zjog_report(str(exc))
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
            self._setup_key = None
        finally:
            with self.lock:
                if self._zjog_generation == generation:
                    self.zjogging = False
                if self.maint_owner == "zjog" and not self.zjogging:
                    self.maint_owner = None
            self._normal_stop("zjog stop")
            self._zjog_clamped = False
            self._rjog_clamped = False
            if not self.zjogging:
                self._send_zjog_state(mode="stopped", reason="stopped")

    # -- maintenance: grip -------------------------------------------------------------------------------------------
    def _on_grip(self, client: Client, msg: dict) -> None:
        on = msg.get("on")
        request_id = msg.get("requestId")
        if not isinstance(on, bool):
            self._reject(client, "grip", "on must be true or false", request_id)
            return
        self.say(f"<- grip on={str(on).lower()}")
        cooldown = self.maint.grip_cooldown_s if self.maint else mt.GRIP_COOLDOWN_S
        with self.lock:
            if self.estopped:
                self._reject(client, "grip", "E-STOP active (latched): send estop_reset first", request_id)
                return
            busy = self._busy_reason()
            if busy:
                self._reject(client, "grip", busy, request_id)
                return
            if self._grip is not None or not self.grip_q.empty():
                self._reject(client, "grip", "Wait: the previous suction toggle is still running", request_id)
                return
            left = cooldown - (time.monotonic() - self._last_grip_request)
            if left > 0:
                self._reject(client, "grip", f"Wait {left:.1f} s: at least {cooldown:g} s between suction toggles "
                                             f"(the valve heats up)", request_id)
                return
            self._last_grip_request = time.monotonic()
            self.grip_q.put((on, request_id, client))

    def _service_grip(self) -> None:
        """Robot worker: advances the running suction pulse (never sleeps)."""
        now = time.monotonic()
        if self._grip is None:
            try:
                on, request_id, client = self.grip_q.get_nowait()
            except queue.Empty:
                return
            self._grip = GripPulse(self.cfg, on, request_id, client, now)
            self.say(f"grip {'on' if on else 'off'}: pulse started")
        pulse = self._grip
        try:
            while not pulse.done and now >= pulse.due:
                if self.estopped:
                    raise mg400.Aborted("stopped by E-STOP")
                index, value, hold = pulse.steps[pulse.index]
                if self.robot is not None:
                    if value:
                        other = self.cfg.blow_do if index == self.cfg.vacuum_do else self.cfg.vacuum_do
                        if self.robot.do_state.get(other) != 0:
                            raise gp.GripError(f"refused: DO{other} is not confirmed OFF, never DO{index} ON with it")
                        if index == self.cfg.vacuum_do:
                            self.robot.gem_possibly_held = True
                    self.robot.set_do(index, bool(value))
                slog.info(f"grip: DO{index}={value}")
                pulse.index += 1
                pulse.due = now + hold
            if not pulse.done:
                return
            if not pulse.on and self.robot is not None:
                self.robot.gem_possibly_held = False
            self.last_grip_on = pulse.on
            self.sim_grip = pulse.on
            message = {"type": "grip_state", "on": pulse.on}
            if pulse.request_id:
                message["requestId"] = pulse.request_id
            pulse.client.send(message)
            self.say(f"-> grip_state on={str(pulse.on).lower()}")
        except Exception as exc:        # noqa: BLE001 - the valve must never kill the server
            self.say(f"!! grip failed: {exc}")
            if self.robot is not None:
                for failure in self.robot.outputs_off([self.cfg.vacuum_do, self.cfg.blow_do]):
                    self.say(f"!! {failure}")
            message = {"type": "cmd_error", "cmd": "grip", "reason": str(exc)}
            if pulse.request_id:
                message["requestId"] = pulse.request_id
            pulse.client.send(message)
        self._grip = None

    # -- maintenance: move_to_start ----------------------------------------------------------------------------------
    def _on_move_to_start(self, client: Client, msg: dict) -> None:
        request_id = str(msg.get("requestId") or f"move_to_start-{int(time.monotonic() * 1000) % 10_000_000}")
        self.say(f"<- move_to_start {request_id}")
        with self.lock:
            reason = ""
            if self.estopped:
                reason = "E-STOP active (latched): send estop_reset first"
            elif self.robot is None or self.maint is None:
                reason = "dry run: no robot - start robot_server.py with --sim or --arm"
            else:
                reason = self._busy_reason()
            if not reason and self.maint_owner == "oneshot":
                reason = "robot busy: move_to_start is already running"
            if reason:
                self._reject(client, "move_to_start", reason, request_id)
                return
            was_following = self.maint_owner == "follow"
            was_zjogging = self.maint_owner == "zjog"
            self.maint_owner = "oneshot"
        if was_following:
            self._stop_follow("move_to_start")
        if was_zjogging:
            self._stop_zjog("move_to_start")
        self.work.put(("move_to_start", request_id, client))

    def _move_to_start(self, request_id: str, client) -> None:
        try:
            with self.lock:
                if self.estopped:
                    raise mg400.Aborted("stopped by E-STOP")
            cur = self._prepare()
            plan = mt.move_to_start_plan(self.cfg, self.maint, tuple(cur))
            for step in plan.steps:
                if step.target:
                    self.say(f"move_to_start: {step.label} -> {gp.fmt(step.target)}")

            def on_step(index: int, total: int, step: gp.Step) -> None:
                if self.abort.is_set():
                    raise mg400.Aborted("stopped by E-STOP")
            self._exec_plan(plan, request_id, on_step)
            _, _, _, seq = self._cached()
            pose, _ = self._wait_fresh_pose(seq)
            at_start = mt.at_start(self.maint, pose)
            client.send({"type": "move_to_start_done", "x": round(pose[0], 2), "y": round(pose[1], 2),
                         "z": round(pose[2], 2), "r": round(pose[3], 2), "at_start": at_start, "requestId": request_id})
            self.say(f"-> move_to_start_done ({pose[0]:.1f}, {pose[1]:.1f}, {pose[2]:.1f}, r {pose[3]:.2f}) at_start={at_start}")
        except mg400.Aborted as exc:
            client.send({"type": "cmd_error", "cmd": "move_to_start", "reason": str(exc), "requestId": request_id})
        except (mg400.MG400Error, gp.PickerError) as exc:
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
            self.say(f"!! move_to_start failed: {exc}")
            if self.robot is not None and not self.estopped:
                gp.abort_safely(self.robot, self.cfg, self.say, "move_to_start failed: stopping")
            client.send({"type": "cmd_error", "cmd": "move_to_start", "reason": str(exc), "requestId": request_id})
        finally:
            with self.lock:
                if self.maint_owner == "oneshot":
                    self.maint_owner = None

    # -- networking --------------------------------------------------------------------------------------------
    def serve_client(self, client: Client) -> None:
        with self.clients_lock:
            client.others = sum(1 for c in self.clients if getattr(c, "role", "app") == "app")
            client.idle_gap = (time.monotonic() - self._last_client_gone) if client.others == 0 else 0.0
            self.clients.append(client)
        self.say(f"Unity connected from {client.addr[0]}:{client.addr[1]}")
        buf = b""
        try:
            while self.running and client.alive:
                data = client.sock.recv(4096)
                if not data:
                    break
                buf += data
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        msg = json.loads(line.decode("utf-8"))
                    except (ValueError, UnicodeDecodeError):
                        self._note_invalid_json(line)
                        continue
                    self.handle_message(client, msg)
                if len(buf) > MAX_LINE:
                    buf = b""
        except OSError:
            pass
        finally:
            with self.clients_lock:
                if client in self.clients:
                    self.clients.remove(client)
                if not any(getattr(c, "role", "app") == "app" for c in self.clients) and client.role == "app":
                    self._last_client_gone = time.monotonic()
            client.close()
            self.say(f"Unity disconnected ({client.addr[0]}:{client.addr[1]})")
            if self.following:
                with self.clients_lock:
                    nobody = not self.clients
                if nobody:
                    self._stop_follow("the client disconnected")

    def listen(self, host: str, port: int) -> socket.socket:
        server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                server.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            else:
                server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            server.bind((host, port))
        except OSError:
            server.close()
            raise
        server.listen(5)
        server.settimeout(0.5)
        return server

    def accept_loop(self, server: socket.socket) -> None:
        while self.running:
            try:
                sock, addr = server.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            threading.Thread(target=self.serve_client, args=(Client(sock, addr),), daemon=True).start()


def setup_server_log(log_dir: str) -> str:
    os.makedirs(log_dir, exist_ok=True)
    path = os.path.join(log_dir, datetime.now().strftime("server_%Y%m%d_%H%M%S.log"))
    slog.setLevel(logging.DEBUG)
    handler = logging.FileHandler(path, encoding="utf-8")
    handler.setFormatter(logging.Formatter("%(asctime)s.%(msecs)03d %(threadName)s %(message)s", "%H:%M:%S"))
    slog.addHandler(handler)
    slog.propagate = False
    return path


def find_listener_pids(port: int) -> list:
    import subprocess
    pids = []
    try:
        if os.name == "nt":
            out = subprocess.run(["netstat", "-ano", "-p", "tcp"], capture_output=True, text=True, timeout=10).stdout
            for line in out.splitlines():
                parts = line.split()
                if len(parts) >= 5 and parts[3].upper() == "LISTENING" and parts[1].rsplit(":", 1)[-1] == str(port):
                    pids.append(int(parts[4]))
        else:
            out = subprocess.run(["lsof", "-nP", f"-iTCP:{port}", "-sTCP:LISTEN", "-t"],
                                 capture_output=True, text=True, timeout=10).stdout
            pids = [int(x) for x in out.split()]
    except (OSError, ValueError, subprocess.SubprocessError):
        pass
    return sorted(set(pids))


def listen_error_text(host: str, port: int, exc: OSError) -> str:
    pids = find_listener_pids(port)
    text = f"ERROR: cannot listen on {host}:{port}: {exc}"
    if pids:
        text += f"\nPort {port} is already in use by PID {', '.join(str(p) for p in pids)}. Stop it first, e.g.:  Stop-Process -Id {pids[0]}"
    else:
        text += f"\nPort {port} is probably already in use by another program. Find it with:  netstat -ano | findstr :{port}"
    return text


def _floats(text: str, n: int, name: str) -> tuple:
    try:
        values = tuple(float(v) for v in text.split(","))
    except ValueError:
        raise SystemExit(f"ERROR: {name}: expected {n} comma-separated numbers, got {text!r}") from None
    if len(values) != n:
        raise SystemExit(f"ERROR: {name}: expected {n} comma-separated numbers, got {text!r}")
    return values


def make_sim_robot(cfg: gp.Config, maint: mt.Maint, start=None, latency=(0.02, 0.08), query_latency=(0.003, 0.010),
                   fault_not_started: int = 0, seed=None):
    import mg400_sim
    start = start or (-135.5, 333.3, 100.0, cfg.safe_pose[3])
    sim = mg400_sim.SimMG400(maint.boundary.outer_raw, start, latency=latency, query_latency=query_latency,
                             fault_not_started=fault_not_started, seed=seed,
                             vacuum_do=cfg.vacuum_do, blow_do=cfg.blow_do)
    robot = mg400.MG400(cfg.robot_ip, cfg.dashboard_port, cfg.motion_port, mg400_sim.factory(sim), cfg.inline_frame_args)
    robot.simulated = True
    robot.sim = sim
    robot.poll_s = 0.02
    return robot


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    group = ap.add_mutually_exclusive_group()
    group.add_argument("--arm", action="store_true", help="the REAL robot moves")
    group.add_argument("--sim", action="store_true", help="simulated MG400 (default)")
    group.add_argument("--dry-run", action="store_true", help="orders only logged, no robot, no maintenance motion")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=5005)
    ap.add_argument("--config", default=gp.DEFAULT_CONFIG)
    ap.add_argument("--log-dir", default=gp.DEFAULT_LOG_DIR)
    ap.add_argument("--dry-delay", type=float, default=0.3, help="seconds per step in --dry-run")
    ap.add_argument("--max-age", type=float, default=MAX_AGE_S, help="reject orders older than this many seconds")
    ap.add_argument("--order-speed", type=int, default=None, metavar="P",
                    help=f"order picking speed percent for this run (1..{gp.ORDER_SPEED_CAP}), overrides "
                         f"order_speed_percent in the config; setup / maintenance speeds are not changed")
    ap.add_argument("--sim-latency", default="20,80", help="sim: command reply latency range in ms")
    ap.add_argument("--sim-query-latency", default="3,10", help="sim: GetPose/RobotMode reply latency range in ms")
    ap.add_argument("--sim-start", default=None, help="sim: start pose x,y,z,r")
    ap.add_argument("--sim-fault-notstart", type=int, default=0, help="sim: the next N moves are accepted but never start")
    ap.add_argument("--sim-fault", action="append", default=[], metavar="FAULT",
                    help="sim: inject a fault, once: alarm17@<step number or text> (alarm 17 before that order step) or "
                         "suction_fail@<slot> (no vacuum when picking that slot); may be repeated")
    ap.add_argument("--twin-host", default="127.0.0.1", help="read-only state stream for the Digital Twin: bind address")
    ap.add_argument("--twin-port", type=int, default=8765, help="state stream port (WebSocket), 0 = off")
    ap.add_argument("--twin-hz", type=float, default=15.0, help="state frames per second")
    args = ap.parse_args(argv)
    faults = []
    for text in args.sim_fault:
        kind, _, arg = text.partition("@")
        if kind not in ("alarm17", "suction_fail") or not arg:
            print(f"ERROR: --sim-fault {text!r}: use alarm17@<step> or suction_fail@<slot>")
            return 1
        if kind == "suction_fail" and not arg.isdigit():
            print(f"ERROR: --sim-fault {text!r}: the slot must be a number")
            return 1
        faults.append((kind, arg))
    if faults and not args.sim:
        print("ERROR: --sim-fault only works with --sim")
        return 1

    try:
        cfg = gp.load_config(args.config)
        if args.order_speed is not None:
            cfg = gp.validate_config(dataclasses.replace(cfg, order_speed_percent=args.order_speed))
        maint = mt.load(args.config, cfg)
    except gp.PickerError as exc:
        print(f"ERROR in {args.config}: {exc}")
        return 1
    log_path = setup_server_log(args.log_dir)
    mode = "arm" if args.arm else "dry" if args.dry_run else "sim"
    robot = None
    if mode == "arm":
        mg400.setup_logging(args.log_dir)
        robot = mg400.MG400(cfg.robot_ip, cfg.dashboard_port, cfg.motion_port, None, cfg.inline_frame_args)
        try:
            robot.connect()
        except mg400.MG400Error as exc:
            print(f"ERROR: {exc}\nCheck: robot on, cable, PC Ethernet 192.168.1.x, DobotStudio closed.")
            return 1
    elif mode == "sim":
        mg400.setup_logging(args.log_dir)
        lat = tuple(v / 1000.0 for v in _floats(args.sim_latency, 2, "--sim-latency"))
        qlat = tuple(v / 1000.0 for v in _floats(args.sim_query_latency, 2, "--sim-query-latency"))
        start = _floats(args.sim_start, 4, "--sim-start") if args.sim_start else None
        robot = make_sim_robot(cfg, maint, start, lat, qlat, args.sim_fault_notstart)
        robot.connect()
    server = Server(cfg, robot, args.dry_delay, args.max_age, maint=maint, config_path=args.config)
    server.faults = faults
    try:
        sock = server.listen(args.host, args.port)
    except OSError as exc:
        print(listen_error_text(args.host, args.port, exc))
        if robot:
            robot.close()
        return 1
    server.say(f"robot_server.py version {SERVER_VERSION}")
    server.say("message types handled: " + ", ".join(HANDLED_TYPES))
    server.say(f"log file: {log_path}")
    if mode == "arm":
        server.say(f"*** ARMED: the robot at {cfg.robot_ip} WILL MOVE. Keep a hand on the physical E-STOP. "
                   f"Ctrl+C = normal stop + exit ***")
    elif mode == "sim":
        sim = robot.sim
        server.say(f"SIM: simulated MG400 (no robot contact). Start pose {tuple(round(v, 1) for v in sim.pose)}, "
                   f"latency {args.sim_latency} ms (queries {args.sim_query_latency} ms), "
                   f"full speed {sim.full_speed_mm_s:g} mm/s at 100 %, fault not-started x{args.sim_fault_notstart}")
    else:
        server.say("DRY RUN: orders are only logged; maintenance motion is refused (use --sim)")
    for line in mt.describe(maint, cfg):
        server.say(line)
    server.say(f"orders: speed {cfg.order_speed_percent} % (cap {gp.ORDER_SPEED_CAP} %) for EVERY flow move, acc carry "
               f"{cfg.order_acc_carry_percent} % / empty {cfg.order_acc_empty_percent} % (cap {gp.ORDER_ACC_CAP} %), "
               f"no CP blending (the 'orders' speed in the line above is the setup speed_percent)")
    server.say(f"feedback poller target {POLL_HZ:g} Hz, robot_pose stream 10 Hz, teleop segments <= {maint.send_hz:g} Hz, "
               f"CP {maint.cp_ratio}")
    if robot is not None:
        try:
            robot.select_frames(cfg.user_frame, cfg.tool_frame)
        except mg400.MG400Error as exc:
            server.say(f"!! could not select User/Tool frames at start: {exc}")
    server.conveyor_off("server start")
    server.say(f"listening on {args.host}:{args.port}")
    for kind, arg in faults:
        server.say(f"SIM FAULT armed: {kind}@{arg}")
    if args.twin_port:
        server.publisher = state_publisher.StatePublisher(server.twin_state, server.twin_hello, args.twin_hz, log=server.say)
        try:
            port = server.publisher.start(args.twin_host, args.twin_port)
            server.say(f"Digital Twin state stream (read-only): ws://{args.twin_host}:{port}")
        except OSError as exc:
            server.publisher = None
            server.say(f"!! Digital Twin state stream not started on {args.twin_host}:{args.twin_port}: {exc}")
    server.start_worker(ticker=True)
    threading.Thread(target=server.accept_loop, args=(sock,), daemon=True).start()
    try:
        while True:
            time.sleep(0.5)
    except KeyboardInterrupt:
        server.say("Ctrl+C")
        thread = server.estop("Ctrl+C")
        if thread is not None:
            thread.join(8.0)
    finally:
        server.stop()
        if server.publisher is not None:
            server.publisher.stop()
        sock.close()
        if robot:
            server.conveyor_off("server exit")
            robot.close()
        mg400.close_logging()
    return 0


if __name__ == "__main__":
    sys.exit(main())
