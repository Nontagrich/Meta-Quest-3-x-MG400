"""Fit the CAD gem tray (Workpiece-Tray, 4 x 3 pockets) onto the taught pick points P1-P9 and write the result to
web/data/mg400_model.json ("user_frame_1_fitted", "station_tray"). Read-only for everything else.

Why the tray moves and not the User frame: base_x / base_y of User frame 1 are not a guess, they were identified from the taught
(pose, joints) pairs (validate_fk.py, 0.02 mm), so the arm always reaches the taught points in the base frame. Re-fitting x / y of the
frame to the CAD tray would move the markers away from where the arm really is. The CAD tray sits ~150 mm away from the taught slots
(station layout != real layout), so the tray module is moved onto the taught points (rigid, same fit math). z is different: the User
frame z (the height of the frame origin above the arm base bottom) cannot be measured from joints (it is degenerate with the tool length),
so it is derived from the CAD vacuum tool: tool.below_wrist - (wrist pivot -> cup tip in the CAD).
Usage:  python DigitalTwin/tools/fit_user_frame.py [--write]
"""
import itertools, json, math, os, sys
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
MODEL = os.path.join(HERE, "..", "web", "data", "mg400_model.json")
CONFIG = os.path.join(HERE, "..", "..", "robot_config.json")

# --- station STEP facts (mm, station frame Y up; measured with probe_tray.js) ---
ROWS_X = [239.0, 281.0, 323.0, 365.0]          # pocket row centres  (x_s), 4 rows
COLS_Z = [31.0, -6.0, -43.0]                   # pocket column centres (z_s), 3 columns
X0, Z0, ARM_Y0 = -135.0, -159.0, 52.0          # MG400 base axis in the station, arm base bottom (station y of arm z = 0)
PLATE_TOP_Y = 182.0                            # 12-pocket plate top surface (station y)
MOTOR_BOTTOM_Y, CUP_TIP_Y = 397.0, 349.0       # J4 motor bottom (mesh 181) and suction cup tip (mesh 196) in the station
MOTOR_BELOW_W0 = 52.69                         # zero pose (MG400-arm.stp): wrist pivot z (p2.z + L1) minus J4_MOTOR_1 bottom z (346)

model = json.load(open(MODEL, encoding="utf-8"))
cfg = json.load(open(CONFIG, encoding="utf-8"))
bx, by = model["base_x"], model["base_y"]
gem_h = model.get("gem", {}).get("height_mm", 10.0)

# --- 1. User frame z from the CAD tool length ---
tool_cad = (MOTOR_BOTTOM_Y + MOTOR_BELOW_W0) - CUP_TIP_Y                     # wrist pivot -> cup tip in the CAD
below_wrist = model["tool"]["below_wrist"]                                   # = tool length + user_frame_z (calibrated sum)
ufz = round(below_wrist - tool_cad, 2)

# --- 2. tray fit: rigid transform of the pocket grid onto the taught slots (base frame, xy) ---
S = {int(k): np.array([v[0] - bx, v[1] - by]) for k, v in cfg["pick_poses"].items()}
P = {(r, c): np.array([COLS_Z[c] - Z0, ROWS_X[r] - X0]) for r in range(4) for c in range(3)}   # station -> base: x = z_s - z0, y = x_s - x0


def kabsch(A, B):
    ca, cb = A.mean(0), B.mean(0)
    U, _, Vt = np.linalg.svd((A - ca).T @ (B - cb))
    d = np.sign(np.linalg.det(Vt.T @ U.T))
    R = Vt.T @ np.diag([1, d]) @ U.T
    return R, cb - R @ ca, d


best = None
for rs in itertools.combinations(range(4), 3):
    for cp in itertools.permutations(range(3)):
        for rp in itertools.permutations(rs):
            for tr in (0, 1):
                A, B, used = [], [], {}
                for n in sorted(S):
                    i, j = (n - 1) // 3, (n - 1) % 3
                    key = (rp[j], cp[i]) if tr else (rp[i], cp[j])
                    A.append(P[key]); B.append(S[n]); used[n] = key
                A, B = np.array(A), np.array(B)
                R, t, d = kabsch(A, B)
                if d < 0:
                    continue
                res = np.linalg.norm(A @ R.T + t - B, axis=1)
                yaw = math.degrees(math.atan2(R[1, 0], R[0, 0]))
                # prefer the smallest residual, then the smallest move of the module
                score = (round(float(math.sqrt((res ** 2).mean())), 2), round(float(np.linalg.norm(t)), 1))
                if abs(yaw) < 45 and (best is None or score < best[0]):
                    best = (score, yaw, t, res, used, R)
