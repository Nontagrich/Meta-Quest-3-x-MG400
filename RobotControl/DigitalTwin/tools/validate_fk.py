"""Validate the Digital Twin forward kinematics against the taught (x, y, z, r) / (J1..J4) pairs of robot_config.json.

Read-only: nothing is written. Prints the error per pose for
  (1) the CAD link lengths (rear arm 174.0, forearm 174.5 mm, measured from the CAD holes) with only the User-frame
      offset (x, y) and the tool offset (rho, below the wrist) fitted, and
  (2) the model in web/data/mg400_model.json (lengths trimmed within 0.6 mm of the CAD, same four offsets).
Pass criterion: every pose below 5 mm.   Usage:  python DigitalTwin/tools/validate_fk.py
"""
import json, math, os, sys
import numpy as np
from scipy.optimize import least_squares

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, ROOT)
import twin_kinematics as tk

cfg = json.load(open(os.path.join(ROOT, "robot_config.json"), encoding="utf-8"))["flow"]
POINTS = [(k, v["pose"], v["joints"]) for k, v in cfg.items() if isinstance(v, dict) and "pose" in v]


def fk(j, p):
    a, b, th = math.radians(j[1]), math.radians(j[2]), math.radians(j[0])
    rho = p["p2"] + p["L1"] * math.sin(a) + p["L2"] * math.cos(b) + p["orho"]
    z = p["z2"] + p["L1"] * math.cos(a) - p["L2"] * math.sin(b) + p["oz"]
    return np.array([p["bx"] + rho * math.cos(th), p["by"] + rho * math.sin(th), z])


def fit(base, free):
    def res(v):
        p = dict(base, **dict(zip(free, v)))
        return np.concatenate([fk(j, p) - np.array(pose[:3]) for _, pose, j in POINTS])
    s = least_squares(res, [base[n] for n in free])
    return dict(base, **dict(zip(free, s.x)))


base = dict(p2=38.5, z2=224.5, L1=174.0, L2=174.5, orho=65.0, oz=-228.0, bx=-352.69, by=3.77)
cad = fit(base, ["bx", "by", "orho", "oz"])
print("(1) CAD lengths L1=174.0 L2=174.5, fitted offsets: user frame (%.2f, %.2f) tool rho %.2f below wrist %.2f" % (cad["bx"], cad["by"], cad["orho"], -cad["oz"]))
print("%-14s %10s %10s %14s" % ("pose", "CAD only", "model", "model joints"))
worst_cad = worst_model = 0.0
for name, pose, joints in POINTS:
    e1 = float(np.linalg.norm(fk(joints, cad) - np.array(pose[:3])))
    f = tk.forward(joints)
    e2 = math.dist(f[:3], pose[:3])
    ik = tk.inverse(pose)
    dj = max(abs(a - b) for a, b in zip(ik, joints)) if ik else float("nan")
    worst_cad, worst_model = max(worst_cad, e1), max(worst_model, e2)
    print("%-14s %7.2f mm %7.3f mm   r err %.3f deg, IK joint diff %.3f deg" % (name, e1, e2, abs(f[3] - pose[3]), dj))
print("worst: CAD-only %.2f mm, model %.3f mm  (limit 5 mm)  ->  %s" % (worst_cad, worst_model, "PASS" if worst_cad < 5 and worst_model < 5 else "FAIL"))
sys.exit(0 if worst_cad < 5 and worst_model < 5 else 1)
