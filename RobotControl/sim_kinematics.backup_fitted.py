"""sim_kinematics.py - PLACEHOLDER kinematics for `robot_server.py --sim` only.

!! This is NOT the Digital Twin's kinematics and must not be presented as matching it. !!
It is a small model fitted to the eight taught (pose, joints) pairs in robot_config.json "flow" (the fit error on those
points is below 0.1 mm). It exists only so the simulator can report joints J1-J4 for Cartesian moves and can refuse
unreachable targets (error 17) before the real twin kinematics are available.

TO SWAP: replace `forward` and `inverse` (same signatures) with the Digital Twin's kinematics and keep `LIMITS`
consistent with the twin's joint limits. Nothing else in the simulator depends on the numbers below.

Model (User-frame 1 x, y, z in mm, joints in degrees):
    J1 = atan2(y - BASE_Y, x - BASE_X)            r = J1 + J4
    rho = RHO0 + L1 sin(J2) + L2 cos(J3)          z = Z0 + L1 cos(J2) - L2 sin(J3)
"""

from __future__ import annotations

import math

PLACEHOLDER = True

BASE_X, BASE_Y = -352.689, 3.770
RHO0, L1, L2, Z0 = 109.38, 174.13, 175.10, -3.25
LIMITS = ((-160.0, 160.0), (-25.0, 85.0), (-25.0, 105.0), (-360.0, 360.0))     # J1..J4 (deg), placeholder limits


def forward(joints) -> tuple:
    j1, j2, j3, j4 = joints
    a, b = math.radians(j2), math.radians(j3)
    rho = RHO0 + L1 * math.sin(a) + L2 * math.cos(b)
    z = Z0 + L1 * math.cos(a) - L2 * math.sin(b)
    th = math.radians(j1)
    return (BASE_X + rho * math.cos(th), BASE_Y + rho * math.sin(th), z, j1 + j4)


def within_limits(joints) -> bool:
    return all(lo - 1e-6 <= v <= hi + 1e-6 for v, (lo, hi) in zip(joints, LIMITS))


def inverse(pose, prev_j1=None):
    """Joints (J1..J4) for (x, y, z, r), or None when unreachable / outside the joint limits."""
    x, y, z, r = pose
    dx, dy = x - BASE_X, y - BASE_Y
    rho = math.hypot(dx, dy)
    j1 = math.degrees(math.atan2(dy, dx))
    A, B = rho - RHO0, z - Z0
    s = (A * A + B * B - L1 * L1 - L2 * L2) / (2 * L1 * L2)
    if abs(s) > 1.0:
        return None
    g = math.asin(s)                                  # alpha - beta (elbow branch used by the taught poses)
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
