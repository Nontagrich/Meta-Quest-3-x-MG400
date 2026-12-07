"""mg400_sim.py - a simulated MG400 controller behind the same ASCII protocol as the real one (dashboard + motion port).

robot_server.py --sim plugs this in as mg400.MG400's link_factory, so the server runs exactly the same ARMED code path
it runs against the real arm (setup, MovL, polling, ResetRobot, DOExecute, E-STOP) - only the bytes go to this model
instead of 192.168.1.6.

Model:
  * kinematics: queued targets executed one after the other. MovL: straight TCP line at
    full_speed_mm_s * SpeedFactor / 100 (r at full_speed_deg_s * SpeedFactor / 100). MovJ / JointMovJ: joint space,
    the slowest joint at full_joint_deg_s * SpeedFactor / 100. Position is integrated from a monotonic clock on every
    request, so no background thread is needed. Joints J1-J4 come from sim_kinematics.py (the Digital Twin kinematics, fitted model as fallback), validated on the
    taught points; with strict_reach a target outside the joint limits is refused
    with error 17.
  * suction: DO9 ON starts the vacuum after suction_delay_s, DO10 ON releases it (the valve latches).
  * RobotMode: 4 disabled -> EnableRobot -> 5 idle after enable_delay_s; 7 while the queue runs; 9 alarm; 10 paused.
  * alarms: a target (or a straight path to it) outside the raw taught boundary -> alarm 22, mode 9, queue cleared
    (the real controller alarms when commanded past its reach). EmergencyStop -> alarm 85, disabled.
  * DO states: DOExecute/DO set them; switching DO9 and DO10 ON together is recorded as a valve violation.
  * latency: every reply is delayed by a random time in `latency` (commands) or `query_latency` (GetPose / RobotMode /
    GetErrorID / GetAngle), one request at a time per link, like a real socket.
  * fault injection: fault_not_started = N -> N times, a MovL/MovJ is answered "0" (accepted) but the queue stalls:
    it and every later move stay queued and never start (RobotMode stays 5) until ResetRobot / ClearError.
"""

from __future__ import annotations

import collections
import math
import random
import re
import threading
import time

import maintenance as mt
import sim_kinematics as kin     # kinematics (Digital Twin, see that file): joints for Cartesian moves, reach / limit check

QUERY_COMMANDS = ("GetPose", "RobotMode", "GetErrorID", "GetAngle")
ALARM_OUT_OF_REACH = 22
ALARM_ESTOP = 85


