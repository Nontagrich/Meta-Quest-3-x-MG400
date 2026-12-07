#!/usr/bin/env python3
"""robot_server.py - TCP order server between the Unity store app and the MG400 (our own code, no bridge).

    python robot_server.py                 DRY RUN: log every planned step, send the statuses, never touch the robot
    python robot_server.py --arm           armed: the robot really moves (speed from robot_config.json, max 30 %)
    options: --host 0.0.0.0 --port 5005 --config FILE --log-dir DIR --dry-delay S --max-age S

Protocol (same as Unity's RobotLink; one JSON object per line, UTF-8):
  Unity -> server  {"type":"ping"}                                   -> {"type":"pong"}
                   {"type":"order","orderId":"1234","createdAt":1700000000,
                    "items":[{"gemId":"gem_ruby_round","slot":1,"shape":"round","color":"red",...}]}
                                                                     -> {"type":"ack","orderId":"1234"} at once, then
                   {"type":"status","orderId":"1234","status":"picking|packing|done|error","message":"..."}
                   {"type":"estop"}  /  {"type":"estop_reset"}
Slot 1..9 = physical pick pose #1..#9 (cabinet Slot_0..Slot_8 + 1). The queue is kept in memory only. Orders older than
--max-age seconds (default 600; needs "createdAt", unix seconds) are rejected with status "error".
Maintenance (Unity AR teleop, Docs/Robot_TCP_Interface.md): robot_pose stream at 10 Hz; calib_goto, goto_xy, pick_here,
place_here, teleop (follow, latest target wins, 0.5 s watchdog); every target is checked against the maintenance area.
Customer orders and maintenance commands never run at the same time ("robot busy").
E-STOP (message from Unity, or Ctrl+C on this server): normal stop first, DO9/DO10 OFF (DO10 is NOT pulsed: the gem may
still be held), further orders are rejected until {"type":"estop_reset"}.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import queue
import socket
import sys
import threading
import time
from collections import OrderedDict
from datetime import datetime

import gem_picker as gp
import maintenance as mt
import math
import mg400

MAX_ITEMS = 9
SLOT_MIN, SLOT_MAX = 1, 9
MAX_AGE_S = 600.0
MAX_QUEUE = 50
MAX_LINE = 1 << 20

slog = logging.getLogger("robot_server")


class Client:
    """One connected Unity app."""

    def __init__(self, sock: socket.socket, addr):
        self.sock, self.addr = sock, addr
        self.alive = True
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


class Job:
    def __init__(self, order_id: str, picks: list, items: list):
        self.order_id, self.picks, self.items = order_id, picks, items


class Server:
    """Order queue + worker. robot=None means dry run. All robot motion happens on the worker thread; E-STOP is
    handled directly on the network thread."""

    def __init__(self, cfg: gp.Config, robot=None, dry_delay: float = 0.3, max_age: float = MAX_AGE_S,
                 out=None, clock=time.time, sleep=time.sleep, maint: mt.Maint | None = None):
        self.cfg, self.robot = cfg, robot
        self.maint = maint or mt.build(cfg)
        self.dry_delay, self.max_age, self.clock, self.sleep = dry_delay, max_age, clock, sleep
        self.out = out or (lambda text: print(text, flush=True))
        self.clients: list[Client] = []
        self.clients_lock = threading.Lock()
        self.jobs: queue.Queue = queue.Queue()
        self.seen: OrderedDict = OrderedDict()
        self.lock = threading.RLock()
        self.estopped = False
        self.abort = threading.Event()
        self.current: Job | None = None
        self.running = True
        self.worker: threading.Thread | None = None
        self._warned_teleop = False
        self._reconnect = False
        self._say_lock = threading.Lock()
        # maintenance (AR teleop) state. maint_owner: None | "follow" | "oneshot" (claimed under self.lock)
        self.maint_q: queue.Queue = queue.Queue()
        self.maint_owner = None
        self.oneshot_running = False
        self.following = False
        self.latest = None              # newest teleop target (x, y), unclamped
        self.last_teleop = 0.0
        self.move_abort = threading.Event()     # stops the current follow move (teleop disable / timeout)
        self.sim_pose = tuple(cfg.safe_pose)    # dry run: where the pretend arm is
        self.sim_grip = False
        self.sim_moving = False
        self.threads: list = []
        self._clamped = False
        self._last_reject = {}

    # -- output ------------------------------------------------------------------------------------------------
    def say(self, text: str, console: bool = True) -> None:
        if console:
            with self._say_lock:
                self.out(f"{datetime.now().strftime('%H:%M:%S')} {text}")
        slog.info(text)

    # -- sending -----------------------------------------------------------------------------------------------
    def broadcast(self, obj: dict) -> None:
        with self.clients_lock:
            clients = list(self.clients)
        for client in clients:
            client.send(obj)

    def status(self, order_id: str, status: str, message: str = "") -> None:
        self.say(f"-> status {order_id} {status}" + (f": {message}" if message else ""))
        self.broadcast({"type": "status", "orderId": order_id, "status": status, "message": message})

    # -- message handling (network threads) --------------------------------------------------------------------
    def handle_message(self, client: Client, msg) -> None:
        if not isinstance(msg, dict):
            return
        kind = msg.get("type")
        if kind == "ping":
            client.send({"type": "pong"})
        elif kind == "pong":
            pass
        elif kind == "order":
            self._on_order(client, msg)
        elif kind == "estop":
            self.estop("Unity")
        elif kind == "estop_reset":
            self.estop_reset("Unity")
        elif kind == "teleop":
            self._on_teleop(client, msg)
        elif kind in ("calib_goto", "goto_xy", "pick_here", "place_here"):
            self._on_oneshot(client, kind, msg)
        elif kind == "maint_info":
            m = self.maint
            client.send({"type": "maint_info",
                         "area": [[round(px, 2), round(py, 2)] for px, py in m.area],
                         "pick_z": m.pick_z, "hover_z": m.hover_z,
                         "calib_points": [[round(v, 2) for v in p[:3]] for p in m.calib_points]})
        else:
            slog.debug("ignored message type %r", kind)

    def _validate(self, msg: dict) -> tuple[list, str]:
        """Returns (picks, error). picks[k] is the pick number (= slot) of item k."""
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
            self.say("order without orderId ignored")
            return
        client.send({"type": "ack", "orderId": order_id})        # ack every copy, also duplicates and rejects
        with self.lock:
            if order_id in self.seen:
                self.say(f"order {order_id}: duplicate (acked again, not queued twice)")
                return
            self.seen[order_id] = self.clock()
            while len(self.seen) > 500:
                self.seen.popitem(last=False)
        self.say(f"<- order {order_id}: {len(msg.get('items') or [])} item(s)")

        created = msg.get("createdAt")
        if isinstance(created, (int, float)) and not isinstance(created, bool):
            age = self.clock() - float(created)
            if age > self.max_age:
                self.status(order_id, "error", f"order too old ({age / 60:.0f} min, limit {self.max_age / 60:.0f} min)")
                return
        if self.estopped:
            self.status(order_id, "error", "E-STOP active: order rejected until estop_reset")
            return
        picks, error = self._validate(msg)
        if error:
            self.status(order_id, "error", error)
            return
        if self.maint_owner:
            self.status(order_id, "error", "robot busy: a maintenance command is using the arm")
            return
        if self.jobs.qsize() >= MAX_QUEUE:
            self.status(order_id, "error", "order queue is full")
            return
        job = Job(order_id, picks, msg["items"])
        for index, (n, item) in enumerate(zip(picks, job.items), 1):
            self.say(f"   item {index}/{len(picks)}: slot {n} -> pick {n}  gem={item.get('gemId')}")
        self.jobs.put(job)
        self.say(f"order {order_id} queued ({self.jobs.qsize()} waiting)")

    # -- E-STOP ------------------------------------------------------------------------------------------------
    def estop(self, source: str) -> None:
        with self.lock:
            repeat = self.estopped and self.current is None and self.maint_owner is None
            self.estopped = True
            self.abort.set()
            self.following = False
            self.move_abort.set()
            if self.robot is not None:
                self.robot.abort.set()
            self._drain_maint()
        if repeat:
            self.say(f"E-STOP ({source}): already stopped")
            return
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
        if self.robot is not None:
            try:
                text, latched = self.robot.stop_motion()
                self.say(f"!! {text}")
                failures = self.robot.outputs_off([self.cfg.vacuum_do, self.cfg.blow_do])
                for failure in failures:
                    self.say(f"!! {failure}")
                if not failures:
                    self.say(f"!! DO{self.cfg.vacuum_do} and DO{self.cfg.blow_do} are OFF")
                if self.robot.gem_possibly_held:
                    self.say(self._held_warning())
                if latched:
                    self.say("!! EmergencyStop() was used: the robot is latched in an alarm (it is cleared on estop_reset)")
            except Exception as exc:        # noqa: BLE001 - the stop path must never raise
                self.say(f"!! stop failed: {exc} - use the robot's physical E-STOP")
        else:
            self.say("!! (dry run: no robot to stop)")

    @staticmethod
    def _held_warning() -> str:
        return ("!! WARNING: the gem may STILL BE HELD. The valve latches, so DO9/DO10 OFF does not release it and DO10 "
                "was NOT pulsed. Move the arm over a safe place and run 'python gem_picker.py grip off'.")

    def estop_reset(self, source: str) -> None:
        with self.lock:
            self.estopped = False
            self.abort.clear()
            self.move_abort.clear()
            if self.robot is not None:
                self.robot.abort.clear()
        self.say(f"E-STOP reset ({source}): orders are accepted again")
        if self.robot is not None:
            try:
                self.robot.clear_error()
                self.say("ClearError() sent (check in DobotStudio that the cause of the stop is gone)")
            except mg400.MG400Error as exc:
                self.say(f"ClearError() refused: {exc}")

    # -- worker ------------------------------------------------------------------------------------------------
    def start_worker(self, ticker: bool = False) -> None:
        """Order worker + maintenance worker (+ the 10 Hz pose/watchdog ticker when ticker=True)."""
        self.worker = threading.Thread(target=self._work, name="orders", daemon=True)
        self.worker.start()
        self.threads = [self.worker, threading.Thread(target=self._maint_loop, name="maintenance", daemon=True)]
        self.threads[1].start()
        if ticker:
            self.threads.append(threading.Thread(target=self._ticker, name="pose", daemon=True))
            self.threads[-1].start()

    def stop(self) -> None:
        self.running = False

    def wait_idle(self, timeout: float = 30.0) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.jobs.unfinished_tasks == 0:
                return True
            time.sleep(0.01)
        return False

    def _work(self) -> None:
        while self.running:
            try:
                job = self.jobs.get(timeout=0.2)
            except queue.Empty:
                continue
            try:
                self._run_job(job)
            except Exception as exc:        # noqa: BLE001 - the server must survive anything
                self.say(f"!! unexpected error in order {job.order_id}: {type(exc).__name__}: {exc}")
                self.status(job.order_id, "error", f"internal error: {exc}")
            finally:
                self.current = None
                self.jobs.task_done()

    def _line_out(self, prefix: str):
        buf = []

        def out(text: str = "", end: str = "\n") -> None:
            buf.append(text)
            if "\n" in end:
                self.say(f"{prefix} {''.join(buf)}".rstrip())
                buf.clear()
        return out

    def _run_job(self, job: Job) -> None:
        n_items = len(job.picks)
        with self.lock:
            if self.estopped:
                self.status(job.order_id, "error", "cancelled by E-STOP")
                return
            if self.maint_owner:
                self.status(job.order_id, "error", "robot busy: a maintenance command is using the arm")
                return
            self.current = job
        self.say(f"== order {job.order_id}: picks {job.picks} ({'ARMED' if self.robot else 'dry run'})")
        state = {"key": None}

        def on_step(index: int, total: int, step: gp.Step) -> None:
            if self.abort.is_set():
                raise mg400.Aborted("stopped by E-STOP")
            if step.item and (step.item, step.phase) != state["key"]:
                state["key"] = (step.item, step.phase)
                pick = job.picks[step.item - 1]
                if step.phase == "picking":
                    self.status(job.order_id, "picking", f"gem {step.item}/{n_items}: moving to pick {pick} and gripping it")
                else:
                    self.status(job.order_id, "packing", f"gem {step.item}/{n_items}: carrying it to the drop and releasing it")

        try:
            cur = self._prepare()
            plan = gp.build_order_plan(self.cfg, job.picks, cur)
            self._exec_plan(plan, job.order_id, on_step)
        except mg400.Aborted as exc:
            self.status(job.order_id, "error", str(exc))
            return
        except (mg400.MG400Error, gp.PickerError) as exc:
            self.say(f"!! order {job.order_id} failed: {exc}")
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
            if self.robot is not None:
                gp.abort_safely(self.robot, self.cfg, self.say, "error: stopping")
            self.status(job.order_id, "error", str(exc))
            return
        self.status(job.order_id, "done", f"{n_items} gem(s) delivered")

    def _prepare(self) -> tuple:
        """Dry run: the arm is assumed to be parked. Armed: reconnect if needed, then the same preflight as the CLI."""
        if self.robot is None:
            return self.sim_pose
        if self._reconnect:
            self.robot.close()
            self.robot.connect()
            self._reconnect = False
        self.robot.motion_sent = False          # a stop after a failure is only for motion of THIS order
        return gp.preflight(self.robot, self.cfg, self.say)

    def _dry_execute(self, plan: gp.Plan, on_step, out) -> None:
        total = len(plan.steps)
        for index, step in enumerate(plan.steps, 1):
            if on_step is not None:
                on_step(index, total, step)
            target = f"  -> {gp.fmt(step.target)}" if step.target else ""
            out(f"[{index}/{total}] {step.label}{target} ... ", end="")
            self.sim_moving = step.kind in ("movl", "movj")
            self.sleep(self.dry_delay)
            self.sim_moving = False
            if step.target is not None:
                self.sim_pose = tuple(step.target)
            elif step.kind == "grip_on":
                self.sim_grip = True
            elif step.kind == "grip_off":
                self.sim_grip = False
            out("DRY RUN (not sent)")

    # -- shared plan execution (orders and maintenance) ---------------------------------------------------------
    def _exec_plan(self, plan: gp.Plan, tag: str, on_step=None) -> None:
        out = self._line_out(f"[{tag}]")
        if self.robot is None:
            self._dry_execute(plan, on_step, out)
        else:
            gp.execute(self.robot, self.cfg, plan, False, None, out, self.sleep, on_step=on_step)

    def _arm_pose(self):
        """(x, y, z, r) now, or None when it cannot be read."""
        if self.robot is None:
            return self.sim_pose
        try:
            return self.robot.get_pose()
        except mg400.MG400Error:
            return None

    def _arm_setup(self, speed: float) -> None:
        if self.robot is None:
            return
        self._prepare()
        gp._do_setup(self.robot, self.cfg, lambda *a, **k: None, speed)

    def _arm_move(self, kind: str, target: tuple) -> None:
        """One blocking move that a stop request (teleop disable / E-STOP) can interrupt."""
        gp.check_target(self.cfg, target, "teleop target")
        if self.robot is None:
            self.sim_moving = True
            end = time.monotonic() + self.dry_delay
            try:
                while time.monotonic() < end:
                    if self.move_abort.is_set() or self.abort.is_set():
                        raise mg400.Aborted("stopped")
                    time.sleep(0.002)
                if self.move_abort.is_set() or self.abort.is_set():
                    raise mg400.Aborted("stopped")
                self.sim_pose = tuple(target)
            finally:
                self.sim_moving = False
            return
        (self.robot.mov_l if kind == "movl" else self.robot.mov_j)(*target)
        self.robot.wait_until_arrived(target, self.cfg.arrive_tol_mm, self.cfg.arrive_tol_deg, self.cfg.move_timeout_s)

    # -- maintenance: bookkeeping ------------------------------------------------------------------------------
    def _reject(self, client, cmd: str, reason: str, request_id=None) -> None:
        now = time.monotonic()
        if cmd == "teleop" and now - self._last_reject.get((cmd, reason), -9.0) < 1.0:
            return                                   # a rejected teleop stream must not flood the log / link
        self._last_reject[(cmd, reason)] = now
        self.say(f"!! {cmd} rejected: {reason}")
        message = {"type": "cmd_error", "cmd": cmd, "reason": reason}
        if request_id:
            message["requestId"] = request_id
        if client is not None:
            client.send(message)

    def _drain_maint(self) -> None:
        """E-STOP (called with self.lock held): drop maintenance commands that have not started."""
        dropped = False
        while True:
            try:
                self.maint_q.get_nowait()
                dropped = True
            except queue.Empty:
                break
        if dropped and not self.oneshot_running and not self.following:
            self.maint_owner = None

    def _send_teleop_state(self, clamped: bool = False, x=None, y=None, reason: str = "") -> None:
        message = {"type": "teleop_state", "following": self.following, "clamped": clamped}
        if x is not None:
            message["x"], message["y"] = round(x, 2), round(y, 2)
        if reason:
            message["reason"] = reason
        self.broadcast(message)

    def _stop_follow(self, reason: str) -> None:
        with self.lock:
            if not self.following:
                return
            self.following = False
            self.move_abort.set()
            if self.robot is not None:
                self.robot.abort.set()
        self.say(f"teleop: stop ({reason})")
        self._send_teleop_state(reason=reason)

    def _clear_move_abort(self) -> None:
        with self.lock:
            if not self.estopped:
                self.move_abort.clear()
                if self.robot is not None:
                    self.robot.abort.clear()

    # -- maintenance: teleop follow ----------------------------------------------------------------------------
    @staticmethod
    def _number(value) -> bool:
        return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)

    def _on_teleop(self, client: Client, msg: dict) -> None:
        if msg.get("enable") is not True:
            if self.following:
                self.say("<- teleop enable=false")
                self._stop_follow("enable=false")
            return
        x, y = msg.get("x"), msg.get("y")
        if not (self._number(x) and self._number(y)):
            self._reject(client, "teleop", "x and y must be numbers")
            return
        self.say(f"<- teleop seq={msg.get('seq')} x={x:.1f} y={y:.1f}", console=False)
        with self.lock:
            if self.estopped:
                self._reject(client, "teleop", "E-STOP active: send estop_reset first")
                return
            self.latest = (float(x), float(y))
            self.last_teleop = self.clock()
            if self.following:
                return
            if self.current is not None or self.jobs.unfinished_tasks > 0:
                self._reject(client, "teleop", "robot busy: a customer order is running")
                return
            if self.maint_owner:
                self._reject(client, "teleop", "robot busy: another maintenance command is running")
                return
            self.maint_owner = "follow"
            self.following = True
            self.maint_q.put(("follow",))
        self.say("<- teleop: follow started")

    def _note_clamp(self, clamped: bool, x: float, y: float) -> None:
        if clamped != self._clamped:
            self._clamped = clamped
            self.say("teleop: target clamped to the maintenance area" if clamped else "teleop: target back inside the area")
        if clamped:
            self._send_teleop_state(True, x, y, "clamped")

    def _follow_loop(self) -> None:
        self._clear_move_abort()
        area, m = self.maint.area, self.maint
        goal = None
        interrupted = False
        try:
            if not self.following:
                return
            self._arm_setup(m.speed_percent)
            self.say(f"teleop: following at {m.speed_percent} % (hover z {m.hover_z:.1f})")
            self._send_teleop_state()
            while self.running and self.following and not self.estopped:
                latest = self.latest
                if latest is None:
                    time.sleep(0.01)
                    continue
                x, y, clamped = mt.clamp_to_area(area, latest[0], latest[1])
                self._note_clamp(clamped, x, y)
                if goal is not None and math.hypot(x - goal[0], y - goal[1]) < m.min_move_mm:
                    time.sleep(0.01)
                    continue
                self.say(f"teleop: MovL -> ({x:.1f}, {y:.1f}, {m.hover_z:.1f})", console=False)
                self._arm_move("movl", (x, y, m.hover_z, m.teleop_r))
                goal = (x, y)
        except mg400.Aborted:
            interrupted = True
        except (mg400.MG400Error, gp.PickerError) as exc:
            interrupted = True
            self.say(f"!! teleop failed: {exc}")
            self.broadcast({"type": "cmd_error", "cmd": "teleop", "reason": str(exc)})
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
        finally:
            with self.lock:
                self.following = False
            if interrupted and self.robot is not None and not self.estopped:
                try:
                    text, _ = self.robot.stop_motion()
                    self.say(f"teleop: {text}")
                except Exception as exc:    # noqa: BLE001 - stopping must never raise
                    self.say(f"!! stop failed: {exc}")
            self._clear_move_abort()
            with self.lock:
                if self.maint_owner == "follow":
                    self.maint_owner = None
            self._clamped = False
            self._send_teleop_state(reason="stopped")

    # -- maintenance: one-shot commands ------------------------------------------------------------------------
    def _on_oneshot(self, client: Client, kind: str, msg: dict) -> None:
        request_id = str(msg.get("requestId") or f"{kind}-{int(self.clock() * 1000) % 10_000_000}")
        args = {k: v for k, v in msg.items() if k != "type"}
        self.say(f"<- {kind} {json.dumps(args, separators=(',', ':'))}")
        try:
            action = self._oneshot_action(kind, msg)
        except gp.PickerError as exc:
            self._reject(client, kind, str(exc), request_id)
            return
        with self.lock:
            if self.estopped:
                self._reject(client, kind, "E-STOP active: send estop_reset first", request_id)
                return
            if self.current is not None or self.jobs.unfinished_tasks > 0:
                self._reject(client, kind, "robot busy: a customer order is running", request_id)
                return
            if self.maint_owner == "oneshot":
                self._reject(client, kind, "robot busy: another maintenance command is running", request_id)
                return
            was_following = self.maint_owner == "follow"
            self.maint_owner = "oneshot"
        if was_following:
            self._stop_follow("new command")
        if kind in ("pick_here", "place_here"):
            client.send({"type": "ack", "requestId": request_id, "orderId": request_id})
        self.maint_q.put(("oneshot", kind, msg, request_id, client, action))

    def _oneshot_action(self, kind: str, msg: dict):
        """Validate the message (no robot access). Returns what _run_oneshot needs."""
        m, cfg = self.maint, self.cfg
        if kind == "calib_goto":
            index = msg.get("index")
            if isinstance(index, bool) or not isinstance(index, int) or not 0 <= index < len(m.calib_points):
                raise mt.MaintError(f"calib_goto: index must be 0..{len(m.calib_points) - 1}")
            return index
        if kind == "goto_xy":
            x, y = msg.get("x"), msg.get("y")
            if not (self._number(x) and self._number(y)):
                raise mt.MaintError("goto_xy: x and y must be numbers")
            mt.check_xy(cfg, m, float(x), float(y), "goto_xy target")
            return float(x), float(y)
        return None

    def _run_oneshot(self, item) -> None:
        _, kind, msg, request_id, client, action = item
        m = self.maint
        self.oneshot_running = True
        self._clear_move_abort()
        try:
            with self.lock:
                if self.estopped:
                    raise mg400.Aborted("stopped by E-STOP")
            cur = self._prepare()
            if kind == "calib_goto":
                x, y, z, r = m.calib_points[action]
                plan = mt.goto_plan(self.cfg, m, x, y, z, r, f"calibration point {action}")
            elif kind == "goto_xy":
                plan = mt.goto_plan(self.cfg, m, action[0], action[1], m.hover_z, m.teleop_r, "go to x, y")
            elif kind == "pick_here":
                plan = mt.pick_here_plan(self.cfg, m, tuple(cur))
            else:
                plan = mt.place_here_plan(self.cfg, m, tuple(cur))
            report = kind in ("pick_here", "place_here")
            state = {"key": None}

            def on_step(index: int, total: int, step: gp.Step) -> None:
                if self.abort.is_set():
                    raise mg400.Aborted("stopped by E-STOP")
                if report and step.item and (step.item, step.phase) != state["key"]:
                    state["key"] = (step.item, step.phase)
                    if step.phase == "picking":
                        self._maint_status(request_id, "picking", "moving down to the gem and gripping it")
                    else:
                        self._maint_status(request_id, "packing", "carrying it to the drop and releasing it"
                                           if kind == "pick_here" else "lowering and releasing it")

            self._exec_plan(plan, request_id, on_step)
            pose = self._arm_pose() or plan.steps[-1].target
            if kind == "calib_goto":
                client.send({"type": "calib_ready", "index": action, "x": round(pose[0], 2), "y": round(pose[1], 2),
                             "z": round(pose[2], 2)})
                self.say(f"-> calib_ready {action} at ({pose[0]:.1f}, {pose[1]:.1f}, {pose[2]:.1f})")
            elif kind == "goto_xy":
                client.send({"type": "goto_done", "x": round(pose[0], 2), "y": round(pose[1], 2), "z": round(pose[2], 2)})
                self.say(f"-> goto_done ({pose[0]:.1f}, {pose[1]:.1f}, {pose[2]:.1f})")
            else:
                self._maint_status(request_id, "done", "gem delivered" if kind == "pick_here" else "gem placed")
        except mg400.Aborted as exc:
            self._oneshot_failed(kind, request_id, client, str(exc), stop=False)
        except (mg400.MG400Error, gp.PickerError) as exc:
            if isinstance(exc, mg400.LinkError):
                self._reconnect = True
            self._oneshot_failed(kind, request_id, client, str(exc), stop=True)
        except Exception as exc:        # noqa: BLE001 - the server must survive anything
            self._oneshot_failed(kind, request_id, client, f"internal error: {exc}", stop=True)
        finally:
            self.oneshot_running = False
            with self.lock:
                if self.maint_owner == "oneshot" and self.maint_q.empty():
                    self.maint_owner = None

    def _maint_status(self, request_id: str, status: str, message: str) -> None:
        self.say(f"-> status {request_id} {status}: {message}")
        self.broadcast({"type": "status", "orderId": request_id, "requestId": request_id, "status": status,
                        "message": message})

    def _oneshot_failed(self, kind: str, request_id: str, client, text: str, stop: bool) -> None:
        self.say(f"!! {kind} failed: {text}")
        if stop and self.robot is not None:
            gp.abort_safely(self.robot, self.cfg, self.say, f"{kind} failed: stopping")
        if kind in ("pick_here", "place_here"):
            self._maint_status(request_id, "error", text)
        else:
            client.send({"type": "cmd_error", "cmd": kind, "reason": text, "requestId": request_id})

    # -- maintenance: threads, pose stream ---------------------------------------------------------------------
    def _maint_loop(self) -> None:
        while self.running:
            try:
                item = self.maint_q.get(timeout=0.1)
            except queue.Empty:
                continue
            try:
                if item[0] == "follow":
                    self._follow_loop()
                else:
                    self._run_oneshot(item)
            except Exception as exc:        # noqa: BLE001
                self.say(f"!! unexpected maintenance error: {type(exc).__name__}: {exc}")
                with self.lock:
                    self.following = False
                    self.maint_owner = None

    def pose_message(self):
        """The robot_pose message for the clients (None when the pose cannot be read)."""
        pose = self._arm_pose()
        if pose is None:
            return None
        if self.robot is None:
            mode, moving, grip = 5, self.sim_moving, self.sim_grip
        else:
            try:
                mode = self.robot.robot_mode()
            except mg400.MG400Error:
                return None
            moving, grip = mode == mg400.MODE_RUNNING, bool(self.robot.gem_possibly_held)
        return {"type": "robot_pose", "x": round(pose[0], 2), "y": round(pose[1], 2), "z": round(pose[2], 2),
                "r": round(pose[3], 2), "mode": mode, "moving": moving, "grip": grip}

    def tick(self) -> None:
        """One 10 Hz step: teleop watchdog + robot_pose to every client."""
        if self.following and self.clock() - self.last_teleop > self.maint.timeout_s:
            self._stop_follow(f"no teleop message for {self.maint.timeout_s:g} s")
        with self.clients_lock:
            has_clients = bool(self.clients)
        if has_clients:
            message = self.pose_message()
            if message is not None:
                self.broadcast(message)

    def _ticker(self) -> None:
        while self.running:
            try:
                self.tick()
            except Exception as exc:        # noqa: BLE001
                slog.warning("tick failed: %s", exc)
            time.sleep(0.1)

    # -- networking --------------------------------------------------------------------------------------------
    def serve_client(self, client: Client) -> None:
        with self.clients_lock:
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
                        self.say(f"ignored a line that is not valid JSON: {line[:80]!r}")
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
            client.close()
            self.say(f"Unity disconnected ({client.addr[0]}:{client.addr[1]})")

    def listen(self, host: str, port: int) -> socket.socket:
        server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                # Windows: SO_REUSEADDR would let a second server bind the same port and steal connections.
                server.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            else:
                # POSIX: SO_REUSEADDR only skips TIME_WAIT, a live listener still makes bind() fail.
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
    handler.setFormatter(logging.Formatter("%(asctime)s.%(msecs)03d %(message)s", "%H:%M:%S"))
    slog.addHandler(handler)
    slog.propagate = False
    return path


def find_listener_pids(port: int) -> list:
    """PIDs of the processes listening on TCP <port> (best effort, [] if unknown)."""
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
        who = ", ".join(str(p) for p in pids)
        text += f"\nPort {port} is already in use by PID {who}. Stop it first, e.g.:  Stop-Process -Id {pids[0]}"
    else:
        text += f"\nPort {port} is probably already in use by another program (PID unknown). Find it with:  netstat -ano | findstr :{port}"
    return text


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--arm", action="store_true", help="allow real robot motion (default: dry run)")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=5005)
    ap.add_argument("--config", default=gp.DEFAULT_CONFIG)
    ap.add_argument("--log-dir", default=gp.DEFAULT_LOG_DIR)
    ap.add_argument("--dry-delay", type=float, default=0.3, help="seconds per step in dry-run mode")
    ap.add_argument("--max-age", type=float, default=MAX_AGE_S, help="reject orders older than this many seconds")
    args = ap.parse_args(argv)

    try:
        cfg = gp.load_config(args.config)
    except gp.PickerError as exc:
        print(f"ERROR: {exc}")
        return 1
    log_path = setup_server_log(args.log_dir)
    robot = None
    if args.arm:
        mg400.setup_logging(args.log_dir)
        robot = mg400.MG400(cfg.robot_ip, cfg.dashboard_port, cfg.motion_port, None, cfg.inline_frame_args)
        try:
            robot.connect()
        except mg400.MG400Error as exc:
            print(f"ERROR: {exc}\nCheck: robot on, cable, PC Ethernet 192.168.1.x, DobotStudio closed.")
            return 1
    try:
        maint = mt.load(args.config, cfg)
    except gp.PickerError as exc:
        print(f"ERROR: {exc}")
        if robot:
            robot.close()
        return 1
    server = Server(cfg, robot, args.dry_delay, args.max_age, maint=maint)
    try:
        sock = server.listen(args.host, args.port)
    except OSError as exc:
        print(listen_error_text(args.host, args.port, exc))
        if robot:
            robot.close()
        return 1
    server.say(f"log file: {log_path}")
    if robot:
        server.say(f"*** ARMED: the robot at {cfg.robot_ip} WILL MOVE (speed {cfg.speed_percent} %, cap {gp.HARD_SPEED_CAP} %) ***")
        server.say("Keep a hand on the physical E-STOP. Ctrl+C = stop (normal stop first) and exit.")
    else:
        server.say("DRY RUN: no robot contact, orders are only logged and answered with statuses (use --arm to move)")
    server.say(f"listening on {args.host}:{args.port}")
    m = server.maint
    server.say(f"maintenance: area {len(m.area)}-gon, pick z {m.pick_z:.1f}, hover z {m.hover_z:.1f}, teleop speed "
               f"{m.speed_percent} % (cap {mt.TELEOP_SPEED_CAP} %), robot_pose stream 10 Hz")
    server.start_worker(ticker=True)
    accept = threading.Thread(target=server.accept_loop, args=(sock,), daemon=True)
    accept.start()
    try:
        while True:
            time.sleep(0.5)
    except KeyboardInterrupt:
        server.say("Ctrl+C")
        server.estop("Ctrl+C")
    finally:
        server.stop()
        sock.close()
        if robot:
            robot.close()
        mg400.close_logging()
    return 0


if __name__ == "__main__":
    sys.exit(main())