(_, yaw, t, res, used, R) = best

# --- 3. plate height: the nozzle (gem top) touches the pocket, gem sits on the plate ---
z_pick_base = cfg["pick_poses"]["1"][2] + ufz
plate_top_target = z_pick_base - gem_h                                      # base frame z of the plate top surface
plate_top_now = PLATE_TOP_Y - ARM_Y0
dz = plate_top_target - plate_top_now

# --- 4. conveyor + gift bag (Example1 layout): the CAD Belt-Conveyor stays at its CAD place (no offset); a narrow tall kraft bag stands on
# the CAD belt at the feeder / arm end, as close as possible to the taught points (opening under `drop`, flap on the lid-push line, bow face
# nearest `bow_place`). app.js computes the same placement from the hello points and `bag.belt_gl_mm`; this section only reports it.
BELT_CAD = {"x_min": 281.0, "x_max": 337.0, "z_min": -394.0, "z_max": 104.0, "top": 94.0}   # CAD belt at its CAD place (three.js / GL mm: x across, z along, y up)
old = model.get("bag", {})
bag = {"size_mm": [50.0, 75.0, 120.0], "color": "#b8956a", "rope_color": "#a98a5f", "handle_mm": 48.0, "fold_mm": 28.0, "snap_at": 0.7,
       "belt_speed_mm_s": old.get("belt_speed_mm_s", 60.0), "overhang_mm": 4.0, "end_margin_mm": 8.0, "align": "bow_face", "close_anim_s": 0.45,
       "_comment": "kraft paper shopping bag like the real one (W = gusset depth across the belt, D = panel width along the belt, H, mm), side gussets, "
                   "twisted rope handles, open top. Magnets inside the top of both wide panels: the bracket head pushes the arm-side panel top "
                   "(above the fold line, fold_mm) in; past snap_at the tops pull together. H is fitted to the bracket head height by tools/fit_user_frame.py; "
                   "stands on the belt (belt_gl_mm); align bow_face: the far (+x) panel is on bow_place x, the drop point stays inside the opening "
                   "(gem half width + 3 mm from the walls); the conveyor carries it to the tower end (z_min) where it stays"}

def gl(pose):                                   # User frame 1 -> three.js GL (mm)
    xb, yb, zb = pose[0] - bx, pose[1] - by, pose[2] + ufz
    return np.array([xb, zb, -yb])

flow = cfg["flow"]
G = {k: gl(flow[k]["pose"]) for k in ("drop", "bow_place", "bow_preplace", "push_ready", "push_end") if k in flow}
# belt under the gem drop: the Belt-Conveyor module is shifted across the belt (GL x = base x) only, so the belt centre is under `drop`
shift = round(float(G["drop"][0] - (BELT_CAD["x_min"] + BELT_CAD["x_max"]) / 2), 2)
BELT = dict(BELT_CAD, x_min=BELT_CAD["x_min"] + shift, x_max=BELT_CAD["x_max"] + shift)
bag["belt_gl_mm"] = BELT
conv = {"note": "Belt-Conveyor moved across the belt only (base frame x, mm) so the belt centre is under the taught drop point; y and height stay at the CAD place",
        "tx": shift, "ty": 0.0, "dz": 0.0}
