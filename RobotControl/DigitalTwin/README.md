# MG400 Digital Twin (read-only web page)

Shows the arm, the gem tray, the bow, and the order progress live. It only LISTENS to the robot server's read-only state
stream (`ws://localhost:8765`); it never connects to the MG400 and has no control buttons (the only buttons change the camera
or clear the trail).

## Run
```
python DigitalTwin/serve.py            # http://localhost:8080  (--port, --host 0.0.0.0 for another PC)
python robot_server.py --sim --host 127.0.0.1 --port 5016     # a robot server to watch (the page connects to 8765 by default)
```
Open `http://localhost:8080`. Other stream address: `?ws=ws://host:port` or `?wsport=8766`. No robot server at all: `?demo=1`
plays a scripted motion. Everything is served from `DigitalTwin/web` and works offline (three.js 0.170.0 is vendored).
When the stream drops or stops for 3 s the scene and the panel are greyed out with the last state and the page reconnects by itself.

## What is on screen
Gem names and colours match the Unity storefront. `gem.catalog` in `web/data/mg400_model.json` is copied from `Assets/_Project/Prefabs/ShowcaseCabinet.prefab` (Slot_0..8 = P1..P9) and its GemData assets: P1 Ruby Round, P2 Sapphire Round, P3 Amethyst Round, P4 Tsavorite Emerald, P5 Diamond Emerald, P6 Morganite Emerald, P7 Peridot Round, P8 Sapphire Emerald, P9 Citrine Round. Update it there if the store changes. The names appear in the tray cards, the hover tip (with the store price in THB), the step line and the event log.

Layout: a control-room dashboard over a full-screen 3D view.
- Header: title, connection, date and clock, and the theme switch (Dark / Light / Shrine). The choice is saved in the browser (localStorage `twinTheme`), and the page opens dark the first time.
  - Dark: navy scene with a glowing blue floor grid and fog.
  - Light: pale scene with a soft grid.
  - Shrine: a crimson horror-poster look. A blood-red moon hangs behind the station, which stands on dark water with slow ripple rings. Red key light with a cool blue fill, red-black fog. The panels are near-black crimson glass with red glow, Mincho serif titles (system fonts, nothing downloaded), film grain and a vignette over the 3D view.
  - The scene colours, lights, floor and moon per theme are in `THEMES` in `app.js`; the page colours are CSS variables in `style.css` (`body.lightbg`, `body.shrine`).
- KPI strip at the top centre: gems in the tray, stock value (sum of the store prices of the gems still present, THB), order progress in % and the TCP speed.
- Left column: Current order (order id, step with a progress bar, step label, queue, bow), Robot (mode, alarm, flags, lights for conveyor and suction valve) and Motion (TCP speed sparkline for the last 10 s, joints and TCP).
- Right column: Gem tray (3 x 3 grid in the real tray layout) and Events. Each tray card shows the slot, a picture of the gem, its name and its state. The picture is a top view of the cut (round brilliant or emerald step cut) in the store colour, drawn as SVG by `gemSvg()` in `app.js`, because the Unity project has no gem icon images. A picked gem turns grey.
- Bottom bar: view buttons, show toggles and the legend.
Below 1000 px wide the KPI strip hides; below 760 px the panels stack under the 3D view.

Arm (10 CAD links + a simple suction tool), TCP trail (last 10 s), gem slots P1-P9 (gems 21 x 15 mm) (present / blinking picking / empty picked /
red failed), bow supply and bag place markers, gem drop box and lid push line (all from the taught points in the `hello`),
and a panel with connection, robot mode and alarm, order / step / queue, joints and TCP, conveyor and suction, tray grid, bow
state (and whether this order skips the bow) and an event log. The Training Station (`web/models/station.glb`, from `Dobot-MG400/Training-Station/MG400-Training-Station.step`: table frame,
conveyor, tray frame, pump box, cover, vision stand, operator buttons, signal tower, tool case) is approximate scenery behind a
"Show station" checkbox. The belt scrolls while DO2 is ON, the signal tower follows the robot (green idle / done, yellow order
running, red alarm / E-STOP / failed, all off when offline) and the cover is drawn at 14 % opacity. The taught markers are the
truth: the station is placed by the arm base only and the markers are never moved to match the CAD. Hover a gem to see its slot.

## Files
* `web/` page (`index.html`, `app.js`, `kin.js`, `style.css`), `web/models/*.glb` links, `web/data/mg400_model.json` kinematic
  parameters, `web/vendor/` three.js (MIT, see LICENSE.three.txt).
* `../twin_kinematics.py` the same kinematics in Python (used by `robot_server.py --sim`).
* `tools/convert_cad.js` STEP -> GLB (needs `npm install` in `tools/`: occt-import-js 0.0.23 and three 0.170.0, pinned);
  `node tools/convert_cad.js ../Dobot-MG400/MG400-arm.stp web/models` (reads the CAD only).
