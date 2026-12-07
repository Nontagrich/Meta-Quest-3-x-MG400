#!/usr/bin/env python3
"""gem_picker.py - standalone MG400 pick-and-place for the gem store (no bridge, no Unity). Standard library only.

    python gem_picker.py status                       connect, print pose (User 1 / Tool 1), mode, alarms
    python gem_picker.py clear                        ClearError() after an alarm / E-STOP, then print the state
    python gem_picker.py pick N [--yes] [--step] [--speed P]
                                                      STORE FLOW for gem N (1..9): MovJ slot PN, suction ON, JointMovJ
                                                      rest, JointMovJ drop, release, JointMovJ rest
    python gem_picker.py goto <point> | pick N        ONE move to a taught point (rest, drop, bow_ready, bow_pick,
                                                      bow_preplace, bow_place, push_ready, push_end) or gem slot PN
    python gem_picker.py pack [--step]                bow (ready, pick, pre-place, attach, back) + push (ready, push, back)
    python gem_picker.py conveyor --seconds 5         conveyor test: DO2 ON for 5 s, then OFF (refused if the arm moves)
    python gem_picker.py cycle N [--step]             everything for slot N: store flow, bow, push, conveyor
    python gem_picker.py grip on|off
    python gem_picker.py --dry-run cycle 5            no connection: print every planned move, target and joints

Safety: the whole plan is printed and confirmed first ("Run? [y/N]", skip with --yes, --step asks before every step),
setup / goto speed is capped at 30 %, order moves (pick / pack / cycle / robot_server orders) run at
order_speed_percent (max 100 %) with capped acceleration (never above 70 %), targets outside the z limits are refused, the arm must report a real pose, and Ctrl+C or any
error stops the arm and switches DO9 and DO10 OFF (it never pulses the release valve by itself). The suction valve latches:
a DO9 pulse = vacuum, a DO10 pulse = release. DO9 and DO10 are never ON together.
"""

from __future__ import annotations

import argparse
import dataclasses
import json
import math
import os
import re
import sys
import time
from dataclasses import dataclass, field
from datetime import datetime

import mg400
from mg400 import MG400, MG400Error, MODE_ERROR, MODE_NAMES

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_CONFIG = os.path.join(HERE, "robot_config.json")
DEFAULT_LOG_DIR = os.path.join(HERE, "logs")
HARD_SPEED_CAP = mg400.HARD_SPEED_CAP
ORDER_SPEED_CAP = 100                   # order picking (pick N, robot_server orders) may run up to 100 % SpeedFactor
ORDER_ACC_CAP = 70                      # AccJ/AccL for order picking: NEVER 100 (alarm 98 Joint2 drive + 8992 J2
                                        # software overcurrent were hit with full acceleration)

# Rough motion model, ONLY for the printed time estimate (never used for control): straight-line distance at
# EST_FULL_SPEED_MM_S x speed % (same 100 % speed as mg400_sim.py), trapezoidal profile with EST_FULL_ACC_MM_S2 x acc %,
# plus EST_STOP_S per full stop (arrival check: two still GetPose polls + command latency).
EST_FULL_SPEED_MM_S = 600.0
EST_FULL_ACC_MM_S2 = 2500.0
EST_STOP_S = 0.3
EST_DO_S = 0.05
FLOW_POINTS = ("rest", "drop", "bow_ready", "bow_pick", "bow_preplace", "bow_place", "push_ready", "push_end")
STILL_MODES = {4, mg400.MODE_IDLE}     # disabled or enabled-idle: the arm cannot be moving
STOPPED_TIMEOUT_S = 5.0                 # the arm must be confirmed standing still at safe z before the conveyor starts
BUSY_MODES = {6, 7, 8, 10, 11}          # drag, running, recording, paused, jog: do not start a plan


# ---------------------------------------------------------------------------------------------------------------
# errors
# ---------------------------------------------------------------------------------------------------------------
class PickerError(Exception):
    pass


class ConfigError(PickerError):
    pass


class LimitError(PickerError):
    pass


class GripError(PickerError):
    pass


class PlanDeclined(PickerError):
    pass


# ---------------------------------------------------------------------------------------------------------------
# configuration
# ---------------------------------------------------------------------------------------------------------------
@dataclass(frozen=True)
class FlowPoint:
    """A point taught by hand: Cartesian pose (User 1 / Tool 1) and the joint values, used exactly as given."""
    name: str
    pose: tuple
    joints: tuple


@dataclass(frozen=True)
class Flow:
    """robot_config.json "flow": the taught store / bow / push points and the delays (defaults match the taught flow)."""
    points: dict
    gem_grip_delay_s: float = 0.0
    bow_grip_delay_s: float = 0.0
    release_wait_s: float = 0.0
    gem_lift_mm: float = 30.0     # straight up (MovL, +z) after the gem suction, before the next point
    bow_lift_mm: float = 40.0     # same after the bow suction
    gem_approach_z: float = -17.0  # a gem slot is first reached at this z (MovJ), then MovL straight down to the slot z


@dataclass(frozen=True)
class Config:
    robot_ip: str
    dashboard_port: int
    motion_port: int
    user_frame: int
    tool_frame: int
    inline_frame_args: bool
    speed_percent: int
    acc_percent: int
    safe_z: float
    picks: dict
    drop: tuple
    safe_pose: tuple
    vacuum_do: int
    blow_do: int
    vacuum_pulse_s: float
    release_pulse_s: float
    z_min: float
    z_max: float
    arrive_tol_mm: float
    arrive_tol_deg: float
    move_timeout_s: float
    pick_approach_z: float = None   # z of 'above pick N' (None = safe_z); drop and travel keep safe_z
    # order picking (pick N and robot_server orders only; setup / goto / maintenance keep speed_percent / acc_percent)
    order_speed_percent: int = 100      # travel speed of order moves (SpeedFactor), max ORDER_SPEED_CAP
    order_acc_carry_percent: int = 40   # AccJ/AccL while a gem is on the nozzle
    order_acc_empty_percent: int = 60   # AccJ/AccL without a gem
    order_cp_ratio: int = 50            # CP() blending of the travel moves at safe height (0 = never blend)
    flow: Flow | None = None            # None = no flow points configured (pick / cycle / pack refused)
    conveyor_do: int = 2                # conveyor motor output
    conveyor_run_s: float = 5.0
    bow_once: bool = True             # the bow is attached only on the first order after a tray reset (False = every order)
    stock_reset_gap_s: float = -1.0   # fallback for clients that send no hello: connect after this many s without a client resets the tray (-1 = never)


def _pose(value, name: str) -> tuple:
    try:
        pose = tuple(float(v) for v in value)
    except (TypeError, ValueError):
        raise ConfigError(f"{name}: expected [x, y, z, r], got {value!r}") from None
    if len(pose) != 4 or not all(math.isfinite(v) for v in pose):
        raise ConfigError(f"{name}: expected 4 finite numbers [x, y, z, r], got {value!r}")
    return pose