# bag height: the bracket head (Part1) must catch the arm-side panel top (open top above the head bottom)
# and pass over the closed top (both panel tops meet in the middle, sqrt(F^2 - (W/2)^2) above the fold line) with HEAD_GAP_MM to spare
HEAD_BELOW_CUP_MM, HEAD_GAP_MM = 1.2, 2.0      # head bottom below the cup tip at push_end: measured in the page with the turned bracket (tool_bracket_yaw_deg 230.7; CAD lowest corner 5 mm)
_W, _F = bag["size_mm"][0], bag["fold_mm"]
head_bottom = float(G["push_end"][1] - HEAD_BELOW_CUP_MM); closed_rise = math.sqrt(max(0.0, _F ** 2 - (_W / 2) ** 2))
bag["size_mm"][2] = float(math.floor(head_bottom - HEAD_GAP_MM - closed_rise + _F - BELT["top"]))
W, D, H = bag["size_mm"]; ov = bag["overhang_mm"]
gem_margin = model.get("gem", {}).get("width_mm", 14.0) / 2 + 3.0
arm_face = model.get("bow", {}).get("face") == "arm"
cx = float(G["bow_place"][0] + (W / 2 if arm_face else -W / 2))                        # the bow panel (arm-side or far) on bow_place x, if allowed
cx = float(np.clip(cx, G["drop"][0] - W / 2 + gem_margin, G["drop"][0] + W / 2 - gem_margin))   # the gem still falls into the opening
cx = float(np.clip(cx, BELT["x_min"] + W / 2 - ov, BELT["x_max"] - W / 2 + ov))
cz = float(np.clip(G["drop"][2], BELT["z_min"] + D / 2, BELT["z_max"] - D / 2))
lo, hi = np.array([cx - W / 2, BELT["top"], cz - D / 2]), np.array([cx + W / 2, BELT["top"] + H, cz + D / 2])
q = np.clip(G["bow_place"], lo, hi); q[0] = lo[0] if arm_face else hi[0]; q[1] = min(q[1], hi[1] - _F); bow_gap = float(np.linalg.norm(G["bow_place"] - q))
d = G["drop"]; dq = np.clip(d[[0, 2]], [lo[0] + 3, lo[2] + 3], [hi[0] - 3, hi[2] - 3])
drop_off = float(np.linalg.norm(d[[0, 2]] - dq))
push_dy = float(G["push_end"][1] - hi[1]) if "push_end" in G else float("nan")
run = cz - (BELT["z_min"] + D / 2 + bag["end_margin_mm"])
bag["belt_length_mm"] = round(run, 1)
fit_report = {"bag_centre_gl_mm": [round(cx, 1), round(BELT["top"], 1), round(cz, 1)], "bag_top_y": round(float(hi[1]), 1),
              "bow_place_to_bow_on_panel_mm": round(bow_gap, 1), "bow_place_offset_xyz_mm": [round(float(v), 1) for v in G["bow_place"] - q],
              "drop_to_opening_mm": round(drop_off, 1), "drop_height_over_top_mm": round(float(d[1] - hi[1]), 1),
              "push_line_vs_top_mm": round(push_dy, 1), "bracket_head_below_open_top_mm": round(float(hi[1] - head_bottom), 1), "bracket_head_over_closed_top_mm": round(float(head_bottom - (hi[1] - _F + closed_rise)), 1), "conveyor_run_mm": round(run, 1)}
bag["fit_report"] = fit_report

out = {
    "bag": bag, "station_conveyor": conv,
    "user_frame_1_fitted": {"x": round(-bx, 2), "y": round(-by, 2), "z": ufz, "yaw_deg": 0.0,
                            "note": "User frame 1 origin in the robot base frame (mm). x, y: identified from the taught pose/joint pairs (0.02 mm, "
                                    "validate_fk.py). z: not measurable from joints; = tool.below_wrist - CAD tool length (wrist pivot to suction cup tip)."},
    "user_frame_1_measured": {},
    "station_tray": {"note": "rigid move of the CAD Workpiece-Tray module onto the taught slots P1-P9 (base frame, mm / deg); written by tools/fit_user_frame.py",
                     "yaw_deg": round(yaw, 3), "tx": round(float(t[0]), 2), "ty": round(float(t[1]), 2), "dz": round(dz, 2),
                     "pockets_used": {str(n): f"R{k[0] + 1}C{k[1] + 1}" for n, k in used.items()},
                     "residual_mm": {str(n): round(float(r), 2) for n, r in zip(sorted(S), res)}},
    "gem": model.get("gem", {"height_mm": 10.0, "width_mm": 14.0}),
    "bow": model.get("bow", {"size_mm": [30.0, 22.0, 8.0], "color": "#6b3f22", "face": "nearest", "_comment": "brown ribbon bow (W x H x D mm); snapped onto the bag face nearest bow_place (face: arm = the arm-side panel)"}),
}
print("User frame 1 (derived): x %.2f y %.2f z %.2f yaw 0  | CAD tool (wrist pivot -> cup tip) %.2f mm, old tool %.2f mm -> difference %.2f mm"
      % (-bx, -by, ufz, tool_cad, below_wrist - model["user_frame_z"], (below_wrist - model["user_frame_z"]) - tool_cad))
print("Tray module move: tx %.2f ty %.2f yaw %.2f deg dz %.2f mm; residual per slot (mm): %s  rms %.2f max %.2f"
      % (t[0], t[1], yaw, dz, {n: round(float(r), 1) for n, r in zip(sorted(S), res)}, math.sqrt((res ** 2).mean()), res.max()))
print("pockets:", out["station_tray"]["pockets_used"])
print("conveyor:", conv["note"]); print("bag fit (GL mm):", fit_report)
if "--write" in sys.argv:
    model["user_frame_z"] = ufz
    model.update(out)
    json.dump(model, open(MODEL, "w", encoding="utf-8"), indent=2, ensure_ascii=False)
    print("written", MODEL)