* `tools/convert_station.js` STEP -> `web/models/station.glb` (arm, tool and demo workpieces removed, merged per material, about 3.4k triangles).
* `tools/validate_fk.py` forward kinematics vs the taught poses (per-pose error table).
* `demo_orders.py` sends an order like Unity (`python DigitalTwin/demo_orders.py 5 --port 5016`).

## Model notes
Zero pose (CAD): rear arm vertical, forearm horizontal. J1 turns the arm, J2 tilts the rear arm, J3 is the absolute pitch of the
forearm (parallel links), the wrist stays vertical, J4 spins the tool. Link lengths 174.19 / 175.06 mm (CAD 174.0 / 174.5), User
frame 1 = base translated by (-352.68, 3.56), tool 71 mm out and 227.8 mm below the wrist pivot. The CAD has no end effector, so
the flange, vacuum tool and bracket now come from the station STEP (see below). `user_frame_z` is derived from the CAD tool length (see "User frame 1 and the gem tray").

## Station alignment
Station STEP (Y up) -> robot base frame: x = z_s + 159, y = x_s + 135, z = y_s - 48 (mm), yaw 0, i.e. the station's MG400 base axis
(x_s -135, z_s -159, base bottom y_s 48) is the animated arm's base axis and J1 = 0 points along +z_s. Taught points sit on the CAD
conveyor (drop, lid push, bag), which confirms the yaw. The CAD gem tray frame is about 147 mm from the taught slots P1-P9 and the Bag
point is 31 mm beyond the belt edge, so the station is only a visual guide.

## Station model and look (station.glb v2)
Diagnosis of `MG400-Training-Station.step`: 203 solids in 33 module groups; the STEP stores no per-solid colours (every solid has the
same default colour), so colours are assigned by module and solid name from Station.png (rules table in `tools/convert_station.js`,
names read by `tools/step_solids.py`). Arm solids (meshes 172-186), the vacuum tool (187-196), Part1 and the flange are removed; the
white plinth under the arm stays. No other solid is dropped; solids are merged only when module and colour are equal. Result: about
52 primitives, 6.8k triangles after 0.1 mm-level cleanup. Rebuild: `node tools/convert_station.js <step> web/models/station.glb 0.1`.

Page controls: toggles "Show station", "Show taught markers", "Show labels", "CAD edges" (black feature lines) and "Light background";
camera preset "Station view" (same angle as Station.png, fov 30). The cover is glass (opacity 0.25, no depth write, drawn after the
opaque parts) so the workpieces inside are visible. Lighting: hemisphere + one shadow-casting directional light (PCF soft shadows).
Still different from Station.png: the CAD gem tray is not at the taught slots, no SolidWorks-style ambient occlusion, edges are a
simple crease-angle outline, and the arm's own base mesh is hidden in favour of the station plinth.

## User frame 1 and the gem tray
- The 12-pocket Workpiece-Tray of the CAD is the gem tray. The 9 CAD workpieces are removed; the page draws our 9 gems (round / emerald cut, store colours from `RobotControl/README.md`, `gem` block of `mg400_model.json`) at the taught P1-P9, hidden when picked, blinking when picking, red when failed.
- `tools/fit_user_frame.py [--write]` fits it. x / y of User frame 1 are not a guess: they come from the taught pose / joint pairs (0.02 mm, `validate_fk.py`), so the markers always sit where the arm really goes. Re-fitting them to the CAD tray would detach the markers from the arm (the CAD tray is ~150 mm from the taught slots). So the **tray module is moved onto the taught points** (rigid, yaw -0.53 deg, tx 43.70 / ty -116.71 mm in the base frame; pockets R1-R3 x C1-C3 used, rms residual 2.7 mm, worst 4.0 mm at P9) and lowered 33 mm so the gem top (10 mm gem on the plate) is at the taught pick z. The values are in `station_tray`; `convert_station.js` applies them.
- z of the User frame (height of its origin above the arm base bottom) cannot be measured from joints (it adds up with the tool length: `below_wrist` 227.81 mm). It is now `tool.below_wrist` minus the CAD tool length (wrist pivot to cup tip 100.69 mm) = **127.12 mm** (was a guess of 40). Stored as `user_frame_1_fitted` {x 352.68, y -3.56, z 127.12, yaw 0}.
- `user_frame_1_measured` (empty): fill `{"x":..,"y":..,"z":..}` (User frame 1 origin in the base frame, from DobotStudio) and it overrides the fitted values in the page and in `twin_kinematics.py` (yaw is not supported).
- Bow block (`bow_block` in the model: size 40 x 30 x 20 mm, colour, bow height) sits at the bow point, follows the tool from the suction at the bow point, stays on the bag once it is pressed on (the taught flow keeps holding, then releases the empty cup back at the bow point), returns to the supply on a tray reset; `bow_step: skipped` leaves it where it is.
- End effector: vacuum tool, wrist adapter, end flange and the black bracket (`Part1`) are extracted from the station STEP with their exact CAD placement relative to the J4 flange and written to `models/j4_tool.glb` (`node tools/convert_station.js <step> web/models/station.glb 0.1 web/models/j4_tool.glb`); they rotate with J4. The orange placeholder is gone. Assumption: the CAD arm pose has J4 = 0 for the bracket direction.