def validate_config(cfg: Config) -> Config:
    if not 1 <= cfg.speed_percent <= HARD_SPEED_CAP:
        raise ConfigError(f"speed_percent {cfg.speed_percent} refused (allowed 1..{HARD_SPEED_CAP})")
    if not 1 <= cfg.acc_percent <= 100:
        raise ConfigError(f"acc_percent {cfg.acc_percent} must be 1..100")
    if cfg.z_min >= cfg.z_max:
        raise ConfigError(f"limits: z_min {cfg.z_min} must be below z_max {cfg.z_max}")
    if cfg.vacuum_do == cfg.blow_do:
        raise ConfigError("vacuum_do and blow_do must be different outputs")
    if not 0.1 <= cfg.vacuum_pulse_s <= 10.0:
        raise ConfigError("vacuum_pulse_s must be 0.1..10 s")
    if not 0.1 <= cfg.release_pulse_s <= 5.0:
        raise ConfigError("release_pulse_s must be 0.1..5 s")
    if not cfg.z_min <= cfg.safe_z <= cfg.z_max:
        raise ConfigError(f"safe_z {cfg.safe_z} is outside the z limits {cfg.z_min}..{cfg.z_max}")
    if cfg.pick_approach_z is not None and not cfg.z_min <= cfg.pick_approach_z <= cfg.z_max:
        raise ConfigError(f"pick_approach_z {cfg.pick_approach_z} is outside the z limits {cfg.z_min}..{cfg.z_max}")
    if not 1 <= cfg.order_speed_percent <= ORDER_SPEED_CAP:
        raise ConfigError(f"order_speed_percent {cfg.order_speed_percent} refused (allowed 1..{ORDER_SPEED_CAP})")
    for key in ("order_acc_carry_percent", "order_acc_empty_percent"):
        if not 1 <= getattr(cfg, key) <= ORDER_ACC_CAP:
            raise ConfigError(f"{key} {getattr(cfg, key)} refused (allowed 1..{ORDER_ACC_CAP}; full acceleration "
                              f"caused alarm 98 / 8992 J2 overcurrent)")
    if not 0 <= cfg.order_cp_ratio <= 100:
        raise ConfigError(f"order_cp_ratio {cfg.order_cp_ratio} refused (allowed 0..100)")
    if cfg.conveyor_do in (cfg.vacuum_do, cfg.blow_do) or not 1 <= cfg.conveyor_do <= 24:
        raise ConfigError(f"conveyor_do {cfg.conveyor_do} refused (1..24, not the suction outputs)")
    if not 0.5 <= cfg.conveyor_run_s <= 60.0:
        raise ConfigError(f"conveyor_run_s {cfg.conveyor_run_s} refused (allowed 0.5..60 s)")
    fl = cfg.flow
    if fl is not None:
        for key in ("gem_grip_delay_s", "bow_grip_delay_s", "release_wait_s"):
            if not 0.0 <= getattr(fl, key) <= 10.0:
                raise ConfigError(f"flow.{key} must be 0..10 s")
        for key in ("gem_lift_mm", "bow_lift_mm"):
            if not 0.0 <= getattr(fl, key) <= 100.0:
                raise ConfigError(f"flow.{key} must be 0..100 mm")
        missing = [n for n in FLOW_POINTS if n not in fl.points]
        if missing:
            raise ConfigError(f"flow: missing points {missing}")
        for name, point in fl.points.items():
            if not cfg.z_min <= point.pose[2] <= cfg.z_max:
                raise ConfigError(f"flow.{name} z={point.pose[2]} is outside the z limits {cfg.z_min}..{cfg.z_max}")
    if not cfg.picks:
        raise ConfigError("no pick_poses configured")
    for name, pose in list(cfg.picks.items()) + [("drop", cfg.drop), ("safe_pose", cfg.safe_pose)]:
        if not cfg.z_min <= pose[2] <= cfg.z_max:
            raise ConfigError(f"pose {name} z={pose[2]} is outside the z limits {cfg.z_min}..{cfg.z_max}")
    return cfg


def _flow(raw) -> Flow | None:
    if raw is None:
        return None
    if not isinstance(raw, dict):
        raise ConfigError("flow: must be an object")
    points = {}
    for name in FLOW_POINTS:
        entry = raw.get(name)
        if not isinstance(entry, dict):
            raise ConfigError(f'flow.{name}: expected {{"pose": [x, y, z, r], "joints": [J1, J2, J3, J4]}}')
        points[name] = FlowPoint(name, _pose(entry.get("pose"), f"flow.{name}.pose"),
                                 _pose(entry.get("joints"), f"flow.{name}.joints"))
    return Flow(points, float(raw.get("gem_grip_delay_s", 0.0)), float(raw.get("bow_grip_delay_s", 0.0)),
                float(raw.get("release_wait_s", 0.0)),
                float(raw.get("gem_lift_mm", 30.0)), float(raw.get("bow_lift_mm", 40.0)),
                float(raw.get("gem_approach_z", -17.0)))


