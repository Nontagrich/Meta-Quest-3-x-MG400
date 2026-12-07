"""boundary_plot.py - draws the maintenance boundary (two rings + margins + allowed area) to boundary.png.

Run:  python boundary_plot.py [robot_config.json] [out.png]

Shows: the taught outer/inner points (labelled), the curve through them (spline or polygon), the margin-adjusted
curves, the allowed region shaded, the robot base at (0, 0), maintenance.start_pose, the 9 gem pick poses and the
drop pose. Pure plotting - does not move the robot, does not need one connected.
"""
from __future__ import annotations

import sys

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
from matplotlib.patches import Polygon as MplPolygon
from matplotlib.path import Path as MplPath

import gem_picker as gp
import maintenance as mt


def _xy(poly):
    xs = [p[0] for p in poly] + [poly[0][0]]
    ys = [p[1] for p in poly] + [poly[0][1]]
    return xs, ys


def plot(cfg: gp.Config, m: mt.Maint, out_path: str) -> None:
    b = m.boundary
    fig, ax = plt.subplots(figsize=(10, 10))

    # allowed region shaded: outer_allowed minus inner_allowed, via a compound matplotlib Path (even-odd fill)
    outer_verts = list(b.outer_allowed) + [b.outer_allowed[0]]
    inner_verts = list(b.inner_allowed) + [b.inner_allowed[0]]
    codes_outer = [MplPath.MOVETO] + [MplPath.LINETO] * (len(outer_verts) - 2) + [MplPath.CLOSEPOLY]
    codes_inner = [MplPath.MOVETO] + [MplPath.LINETO] * (len(inner_verts) - 2) + [MplPath.CLOSEPOLY]
    path = MplPath(outer_verts + inner_verts, codes_outer + codes_inner)
    ax.add_patch(MplPatchFromPath(path, facecolor="#8fd98f", edgecolor="none", alpha=0.4, zorder=1))

    def draw(poly, style, label):
        xs, ys = _xy(poly)
        ax.plot(xs, ys, style, label=label, linewidth=1.6)

    draw(b.outer_raw, "b-", f"outer curve ({b.curve_type}, raw)")
    draw(b.outer_allowed, "b--", f"outer allowed (shrunk {b.outer_margin_mm:g} mm)")
    draw(b.inner_raw, "r-", f"inner curve ({b.curve_type}, raw, keep-out)")
    draw(b.inner_allowed, "r--", f"inner allowed (grown {b.inner_margin_mm:g} mm)")

    ox, oy = zip(*b.outer_points)
    ax.plot(ox, oy, "bo", markersize=6, zorder=3)
    for i, (x, y) in enumerate(b.outer_points):
        ax.annotate(f"O{i + 1}", (x, y), textcoords="offset points", xytext=(5, 5), fontsize=8, color="b")
    ix, iy = zip(*b.inner_points)
    ax.plot(ix, iy, "rs", markersize=6, zorder=3)
    for i, (x, y) in enumerate(b.inner_points):
        ax.annotate(f"I{i + 1}", (x, y), textcoords="offset points", xytext=(5, 5), fontsize=8, color="r")

    ax.plot(0, 0, "k^", markersize=12, zorder=4)
    ax.annotate("robot base", (0, 0), textcoords="offset points", xytext=(8, 8), fontsize=9, fontweight="bold")

    if m.start_pose is not None:
        sx, sy = m.start_pose[0], m.start_pose[1]
        ax.plot(sx, sy, "g*", markersize=16, zorder=4)
        ax.annotate("start pose", (sx, sy), textcoords="offset points", xytext=(8, -12), fontsize=9, color="g")

    for num, pose in sorted(cfg.picks.items()):
        x, y = pose[0], pose[1]
        ax.plot(x, y, "m.", markersize=10, zorder=4)
        ax.annotate(f"pick {num}", (x, y), textcoords="offset points", xytext=(5, -10), fontsize=7, color="m")
    dx, dy = cfg.drop[0], cfg.drop[1]
    ax.plot(dx, dy, "c.", markersize=10, zorder=4)
    ax.annotate("drop", (dx, dy), textcoords="offset points", xytext=(5, -10), fontsize=7, color="c")

    ax.set_aspect("equal", adjustable="box")
    ax.set_xlabel("x (mm, User Frame 1)")
    ax.set_ylabel("y (mm, User Frame 1)")
    ax.set_title("Maintenance boundary: allowed region shaded (inside outer, outside keep-out)")
    ax.legend(loc="upper left", fontsize=8)
    ax.grid(True, linewidth=0.3, alpha=0.5)
    fig.tight_layout()
    fig.savefig(out_path, dpi=150)
    print(f"wrote {out_path}")


def MplPatchFromPath(path, **kwargs):
    from matplotlib.patches import PathPatch
    return PathPatch(path, **kwargs)


def main() -> int:
    config_path = sys.argv[1] if len(sys.argv) > 1 else "robot_config.json"
    out_path = sys.argv[2] if len(sys.argv) > 2 else "boundary.png"
    cfg = gp.load_config(config_path)
    m = mt.load(config_path, cfg)
    plot(cfg, m, out_path)
    for line in mt.boundary_report(m, cfg):
        print(line)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
