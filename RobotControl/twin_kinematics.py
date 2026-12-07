"""twin_kinematics.py - MG400 forward / inverse kinematics of the Digital Twin (standard library only).

Geometry from the Dobot CAD (MG400-arm.stp), calibrated against the taught poses (see DigitalTwin/tools/validate_fk.py):
    J1 turns the whole arm about the base axis.
    J2 tilts the rear arm (length L1) from vertical, positive = forward.
    J3 is the ABSOLUTE pitch of the forearm (length L2): the parallel links keep it independent of J2, positive = down.
    The wrist stays vertical (second parallelogram), J4 spins the tool about the vertical axis.
All values come from DigitalTwin/web/data/mg400_model.json, the same file the web page reads.

    TCP rho = p2.rho + L1 sin J2 + L2 cos J3 + tool.rho
    TCP z   = p2.z   + L1 cos J2 - L2 sin J3 - tool.below_wrist + user_frame_z      (base frame; the User frame has z - user_frame_z)
"""

from __future__ import annotations

import json
import math
import os

MODEL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "DigitalTwin", "web", "data", "mg400_model.json")

with open(MODEL_PATH, encoding="utf-8") as _f:
    MODEL = json.load(_f)

_MEASURED = MODEL.get("user_frame_1_measured") or {}       # values read from DobotStudio override the fitted ones (x, y, z of the User frame 1 origin in the base frame)
if all(k in _MEASURED for k in ("x", "y", "z")):
    MODEL["base_x"], MODEL["base_y"], MODEL["user_frame_z"] = -float(_MEASURED["x"]), -float(_MEASURED["y"]), float(_MEASURED["z"])
BASE_X, BASE_Y = MODEL["base_x"], MODEL["base_y"]
P2RHO, P2Z = MODEL["p2"]
L1, L2 = MODEL["L1"], MODEL["L2"]
RHO0 = P2RHO + MODEL["tool"]["rho"]                       # rho of the TCP when sin J2 = 0 and cos J3 = 0
Z0 = P2Z - MODEL["tool"]["below_wrist"]                   # z (User frame) of the TCP at the zero pose minus the arm terms
LIMITS = tuple(tuple(MODEL["limits"][k]) for k in ("J1", "J2", "J3", "J4"))


def forward(joints) -> tuple:
    """(J1..J4 deg) -> (x, y, z, r) in User frame 1 (mm, deg)."""
    j1, j2, j3, j4 = joints
    a, b = math.radians(j2), math.radians(j3)
    rho = RHO0 + L1 * math.sin(a) + L2 * math.cos(b)
    z = Z0 + L1 * math.cos(a) - L2 * math.sin(b)
    th = math.radians(j1)
    return (BASE_X + rho * math.cos(th), BASE_Y + rho * math.sin(th), z, j1 + j4)


def within_limits(joints) -> bool:
    return all(lo - 1e-6 <= v <= hi + 1e-6 for v, (lo, hi) in zip(joints, LIMITS))


def inverse(pose, prev_j1=None):
    """Joints (J1..J4) for (x, y, z, r) in User frame 1, or None when unreachable / outside the joint limits."""
    x, y, z, r = pose
    dx, dy = x - BASE_X, y - BASE_Y
    rho = math.hypot(dx, dy)
    j1 = math.degrees(math.atan2(dy, dx))
    A, B = rho - RHO0, z - Z0
    s = (A * A + B * B - L1 * L1 - L2 * L2) / (2 * L1 * L2)
    if abs(s) > 1.0:
        return None
    g = math.asin(s)                                  # alpha - beta: the elbow branch the taught poses use
    P, Q = L1 + L2 * math.sin(g), L2 * math.cos(g)
    den = P * P + Q * Q
    alpha = math.atan2((A * P - B * Q) / den, (A * Q + B * P) / den)
    j2, j3 = math.degrees(alpha), math.degrees(alpha - g)
    joints = (j1, j2, j3, r - j1)
    return joints if within_limits(joints) else None


def nearest_equivalent(joints, previous):
    """Keep J1 / J4 continuous with the previous joints (J4 may wind past +-180)."""
    out = list(joints)
    if previous is not None:
        for i in (0, 3):
            while out[i] - previous[i] > 180:
                out[i] -= 360
            while out[i] - previous[i] < -180:
                out[i] += 360
    return tuple(out)
