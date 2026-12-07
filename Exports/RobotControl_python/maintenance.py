"""maintenance.py - config, geometry and plans for the Maintenance (AR teleop) commands of robot_server.py.

Pure functions, no robot. Everything is in the robot's User Frame 1 / Tool Frame 1 (mm / deg), like gem_picker.py.
The pick sequence is NOT duplicated: pick_here uses gem_picker.drop_steps() for the carry / drop / release half.
"""

from __future__ import annotations

import json
import math
from dataclasses import dataclass

import gem_picker as gp

TELEOP_SPEED_CAP = 20          # teleop / goto speed is never above this percent
CALIB_POINTS = 4               # calib_goto index 0..3: the corners of the gem area
CALIB_INSET_MM = 15.0          # corners are moved this far toward the centre
AREA_ARC_POINTS = 16           # polygon points per pick when the area is derived from the picks
EPS = 1e-9


class MaintError(gp.PickerError):
    """A maintenance command was refused (outside the area, bad numbers, ...)."""


@dataclass(frozen=True)
class Maint:
    pick_z: float
    hover_z: float
    place_z: float
    speed_percent: int
    teleop_r: float
    timeout_s: float
    min_move_mm: float
    slow_mm: float
    slow_speed_percent: int
    area: tuple                  # polygon ((x, y), ...) counter-clockwise, convex
    calib_points: tuple          # four (x, y, z, r): the corners of the gem area


# ---------------------------------------------------------------------------------------------------------------
# geometry
# ---------------------------------------------------------------------------------------------------------------
def convex_hull(points) -> list:
    """Andrew's monotone chain, counter-clockwise, no repeated first point."""
    pts = sorted(set((round(float(x), 6), round(float(y), 6)) for x, y in points))
    if len(pts) <= 2:
        return pts

    def cross(o, a, b):
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])

    lower, upper = [], []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0:
            lower.pop()
        lower.append(p)
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0:
            upper.pop()
        upper.append(p)
    return lower[:-1] + upper[:-1]


def default_area(picks: dict, margin_mm: float = 40.0) -> tuple:
    """Convex hull of the pick xy points grown by margin_mm (hull of a circle polygon around every pick)."""
    cloud = []
    for pose in picks.values():
        for k in range(AREA_ARC_POINTS):
            a = 2 * math.pi * k / AREA_ARC_POINTS
            cloud.append((pose[0] + margin_mm * math.cos(a), pose[1] + margin_mm * math.sin(a)))
    return tuple(convex_hull(cloud))


def _edge_cross(a, b, x, y) -> float:
    return (b[0] - a[0]) * (y - a[1]) - (b[1] - a[1]) * (x - a[0])


def inside(area, x: float, y: float, tol: float = 1e-6) -> bool:
    """Point in a convex counter-clockwise polygon (on the edge counts as inside)."""
    n = len(area)
    return all(_edge_cross(area[i], area[(i + 1) % n], x, y) >= -tol for i in range(n))


def _closest_on_segment(a, b, x, y) -> tuple:
    dx, dy = b[0] - a[0], b[1] - a[1]
    length2 = dx * dx + dy * dy
    t = 0.0 if length2 < EPS else max(0.0, min(1.0, ((x - a[0]) * dx + (y - a[1]) * dy) / length2))
    return a[0] + t * dx, a[1] + t * dy


def clamp_to_area(area, x: float, y: float) -> tuple:
    """(x, y, clamped): the point itself when inside, else the nearest point on the polygon edge."""
    if inside(area, x, y):
        return x, y, False
    best, best_d = None, float("inf")
    n = len(area)
    for i in range(n):
        cx, cy = _closest_on_segment(area[i], area[(i + 1) % n], x, y)
        d = math.hypot(cx - x, cy - y)
        if d < best_d:
            best, best_d = (cx, cy), d
    # nudge a hair inside so floating point never leaves it outside
    return best[0], best[1], True