class SimMG400:
    def __init__(self, boundary_raw, start_pose, full_speed_mm_s: float = 600.0, full_speed_deg_s: float = 300.0,
                 latency=(0.020, 0.080), query_latency=(0.003, 0.010), fault_not_started: int = 0,
                 enable_delay_s: float = 0.3, seed=None, clock=time.monotonic, sleep=time.sleep, vacuum_do=9, blow_do=10,
                 full_joint_deg_s: float = 300.0, suction_delay_s: float = 0.3):
        self.boundary_raw = tuple(tuple(p) for p in boundary_raw)
        self.pose = [float(v) for v in start_pose]
        self.full_joint_deg_s = full_joint_deg_s
        self.suction_delay_s = suction_delay_s
        self.strict_reach = False           # True: a move whose target the placeholder IK cannot reach gets error 17
        self.vacuum_latched = False         # latched valve: DO9 pulse = vacuum, DO10 pulse = release
        self.vacuum_since = None
        start_joints = kin.inverse(self.pose)
        self.joints = list(start_joints) if start_joints else [0.0, 0.0, 0.0, 0.0]
        self.full_speed_mm_s, self.full_speed_deg_s = full_speed_mm_s, full_speed_deg_s
        self.latency, self.query_latency = latency, query_latency
        self.fault_not_started = int(fault_not_started)
        self.enable_delay_s = enable_delay_s
        self.clock, self.sleep = clock, sleep
        self.rng = random.Random(seed)
        self.vacuum_do, self.blow_do = vacuum_do, blow_do
        self.lock = threading.RLock()
        self.queue: collections.deque = collections.deque()
        self.enabled = False
        self.enable_at = None
        self.paused = False
        self.errors: list[int] = []
        self.speed_factor = 100
        self.cp = 0
        self.frames = {"User": 0, "Tool": 0}
        self.do = {}
        self.do_history = []                # (time, index, value)
        self.valve_violations = 0
        self.moves_received = 0
        self.moves_dropped = 0
        self.stalled = False
        self.log = []                       # (time, link name, command)
        self._last = clock()

    # -- model ----------------------------------------------------------------------------------------------------
    def _advance(self) -> None:
        now = self.clock()
        dt, self._last = now - self._last, now
        if self.enable_at is not None and now >= self.enable_at:
            self.enabled, self.enable_at = True, None
        if self.errors or self.paused or not self.enabled or self.stalled:
            return
        v = self.full_speed_mm_s * self.speed_factor / 100.0
        vr = self.full_speed_deg_s * self.speed_factor / 100.0
        vj = self.full_joint_deg_s * self.speed_factor / 100.0
        while dt > 1e-9 and self.queue:
            item = self.queue[0]
            if isinstance(item, list):                       # a plain Cartesian target (kept for older callers)
                item = {"kind": "L", "pose": item, "joints": None}
                self.queue[0] = item
            target = item["pose"]
            if item["kind"] == "J" and item["joints"] is not None:
                ej = item["joints"]
                need = max(abs(b - a) for a, b in zip(self.joints, ej)) / vj if vj > 0 else 0.0
                if need <= dt:
                    self.joints = list(ej)
                    self.queue.popleft()
                    dt -= need
                else:
                    k = dt / need
                    self.joints = [a + (b - a) * k for a, b in zip(self.joints, ej)]
                    dt = 0.0
                self.pose = list(kin.forward(self.joints))
                continue
            d = math.dist(self.pose[:3], target[:3])
            dr = abs(target[3] - self.pose[3])
            need = max(d / v if v > 0 else 0.0, dr / vr if vr > 0 else 0.0)
            if need <= dt:
                self.pose = list(target)
                self.queue.popleft()
                dt -= need
            else:
                k = dt / need
                self.pose = [a + (b - a) * k for a, b in zip(self.pose, target)]
                dt = 0.0
            ik = kin.inverse(self.pose)
            if ik is not None:
                self.joints = list(kin.nearest_equivalent(ik, self.joints))

    def mode(self) -> int:
        with self.lock:
            self._advance()
            if self.errors:
                return 9
            if not self.enabled:
                return 4
            if self.paused:
                return 10
            return 7 if self.queue and not self.stalled else 5

    def _alarm(self, code: int) -> None:
        self.errors = [code]
        self.queue.clear()

    def snapshot(self) -> dict:
        with self.lock:
            self._advance()
            return {"pose": tuple(self.pose), "joints": tuple(self.joints), "mode": self.mode(), "queue": len(self.queue),
                    "do": dict(self.do), "vacuum": self.vacuum_latched,
                    "errors": list(self.errors), "speed": self.speed_factor}

    # -- protocol -------------------------------------------------------------------------------------------------
    def handle(self, link: str, command: str) -> str:
        name, _, rest = command.partition("(")
        args = rest.rsplit(")", 1)[0]
        with self.lock:
            self.log.append((self.clock(), link, command))
            self._advance()
            return self._handle(name, args, command)

    def _ok(self, command: str, payload: str = "") -> str:
        return f"0,{{{payload}}},{command};"

    def _err(self, command: str, code: int = -1) -> str:
        return f"{code},{{}},{command};"

    def _handle(self, name: str, args: str, command: str) -> str:
        if name == "RobotMode":
            return self._ok(command, str(self.mode()))
        if name == "GetPose":
            return self._ok(command, ",".join(f"{v:.4f}" for v in self.pose) + ",0.0000,0.0000")
        if name == "GetAngle":
            return self._ok(command, ",".join(f"{v:.4f}" for v in self.joints) + ",0.0000,0.0000")
        if name == "GetErrorID":
            body = "[" + ",".join(f"[{e}]" for e in self.errors) + "]" if self.errors else "[[],[],[],[],[],[],[]]"
            return self._ok(command, body)
        if name == "ClearError":
            self.errors = []
            self.stalled = False
            return self._ok(command)
        if name == "EnableRobot":
            if self.errors:
                return self._err(command)
            if not self.enabled and self.enable_at is None:
                self.enable_at = self.clock() + self.enable_delay_s
            return self._ok(command)
        if name == "DisableRobot":
            self.enabled, self.enable_at = False, None
            self.queue.clear()
            return self._ok(command)
        if name in ("User", "Tool"):
            self.frames[name] = int(float(args or 0))
            return self._ok(command)
        if name == "SpeedFactor":
            value = int(float(args))
            if not 1 <= value <= 100:
                return self._err(command)
            self.speed_factor = value
            return self._ok(command)
        if name in ("AccJ", "AccL", "SpeedJ", "SpeedL"):
            return self._ok(command)
        if name == "CP":
            self.cp = int(float(args))
            return self._ok(command)
        if name == "GetDO":
            return self._ok(command, str(self.do.get(int(float(args)), 0)))
        if name in ("DOExecute", "DO"):
            index, value = (int(float(v)) for v in args.split(","))
            self.do[index] = value
            if value == 1 and index == self.vacuum_do:
                self.vacuum_latched, self.vacuum_since = True, self.clock()
            elif value == 1 and index == self.blow_do:
                self.vacuum_latched, self.vacuum_since = False, None
            self.do_history.append((self.clock(), index, value))
            if self.do.get(self.vacuum_do) == 1 and self.do.get(self.blow_do) == 1:
                self.valve_violations += 1
            return self._ok(command)
        if name == "ResetRobot":
            self.queue.clear()
            self.stalled = False
            self.paused = False
            return self._ok(command)
        if name == "Pause":
            self.paused = True
            return self._ok(command)
        if name == "Continue":
            self.paused = False
            return self._ok(command)
        if name == "EmergencyStop":
            self._alarm(ALARM_ESTOP)
            self.enabled, self.enable_at = False, None
            return self._ok(command)
        if name in ("MovL", "MovJ"):
            return self._move(args, command, kind="L" if name == "MovL" else "J")
        if name == "JointMovJ":                  # the given joints are used exactly; the pose comes from the placeholder FK
            joints = tuple(float(v) for v in re.findall(r"-?\d+(?:\.\d+)?", args)[:4])
            if len(joints) != 4 or not kin.within_limits(joints):
                return self._err(command, 17)
            return self._move(",".join(f"{v:.2f}" for v in kin.forward(joints)), command, kind="J", joints=joints)
        if name == "InverseSolution":            # reachable = inside the taught outer boundary (the sim's reach model)
            values = [float(v) for v in re.findall(r"-?\d+(?:\.\d+)?", args)[:4]]
            if len(values) == 4 and mt.inside(self.boundary_raw, values[0], values[1], 0.5):
                return self._ok(command, "0.0000,0.0000,0.0000,0.0000")
            return self._err(command, 17)
        if name == "Sync":
            return self._ok(command)
        return self._err(command)

    def vacuum_ready(self) -> bool:
        """The latched vacuum has had suction_delay_s to build up."""
        return self.vacuum_latched and self.vacuum_since is not None and self.clock() - self.vacuum_since >= self.suction_delay_s

    def inject_alarm(self, code: int) -> None:
        """Fault injection: the controller alarms now (mode 9, queue cleared), like a real alarm in the middle of a move."""
        with self.lock:
            self._advance()
            self._alarm(code)

    def _move(self, args: str, command: str, kind: str = "L", joints=None) -> str:
        if self.errors or not self.enabled:
            return self._err(command)
        values = [float(v) for v in re.findall(r"-?\d+(?:\.\d+)?", args.split(",User")[0])[:4]]
        if len(values) != 4:
            return self._err(command)
        if joints is None:                        # a Cartesian target: joints from the placeholder IK
            ik = kin.inverse(values)
            if ik is None and self.strict_reach:
                return self._err(command, 17)     # unreachable (outside the placeholder reach / joint limits)
            if ik is not None:
                ik = kin.nearest_equivalent(ik, self.joints)
            item_joints = ik
        else:
            item_joints = joints
        item = {"kind": kind, "pose": values, "joints": item_joints if kind == "J" else None}
        self.moves_received += 1
        if self.stalled:
            self.moves_dropped += 1
            self.queue.append(item)
            return self._ok(command)              # accepted, never starts
        if self.fault_not_started > 0:
            self.fault_not_started -= 1
            self.stalled = True
            self.moves_dropped += 1
            self.queue.append(item)
            return self._ok(command)              # accepted, never starts
        last = self.queue[-1] if self.queue else self.pose
        start = last["pose"] if isinstance(last, dict) else last
        if self._out_of_reach(start, values):
            self._alarm(ALARM_OUT_OF_REACH)       # the real controller alarms when commanded past its reach
            return self._ok(command)
        self.queue.append(item)
        return self._ok(command)

    def _out_of_reach(self, start, target) -> bool:
        """Commanded past the taught reach: the straight path leaves the raw boundary. A path that starts outside
        (the arm was put there by hand) only alarms if it goes further out."""
        tol = 0.5
        if mt.inside(self.boundary_raw, start[0], start[1], tol):
            return not mt.segment_inside(self.boundary_raw, start[0], start[1], target[0], target[1], tol=tol)
        if mt.inside(self.boundary_raw, target[0], target[1], tol):
            return False
        return (mt.distance_to_edge(self.boundary_raw, target[0], target[1])
                > mt.distance_to_edge(self.boundary_raw, start[0], start[1]) + tol)


class SimLink:
    """Same interface as mg400.TcpLink (connect / close / request), one request at a time."""

    def __init__(self, sim: SimMG400, name: str):
        self.sim, self.name = sim, name
        self.lock = threading.RLock()
        self.connected = False

    def connect(self) -> None:
        self.connected = True

    def close(self) -> None:
        self.connected = False

    def request(self, command: str, timeout: float = 5.0) -> str:
        with self.lock:
            name = command.partition("(")[0].strip()
            lo, hi = self.sim.query_latency if name in QUERY_COMMANDS else self.sim.latency
            delay = self.sim.rng.uniform(lo, hi) if hi > 0 else 0.0
            if delay > 0:
                self.sim.sleep(delay)
            if name == "Sync":
                deadline = time.monotonic() + timeout
                while self.sim.mode() == 7 and time.monotonic() < deadline:
                    time.sleep(0.01)
            return self.sim.handle(self.name, command.strip())


def factory(sim: SimMG400):
    return lambda name, ip, port: SimLink(sim, name)
