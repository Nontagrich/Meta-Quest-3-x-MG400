"""maintenance.py - config, geometry and plans for the Maintenance (AR teleop) part of robot_server.py.

Pure functions, no robot. Everything is in the robot's User Frame 1 / Tool Frame 1 (mm / deg), like gem_picker.py.

Limits used by teleop / move_to_start:
  * boundary (two rings)  - maintenance_boundary.outer / .inner from robot_config.json: XY points taught on the
                    real arm. outer = the farthest reach before the controller alarms (arm must stay INSIDE it).
                    inner = a keep-out zone around the robot body (arm must stay OUTSIDE it). Z is not used by
                    either ring. Each ring is turned into a smooth closed curve (spline or polygon, configurable)
                    sampled every ~5 mm once at startup. The ALLOWED region is: inside (outer shrunk inward by
                    outer_margin_mm) AND outside (inner grown outward by inner_margin_mm). Every teleop target is
                    clamped into the allowed region; every straight path the arm is sent along is checked against
                    the RAW (unmargined) rings and shortened/held rather than crossing either one.
  * z             - targets are clamped to [teleop_z_min_mm, safe_z], both ends inclusive. teleop_z_min_mm defaults
                    to table_z + 2 but can be set lower in robot_config.json when a real item sits below the taught
                    table_z (order-picking's table_z/pick poses are untouched either way). A target is never
                    rejected because of z; only the arm's current z is checked (with Z_TOL_MM tolerance).
"""

from __future__ import annotations

import json
import math
from dataclasses import dataclass

import gem_picker as gp

TELEOP_SPEED_CAP = 20          # setup speed (move_to_start) is never above this percent
LIVE_SPEED_PERCENT = 60        # live teleop speed default (Part 3: raised from 40 once accel/queue-feed/jump-guard
                                # mitigations below made the higher speed safe - see Docs/Maintenance_Guide.md 2b/2c)
LIVE_SPEED_CAP = 80            # live teleop speed is never above this percent, however the config sets live_speed_cap
LIVE_SPEED_CAP_DEFAULT = 80    # default for the configurable teleop_live_speed_cap_percent (<= LIVE_SPEED_CAP)
LIVE_ACCEL_PERCENT_DEFAULT = 50  # AccJ/AccL for live teleop (follow + zjog) ONLY - separate from cfg.acc_percent
                                 # (orders / setup), which stayed low on purpose and must not slow live teleop down
LONG_STEP_MM_DEFAULT = 60.0     # longest MovL segment when the real target is far away (teleop_step_mm is used once
                                 # close); lets the arm commit to a bigger, faster move instead of many tiny ones
MAX_JUMP_MM_DEFAULT = 80.0      # a hand target that jumps more than this between two teleop messages is ignored and
                                 # stops the follow (clutch release + re-press required) - guards a tracking glitch
                                 # or dropped frames from sending the now-faster arm somewhere unintended
SETUP_SPEED_PERCENT = 10
TABLE_MARGIN_MM = 2.0          # teleop z is never below table_z + this
Z_TOL_MM = 1.0                 # tolerance for "is the arm's current z inside the z limits"
XY_TOL_MM = 1.0                # tolerance for "is the arm's current xy inside the raw boundary"
DEFAULT_OUTER_MARGIN_MM = 20.0  # the spline bulges outward between taught points, so the outer curve is shrunk by
                                 # this much to stay safely inside the real reach limit
DEFAULT_INNER_MARGIN_MM = 15.0  # the keep-out curve is grown outward by this much so the arm body itself never
                                 # grazes the taught keep-out points
CURVE_SAMPLE_STEP_MM = 5.0      # how densely a "spline" ring is sampled into a polygon
DEFAULT_TELEOP_STEP_MM = 20.0
DEFAULT_MIN_MOVE_MM = 2.0
DEFAULT_TIMEOUT_S = 0.5
GRIP_COOLDOWN_S = 2.0          # the latching valve heats up with frequent toggles
EPS = 1e-9

# -- Z jog (Part A) ------------------------------------------------------------------------------------------------
ZJOG_DEADZONE_DEFAULT = 0.2
ZJOG_MAX_SPEED_DEFAULT = 30.0       # mm/s at full stick deflection
ZJOG_FLOOR_SLOW_MM_DEFAULT = 10.0   # within this of the z floor, |vz| is capped lower
ZJOG_FLOOR_SPEED_DEFAULT = 8.0      # mm/s cap near the z floor
ZJOG_TIMEOUT_S_DEFAULT = 0.5        # watchdog: no zjog message for this long -> stop

# -- R jog: thumbstick X of either controller rotates the end effector (rides on the zjog stream as "vr") -----------
RJOG_DEADZONE_DEFAULT = 0.2
RJOG_MAX_SPEED_DEFAULT = 20.0       # deg/s at full stick deflection
RJOG_R_MIN_DEFAULT = -90.0          # absolute r limits (deg, User/Tool frame of the config) the jog never passes
RJOG_R_MAX_DEFAULT = 90.0

# -- follow edge/floor slowdown (Part B item 3; floor zone widened/lowered in Part 3 for the higher live speed) ----
FOLLOW_EDGE_SLOW_MM_DEFAULT = 30.0   # within this of the boundary edge (outer or inner ring), follow speed drops
FOLLOW_FLOOR_SLOW_MM_DEFAULT = 30.0  # within this of the z floor, follow speed drops
FOLLOW_SLOW_RATIO_DEFAULT = 0.20     # follow speed ratio while inside either slowdown zone


class MaintError(gp.PickerError):
    """A maintenance command was refused (outside the boundary, bad numbers, ...)."""


@dataclass(frozen=True)
class Boundary:
    """The two-ring maintenance boundary, built once at startup from the taught points.

    outer_points/inner_points: the sparse XY points taught on the real arm, as given in robot_config.json.
    curve_type: "spline" (centripetal Catmull-Rom, sampled every ~CURVE_SAMPLE_STEP_MM) or "polygon" (straight
    edges between the taught points, no sampling needed).
    outer_raw/inner_raw: the dense closed curve through the taught points, no margin applied - the physical reach
    limit / keep-out zone a straight path must never cross.
    outer_allowed/inner_allowed: outer_raw inset inward by outer_margin_mm, inner_raw grown outward by
    inner_margin_mm - what a teleop TARGET is clamped into.
    """
    outer_points: tuple
    inner_points: tuple
    curve_type: str
    outer_margin_mm: float
    inner_margin_mm: float
    outer_raw: tuple
    inner_raw: tuple
    outer_allowed: tuple
    inner_allowed: tuple