## Kraft gift bag, brown bow, magnet close and conveyor run
- Conveyor: the CAD Belt-Conveyor is moved across the belt only (`station_conveyor` tx = 39.8 mm, ty = dz = 0), so the belt centre is under the taught `drop` point (GL x 320.8..376.8, z -394..104, top y 94 mm). It clears the Vision-Stand pole by about 5 mm. The Operator-Buttons module (button box) is removed from `station.glb` (rule in `convert_station.js`), so nothing else is in the way.
- `bag` block in mg400_model.json (written by `tools/fit_user_frame.py --write`): a kraft paper shopping bag like the real one. It has two wide panels, side gussets, twisted rope handles, a serrated open top and bottom fold lines. Size: 50 W (gusset depth, across the belt) x 75 D (panel width, along the belt) x 122 H mm. Other keys: `fold_mm` 28, `handle_mm` 48, `snap_at` 0.7, `close_anim_s` 0.45, `belt_gl_mm`, `overhang_mm` 4, `end_margin_mm` 8.
- `align: bow_face` moves the bag across the belt so that the bow panel (`bow.face`: arm-side or far) is as close to the taught `bow_place` x as the drop point allows. The drop point stays inside the opening, at least half a gem width + 3 mm from the walls, and the bag stays on the belt (4 mm overhang). With the arm-side panel, the bag centre is at x 355.8 and the panel is at 330.8.
- Magnet close: in the real bag, magnets sit inside the top of both wide panels. During `lid push` the bracket head pushes the upper 28 mm of the arm-side panel (above the fold line) toward the far panel. This is contact, not a timer: the bracket mesh is posed at the reported joints (6 sub-steps per state frame), and every bracket vertex inside the panel top's swing sets the panel angle to at least that vertex's angle. Once the panel is `snap_at` (70 %) of the way, the magnets pull both panel tops together. If push frames are missed, the bag closes when the conveyor starts.
- Close animation: the arm-side panel top follows the push with a fast ease. At the magnet snap, the far panel swings in on a damped spring (`close_anim_s`), overshoots about 6 % and settles as the magnets clack together. Then the gussets tuck in and, once the tops meet, the handles fold down over the top (about 0.5 s).
- The bag height is fitted to the bracket head so that the head catches the open panel top and passes over the closed top. The head bottom is 1.2 mm below the cup tip at `push_end`, measured in the page with the turned bracket. The head is 13.4 mm below the open top (catches the panel) and 2.0 mm over the closed top.
- Bow (`bow` block, `face: "arm"`): a brown ribbon bow, 30 x 22 x 8 mm. It hangs under the cup while vacuum is on at the bow steps. When the arm backs away from the press, it snaps onto the arm-side panel at the point nearest the taught `bow_place`, kept below the fold line so it does not get in the way when the top closes. `face: "nearest"` uses the face nearest `bow_place` instead (the far panel, which can then sit exactly on `bow_place` x). The bow stays there and travels with the bag. A stock reset (the server's tray bow going from used to present) returns it to the supply.
- Conveyor run: while DO2 is ON the bag moves toward the tower (motor) end and stops 8 mm before the belt end, after 307.9 mm. It stays there. A fresh empty bag appears for the next order or on a stock reset.
- Remaining mismatch with the taught points (reported by `fit_user_frame.py` as `bag.fit_report`):
  - `bow_place` is 80.5 mm from the bow on the arm-side panel: 36.7 mm past the panel in x and 71.7 mm above the bow. The arm-side panel cannot reach `bow_place` x (19 mm farther from the arm than `drop`) while the gem still drops inside. The cup at `bow_place` (259.7 mm) is above the bag top (216 mm), and the bow stays below the fold line (188 mm) for the closing.
  - `drop` is inside the opening, 13.5 mm from the arm-side wall (a 21 mm gem plus 3 mm) and 128 mm above the open top.
- Tool bracket: the black bracket (Part1, the lid pusher) is turned 230.7 deg about the J4 axis relative to the CAD (`tool_bracket_yaw_deg` in mg400_model.json, applied by `convert_station.js` to `j4_tool.glb`). At `push_end` (taught r 129.37) it then points along the push direction, at the bag front (measured 0.2 deg off). Set it to 0 for the CAD orientation and rebuild.
- `docs/example1_vs_twin.png`: Example1.mp4 frames (2.6, 14.4, 16.2 and 19.4 s) next to twin screenshots of idle, bow on bag, lid closed and bag at the conveyor end. The twin shots use an Example1-like camera and the Station view.

Update: the "Clear trail" button is replaced by a "Trail: on/off" toggle (remembered in the browser). A picked gem hangs under the cup and, when the valve releases it, falls with gravity into the bag (it lands inside the opening, clamped to the bag footprint, and travels with the bag). 