def load_config(path: str = DEFAULT_CONFIG) -> Config:
    try:
        with open(path, encoding="utf-8") as handle:
            raw = json.load(handle)
    except OSError as exc:
        raise ConfigError(f"cannot read config {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ConfigError(f"config {path} is not valid JSON: {exc}") from exc
    try:
        picks = {int(k): _pose(v, f"pick_poses[{k}]") for k, v in raw["pick_poses"].items()}
        limits = raw["limits"]
        cfg = Config(
            robot_ip=str(raw["robot_ip"]),
            dashboard_port=int(raw.get("dashboard_port", 29999)),
            motion_port=int(raw.get("motion_port", 30003)),
            user_frame=int(raw["user_frame"]),
            tool_frame=int(raw["tool_frame"]),
            inline_frame_args=bool(raw.get("inline_frame_args", False)),
            speed_percent=int(raw["speed_percent"]),
            acc_percent=int(raw["acc_percent"]),
            safe_z=float(raw["safe_z"]),
            picks=picks,
            drop=_pose(raw["drop_pose"], "drop_pose"),
            safe_pose=_pose(raw["safe_pose"], "safe_pose"),
            vacuum_do=int(raw["vacuum_do"]),
            blow_do=int(raw["blow_do"]),
            vacuum_pulse_s=float(raw["vacuum_pulse_s"]),
            release_pulse_s=float(raw["release_pulse_s"]),
            z_min=float(limits["z_min"]),
            z_max=float(limits["z_max"]),
            arrive_tol_mm=float(raw.get("arrive_tol_mm", 1.0)),
            arrive_tol_deg=float(raw.get("arrive_tol_deg", 1.0)),
            move_timeout_s=float(raw.get("move_timeout_s", 60)),
            pick_approach_z=float(raw.get("pick_approach_z", raw["safe_z"])),
            order_speed_percent=int(raw.get("order_speed_percent", 100)),
            order_acc_carry_percent=int(raw.get("order_acc_carry_percent", 40)),
            order_acc_empty_percent=int(raw.get("order_acc_empty_percent", 60)),
            order_cp_ratio=int(raw.get("order_cp_ratio", 50)),
            flow=_flow(raw.get("flow")),
            conveyor_do=int(raw.get("conveyor_do", 2)),
            conveyor_run_s=float(raw.get("conveyor_run_s", 5.0)),
            bow_once=bool(raw.get("bow_once", True)),
            stock_reset_gap_s=float(raw.get("stock_reset_gap_s", -1.0)),
        )
    except KeyError as exc:
        raise ConfigError(f"config {path}: missing key {exc}") from exc
    except (TypeError, ValueError, AttributeError) as exc:
        raise ConfigError(f"config {path}: bad value ({exc})") from exc
    return validate_config(cfg)


def check_target(cfg: Config, pose, what: str = "target") -> None:
    """Refuse a target outside the z limits (or not a finite number)."""
    if len(pose) != 4 or not all(math.isfinite(v) for v in pose):
        raise LimitError(f"{what}: {pose} is not a finite (x, y, z, r)")
    if not cfg.z_min <= pose[2] <= cfg.z_max:
        raise LimitError(f"{what}: z={pose[2]:.2f} is outside the allowed range {cfg.z_min:.2f}..{cfg.z_max:.2f}")


def fmt(pose) -> str:
    return "(" + ", ".join(f"{v:.2f}" for v in pose) + ")"


# ---------------------------------------------------------------------------------------------------------------
# planner (pure functions, no robot)
# ---------------------------------------------------------------------------------------------------------------
@dataclass
class Step:
    kind: str                    # setup | speed | movl | movj | jointmovj | grip_on | grip_off | wait | note | settle | conveyor
    label: str
    target: tuple | None = None
    item: int = 0                # 1-based gem number inside an order (0 = not part of an order)
    phase: str = ""              # "picking" (to the gem, gripping, lifting) | "packing" (carry, drop, release; bow +
                                 # lid) | "delivering" (clear the conveyor, conveyor run)
    arg: float = 0.0             # setup / speed: speed percent (0 = cfg.speed_percent); wait / conveyor: seconds
    speed: int = 0               # order moves: SpeedFactor for this move (0 = leave the current speed)
    acc: int = 0                 # order moves: AccJ/AccL for this move (0 = leave the current acceleration)
    travel: bool = False         # order moves at safe height: may be CP-blended into the next travel move
    part: str = ""               # packing: "bow" | "lid" (status messages)
    joints: tuple | None = None  # jointmovj: the taught joint values, sent exactly as given
    name: str = ""               # taught point name (rest, drop, ..., P5)


@dataclass
class Plan:
    title: str
    steps: list = field(default_factory=list)
    start: tuple | None = None
    notes: list = field(default_factory=list)


def _setup_step(cfg: Config, speed: float = 0.0) -> Step:
    percent = speed or cfg.speed_percent
    return Step("setup", f"enable, User {cfg.user_frame} / Tool {cfg.tool_frame}, speed {percent:g} %, "
                         f"acc {cfg.acc_percent} %", arg=speed)


def _speed_step(percent: float) -> Step:
    return Step("speed", f"speed {percent:g} %", arg=percent)


def _validate_plan(cfg: Config, plan: Plan) -> Plan:
    for index, step in enumerate(plan.steps, 1):
        if step.target is not None:
            check_target(cfg, step.target, f"step {index} ({step.label})")
    return plan


def _grip_on_step(cfg: Config) -> Step:
    return Step("grip_on", f"grip on (DO{cfg.blow_do} OFF, DO{cfg.vacuum_do} ON for {cfg.vacuum_pulse_s:g} s, "
                           f"DO{cfg.vacuum_do} OFF; the valve latches vacuum)")


def _grip_off_step(cfg: Config) -> Step:
    return Step("grip_off", f"release (DO{cfg.vacuum_do} OFF, DO{cfg.blow_do} ON for {cfg.release_pulse_s:g} s, "
                            f"DO{cfg.blow_do} OFF; the valve latches release)")


def _tag(steps: list, item: int, phase: str) -> list:
    for step in steps:
        step.item, step.phase = item, phase
    return steps


def _need_flow(cfg: Config) -> Flow:
    if cfg.flow is None:
        raise PickerError('no "flow" block in the config (rest, drop, bow_ready, bow_pick, bow_preplace, bow_place, '
                          'push_ready, push_end)')
    return cfg.flow


def flow_point(cfg: Config, name: str) -> FlowPoint:
    return _need_flow(cfg).points[name]


def joint_map(cfg: Config) -> dict:
    """{joints rounded to 2 decimals: (x, y, z, r)} of every taught flow point (the simulator needs it: it has no
    kinematics)."""
    return {tuple(round(v, 2) for v in p.joints): p.pose for p in _need_flow(cfg).points.values()}


def _jmove(cfg: Config, name: str, label: str, acc: int, kind: str = "jointmovj") -> Step:
    """A taught point: JointMovJ with exactly the taught joints (kind jointmovj) or MovL to its Cartesian pose."""
    point = flow_point(cfg, name)
    return Step(kind, label, point.pose, speed=cfg.order_speed_percent, acc=acc, joints=point.joints, name=name)


def _movj_slot(cfg: Config, n: int, acc: int) -> Step:
    return Step("movj", f"MovJ to gem slot P{n}", cfg.picks[n], speed=cfg.order_speed_percent, acc=acc, name=f"P{n}")


def _wait(label: str, seconds: float) -> list:
    return [Step("wait", f"{label} {seconds:g} s", arg=seconds)] if seconds > 0 else []


def _part(steps: list, part: str) -> list:
    for step in steps:
        step.part = part
    return steps


def _lift_step(cfg: Config, target: tuple, mm: float, acc: int, what: str) -> list:
    """Straight up by mm (MovL, same x, y, r) after a pick, before the next point. Nothing if mm is 0."""
    if mm <= 0:
        return []
    up = (target[0], target[1], target[2] + mm, target[3])
    return [Step("movl", f"MovL up {mm:g} mm after the {what} pick", up, speed=cfg.order_speed_percent, acc=acc,
                 name=f"{what}_lift")]


def gem_steps(cfg: Config, n: int, item: int = 1) -> list:
    """STORE FLOW for one gem (status "picking"):
    MovJ gem slot PN, suction ON, JointMovJ rest, JointMovJ drop (J1 decreases), release, JointMovJ rest (J1 increases).
    Acceleration: empty until the suction is on, carry from there to the release, empty after it."""
    if n not in cfg.picks:
        raise PickerError(f"no pick pose {n} (configured: {sorted(cfg.picks)})")
    fl = _need_flow(cfg)
    carry, empty = cfg.order_acc_carry_percent, cfg.order_acc_empty_percent
    slot = cfg.picks[n]
    steps = [Step("movj", f"MovJ to gem slot P{n} at z {fl.gem_approach_z:g}", (slot[0], slot[1], fl.gem_approach_z, slot[3]),
                  speed=cfg.order_speed_percent, acc=empty, name=f"P{n}_above"),
             Step("movl", f"MovL down to gem slot P{n}", slot, speed=cfg.order_speed_percent, acc=empty, name=f"P{n}"),
             _grip_on_step(cfg)]
    steps += _wait("wait after suction ON", fl.gem_grip_delay_s)
    steps.append(Step("movl", f"MovL up to z {fl.gem_approach_z:g} after the gem pick", (slot[0], slot[1], fl.gem_approach_z, slot[3]),
                      speed=cfg.order_speed_percent, acc=carry, name=f"P{n}_after"))
    steps += _lift_step(cfg, cfg.picks[n], fl.gem_lift_mm, carry, "gem")
    steps.append(_jmove(cfg, "rest", "JointMovJ to the rest point", carry))
    steps.append(_jmove(cfg, "drop", "JointMovJ to the gem drop point (J1 decreases)", carry))
    steps.append(_grip_off_step(cfg))
    steps += _wait("wait after the release", fl.release_wait_s)
    steps.append(_jmove(cfg, "rest", "JointMovJ back to the rest point (J1 increases)", empty))
    return _tag(steps, item, "picking")


def bow_steps(cfg: Config) -> list:
    """AFTER THE ORDER, bow (status "packing"): bow_ready, bow_pick + suction + lift, bow_preplace, MovL +x to bow_place
    (no release), MovL back to bow_preplace, bow_ready, bow_pick + release, bow_ready. The push (push_ready first) follows."""
    fl = _need_flow(cfg)
    carry, empty = cfg.order_acc_carry_percent, cfg.order_acc_empty_percent
    steps = [_jmove(cfg, "bow_ready", "JointMovJ to the bow ready point", empty),
             _jmove(cfg, "bow_pick", "JointMovJ to the bow point", empty),
             _grip_on_step(cfg)]
    steps += _wait("wait after suction ON (bow)", fl.bow_grip_delay_s)
    steps += _lift_step(cfg, flow_point(cfg, "bow_pick").pose, fl.bow_lift_mm, carry, "bow")
    steps.append(_jmove(cfg, "bow_preplace", "JointMovJ to the bow pre-place point", carry))
    steps.append(_jmove(cfg, "bow_place", "MovL +x to place the bow (no release here)", carry, kind="movl"))
    steps.append(_jmove(cfg, "bow_preplace", "MovL back to the bow pre-place point (still holding)", carry, kind="movl"))
    steps.append(_jmove(cfg, "bow_ready", "JointMovJ back to the bow ready point (still holding)", carry))
    steps.append(_jmove(cfg, "bow_pick", "JointMovJ to the bow point (release there)", carry))
    steps.append(_grip_off_step(cfg))
    steps += _wait("wait after the bow release", fl.release_wait_s)
    steps.append(_jmove(cfg, "bow_ready", "JointMovJ to the bow ready point", empty))
    return _part(steps, "bow")


def push_steps(cfg: Config) -> list:
    """Push the bag closed (status "packing"): JointMovJ push_ready, MovL +x to push_end, MovL back to push_ready."""
    empty = cfg.order_acc_empty_percent
    return _part([_jmove(cfg, "push_ready", "JointMovJ to the ready-to-push point", empty),
                  _jmove(cfg, "push_end", "MovL +x to push", empty, kind="movl"),
                  _jmove(cfg, "push_ready", "MovL back to the ready-to-push point", empty, kind="movl")], "lid")


def conveyor_steps(cfg: Config) -> list:
    """Conveyor (status "delivering"): the arm stands still where it is (the ready-to-push point), DO2 ON, then OFF."""
    return _tag([
        Step("settle", "wait until the arm stands still (RobotMode idle, pose stable)"),
        Step("conveyor", f"conveyor DO{cfg.conveyor_do} ON for {cfg.conveyor_run_s:g} s, then OFF (verified)",
             arg=cfg.conveyor_run_s)], 0, "delivering")


def build_pick_plan(cfg: Config, n: int, cur: tuple) -> Plan:
    plan = Plan(f"store gem {n} (pick, rest, drop, rest)", start=cur)
    plan.steps.append(_setup_step(cfg))
    plan.steps += gem_steps(cfg, n)
    return _validate_plan(cfg, plan)


def build_order_plan(cfg: Config, picks: list, cur: tuple) -> Plan:
    if not picks:
        raise PickerError("an order needs at least one pick")
    plan = Plan("order: store gems " + ", ".join(str(n) for n in picks), start=cur)
    plan.steps.append(_setup_step(cfg))
    for index, n in enumerate(picks, 1):
        plan.steps += gem_steps(cfg, n, index)
    return _validate_plan(cfg, plan)


def build_cycle_plan(cfg: Config, picks: list, cur: tuple, with_bow: bool = True) -> Plan:
    """One order = one cycle: store every gem, then the bow (unless with_bow is False), the push and the conveyor run."""
    plan = build_order_plan(cfg, picks, cur)
    plan.title = "cycle: store " + ", ".join(str(n) for n in picks) + (", bow" if with_bow else "") + ", push, conveyor"
    packing = (bow_steps(cfg) if with_bow else []) + push_steps(cfg)
    plan.steps += _tag(packing, 0, "packing") + conveyor_steps(cfg)
    return _validate_plan(cfg, plan)


def build_pack_plan(cfg: Config, cur: tuple) -> Plan:
    """pack: steps 1-8 after the order (bow + push), no conveyor."""
    plan = Plan("pack: bow + push", start=cur)
    plan.steps.append(_setup_step(cfg))
    plan.steps += _tag(bow_steps(cfg) + push_steps(cfg), 0, "packing")
    return _validate_plan(cfg, plan)


ERROR_HINTS = {
    17: "controller rejected the target (check reach / joint limits)",
    98: "Joint2 drive alarm (too much acceleration?)",
    8992: "J2 software overcurrent (too much acceleration?)",
}


def explain_error_ids(ids) -> str:
    return "; ".join(f"error {i}: {ERROR_HINTS[i]}" for i in ids if i in ERROR_HINTS)


def explain_error(exc: Exception) -> str:
    """Hints for the error ids / codes mentioned in an exception (e.g. 17 -> rejected target)."""
    ids = []
    code = getattr(exc, "code", None)
    if isinstance(code, int):
        ids.append(code)
    for group in re.findall(r"error ids \[([^\]]*)\]", str(exc)):
        ids += [int(v) for v in re.findall(r"-?\d+", group)]
    return explain_error_ids(dict.fromkeys(ids))


def build_conveyor_plan(cfg: Config, seconds: float) -> Plan:
    if not 0.5 <= seconds <= 60.0:
        raise PickerError(f"--seconds {seconds} refused (allowed 0.5..60)")
    plan = Plan(f"conveyor DO{cfg.conveyor_do} test for {seconds:g} s (the arm does not move)")
    plan.steps += [Step("settle", "check the arm stands still (RobotMode idle, pose stable)"),
                   Step("conveyor", f"conveyor DO{cfg.conveyor_do} ON for {seconds:g} s, then OFF (verified)",
                        arg=seconds)]
    return plan


GOTO_USAGE = "goto <rest|drop|bow_ready|bow_pick|bow_preplace|bow_place|push_ready|push_end> | goto pick N (= gem slot PN)"


def parse_goto(cfg: Config, tokens: list) -> tuple:
    """['rest'] -> ('point', 'rest'); ['pick','3'] / ['p3'] -> ('slot', 3)."""
    words = [t.lower() for t in tokens]
    if len(words) == 1 and words[0] in FLOW_POINTS:
        _need_flow(cfg)
        return "point", words[0]
    if len(words) == 2 and words[0] in ("pick", "slot", "p") or (len(words) == 1 and re.fullmatch(r"p\d+", words[0])):
        text = words[1] if len(words) == 2 else words[0][1:]
        try:
            n = int(text)
        except ValueError:
            raise PickerError(f"bad goto target {tokens!r}; use: {GOTO_USAGE}") from None
        if n not in cfg.picks:
            raise PickerError(f"no pick pose {n} (configured: {sorted(cfg.picks)})")
        return "slot", n
    raise PickerError(f"bad goto target {tokens!r}; use: {GOTO_USAGE}")


def build_goto_plan(cfg: Config, tokens: list, cur: tuple, dz=None) -> Plan:
    """goto: ONE move to the named point (JointMovJ for a taught flow point, MovJ for a gem slot), at setup speed."""
    kind, which = parse_goto(cfg, tokens)
    if dz is not None:
        raise PickerError("--dz is not used any more: goto goes exactly to the taught point")
    plan = Plan("goto " + " ".join(tokens), start=cur)
    plan.steps.append(_setup_step(cfg))
    if kind == "slot":
        plan.steps.append(Step("movj", f"MovJ to gem slot P{which}", cfg.picks[which], name=f"P{which}"))
    else:
        point = flow_point(cfg, which)
        plan.steps.append(Step("jointmovj", f"JointMovJ to {which}", point.pose, joints=point.joints, name=which))
    return _validate_plan(cfg, plan)


def build_grip_plan(cfg: Config, state: str) -> Plan:
    plan = Plan(f"grip {state}")
    plan.steps.append(_grip_on_step(cfg) if state == "on" else _grip_off_step(cfg))
    return plan


def is_order_plan(plan: Plan) -> bool:
    return any(step.speed for step in plan.steps)


def can_blend(cfg: Config, step: Step, nxt) -> bool:
    """A travel move is CP-blended into the next one only if that is a travel move too, with the same speed and
    acceleration (nothing may be changed while a move is still running). Vertical moves never are."""
    return (cfg.order_cp_ratio > 0 and step.travel and nxt is not None and nxt.travel
            and nxt.kind in ("movl", "movj") and (nxt.speed, nxt.acc) == (step.speed, step.acc))


def step_text(step: Step, blend: bool = False) -> str:
    """'<label> -> (x, y, z, r)  [MovL, speed 20 %, acc 60 %]' (the motion part only for order moves)."""
    text = step.label + (f" -> {fmt(step.target)}" if step.target else "")
    if step.joints:
        text += f" joints {fmt(step.joints)}"
    if step.kind in ("movl", "movj", "jointmovj") and step.speed:
        extra = ", CP blend into next" if blend else ""
        cmd = {"movl": "MovL", "movj": "MovJ", "jointmovj": "JointMovJ"}[step.kind]
        text += f"  [{cmd}, speed {step.speed} %, acc {step.acc} %{extra}]"
    return text


def _move_time(dist: float, speed: float, acc: float) -> float:
    v = EST_FULL_SPEED_MM_S * speed / 100.0
    a = EST_FULL_ACC_MM_S2 * acc / 100.0
    if dist <= 0.0:
        return 0.0
    if dist >= v * v / a:
        return dist / v + v / a
    return 2.0 * math.sqrt(dist / a)


def estimate_plan(cfg: Config, plan: Plan, blend: bool = True) -> tuple:
    """Rough time estimate (see EST_* constants): ([(step index, seconds), ...], total seconds). Setup is not
    counted. A CP-blended chain of travel moves is one continuous path (one accel + one decel, one stop)."""
    pos = plan.start or cfg.safe_pose
    speed, acc = cfg.speed_percent, cfg.acc_percent
    times, total, chain = [], 0.0, 0.0
    for index, step in enumerate(plan.steps):
        if step.kind in ("grip_on", "grip_off"):
            t = (cfg.vacuum_pulse_s if step.kind == "grip_on" else cfg.release_pulse_s) + 3 * EST_DO_S
        elif step.kind in ("wait", "conveyor"):
            t = step.arg + (3 * EST_DO_S if step.kind == "conveyor" else 0.0)
        elif step.kind == "settle":
            t = 0.2
        elif step.kind in ("movl", "movj", "jointmovj"):
            speed, acc = step.speed or speed, step.acc or acc
            chain += math.dist(pos[:3], step.target[:3])
            pos = step.target
            nxt = plan.steps[index + 1] if index + 1 < len(plan.steps) else None
            if blend and can_blend(cfg, step, nxt):
                times.append((index, 0.0))
                continue
            t, chain = _move_time(chain, speed, acc) + EST_STOP_S, 0.0
        else:
            t = 0.0
        times.append((index, t))
        total += t
    return times, total


def format_plan(cfg: Config, plan: Plan) -> list:
    lines = [f"PLAN: {plan.title}",
             f"  robot {cfg.robot_ip}, User {cfg.user_frame} / Tool {cfg.tool_frame}, setup speed {cfg.speed_percent} % "
             f"(cap {HARD_SPEED_CAP} %), z limits {cfg.z_min:.2f}..{cfg.z_max:.2f}"]
    order = is_order_plan(plan)
    if order:
        lines.append(f"  order speed {cfg.order_speed_percent} % (cap {ORDER_SPEED_CAP} %), acc carry "
                     f"{cfg.order_acc_carry_percent} % / empty {cfg.order_acc_empty_percent} % (cap {ORDER_ACC_CAP} %), "
                     f"no CP blending")
    if plan.start:
        lines.append(f"  current pose {fmt(plan.start)}")
    for note in plan.notes:
        lines.append(f"  note: {note}")
    total = len(plan.steps)
    for index, step in enumerate(plan.steps, 1):
        nxt = plan.steps[index] if index < total else None
        lines.append(f"  [{index:>2}/{total}] {step_text(step, can_blend(cfg, step, nxt))}")
    if order:
        _, est = estimate_plan(cfg, plan)
        lines.append(f"  estimated time ~{est:.1f} s (rough model, setup not counted; if the firmware refuses "
                     f"CP: ~{estimate_plan(cfg, plan, blend=False)[1]:.1f} s)")
    return lines


# ---------------------------------------------------------------------------------------------------------------
# grip logic
# ---------------------------------------------------------------------------------------------------------------
class Gripper:
    """Latching suction valve: a vacuum-DO pulse switches to vacuum, a blow-DO pulse switches to release.
    The two outputs are never ON together, and both are OFF after every call (also after an interrupt)."""

    def __init__(self, robot, cfg: Config, sleep=time.sleep):
        self.robot, self.cfg, self.sleep = robot, cfg, sleep

    def _set(self, index: int, on: bool) -> None:
        if on:
            other = self.cfg.blow_do if index == self.cfg.vacuum_do else self.cfg.vacuum_do
            if self.robot.do_state.get(other) != 0:
                raise GripError(f"refused: DO{other} is not confirmed OFF, never DO{index} ON together with it")
        self.robot.set_do(index, on)

    def on(self) -> None:
        self._set(self.cfg.blow_do, False)
        self.robot.gem_possibly_held = True
        try:
            self._set(self.cfg.vacuum_do, True)
            self.sleep(self.cfg.vacuum_pulse_s)
        finally:
            self._set(self.cfg.vacuum_do, False)

    def off(self) -> None:
        self._set(self.cfg.vacuum_do, False)
        try:
            self._set(self.cfg.blow_do, True)
            self.sleep(self.cfg.release_pulse_s)
        finally:
            self._set(self.cfg.blow_do, False)
        self.robot.gem_possibly_held = False


# ---------------------------------------------------------------------------------------------------------------
# execution
# ---------------------------------------------------------------------------------------------------------------
def _print(text: str = "", end: str = "\n") -> None:
    print(text, end=end, flush=True)


def preflight(robot, cfg: Config, out=_print) -> tuple:
    """No motion: refuse on alarms / busy robot, select User/Tool, read the pose (must be a real pose)."""
    errors = robot.error_ids()
    mode = robot.robot_mode()
    if errors or mode == MODE_ERROR:
        raise PickerError(f"robot reports an alarm (RobotMode {mode}, error ids {errors}). Fix the cause, then run "
                          f"'python gem_picker.py clear'")
    if mode in BUSY_MODES:
        raise PickerError(f"robot is busy (RobotMode {mode}: {MODE_NAMES.get(mode, '?')}); stop it first")
    robot.select_frames(cfg.user_frame, cfg.tool_frame)
    return robot.get_pose()


def _do_setup(robot, cfg: Config, out, speed: float = 0.0, cap: int = HARD_SPEED_CAP) -> None:
    try:
        robot.enable()
    except mg400.RobotError as exc:
        if robot.robot_mode() != mg400.MODE_IDLE:
            raise
        out(f"(EnableRobot refused [{exc.code}] but RobotMode is already 5: continuing) ", end="")
    robot.wait_enabled()          # RobotMode() must be 5 (enabled, idle) before any move is queued
    robot.select_frames(cfg.user_frame, cfg.tool_frame)
    robot.set_speed(int(round(speed or cfg.speed_percent)), cap)
    if not robot.set_acc(cfg.acc_percent):
        out("(acceleration not accepted by the firmware, using its default) ", end="")


def _stamp() -> str:
    return datetime.now().strftime("%H:%M:%S.%f")[:-3]


def _sleep_abortable(robot, sleep, seconds: float, slice_s: float = 0.1, check=None) -> None:
    """Sleep in slices so that an E-STOP (robot.abort) or a failed check() stops the wait at once."""
    for _ in range(max(1, int(math.ceil(seconds / slice_s)))):
        if robot.abort.is_set():
            raise mg400.Aborted("stopped (E-STOP) during a wait")
        if check is not None:
            check()
        sleep(min(slice_s, seconds))


def wait_stopped_at_safe_z(robot, cfg: Config, timeout: float = STOPPED_TIMEOUT_S) -> tuple:
    """The conveyor's precondition: RobotMode idle (5) and the pose unchanged over two polls (wherever the arm is).
    Returns the pose; raises PickerError (never starts anything) otherwise."""
    deadline = time.monotonic() + timeout
    last, still = None, 0
    pose, mode = None, None
    while time.monotonic() < deadline:
        if robot.abort.is_set():
            raise mg400.Aborted("stopped (E-STOP) while waiting for the arm to stand still")
        pose, mode = robot.get_pose(), robot.robot_mode()
        if mode == MODE_ERROR:
            raise PickerError(f"robot alarm (RobotMode 9) before the conveyor, error ids {robot.error_ids()}")
        if mode in STILL_MODES and last is not None and math.dist(pose[:3], last[:3]) < mg400.STILL_MM:
            still += 1
            if still >= 2:
                return pose
        else:
            still = 0
        last = pose
        time.sleep(0.05)
    raise PickerError(f"refused: the arm is not standing still (RobotMode {mode}, pose {fmt(pose) if pose else '?'}) "
                      f"after {timeout:g} s: the conveyor must never start while the arm moves")


def run_conveyor(robot, cfg: Config, seconds: float, sleep, out) -> None:
    """DO<conveyor> ON for `seconds`, then OFF - always OFF again (finally), also on E-STOP or if the arm starts
    moving. The OFF is read back with GetDO when the firmware supports it."""
    do = cfg.conveyor_do
    wait_stopped_at_safe_z(robot, cfg)

    def arm_still():
        mode = robot.robot_mode()
        if mode not in STILL_MODES:
            raise PickerError(f"the arm left idle (RobotMode {mode}) while the conveyor ran: conveyor stopped")
    try:
        robot.set_do(do, True)
        out(f"{_stamp()} DO{do} ON (conveyor) ... ", end="")
        _sleep_abortable(robot, sleep, seconds, check=arm_still)
    finally:
        try:
            robot.set_do(do, False)
        except MG400Error:
            robot.set_do(do, False)          # one retry; a second failure propagates (the caller stops everything)
        out(f"{_stamp()} DO{do} OFF (conveyor) ... ", end="")
    state = robot.get_do(do)
    if state is None:
        out(f"(DO{do} read-back not supported by the firmware: the OFF command was accepted) ", end="")
    elif state != 0:
        raise PickerError(f"DO{do} still reads ON after the OFF command: switch the conveyor off by hand")
    else:
        out(f"DO{do} read back OFF ", end="")


def _apply_motion(robot, cfg: Config, step: Step, blend: bool, state: dict, out) -> None:
    """Order moves only: SpeedFactor / AccJ+AccL / CP, each sent only when it changes. Called with the arm standing
    still (never while a blended chain is running)."""
    if not step.speed:
        return
    if state["speed"] != step.speed:
        robot.set_speed(int(step.speed), ORDER_SPEED_CAP)
        state["speed"] = step.speed
    if step.acc and state["acc"] != step.acc:
        if not 1 <= step.acc <= ORDER_ACC_CAP:
            raise PickerError(f"acceleration {step.acc} % refused (cap {ORDER_ACC_CAP} %)")
        if not robot.set_acc(step.acc):
            out("(acceleration not accepted by the firmware) ", end="")
        state["acc"] = step.acc
    if state["cp_ok"]:
        want = cfg.order_cp_ratio if blend else 0
        if state["cp"] != want:
            if robot.set_cp(want):
                state["cp"] = want
            else:
                state["cp_ok"] = False
                out("(CP refused by the firmware: no blending, every move stops) ", end="")


def execute(robot, cfg: Config, plan: Plan, step_mode: bool = False, input_fn=input, out=_print,
            sleep=time.sleep, on_step=None) -> float:
    """Run a plan step by step. on_step(index, total, step) is called before each step (it may raise to stop).
    Order travel moves at safe height are sent back to back with CP blending (no stop at the corner); every other
    move is waited for (arrival checked) before the next step. Returns the elapsed time in seconds."""
    gripper = Gripper(robot, cfg, sleep)
    total = len(plan.steps)
    state = {"speed": None, "acc": None, "cp": None, "cp_ok": True}
    in_flight = False                 # a blended travel move is still running: only the next travel move may follow
    t0 = time.monotonic()
    for index, step in enumerate(plan.steps, 1):
        if on_step is not None:
            on_step(index, total, step)
        nxt = plan.steps[index] if index < total else None
        blend = not step_mode and state["cp_ok"] and can_blend(cfg, step, nxt)
        if step_mode:
            answer = input_fn(f"  step {index}/{total}: {step_text(step)}  Do it? [y/N] ")
            if answer.strip().lower() not in ("y", "yes"):
                raise PlanDeclined(f"stopped before step {index}/{total}")
        out(f"[{index}/{total}] {step_text(step, blend)} ... ", end="")
        try:
            if step.kind == "setup":
                _do_setup(robot, cfg, out, step.arg)
                state.update(speed=int(round(step.arg or cfg.speed_percent)), acc=cfg.acc_percent)
            elif step.kind == "speed":
                robot.set_speed(int(round(step.arg)))
                state["speed"] = int(round(step.arg))
            elif step.kind in ("movl", "movj", "jointmovj"):
                check_target(cfg, step.target, f"step {index}")
                if not in_flight:
                    _apply_motion(robot, cfg, step, blend, state, out)
                    blend = blend and state["cp_ok"]
                    send = {"movl": robot.mov_l, "movj": robot.mov_j,
                            "jointmovj": lambda *_: robot.joint_mov_j(*step.joints)}[step.kind]
                else:
                    send = robot.mov_l_queued if step.kind == "movl" else robot.mov_j_queued
                send(*step.target)
                if blend:
                    in_flight = True
                    out("queued")
                    continue
                robot.wait_until_arrived(step.target, cfg.arrive_tol_mm, cfg.arrive_tol_deg, cfg.move_timeout_s)
                in_flight = False
            elif step.kind == "grip_on":
                gripper.on()
            elif step.kind == "grip_off":
                gripper.off()
            elif step.kind == "wait":
                _sleep_abortable(robot, sleep, step.arg)
            elif step.kind == "note":
                pass
            elif step.kind == "settle":
                wait_stopped_at_safe_z(robot, cfg)
            elif step.kind == "conveyor":
                run_conveyor(robot, cfg, step.arg, sleep, out)
            else:
                raise PickerError(f"unknown step kind {step.kind!r}")
        except BaseException:
            out("FAILED")
            raise
        out("OK")
    if state["cp_ok"] and state["cp"]:
        robot.set_cp(0)               # leave no blending behind for goto / maintenance moves
    elapsed = time.monotonic() - t0
    if is_order_plan(plan):
        out(f"total time {elapsed:.1f} s ({plan.title}, order speed {cfg.order_speed_percent} %)")
    return elapsed


def alarm_and_still(robot, polls: int = 3, gap_s: float = 0.15) -> bool:
    """True if the robot is in alarm (RobotMode 9) and its pose does not change: nothing moves, so no stop command
    (and above all no EmergencyStop) is needed. Never raises."""
    try:
        if robot.robot_mode() != MODE_ERROR:
            return False
        last = robot.get_pose()
        for _ in range(polls - 1):
            time.sleep(gap_s)
            pose = robot.get_pose()
            if math.dist(pose[:3], last[:3]) >= mg400.STILL_MM or abs(pose[3] - last[3]) > 0.2:
                return False
            last = pose
        return robot.robot_mode() == MODE_ERROR
    except MG400Error:
        return False


def abort_safely(robot, cfg: Config, out, reason: str) -> None:
    """Stop motion (only if we ever sent a move), then DO9 and DO10 OFF. Never raises. The release valve is NOT pulsed:
    that would drop the gem wherever the arm is."""
    out(f"!! {reason}")
    latched = False
    if robot.motion_sent:
        if alarm_and_still(robot):
            out("!! robot is in alarm and not moving: no stop command sent (no EmergencyStop)")
        else:
            text, latched = robot.stop_motion()     # normal stop first; EmergencyStop only if that is refused
            out(f"!! {text}")
    failures = robot.outputs_off([cfg.conveyor_do, cfg.vacuum_do, cfg.blow_do])
    for failure in failures:
        out(f"!! {failure}")
    if not failures:
        out(f"!! DO{cfg.conveyor_do} (conveyor), DO{cfg.vacuum_do} and DO{cfg.blow_do} are OFF")
    if robot.gem_possibly_held:
        out("!! WARNING: the gem may STILL BE HELD. The valve latches, so switching DO9/DO10 OFF does not release it, and "
            "DO10 was NOT pulsed (that would drop it wherever the arm is). To release it: move the arm over a safe "
            "place and run 'python gem_picker.py grip off'.")
    if latched:
        out("!! EmergencyStop() was used: the robot is latched in an alarm. Run 'python gem_picker.py clear' before "
            "the next run. If the arm did not stop, use the physical E-STOP.")


def confirm(plan_lines: list, input_fn, out, yes: bool) -> None:
    for line in plan_lines:
        out(line)
    if yes:
        out("--yes given: running without the Run? question")
        return
    if input_fn("Run? [y/N] ").strip().lower() not in ("y", "yes"):
        raise PlanDeclined("not confirmed")


# ---------------------------------------------------------------------------------------------------------------
# commands
# ---------------------------------------------------------------------------------------------------------------
def cmd_status(robot, cfg: Config, out) -> None:
    out(f"robot {cfg.robot_ip}: connected (dashboard {cfg.dashboard_port}, motion {cfg.motion_port})")
    errors = robot.error_ids()
    mode = robot.robot_mode()
    out(f"mode   : {mode} = {MODE_NAMES.get(mode, 'unknown')}")
    out(f"alarms : {errors if errors else 'none'}")
    try:
        robot.select_frames(cfg.user_frame, cfg.tool_frame)
        out(f"frames : User {cfg.user_frame} / Tool {cfg.tool_frame} selected")
    except MG400Error as exc:
        out(f"frames : could NOT select User {cfg.user_frame} / Tool {cfg.tool_frame}: {exc}")
    pose = robot.get_pose()
    out(f"pose   : {fmt(pose)}   (x, y, z mm; r deg)")
    try:
        out(f"joints : {fmt(robot.get_joints())}")
    except MG400Error as exc:
        out(f"joints : unavailable ({exc})")
    out("Compare the pose with DobotStudio (User 1 / Tool 1). Differences above 1 mm: do NOT move the arm.")


def cmd_clear(robot, cfg: Config, out) -> None:
    robot.clear_error()
    mode = robot.robot_mode()
    errors = robot.error_ids()
    out(f"ClearError() ok. mode {mode} = {MODE_NAMES.get(mode, 'unknown')}, alarms: {errors if errors else 'none'}")
    if errors or mode == MODE_ERROR:
        out("alarm still active: check the robot / DobotStudio (physical E-STOP released?)")


def parse_assume_pose(text: str | None, cfg: Config) -> tuple:
    if text:
        try:
            values = tuple(float(v) for v in text.split(","))
        except ValueError:
            raise PickerError(f"--assume-pose expects x,y,z,r numbers, got {text!r}") from None
        if len(values) != 4:
            raise PickerError("--assume-pose expects exactly 4 numbers x,y,z,r")
        return values
    # default for the dry run: parked over the safe-pose XY, low, so that the lift step is shown
    return tuple(_need_flow(cfg).points['rest'].pose) if cfg.flow else tuple(cfg.safe_pose)


# ---------------------------------------------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------------------------------------------
def build_parser() -> argparse.ArgumentParser:
    def add_common(parser, suppress):
        default = argparse.SUPPRESS if suppress else None
        parser.add_argument("--config", default=default or DEFAULT_CONFIG, help="robot_config.json to use")
        parser.add_argument("--dry-run", action="store_true", default=argparse.SUPPRESS if suppress else False,
                            help="no connection: print every planned step and its target")
        parser.add_argument("--yes", action="store_true", default=argparse.SUPPRESS if suppress else False,
                            help="skip the 'Run? [y/N]' question")
        parser.add_argument("--step", action="store_true", default=argparse.SUPPRESS if suppress else False,
                            help="ask before every single step")
        parser.add_argument("--speed", type=int, default=default,
                            help=f"pick: order speed percent (max {ORDER_SPEED_CAP}); goto: speed percent "
                                 f"(max {HARD_SPEED_CAP})")
        parser.add_argument("--assume-pose", default=default, metavar="X,Y,Z,R",
                            help="dry run only: pretend the robot is at this pose")
        parser.add_argument("--log-dir", default=default or DEFAULT_LOG_DIR, help="where robot_<time>.log is written")
        parser.add_argument("-v", "--verbose", action="store_true", default=argparse.SUPPRESS if suppress else False,
                            help="echo every request/reply on the console")

    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common(parser, suppress=False)
    sub = parser.add_subparsers(dest="command", required=True)
    for name, text in (("status", "connect and print pose / mode / alarms"), ("clear", "ClearError() and print state")):
        add_common(sub.add_parser(name, help=text), suppress=True)
    pick = sub.add_parser("pick", help="store flow for gem N: pick, rest, drop, rest")
    add_common(pick, suppress=True)
    pick.add_argument("n", type=int, help="gem number 1..9")
    goto = sub.add_parser("goto", help="ONE move to a taught point: rest | drop | bow_ready | bow_pick | bow_preplace | "
                                       "bow_place | push_ready | push_end | pick N")
    add_common(goto, suppress=True)
    goto.add_argument("target", nargs="+")
    goto.add_argument("--dz", type=float, default=None, help=argparse.SUPPRESS)
    pack = sub.add_parser("pack", help="bow + push only (steps 1-8 after the order)")
    add_common(pack, suppress=True)
    conveyor = sub.add_parser("conveyor", help="conveyor test: DO ON for --seconds, then OFF")
    add_common(conveyor, suppress=True)
    conveyor.add_argument("--seconds", type=float, default=None, help="run time (default conveyor_run_s)")
    cycle = sub.add_parser("cycle", help="full order cycle for slot N: store flow, bow, push, conveyor")
    add_common(cycle, suppress=True)
    cycle.add_argument("n", type=int, help="gem slot 1..9")
    stock_p = sub.add_parser("stock", help="show the tray the running robot_server.py tracks (gems P1-P9, bow); "
                                           "'stock reset' after refilling the real gems and bow")
    add_common(stock_p, suppress=True)
    stock_p.add_argument("action", nargs="?", choices=("show", "reset"), default="show")
    stock_p.add_argument("--server-host", default="127.0.0.1", help="robot_server.py address (default 127.0.0.1)")
    stock_p.add_argument("--server-port", type=int, default=5005, help="robot_server.py port (default 5005)")
    grip = sub.add_parser("grip", help="suction on/off")
    add_common(grip, suppress=True)
    grip.add_argument("state", choices=("on", "off"))
    return parser


def _stock_command(args, out) -> int:
    """Ask the running robot_server.py for the tray ("stock") or reset it ("stock reset"). The server owns the state."""
    import socket
    message = {"type": "stock_reset" if args.action == "reset" else "stock", "requestId": "cli"}
    hello = {"type": "client_hello", "role": "tool"}
    try:
        with socket.create_connection((args.server_host, args.server_port), timeout=3.0) as sock:
            sock.settimeout(5.0)
            sock.sendall((json.dumps(hello) + "\n" + json.dumps(message) + "\n").encode())
            buf = b""
            while True:
                data = sock.recv(4096)
                if not data:
                    out("ERROR: the server closed the connection without answering")
                    return 1
                buf += data
                *lines, buf = buf.split(b"\n")
                for line in lines:
                    try:
                        reply = json.loads(line.decode("utf-8"))
                    except ValueError:
                        continue
                    if reply.get("type") == "stock":
                        slots = reply["slots"]
                        out(("TRAY RESET: " if args.action == "reset" else "tray: ")
                            + f"{reply['gems_left']}/9 gems left, bow {reply['bow']}")
                        out("  " + "  ".join(f"P{n}:{slots[str(n)]}" for n in range(1, 10)))
                        return 0
    except OSError as exc:
        out(f"ERROR: cannot reach robot_server.py at {args.server_host}:{args.server_port}: {exc}")
        return 1


def run(argv=None, link_factory=None, input_fn=input, out=_print, sleep=time.sleep) -> int:
    args = build_parser().parse_args(argv)
    try:
        cfg = load_config(args.config)
        if args.speed is not None:
            key = "order_speed_percent" if args.command in ("pick", "pack", "cycle") else "speed_percent"
            cfg = validate_config(dataclasses.replace(cfg, **{key: args.speed}))
        if args.command in ("pack", "cycle"):
            _need_flow(cfg)
        if args.command in ("pick", "cycle") and args.n not in cfg.picks:
            raise PickerError(f"no pick pose {args.n} (configured: {sorted(cfg.picks)})")
    except PickerError as exc:
        out(f"ERROR: {exc}")
        return 1

    if args.command == "stock":                      # talks to the running server only, never to the robot
        return _stock_command(args, out)
    if args.dry_run:
        return _dry_run(args, cfg, out)

    robot = MG400(cfg.robot_ip, cfg.dashboard_port, cfg.motion_port, link_factory, cfg.inline_frame_args)
    log_path = mg400.setup_logging(args.log_dir, args.verbose)
    out(f"log file: {log_path}")
    try:
        robot.connect()
    except MG400Error as exc:
        out(f"ERROR: {exc}")
        out("Check: robot on, cable, PC Ethernet 192.168.1.x, DobotStudio closed (it holds the connection).")
        return 1
    try:
        _dispatch(args, cfg, robot, input_fn, out, sleep)
        return 0
    except PlanDeclined as exc:
        out(f"cancelled: {exc}. Nothing further was sent; the suction output was left as it is.")
        return 2
    except KeyboardInterrupt:
        out("")
        abort_safely(robot, cfg, out, "Ctrl+C")
        return 130
    except (MG400Error, PickerError) as exc:
        hint = explain_error(exc)
        out(f"ERROR: {exc}" + (f" ({hint})" if hint else ""))
        abort_safely(robot, cfg, out, "error: stopping")
        return 1
    except Exception as exc:     # noqa: BLE001 - any exception must stop the arm
        out(f"UNEXPECTED ERROR: {type(exc).__name__}: {exc}")
        abort_safely(robot, cfg, out, "unexpected error: stopping")
        return 1
    finally:
        robot.close()
        mg400.close_logging()


def _dispatch(args, cfg: Config, robot, input_fn, out, sleep) -> None:
    if args.command == "status":
        cmd_status(robot, cfg, out)
        return
    if args.command == "clear":
        cmd_clear(robot, cfg, out)
        return
    if args.command == "grip":
        plan = build_grip_plan(cfg, args.state)
    elif args.command == "conveyor":
        preflight(robot, cfg, out)             # refuses on an alarm or a busy (moving) robot
        plan = build_conveyor_plan(cfg, args.seconds or cfg.conveyor_run_s)
    else:
        cur = preflight(robot, cfg, out)
        plan = _motion_plan(args, cfg, cur)
    confirm(format_plan(cfg, plan), input_fn, out, args.yes)
    execute(robot, cfg, plan, args.step, input_fn, out, sleep)
    out("done.")


def _motion_plan(args, cfg: Config, cur: tuple) -> Plan:
    if args.command == "pick":
        return build_pick_plan(cfg, args.n, cur)
    if args.command == "cycle":
        return build_cycle_plan(cfg, [args.n], cur)
    if args.command == "pack":
        return build_pack_plan(cfg, cur)
    return build_goto_plan(cfg, args.target, cur, args.dz)


def _dry_run(args, cfg: Config, out) -> int:
    try:
        if args.command in ("status", "clear"):
            out(f"DRY RUN: '{args.command}' would connect to {cfg.robot_ip}:{cfg.dashboard_port} and print the state. "
                "Nothing sent.")
            return 0
        if args.command == "grip":
            plan = build_grip_plan(cfg, args.state)
        elif args.command == "conveyor":
            plan = build_conveyor_plan(cfg, args.seconds or cfg.conveyor_run_s)
        else:
            cur = parse_assume_pose(args.assume_pose, cfg)
            plan = _motion_plan(args, cfg, cur)
            plan.notes.insert(0, "DRY RUN: the current pose is assumed (see --assume-pose), the robot is not contacted")
    except PickerError as exc:
        out(f"ERROR: {exc}")
        return 1
    for line in format_plan(cfg, plan):
        out(line)
    out("DRY RUN: nothing was sent.")
    return 0


def main() -> int:
    return run(sys.argv[1:])


if __name__ == "__main__":
    sys.exit(main())
