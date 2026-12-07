"""sim_kinematics.py - the kinematics `robot_server.py --sim` uses for joints J1-J4 and the reach check.

NOW: the Digital Twin kinematics (twin_kinematics.py: MG400 CAD geometry, validated against the taught poses by
DigitalTwin/tools/validate_fk.py, worst error 0.02 mm). `forward` / `inverse` / `within_limits` / `nearest_equivalent`
delegate to it.

FALLBACK: the earlier small model fitted straight to the eight taught pairs is kept below as `*_fitted`. It is used
only if twin_kinematics cannot be loaded (e.g. its model file is missing) or when SIM_KINEMATICS=fitted is set.
Both models are valid only for the arm sizes of robot_config.json's taught points.
"""

from __future__ import annotations

import math
import os

try:
    import twin_kinematics as _twin
except Exception:                                   # noqa: BLE001  (missing / broken model file: use the fitted fallback)
    _twin = None

PLACEHOLDER = _twin is None or os.environ.get("SIM_KINEMATICS", "") == "fitted"
SOURCE = "fitted fallback (sim_kinematics.py)" if PLACEHOLDER else "Digital Twin kinematics (twin_kinematics.py)"

BASE_X, BASE_Y = -352.689, 3.770
RHO0, L1, L2, Z0 = 109.38, 174.13, 175.10, -3.25
FITTED_LIMITS = ((-160.0, 160.0), (-25.0, 85.0), (-25.0, 105.0), (-360.0, 360.0))
LIMITS = FITTED_LIMITS if PLACEHOLDER else _twin.LIMITS


def forward_fitted(joints) -> tuple:
    j1, j2, j3, j4 = joints
    a, b = math.radians(j2), math.radians(j3)
    rho = RHO0 + L1 * math.sin(a) + L2 * math.cos(b)
    z = Z0 + L1 * math.cos(a) - L2 * math.sin(b)
    th = math.radians(j1)
    return (BASE_X + rho * math.cos(th), BASE_Y + rho * math.sin(th), z, j1 + j4)


def within_limits_fitted(joints) -> bool:
    return all(lo - 1e-6 <= v <= hi + 1e-6 for v, (lo, hi) in zip(joints, FITTED_LIMITS))


def inverse_fitted(pose, prev_j1=None):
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
    return joints if within_limits_fitted(joints) else None


def nearest_equivalent_fitted(joints, previous):
    """Keep J1 / J4 continuous with the previous joints (J4 may wind past +-180)."""
    out = list(joints)
    if previous is not None:
        for i in (0, 3):
            while out[i] - previous[i] > 180:
                out[i] -= 360
            while out[i] - previous[i] < -180:
                out[i] += 360
    return tuple(out)


def forward(joints) -> tuple:
    return forward_fitted(joints) if PLACEHOLDER else _twin.forward(joints)


def within_limits(joints) -> bool:
    return within_limits_fitted(joints) if PLACEHOLDER else _twin.within_limits(joints)


def inverse(pose, prev_j1=None):
    return inverse_fitted(pose, prev_j1) if PLACEHOLDER else _twin.inverse(pose, prev_j1)


def nearest_equivalent(joints, previous):
    return nearest_equivalent_fitted(joints, previous)