@dataclass(frozen=True)
class Maint:
    boundary: Boundary           # the two-ring maintenance boundary (see Boundary above)
    table_z: float
    hover_z: float
    teleop_r: float
    speed_percent: int           # setup speed (move_to_start)
    live_speed_percent: int      # live teleop speed
    timeout_s: float             # watchdog: no teleop message for this long -> stop
    min_move_mm: float           # a target closer than this to where the arm is already going is ignored
    step_mm: float               # longest MovL segment sent while following
    grip_cooldown_s: float = GRIP_COOLDOWN_S
    start_pose: tuple | None = None  # maintenance.start_pose (x, y, z, r): where move_to_start puts the arm
    zjog_deadzone: float = ZJOG_DEADZONE_DEFAULT
    zjog_max_speed_mm_s: float = ZJOG_MAX_SPEED_DEFAULT
    zjog_floor_slow_mm: float = ZJOG_FLOOR_SLOW_MM_DEFAULT
    zjog_floor_speed_mm_s: float = ZJOG_FLOOR_SPEED_DEFAULT
    zjog_timeout_s: float = ZJOG_TIMEOUT_S_DEFAULT
    follow_edge_slow_mm: float = FOLLOW_EDGE_SLOW_MM_DEFAULT
    follow_floor_slow_mm: float = FOLLOW_FLOOR_SLOW_MM_DEFAULT
    follow_slow_ratio: float = FOLLOW_SLOW_RATIO_DEFAULT
    send_hz: float = 10.0            # teleop segment send rate (Part B: 10 vs 20 Hz)
    cp_ratio: int = 50               # CP() blending ratio for queued MovL segments
    live_speed_cap: int = LIVE_SPEED_CAP_DEFAULT   # live_speed_percent is never above this (<= LIVE_SPEED_CAP)
    live_accel_percent: int = LIVE_ACCEL_PERCENT_DEFAULT  # AccJ/AccL for live teleop (follow + zjog) only
    long_step_mm: float = LONG_STEP_MM_DEFAULT      # longest segment when the real target is far away
    max_jump_mm: float = MAX_JUMP_MM_DEFAULT        # a hand target jump bigger than this stops the follow
    teleop_z_min_mm: float = 0.0   # lowest z teleop/zjog may send the arm to - set in build(), see z_low()
    rjog_deadzone: float = RJOG_DEADZONE_DEFAULT
    rjog_max_speed_deg_s: float = RJOG_MAX_SPEED_DEFAULT
    rjog_r_min_deg: float = RJOG_R_MIN_DEFAULT
    rjog_r_max_deg: float = RJOG_R_MAX_DEFAULT


# ---------------------------------------------------------------------------------------------------------------
# geometry - generic polygon math (no config, no boundary rings)
# ---------------------------------------------------------------------------------------------------------------
def signed_area(poly) -> float:
    """> 0 counter-clockwise, < 0 clockwise (x right, y up)."""
    area = 0.0
    n = len(poly)
    for i in range(n):
        x1, y1 = poly[i]
        x2, y2 = poly[(i + 1) % n]
        area += x1 * y2 - x2 * y1
    return area / 2.0


def winding(poly) -> str:
    return "counter-clockwise" if signed_area(poly) > 0 else "clockwise"


def _cross(o, a, b) -> float:
    return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])


def _segments_cross(p1, p2, p3, p4) -> bool:
    """Proper or touching intersection of two closed segments."""
    d1, d2 = _cross(p3, p4, p1), _cross(p3, p4, p2)
    d3, d4 = _cross(p1, p2, p3), _cross(p1, p2, p4)
    if ((d1 > EPS and d2 < -EPS) or (d1 < -EPS and d2 > EPS)) and ((d3 > EPS and d4 < -EPS) or (d3 < -EPS and d4 > EPS)):
        return True

    def on(a, b, c):
        return (abs(_cross(a, b, c)) <= EPS and min(a[0], b[0]) - EPS <= c[0] <= max(a[0], b[0]) + EPS
                and min(a[1], b[1]) - EPS <= c[1] <= max(a[1], b[1]) + EPS)
    return on(p3, p4, p1) or on(p3, p4, p2) or on(p1, p2, p3) or on(p1, p2, p4)


def is_simple(poly) -> bool:
    """No two non-adjacent edges touch (no self-intersection)."""
    n = len(poly)
    if n < 3:
        return False
    for i in range(n):
        a1, a2 = poly[i], poly[(i + 1) % n]
        for j in range(i + 1, n):
            if j == i or (j + 1) % n == i or (i + 1) % n == j:
                continue
            if _segments_cross(a1, a2, poly[j], poly[(j + 1) % n]):
                return False
    return True


def is_convex(poly) -> bool:
    n = len(poly)
    signs = set()
    for i in range(n):
        c = _cross(poly[i], poly[(i + 1) % n], poly[(i + 2) % n])
        if abs(c) > EPS:
            signs.add(c > 0)
    return len(signs) <= 1


def _line_intersect(p1, p2, p3, p4):
    """Where the (infinite) lines p1-p2 and p3-p4 cross, or None when they are parallel."""
    x1, y1 = p1
    x2, y2 = p2
    x3, y3 = p3
    x4, y4 = p4
    denom = (x2 - x1) * (y4 - y3) - (y2 - y1) * (x4 - x3)
    if abs(denom) < EPS:
        return None
    t = ((x3 - x1) * (y4 - y3) - (y3 - y1) * (x4 - x3)) / denom
    return x1 + t * (x2 - x1), y1 + t * (y2 - y1)


def inset_polygon(poly, margin_mm: float) -> tuple:
    """Shrinks a simple polygon (convex or non-convex, either winding) inward by margin_mm: every edge is offset
    along its inward normal, each vertex becomes the crossing of its two offset edges. A negative margin_mm grows
    the polygon outward instead (same formula, the normal direction just points the other way)."""
    n = len(poly)
    if n < 3 or margin_mm == 0:
        return tuple((float(x), float(y)) for x, y in poly)
    sign = 1.0 if signed_area(poly) > 0 else -1.0
    offset_edges = []
    for i in range(n):
        ax, ay = poly[i]
        bx, by = poly[(i + 1) % n]
        dx, dy = bx - ax, by - ay
        length = math.hypot(dx, dy) or 1.0
        nx, ny = (-dy / length) * sign, (dx / length) * sign   # inward normal of this edge
        offset_edges.append(((ax + nx * margin_mm, ay + ny * margin_mm), (bx + nx * margin_mm, by + ny * margin_mm)))
    new_poly = []
    for i in range(n):
        (pa, pb), (ca, cb) = offset_edges[i - 1], offset_edges[i]
        pt = _line_intersect(pa, pb, ca, cb)
        new_poly.append(pt if pt is not None else (float(poly[i][0]), float(poly[i][1])))
    return tuple(new_poly)


def _closest_on_segment(a, b, x, y) -> tuple:
    dx, dy = b[0] - a[0], b[1] - a[1]
    length2 = dx * dx + dy * dy
    t = 0.0 if length2 < EPS else max(0.0, min(1.0, ((x - a[0]) * dx + (y - a[1]) * dy) / length2))
    return a[0] + t * dx, a[1] + t * dy