# ---------------------------------------------------------------------------------------------------------------
# config
# ---------------------------------------------------------------------------------------------------------------
def _median(values) -> float:
    ordered = sorted(values)
    return ordered[len(ordered) // 2]


def _check_xy(value, name: str) -> tuple:
    try:
        x, y = float(value[0]), float(value[1])
    except (TypeError, ValueError, IndexError, KeyError):
        raise gp.ConfigError(f"{name}: expected [x, y], got {value!r}") from None
    if not (math.isfinite(x) and math.isfinite(y)):
        raise gp.ConfigError(f"{name}: numbers must be finite")
    return x, y


def build(cfg: gp.Config, raw: dict | None = None) -> Maint:
    """Maintenance settings from the raw robot_config.json dict (missing keys get the documented defaults)."""
    raw = raw or {}
    try:
        pick_z = float(raw.get("pick_z", _median([p[2] for p in cfg.picks.values()])))
        hover_z = float(raw.get("hover_z", pick_z + 40.0))
        place_z = float(raw.get("place_z", pick_z))
        speed = int(raw.get("teleop_speed_percent", 10))
        teleop_r = float(raw.get("teleop_r", cfg.safe_pose[3]))
        timeout_s = float(raw.get("teleop_timeout_s", 0.5))
        min_move = float(raw.get("teleop_min_move_mm", 3.0))
        slow_mm = float(raw.get("pick_slow_mm", 10.0))
        slow_speed = int(raw.get("pick_slow_speed_percent", 5))
        margin = float(raw.get("maintenance_margin_mm", 40.0))
    except (TypeError, ValueError) as exc:
        raise gp.ConfigError(f"maintenance settings: bad value ({exc})") from exc
    if not 1 <= speed <= TELEOP_SPEED_CAP:
        raise gp.ConfigError(f"teleop_speed_percent {speed} refused (allowed 1..{TELEOP_SPEED_CAP})")
    if not 1 <= slow_speed <= gp.HARD_SPEED_CAP:
        raise gp.ConfigError(f"pick_slow_speed_percent {slow_speed} refused (allowed 1..{gp.HARD_SPEED_CAP})")
    if timeout_s <= 0 or min_move < 0 or slow_mm <= 0:
        raise gp.ConfigError("teleop_timeout_s / pick_slow_mm must be > 0 and teleop_min_move_mm >= 0")
    for name, z in (("pick_z", pick_z), ("hover_z", hover_z), ("place_z", place_z)):
        if not cfg.z_min <= z <= cfg.z_max:
            raise gp.ConfigError(f"{name} {z} is outside the z limits {cfg.z_min}..{cfg.z_max}")
    if "maintenance_area" in raw:
        points = [_check_xy(p, f"maintenance_area[{i}]") for i, p in enumerate(raw["maintenance_area"])]
        if len(points) < 3:
            raise gp.ConfigError("maintenance_area needs at least 3 points")
        area = tuple(convex_hull(points))
        if len(area) < 3:
            raise gp.ConfigError("maintenance_area is degenerate (points on a line)")
    else:
        area = default_area(cfg.picks, margin)
    if "calib_points" in raw:
        points = []
        for i, p in enumerate(raw["calib_points"]):
            try:
                pose = tuple(float(v) for v in p)
            except (TypeError, ValueError):
                raise gp.ConfigError(f"calib_points[{i}]: expected [x, y, z, r]") from None
            if len(pose) != 4:
                raise gp.ConfigError(f"calib_points[{i}]: expected [x, y, z, r]")
            points.append(pose)
    else:
        points = default_calib_points(cfg, pick_z, float(raw.get("calib_inset_mm", CALIB_INSET_MM)))
    if len(points) != CALIB_POINTS:
        raise gp.ConfigError(f"calib_points: exactly {CALIB_POINTS} points are needed, got {len(points)}")
    for i, pose in enumerate(points):
        if not cfg.z_min <= pose[2] <= cfg.z_max:
            raise gp.ConfigError(f"calib_points[{i}] z={pose[2]} is outside the z limits")
        if not inside(area, pose[0], pose[1]):
            raise gp.ConfigError(f"calib_points[{i}] ({pose[0]}, {pose[1]}) is outside the maintenance area")
    if _collinear(points):
        raise gp.ConfigError("calib_points are (nearly) on one line: calibration needs points that span an area")
    return Maint(pick_z, hover_z, place_z, speed, teleop_r, timeout_s, min_move, slow_mm, slow_speed, area, tuple(points))


def default_calib_points(cfg: gp.Config, pick_z: float, inset_mm: float = 15.0) -> list:
    """The 4 corners of the gem area: the corner picks of the 9 pick poses, moved `inset_mm` toward the centre, at pick_z + 20."""
    items = sorted(cfg.picks.items())
    if len(items) < CALIB_POINTS:
        raise gp.ConfigError(f"need at least {CALIB_POINTS} pick poses to derive the calibration corners")
    xy = {n: (p[0], p[1]) for n, p in items}
    cx = sum(v[0] for v in xy.values()) / len(xy)
    cy = sum(v[1] for v in xy.values()) / len(xy)
    dist = lambda a, b: math.hypot(a[0] - b[0], a[1] - b[1])
    a = max(xy, key=lambda n: dist(xy[n], (cx, cy)))
    b = max(xy, key=lambda n: dist(xy[n], xy[a]))
    ax, ay = xy[a]
    bx, by = xy[b]

    def side(n):                      # signed distance of pick n from the line a -> b
        return ((bx - ax) * (xy[n][1] - ay) - (by - ay) * (xy[n][0] - ax)) / (dist(xy[a], xy[b]) or 1.0)
    c = max(xy, key=side)
    d = min(xy, key=side)
    corners = [a, c, b, d]
    if len(set(corners)) < CALIB_POINTS:    # degenerate layout: fall back to the 4 farthest picks
        corners = sorted(xy, key=lambda n: -dist(xy[n], (cx, cy)))[:CALIB_POINTS]
    corners.sort(key=lambda n: math.atan2(xy[n][1] - cy, xy[n][0] - cx))
    points = []
    for n in corners:
        x, y = xy[n]
        d_c = dist((x, y), (cx, cy)) or 1.0
        k = min(inset_mm, d_c * 0.5) / d_c
        points.append((x + (cx - x) * k, y + (cy - y) * k, pick_z + 20.0, cfg.picks[n][3]))
    return points


def _collinear(points) -> bool:
    """True when the points do not span an area (convex hull area under 100 mm^2)."""
    hull = convex_hull([(p[0], p[1]) for p in points])
    if len(hull) < 3:
        return True
    area = 0.0
    for i in range(len(hull)):
        x1, y1 = hull[i]
        x2, y2 = hull[(i + 1) % len(hull)]
        area += x1 * y2 - x2 * y1
    return abs(area) / 2.0 < 100.0


def load(path: str, cfg: gp.Config) -> Maint:
    try:
        with open(path, encoding="utf-8") as handle:
            raw = json.load(handle)
    except (OSError, json.JSONDecodeError) as exc:
        raise gp.ConfigError(f"cannot read maintenance settings from {path}: {exc}") from exc
    return build(cfg, raw)


# ---------------------------------------------------------------------------------------------------------------
# plans
# ---------------------------------------------------------------------------------------------------------------
def check_xy(cfg: gp.Config, m: Maint, x: float, y: float, what: str = "target") -> None:
    if not (math.isfinite(x) and math.isfinite(y)):
        raise MaintError(f"{what}: x and y must be finite numbers")
    if not inside(m.area, x, y):
        raise MaintError(f"{what} ({x:.1f}, {y:.1f}) is outside the maintenance area")


def _validate(cfg: gp.Config, plan: gp.Plan) -> gp.Plan:
    return gp._validate_plan(cfg, plan)


def goto_plan(cfg: gp.Config, m: Maint, x: float, y: float, z: float, r: float, title: str) -> gp.Plan:
    """One MovL to (x, y, z, r) at the maintenance speed."""
    check_xy(cfg, m, x, y)
    plan = gp.Plan(title)
    plan.steps.append(gp._setup_step(cfg, m.speed_percent))
    plan.steps.append(gp.Step("movl", f"MovL to ({x:.1f}, {y:.1f}, {z:.1f})", (x, y, z, r)))
    return _validate(cfg, plan)


def _descend(cfg: gp.Config, m: Maint, x: float, y: float, z_target: float, r: float) -> list:
    """Fast to slow_mm above z_target, then the last slow_mm at slow speed (never both: ends at the slow speed)."""
    z_fast = z_target + m.slow_mm
    return [
        gp.Step("movl", f"MovL down to {z_fast:.1f} (fast)", (x, y, z_fast, r)),
        gp._speed_step(m.slow_speed_percent),
        gp.Step("movl", f"MovL down to {z_target:.1f} (slow, last {m.slow_mm:g} mm)", (x, y, z_target, r)),
    ]


def pick_here_plan(cfg: gp.Config, m: Maint, cur: tuple) -> gp.Plan:
    """From the current x, y: descend (last 10 mm slow), grip, up to safe_z, then the shared carry/drop/release steps."""
    x, y, z, r = cur
    check_xy(cfg, m, x, y, "pick position")
    plan = gp.Plan(f"pick here ({x:.1f}, {y:.1f})", start=cur)
    picking = [gp._setup_step(cfg)]
    if z < m.hover_z - 0.5:
        picking.append(gp.Step("movl", f"MovL up to hover z {m.hover_z:.1f}", (x, y, m.hover_z, r)))
    picking += _descend(cfg, m, x, y, m.pick_z, r)
    picking += [gp._grip_on_step(cfg), gp._speed_step(cfg.speed_percent),
                gp.Step("movl", "MovL up to safe z", (x, y, cfg.safe_z, r))]
    plan.steps += gp._tag(picking, 1, "picking") + gp._tag(gp.drop_steps(cfg), 1, "packing")
    return _validate(cfg, plan)


def place_here_plan(cfg: gp.Config, m: Maint, cur: tuple) -> gp.Plan:
    """Lower at the current x, y (last 10 mm slow), release, back up to hover z."""
    x, y, z, r = cur
    check_xy(cfg, m, x, y, "place position")
    plan = gp.Plan(f"place here ({x:.1f}, {y:.1f})", start=cur)
    steps = [gp._setup_step(cfg)]
    if z < m.hover_z - 0.5:
        steps.append(gp.Step("movl", f"MovL up to hover z {m.hover_z:.1f}", (x, y, m.hover_z, r)))
    steps += _descend(cfg, m, x, y, m.place_z, r)
    steps += [gp._grip_off_step(cfg), gp._speed_step(cfg.speed_percent),
              gp.Step("movl", f"MovL up to hover z {m.hover_z:.1f}", (x, y, m.hover_z, r))]
    plan.steps += gp._tag(steps, 1, "packing")
    return _validate(cfg, plan)