def distance_to_edge(poly, x: float, y: float) -> float:
    best = float("inf")
    n = len(poly)
    for i in range(n):
        cx, cy = _closest_on_segment(poly[i], poly[(i + 1) % n], x, y)
        best = min(best, math.hypot(cx - x, cy - y))
    return best


def _point_in_poly(poly, x: float, y: float) -> bool:
    """Plain ray-cast point-in-polygon, no edge tolerance - a point exactly on an edge may go either way."""
    hit = False
    n = len(poly)
    j = n - 1
    for i in range(n):
        xi, yi = poly[i]
        xj, yj = poly[j]
        if (yi > y) != (yj > y):
            x_at_y = xi + (xj - xi) * (y - yi) / (yj - yi)
            if x < x_at_y:
                hit = not hit
        j = i
    return hit


def inside(area, x: float, y: float, tol: float = 1e-6) -> bool:
    """Point in a simple polygon (convex or non-convex). Within tol of an edge counts as inside."""
    if distance_to_edge(area, x, y) <= tol:
        return True
    return _point_in_poly(area, x, y)


def segment_inside(area, ax: float, ay: float, bx: float, by: float, step_mm: float = 2.0, tol: float = 1e-6) -> bool:
    """True if the whole straight line a -> b stays inside area (a non-convex polygon can contain both ends but not
    the line between them). Sampled every step_mm."""
    length = math.hypot(bx - ax, by - ay)
    if length < EPS:
        return inside(area, ax, ay, tol)
    n = max(1, int(length / step_mm))
    for i in range(n + 1):
        t = i / n
        if not inside(area, ax + (bx - ax) * t, ay + (by - ay) * t, tol):
            return False
    return True


def nearest_edge_point(polygon, x: float, y: float) -> tuple:
    best, best_d = None, float("inf")
    n = len(polygon)
    for i in range(n):
        cx, cy = _closest_on_segment(polygon[i], polygon[(i + 1) % n], x, y)
        d = math.hypot(cx - x, cy - y)
        if d < best_d:
            best, best_d = (cx, cy), d
    return best


def clamp_to_area(area, x: float, y: float) -> tuple:
    """(x, y, clamped): the point itself when inside, else the nearest point on the polygon edge."""
    if inside(area, x, y):
        return x, y, False
    bx, by = nearest_edge_point(area, x, y)
    return bx, by, True


# ---------------------------------------------------------------------------------------------------------------
# geometry - closed curves (the two taught rings become dense polygons)
# ---------------------------------------------------------------------------------------------------------------
def _catmull_rom_point(p0, p1, p2, p3, t0, t1, t2, t3, t):
    def lerp(pa, pb, ta, tb, tt):
        if tb - ta < EPS:
            return pa
        f = (tb - tt) / (tb - ta)
        return (pa[0] * f + pb[0] * (1.0 - f), pa[1] * f + pb[1] * (1.0 - f))
    a1 = lerp(p0, p1, t0, t1, t)
    a2 = lerp(p1, p2, t1, t2, t)
    a3 = lerp(p2, p3, t2, t3, t)
    b1 = lerp(a1, a2, t0, t2, t)
    b2 = lerp(a2, a3, t1, t3, t)
    return lerp(b1, b2, t1, t2, t)


def catmull_rom_closed(points, step_mm: float = CURVE_SAMPLE_STEP_MM, alpha: float = 0.5) -> tuple:
    """Closed centripetal Catmull-Rom spline through points, sampled roughly every step_mm into a polygon."""
    n = len(points)
    if n < 3:
        return tuple((float(x), float(y)) for x, y in points)
    out = []
    for i in range(n):
        p0, p1, p2, p3 = points[(i - 1) % n], points[i], points[(i + 1) % n], points[(i + 2) % n]
        d1 = math.hypot(p1[0] - p0[0], p1[1] - p0[1]) ** alpha
        d2 = math.hypot(p2[0] - p1[0], p2[1] - p1[1]) ** alpha
        d3 = math.hypot(p3[0] - p2[0], p3[1] - p2[1]) ** alpha
        t0 = 0.0
        t1 = t0 + max(d1, EPS)
        t2 = t1 + max(d2, EPS)
        t3 = t2 + max(d3, EPS)
        seg_len = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        samples = max(2, int(seg_len / step_mm))
        for s in range(samples):
            t = t1 + (t2 - t1) * (s / samples)
            out.append(_catmull_rom_point(p0, p1, p2, p3, t0, t1, t2, t3, t))
    return tuple(out)


def build_curve(points, curve_type: str, step_mm: float = CURVE_SAMPLE_STEP_MM) -> tuple:
    """The taught sparse points turned into a dense closed polygon: "spline" (Catmull-Rom) or "polygon" (the
    points themselves, straight edges)."""
    if curve_type == "polygon":
        return tuple((float(x), float(y)) for x, y in points)
    if curve_type == "spline":
        return catmull_rom_closed(points, step_mm)
    raise gp.ConfigError(f"curve_type: {curve_type!r} refused (allowed \"spline\" or \"polygon\")")


# ---------------------------------------------------------------------------------------------------------------
# geometry - the allowed region between two rings (inside outer, outside inner)
# ---------------------------------------------------------------------------------------------------------------
def region_inside(outer, inner, x: float, y: float, tol: float = 1e-6) -> bool:
    """True when (x, y) is inside outer (tolerance on its edge) and not strictly inside inner (its own edge, and
    anything outside it, counts as allowed)."""
    if not inside(outer, x, y, tol):
        return False
    return not _point_in_poly(inner, x, y)


def region_distance_to_edge(outer, inner, x: float, y: float) -> float:
    """Distance to the nearer of the two rings - used for the near-limit slowdown zone."""
    return min(distance_to_edge(outer, x, y), distance_to_edge(inner, x, y))


def region_clamp(outer, inner, x: float, y: float) -> tuple:
    """(x, y, reason): the point itself (reason None) when already allowed, else the nearest point on whichever
    ring it violates ("outer limit" or "keep-out zone")."""
    if not inside(outer, x, y):
        nx, ny = nearest_edge_point(outer, x, y)
        return nx, ny, "outer limit"
    if _point_in_poly(inner, x, y):
        nx, ny = nearest_edge_point(inner, x, y)
        return nx, ny, "keep-out zone"
    return x, y, None


def region_segment_safe(outer, inner, ax: float, ay: float, bx: float, by: float,
                         step_mm: float = 5.0, tol: float = 1e-6) -> bool:
    """True if the whole straight line a -> b stays in the allowed region (sampled every step_mm)."""
    length = math.hypot(bx - ax, by - ay)
    if length < EPS:
        return region_inside(outer, inner, ax, ay, tol)
    n = max(1, int(length / step_mm))
    for i in range(n + 1):
        t = i / n
        if not region_inside(outer, inner, ax + (bx - ax) * t, ay + (by - ay) * t, tol):
            return False
    return True


def region_safe_point_along(outer, inner, ax: float, ay: float, bx: float, by: float,
                             step_mm: float = 5.0) -> tuple:
    """Walking from a to b, the furthest point that is still in the allowed region (binary-searched to ~0.1 mm).
    Returns (ax, ay) when even the start is not allowed, or b itself when the whole segment is safe."""
    length = math.hypot(bx - ax, by - ay)
    if not region_inside(outer, inner, ax, ay):
        return (ax, ay)
    if length < EPS:
        return (ax, ay)
    n = max(1, int(length / step_mm))
    last_safe_t = 0.0
    first_unsafe_t = 1.0
    for i in range(1, n + 1):
        t = i / n
        x, y = ax + (bx - ax) * t, ay + (by - ay) * t
        if region_inside(outer, inner, x, y):
            last_safe_t = t
        else:
            first_unsafe_t = t
            break
    lo_t, hi_t = last_safe_t, first_unsafe_t
    for _ in range(20):
        mid = (lo_t + hi_t) / 2.0
        if region_inside(outer, inner, ax + (bx - ax) * mid, ay + (by - ay) * mid):
            lo_t = mid
        else:
            hi_t = mid
    return (ax + (bx - ax) * lo_t, ay + (by - ay) * lo_t)


# ---------------------------------------------------------------------------------------------------------------
# config
# ---------------------------------------------------------------------------------------------------------------
def _check_xy(value, name: str) -> tuple:
    try:
        x, y = float(value[0]), float(value[1])
    except (TypeError, ValueError, IndexError, KeyError):
        raise gp.ConfigError(f"{name}: expected [x, y], got {value!r}") from None
    if not (math.isfinite(x) and math.isfinite(y)):
        raise gp.ConfigError(f"{name}: numbers must be finite")
    return x, y


def _num(raw: dict, key: str, default, kind=float):
    value = raw.get(key, default)
    try:
        if isinstance(value, bool):
            raise ValueError("a boolean is not a number")
        result = kind(value)
        if kind is int and float(value) != result:
            raise ValueError("must be a whole number")
    except (TypeError, ValueError) as exc:
        raise gp.ConfigError(f"{key}: bad value {value!r} ({exc})") from None
    if isinstance(result, float) and not math.isfinite(result):
        raise gp.ConfigError(f"{key}: must be a finite number")
    return result


_OLD_BOUNDARY_KEYS = ("reach_area", "maintenance_area", "reach_base_xy", "reach_r_min_mm", "reach_r_max_mm",
                      "no_go_zones", "work_area", "boundary_margin_mm")


def _ring(raw_boundary: dict, key: str, min_points: int) -> tuple:
    pts_raw = raw_boundary.get(key)
    if not isinstance(pts_raw, list) or not pts_raw:
        raise gp.ConfigError(f"maintenance_boundary.{key}: required - the XY points taught on the real arm, "
                             f"as [[x, y], ...]")
    pts = tuple(_check_xy(p, f"maintenance_boundary.{key}[{i}]") for i, p in enumerate(pts_raw))
    if len(pts) < min_points:
        raise gp.ConfigError(f"maintenance_boundary.{key}: needs at least {min_points} points")
    if not is_simple(pts):
        raise gp.ConfigError(f"maintenance_boundary.{key}: the ring crosses itself - list the points in order")
    return pts


def _build_boundary(raw: dict) -> Boundary:
    pts_raw = raw.get("maintenance_boundary")
    if isinstance(pts_raw, list):
        raise gp.ConfigError("maintenance_boundary: now needs {\"outer\": [...], \"inner\": [...]} (two rings), "
                             "not a flat list of points - see README.md")
    if not isinstance(pts_raw, dict):
        raise gp.ConfigError("maintenance_boundary: required - {\"outer\": [[x,y], ...], \"inner\": [[x,y], ...]}, "
                             "the XY points taught on the real arm")
    outer_points = _ring(pts_raw, "outer", 3)
    inner_points = _ring(pts_raw, "inner", 3)
    curve_type = pts_raw.get("curve_type", "spline")
    if curve_type not in ("spline", "polygon"):
        raise gp.ConfigError(f"maintenance_boundary.curve_type: {curve_type!r} refused (allowed \"spline\" or "
                             f"\"polygon\")")

    outer_margin = _num(raw, "outer_margin_mm", DEFAULT_OUTER_MARGIN_MM)
    inner_margin = _num(raw, "inner_margin_mm", DEFAULT_INNER_MARGIN_MM)
    if not 0.0 <= outer_margin <= 150.0:
        raise gp.ConfigError(f"outer_margin_mm: {outer_margin} refused (allowed 0..150)")
    if not 0.0 <= inner_margin <= 150.0:
        raise gp.ConfigError(f"inner_margin_mm: {inner_margin} refused (allowed 0..150)")

    outer_raw = build_curve(outer_points, curve_type)
    inner_raw = build_curve(inner_points, curve_type)
    if not is_simple(outer_raw):
        raise gp.ConfigError("maintenance_boundary.outer: the curve through the taught points crosses itself "
                             "(try curve_type \"polygon\", or re-teach the points in order)")
    if not is_simple(inner_raw):
        raise gp.ConfigError("maintenance_boundary.inner: the curve through the taught points crosses itself "
                             "(try curve_type \"polygon\", or re-teach the points in order)")

    outer_allowed = inset_polygon(outer_raw, outer_margin)
    if (abs(signed_area(outer_allowed)) < 100.0 or (signed_area(outer_allowed) > 0) != (signed_area(outer_raw) > 0)
            or not is_simple(outer_allowed) or not all(inside(outer_raw, x, y) for x, y in outer_allowed)):
        raise gp.ConfigError(f"outer_margin_mm: shrinking the outer ring by {outer_margin:g} mm degenerates it "
                             f"(crosses itself or leaves the taught ring) - reduce it")

    inner_allowed = inset_polygon(inner_raw, -inner_margin)
    if (abs(signed_area(inner_allowed)) < 1.0 or (signed_area(inner_allowed) > 0) != (signed_area(inner_raw) > 0)
            or not is_simple(inner_allowed)):
        raise gp.ConfigError(f"inner_margin_mm: growing the inner ring by {inner_margin:g} mm degenerates it "
                             f"(crosses itself) - reduce it")
    if not all(inside(outer_allowed, x, y) for x, y in inner_allowed):
        raise gp.ConfigError("inner_margin_mm/outer_margin_mm: the grown keep-out ring is not fully inside the "
                             "shrunk outer ring - reduce the margins or re-teach the rings")

    return Boundary(outer_points, inner_points, curve_type, outer_margin, inner_margin,
                    outer_raw, inner_raw, outer_allowed, inner_allowed)


def build(cfg: gp.Config, raw: dict | None = None) -> Maint:
    """Maintenance settings from the raw robot_config.json dict. Every error names the config key."""
    raw = raw or {}
    present = [key for key in _OLD_BOUNDARY_KEYS if key in raw]
    if present:
        raise gp.ConfigError(f"{', '.join(present)}: no longer used - the maintenance limit is the two-ring "
                             f"maintenance_boundary (outer/inner) + outer_margin_mm/inner_margin_mm; remove the old key(s)")
    boundary = _build_boundary(raw)

    table_z = _num(raw, "table_z", min(p[2] for p in cfg.picks.values()))
    hover_z = _num(raw, "hover_z", table_z + 40.0)
    teleop_r = _num(raw, "teleop_r", cfg.safe_pose[3])
    speed = _num(raw, "teleop_speed_percent", SETUP_SPEED_PERCENT, int)
    live_speed_cap = _num(raw, "teleop_live_speed_cap_percent", LIVE_SPEED_CAP_DEFAULT, int)
    if not 1 <= live_speed_cap <= LIVE_SPEED_CAP:
        raise gp.ConfigError(f"teleop_live_speed_cap_percent: {live_speed_cap} refused (allowed 1..{LIVE_SPEED_CAP})")
    live = _num(raw, "teleop_live_speed_percent", LIVE_SPEED_PERCENT, int)
    timeout_s = _num(raw, "teleop_timeout_s", DEFAULT_TIMEOUT_S)
    min_move = _num(raw, "teleop_min_move_mm", DEFAULT_MIN_MOVE_MM)
    step = _num(raw, "teleop_step_mm", DEFAULT_TELEOP_STEP_MM)
    cooldown = _num(raw, "grip_cooldown_s", GRIP_COOLDOWN_S)
    if not 1 <= speed <= TELEOP_SPEED_CAP:
        raise gp.ConfigError(f"teleop_speed_percent: {speed} refused (allowed 1..{TELEOP_SPEED_CAP})")
    if not 1 <= live <= live_speed_cap:
        raise gp.ConfigError(f"teleop_live_speed_percent: {live} refused (allowed 1..{live_speed_cap}, "
                             f"the configured teleop_live_speed_cap_percent)")
    if not 0.1 <= timeout_s <= 5.0:
        raise gp.ConfigError(f"teleop_timeout_s: {timeout_s} refused (allowed 0.1..5)")
    if not 0.0 <= min_move <= 20.0:
        raise gp.ConfigError(f"teleop_min_move_mm: {min_move} refused (allowed 0..20)")
    if not 2.0 <= step <= 100.0:
        raise gp.ConfigError(f"teleop_step_mm: {step} refused (allowed 2..100)")
    if not 0.5 <= cooldown <= 30.0:
        raise gp.ConfigError(f"grip_cooldown_s: {cooldown} refused (allowed 0.5..30)")
    zjog_deadzone = _num(raw, "zjog_deadzone", ZJOG_DEADZONE_DEFAULT)
    zjog_max_speed = _num(raw, "zjog_max_speed_mm_s", ZJOG_MAX_SPEED_DEFAULT)
    zjog_floor_slow = _num(raw, "zjog_floor_slow_mm", ZJOG_FLOOR_SLOW_MM_DEFAULT)
    zjog_floor_speed = _num(raw, "zjog_floor_speed_mm_s", ZJOG_FLOOR_SPEED_DEFAULT)
    zjog_timeout = _num(raw, "zjog_timeout_s", ZJOG_TIMEOUT_S_DEFAULT)
    follow_edge_slow = _num(raw, "follow_edge_slow_mm", FOLLOW_EDGE_SLOW_MM_DEFAULT)
    follow_floor_slow = _num(raw, "follow_floor_slow_mm", FOLLOW_FLOOR_SLOW_MM_DEFAULT)
    follow_slow_ratio = _num(raw, "follow_slow_ratio", FOLLOW_SLOW_RATIO_DEFAULT)
    send_hz = _num(raw, "teleop_send_hz", 10.0)
    cp_ratio = _num(raw, "teleop_cp_ratio", 50, int)
    live_accel = _num(raw, "teleop_live_accel_percent", LIVE_ACCEL_PERCENT_DEFAULT, int)
    long_step = _num(raw, "teleop_long_step_mm", LONG_STEP_MM_DEFAULT)
    max_jump = _num(raw, "teleop_max_jump_mm", MAX_JUMP_MM_DEFAULT)
    if not 0.0 <= zjog_deadzone <= 0.9:
        raise gp.ConfigError(f"zjog_deadzone: {zjog_deadzone} refused (allowed 0..0.9)")
    if not 1.0 <= zjog_max_speed <= 100.0:
        raise gp.ConfigError(f"zjog_max_speed_mm_s: {zjog_max_speed} refused (allowed 1..100)")
    if not 0.0 <= zjog_floor_slow <= 50.0:
        raise gp.ConfigError(f"zjog_floor_slow_mm: {zjog_floor_slow} refused (allowed 0..50)")
    if not 0.0 < zjog_floor_speed <= zjog_max_speed:
        raise gp.ConfigError(f"zjog_floor_speed_mm_s: {zjog_floor_speed} refused (must be > 0 and <= "
                             f"zjog_max_speed_mm_s {zjog_max_speed:g})")
    if not 0.1 <= zjog_timeout <= 5.0:
        raise gp.ConfigError(f"zjog_timeout_s: {zjog_timeout} refused (allowed 0.1..5)")
    rjog_deadzone = _num(raw, "rjog_deadzone", RJOG_DEADZONE_DEFAULT)
    rjog_max_speed = _num(raw, "rjog_max_speed_deg_s", RJOG_MAX_SPEED_DEFAULT)
    rjog_r_min = _num(raw, "rjog_r_min_deg", RJOG_R_MIN_DEFAULT)
    rjog_r_max = _num(raw, "rjog_r_max_deg", RJOG_R_MAX_DEFAULT)
    if not 0.0 <= rjog_deadzone <= 0.9:
        raise gp.ConfigError(f"rjog_deadzone: {rjog_deadzone} refused (allowed 0..0.9)")
    if not 1.0 <= rjog_max_speed <= 45.0:
        raise gp.ConfigError(f"rjog_max_speed_deg_s: {rjog_max_speed} refused (allowed 1..45)")
    if not -180.0 <= rjog_r_min < rjog_r_max <= 180.0:
        raise gp.ConfigError(f"rjog_r_min_deg/rjog_r_max_deg: {rjog_r_min}..{rjog_r_max} refused "
                             f"(need -180 <= rjog_r_min_deg < rjog_r_max_deg <= 180)")
    if not 0.0 <= follow_edge_slow <= 100.0:
        raise gp.ConfigError(f"follow_edge_slow_mm: {follow_edge_slow} refused (allowed 0..100)")
    if not 0.0 <= follow_floor_slow <= 100.0:
        raise gp.ConfigError(f"follow_floor_slow_mm: {follow_floor_slow} refused (allowed 0..100)")
    if not 0.05 <= follow_slow_ratio <= 1.0:
        raise gp.ConfigError(f"follow_slow_ratio: {follow_slow_ratio} refused (allowed 0.05..1)")
    if not 5.0 <= send_hz <= 30.0:
        raise gp.ConfigError(f"teleop_send_hz: {send_hz} refused (allowed 5..30)")
    if not 0 <= cp_ratio <= 100:
        raise gp.ConfigError(f"teleop_cp_ratio: {cp_ratio} refused (allowed 0..100)")
    if not 1 <= live_accel <= 100:
        raise gp.ConfigError(f"teleop_live_accel_percent: {live_accel} refused (allowed 1..100)")
    if not step <= long_step <= 150.0:
        raise gp.ConfigError(f"teleop_long_step_mm: {long_step} refused (must be >= teleop_step_mm {step:g} and <= 150)")
    if not 10.0 <= max_jump <= 300.0:
        raise gp.ConfigError(f"teleop_max_jump_mm: {max_jump} refused (allowed 10..300)")
    if not cfg.z_min <= table_z <= cfg.z_max:
        raise gp.ConfigError(f"table_z: {table_z} is outside limits.z_min..z_max ({cfg.z_min}..{cfg.z_max})")
    if not table_z + TABLE_MARGIN_MM < cfg.safe_z:
        raise gp.ConfigError(f"table_z: {table_z} + {TABLE_MARGIN_MM:g} must be below safe_z {cfg.safe_z}")
    teleop_z_min_mm = _num(raw, "teleop_z_min_mm", table_z + TABLE_MARGIN_MM)
    if not -1000.0 <= teleop_z_min_mm <= table_z + TABLE_MARGIN_MM:
        raise gp.ConfigError(f"teleop_z_min_mm: {teleop_z_min_mm} refused (allowed -1000..{table_z + TABLE_MARGIN_MM:g}, "
                             f"i.e. at or below table_z {table_z:g} + {TABLE_MARGIN_MM:g})")
    if not teleop_z_min_mm < cfg.safe_z:
        raise gp.ConfigError(f"teleop_z_min_mm: {teleop_z_min_mm} must be below safe_z {cfg.safe_z}")
    start_pose = _start_pose(raw, boundary, table_z, cfg)
    return Maint(boundary, table_z, hover_z, teleop_r, speed, live, timeout_s, min_move, step, cooldown,
                 start_pose, zjog_deadzone, zjog_max_speed, zjog_floor_slow, zjog_floor_speed, zjog_timeout,
                 follow_edge_slow, follow_floor_slow, follow_slow_ratio, send_hz, cp_ratio,
                 live_speed_cap, live_accel, long_step, max_jump, teleop_z_min_mm,
                 rjog_deadzone, rjog_max_speed, rjog_r_min, rjog_r_max)


def _start_pose(raw: dict, boundary: Boundary, table_z: float, cfg: gp.Config) -> tuple | None:
    """maintenance.start_pose = [x, y, z, r] (User/Tool frame of the config). Must lie inside the allowed region
    (outer shrunk, inner grown) and inside the teleop z limits, so teleop can always start from it. Missing =
    move_to_start only lifts (old behaviour)."""
    section = raw.get("maintenance")
    if section is None:
        return None
    if not isinstance(section, dict):
        raise gp.ConfigError("maintenance: must be an object like {\"start_pose\": [x, y, z, r]}")
    value = section.get("start_pose")
    if value is None:
        return None
    key = "maintenance.start_pose"
    if not isinstance(value, list) or len(value) != 4:
        raise gp.ConfigError(f"{key}: must be [x, y, z, r] (mm, mm, mm, deg)")
    try:
        pose = tuple(float(v) for v in value)
    except (TypeError, ValueError):
        raise gp.ConfigError(f"{key}: bad value {value!r}") from None
    if not all(math.isfinite(v) for v in pose):
        raise gp.ConfigError(f"{key}: must be finite numbers")
    x, y, z, _ = pose
    if not region_inside(boundary.outer_allowed, boundary.inner_allowed, x, y):
        reason = ("outside the outer boundary" if not inside(boundary.outer_allowed, x, y)
                  else "inside the keep-out zone")
        raise gp.ConfigError(f"{key}: xy ({x:g}, {y:g}) is {reason} after margins "
                             f"({distance_to_edge(boundary.outer_allowed, x, y):.1f} mm from the outer edge)")
    lo = table_z + TABLE_MARGIN_MM
    if not lo <= z <= cfg.safe_z:
        raise gp.ConfigError(f"{key}: z {z:g} is outside the teleop z limits [{lo:g} .. {cfg.safe_z:g}]")
    return pose


def load(path: str, cfg: gp.Config) -> Maint:
    try:
        with open(path, encoding="utf-8") as handle:
            raw = json.load(handle)
    except (OSError, json.JSONDecodeError) as exc:
        raise gp.ConfigError(f"cannot read maintenance settings from {path}: {exc}") from exc
    return build(cfg, raw)


def boundary_report(m: Maint, cfg: gp.Config) -> list:
    """Info-only lines: whether each gem pick pose and the drop pose sits in the allowed maintenance region.
    Order-picking does not use this boundary at all and keeps its own fixed poses either way."""
    lines = []
    poses = [(f"pick {num}", pose) for num, pose in sorted(cfg.picks.items())]
    poses.append(("drop", cfg.drop))
    b = m.boundary
    for name, pose in poses:
        x, y = pose[0], pose[1]
        ok = region_inside(b.outer_allowed, b.inner_allowed, x, y)
        lines.append(f"  {name} ({x:.1f}, {y:.1f}): {'inside' if ok else 'OUTSIDE'} the maintenance allowed region "
                     f"(info only - order-picking is unaffected)")
    return lines


def describe(m: Maint, cfg: gp.Config) -> list:
    """Startup lines: the active limits, exactly as they are enforced."""
    def pts(poly, limit=12):
        shown = poly[:limit]
        more = f", ... ({len(poly)} points total)" if len(poly) > limit else ""
        return ", ".join(f"({x:.1f}, {y:.1f})" for x, y in shown) + more
    b = m.boundary
    lines = [
        f"maintenance boundary: {b.curve_type} curve through {len(b.outer_points)} outer / {len(b.inner_points)} "
        f"inner taught points, sampled to {len(b.outer_raw)} / {len(b.inner_raw)} points",
        f"  outer RAW (reach limit, {winding(b.outer_raw)}, simple={is_simple(b.outer_raw)}): {pts(b.outer_raw)}",
        f"  outer ALLOWED (shrunk {b.outer_margin_mm:g} mm, simple={is_simple(b.outer_allowed)}): {pts(b.outer_allowed)}",
        f"  inner RAW (keep-out, {winding(b.inner_raw)}, simple={is_simple(b.inner_raw)}): {pts(b.inner_raw)}",
        f"  inner ALLOWED (grown {b.inner_margin_mm:g} mm, simple={is_simple(b.inner_allowed)}): {pts(b.inner_allowed)}",
        f"teleop z limits [{z_low(m):.1f} .. {cfg.safe_z:.1f}] (teleop_z_min_mm, safe_z; table_z is {m.table_z:.1f}), "
        f"inclusive; arm start tolerance {Z_TOL_MM:g} mm z / {XY_TOL_MM:g} mm xy",
        f"teleop: live speed {m.live_speed_percent} % (cap {m.live_speed_cap} %, hard ceiling {LIVE_SPEED_CAP} %), "
        f"live accel {m.live_accel_percent} %, setup speed {m.speed_percent} % "
        f"(cap {TELEOP_SPEED_CAP} %), orders {cfg.speed_percent} % (cap {gp.HARD_SPEED_CAP} %), segment <= "
        f"{m.step_mm:g} mm ({m.long_step_mm:g} mm when the target is far), min move {m.min_move_mm:g} mm, "
        f"max hand jump {m.max_jump_mm:g} mm, watchdog {m.timeout_s:g} s, grip cooldown {m.grip_cooldown_s:g} s",
        f"frames: User {cfg.user_frame} / Tool {cfg.tool_frame} (teleop keeps the arm's r at the moment the button is pressed)",
        f"teleop tuning: send {m.send_hz:g} Hz, CP {m.cp_ratio}, edge slowdown {m.follow_slow_ratio:.0%} within "
        f"{m.follow_edge_slow_mm:g} mm of the boundary / {m.follow_floor_slow_mm:g} mm of the z floor",
        f"z jog: dead zone {m.zjog_deadzone:g}, max {m.zjog_max_speed_mm_s:g} mm/s, "
        f"{m.zjog_floor_speed_mm_s:g} mm/s within {m.zjog_floor_slow_mm:g} mm of the z floor, "
        f"watchdog {m.zjog_timeout_s:g} s",
        f"r jog (stick X, either hand): dead zone {m.rjog_deadzone:g}, max {m.rjog_max_speed_deg_s:g} deg/s, "
        f"r limits [{m.rjog_r_min_deg:g} .. {m.rjog_r_max_deg:g}] deg, same watchdog",
        (f"start pose (maintenance.start_pose): ({m.start_pose[0]:.1f}, {m.start_pose[1]:.1f}, {m.start_pose[2]:.1f}, "
         f"r {m.start_pose[3]:.2f}) - inside the inset boundary: "
         f"{region_inside(b.outer_allowed, b.inner_allowed, m.start_pose[0], m.start_pose[1])}, "
         f"{distance_to_edge(b.outer_allowed, m.start_pose[0], m.start_pose[1]):.1f} mm from its edge"
         if m.start_pose else "start pose: none configured (maintenance.start_pose) - move_to_start only lifts to safe z"),
        "gem pick / drop poses vs. the maintenance region (info only, order-picking keeps its own fixed poses):",
    ]
    lines.extend(boundary_report(m, cfg))
    return lines


# ---------------------------------------------------------------------------------------------------------------
# teleop limits
# ---------------------------------------------------------------------------------------------------------------
def z_low(m: Maint) -> float:
    return m.teleop_z_min_mm


def clamp_target(m: Maint, cfg: gp.Config, x: float, y: float, z: float) -> tuple:
    """(x, y, z, reasons): xy into the allowed region (inside outer, outside the grown keep-out), z into
    [teleop_z_min_mm, safe_z] (inclusive). reasons lists what was clamped ("outer limit", "keep-out zone", "z low",
    "z high"); empty = target used as is. Never raises: z alone never rejects."""
    reasons = []
    b = m.boundary
    cx, cy, why = region_clamp(b.outer_allowed, b.inner_allowed, x, y)
    if why:
        reasons.append(why)
    lo, hi = z_low(m), cfg.safe_z
    cz = min(max(z, lo), hi)
    if z < lo:
        reasons.append("z low")
    elif z > hi:
        reasons.append("z high")
    return cx, cy, cz, reasons


def zjog_from_stick(m: Maint, stick: float) -> float:
    """Thumbstick Y (-1..1) -> target vz mm/s: 0 inside the dead zone, else proportional to deflection past it,
    reaching zjog_max_speed_mm_s at |stick| == 1."""
    a = min(1.0, abs(stick))
    dz = m.zjog_deadzone
    if a <= dz:
        return 0.0
    frac = (a - dz) / max(EPS, 1.0 - dz)
    speed = frac * m.zjog_max_speed_mm_s
    return speed if stick > 0 else -speed


def rjog_from_stick(m: Maint, stick: float) -> float:
    """Thumbstick X (-1..1) -> target vr deg/s: 0 inside rjog_deadzone, else proportional to deflection past it,
    reaching rjog_max_speed_deg_s at |stick| == 1."""
    a = min(1.0, abs(stick))
    dz = m.rjog_deadzone
    if a <= dz:
        return 0.0
    frac = (a - dz) / max(EPS, 1.0 - dz)
    speed = frac * m.rjog_max_speed_deg_s
    return speed if stick > 0 else -speed


def rjog_step(m: Maint, r: float, vr: float, dt: float) -> tuple:
    """(new_r, reasons): integrate r by vr*dt (|vr| capped at rjog_max_speed_deg_s), clamped to
    [rjog_r_min_deg, rjog_r_max_deg]. An r already outside the limits is never pushed further out, and never
    snapped back in one step: it may only move toward the range. vr == 0 -> r does not move."""
    cap = m.rjog_max_speed_deg_s
    vr = max(-cap, min(cap, vr))
    lo, hi = min(m.rjog_r_min_deg, r), max(m.rjog_r_max_deg, r)
    nr = r + vr * dt
    reasons = []
    if nr <= lo:
        nr = lo
        if vr < 0:
            reasons.append("r min")
    elif nr >= hi:
        nr = hi
        if vr > 0:
            reasons.append("r max")
    return nr, reasons


def zjog_speed_cap(m: Maint, z: float) -> float:
    """Max |vz| allowed right now: zjog_max_speed_mm_s, dropping to zjog_floor_speed_mm_s within
    zjog_floor_slow_mm of the z floor (teleop_z_min_mm)."""
    if z - z_low(m) < m.zjog_floor_slow_mm:
        return min(m.zjog_max_speed_mm_s, m.zjog_floor_speed_mm_s)
    return m.zjog_max_speed_mm_s


def zjog_step(m: Maint, cfg: gp.Config, z: float, vz: float, dt: float) -> tuple:
    """(new_z, reasons): integrate z by vz*dt (vz capped by zjog_speed_cap), clamped to [z_low, safe_z].
    Inside the dead zone (vz == 0) z does not move - "stop immediately"."""
    cap = zjog_speed_cap(m, z)
    vz = max(-cap, min(cap, vz))
    lo, hi = z_low(m), cfg.safe_z
    nz = z + vz * dt
    reasons = []
    if nz <= lo:
        nz = lo
        if vz < 0:
            reasons.append("z low")
    elif nz >= hi:
        nz = hi
        if vz > 0:
            reasons.append("z high")
    return nz, reasons


def follow_speed_ratio(m: Maint, cfg: gp.Config, x: float, y: float, z: float) -> float:
    """1.0 normally; follow_slow_ratio when within follow_edge_slow_mm of either ring's (allowed) edge, or within
    follow_floor_slow_mm of the z floor (Part B item 3: slow down near the limits, never stop abruptly)."""
    b = m.boundary
    if region_distance_to_edge(b.outer_allowed, b.inner_allowed, x, y) < m.follow_edge_slow_mm:
        return m.follow_slow_ratio
    if z - z_low(m) < m.follow_floor_slow_mm:
        return m.follow_slow_ratio
    return 1.0


def start_problem(m: Maint, cfg: gp.Config, pose) -> str:
    """'' when teleop may start from this arm pose, else the exact failing test. Only a pose truly outside fails:
    xy outside the RAW outer ring or inside the RAW keep-out ring by more than XY_TOL_MM, or z outside
    [teleop_z_min_mm, safe_z] by more than Z_TOL_MM."""
    x, y, z = pose[0], pose[1], pose[2]
    b = m.boundary
    if not inside(b.outer_raw, x, y, XY_TOL_MM):
        return (f"arm xy ({x:.1f}, {y:.1f}) is outside the taught maintenance_boundary "
                f"({distance_to_edge(b.outer_raw, x, y):.1f} mm beyond its edge) - press Move to start")
    if _point_in_poly(b.inner_raw, x, y) and distance_to_edge(b.inner_raw, x, y) > XY_TOL_MM:
        return (f"arm xy ({x:.1f}, {y:.1f}) is inside the taught keep-out zone "
                f"({distance_to_edge(b.inner_raw, x, y):.1f} mm beyond its edge) - press Move to start")
    lo, hi = z_low(m), cfg.safe_z
    if z < lo - Z_TOL_MM:
        return f"arm z {z:.1f} is below the teleop z floor {lo:.1f} (tolerance {Z_TOL_MM:g} mm) - press Move to start"
    if z > hi + Z_TOL_MM:
        return f"arm z {z:.1f} is above safe_z = {hi:.1f} (tolerance {Z_TOL_MM:g} mm) - press Move to start"
    return ""


def next_segment(m: Maint, cmd_end: tuple, target: tuple, step_scale: float = 1.0) -> tuple | None:
    """The next MovL end point: from where the arm is already commanded to go (cmd_end), toward the (clamped)
    target. Normally at most step_mm * step_scale; while the target is still further away than step_mm, uses the
    longer long_step_mm instead (Part 3: commit to a bigger, faster segment when there is real ground to cover,
    instead of many tiny ones that each need a fresh accel/decel). step_scale < 1 (follow_speed_ratio) slows the
    follow near a limit without stopping it abruptly - it scales whichever step length was chosen, so the
    near-limit slowdown still applies even on a long segment. None when the target is within min_move_mm of
    cmd_end (nothing to do)."""
    d = math.dist(cmd_end, target)
    if d <= max(m.min_move_mm, 1e-3):
        return None
    base_step = m.long_step_mm if d > m.step_mm else m.step_mm
    k = min(1.0, (base_step * step_scale) / d)
    return tuple(a + (b - a) * k for a, b in zip(cmd_end, target))


# ---------------------------------------------------------------------------------------------------------------
# plans
# ---------------------------------------------------------------------------------------------------------------
START_TOL_MM = 1.0       # "the arm is at the start pose": every axis within this
START_TOL_DEG = 1.0


def at_start(m: Maint, pose) -> bool:
    """True when pose (x, y, z, r) is at maintenance.start_pose (1 mm per axis, 1 deg)."""
    if m.start_pose is None or pose is None:
        return False
    sx, sy, sz, sr = m.start_pose
    return (abs(pose[0] - sx) <= START_TOL_MM and abs(pose[1] - sy) <= START_TOL_MM and abs(pose[2] - sz) <= START_TOL_MM
            and abs((pose[3] - sr + 180.0) % 360.0 - 180.0) <= START_TOL_DEG)


def move_to_start_plan(cfg: gp.Config, m: Maint, cur: tuple) -> gp.Plan:
    """1) lift straight up (MovL, same xy) to safe_z; 2) if that xy is outside the allowed region, MovL at safe_z to
    the nearest point inside it; 3) MovL at safe_z to the start xy (maintenance.start_pose); 4) set the start z and
    r. Without a start pose only 1) and 2). Steps that would not move (< 0.5 mm / 0.5 deg) are left out. The travel
    at safe_z must stay inside the outer ring and outside the keep-out ring (both raw, no margin), else the plan is
    refused."""
    x, y, z, r = cur
    b = m.boundary
    plan = gp.Plan("move to start", start=cur)
    plan.steps.append(gp._setup_step(cfg, m.speed_percent))
    if abs(z - cfg.safe_z) > 0.5:
        plan.steps.append(gp.Step("movl", f"MovL straight to safe z {cfg.safe_z:.1f} at the current xy", (x, y, cfg.safe_z, r)))
    else:
        plan.notes.append(f"z {z:.1f} is already at safe z: no lift")
    if not region_inside(b.outer_allowed, b.inner_allowed, x, y):
        x, y, _ = region_clamp(b.outer_allowed, b.inner_allowed, x, y)
        plan.steps.append(gp.Step("movl", f"MovL at safe z to the nearest point inside the boundary ({x:.1f}, {y:.1f})",
                                  (x, y, cfg.safe_z, r)))
    if m.start_pose is not None:
        sx, sy, sz, sr = m.start_pose
        if math.dist((x, y), (sx, sy)) > 0.5:
            if not region_segment_safe(b.outer_raw, b.inner_raw, x, y, sx, sy):
                raise MaintError(f"the straight path at safe z from ({x:.1f}, {y:.1f}) to the start xy ({sx:.1f}, {sy:.1f}) "
                                 f"leaves the taught maintenance_boundary or crosses the keep-out zone - jog the "
                                 f"arm closer to the start first")
            plan.steps.append(gp.Step("movl", f"MovL at safe z to the start xy ({sx:.1f}, {sy:.1f})", (sx, sy, cfg.safe_z, r)))
        if abs(sz - cfg.safe_z) > 0.5 or abs((sr - r + 180.0) % 360.0 - 180.0) > 0.5:
            plan.steps.append(gp.Step("movl", f"MovL to the start z {sz:.1f} and r {sr:.2f}", (sx, sy, sz, sr)))
    return gp._validate_plan(cfg, plan)
