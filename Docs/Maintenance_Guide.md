# Maintenance mode — steer the arm by hand

Maintenance is the technician mode of Gem Store AR (Meta Quest 3, passthrough: you see the real room and the real arm).
It talks to **our `RobotControl/robot_server.py`** (TCP, default port 5005, the same server customer orders use).
All robot coordinates are User Frame 1 / Tool Frame 1, mm. The scene is `Maintenance` (`MaintenanceFlow`).

Control is a **clutch**: hold A/X and the arm copies your hand 1:1 from wherever both were when you pressed; let go
and the arm stops. Press again and it re-anchors, like lifting a mouse. While A/X is **not** held and the arm is not
following, the chosen hand's **thumbstick jogs z** (up/down only; x, y, r stay locked at the last fresh pose) — see
section 2. There is **no nozzle touch**: the headset does not know where the robot stands in the room, so it draws
nothing robot-related (no boundary, no nozzle marker); the panel shows the robot's x y z, the mode, and "Limit
reached" instead. The old nozzle-point flow is archived in
`Assets/_Project/Legacy/Scripts/Teleop/MaintenanceFlow_NozzlePoint.cs.txt` (not compiled); the older 4-corner /
work-area flow is in `Assets/_Project/Legacy/` too. Neither is in the build.

> Status (4 Dec 2026): verified in the Unity Editor (EditMode tests, PlayMode self-test through the whole flow for both
> hands) against `robot_server.py --sim` (the simulated MG400, same server code as `--arm`), with
> `server_test.py --auto` against `--sim` (now including the z-jog step), and with `teleop_benchmark.py --sim`
> (follow retargeting tuned for lowest lag with zero overshoot — see section 2b). Evidence: `Docs/Evidence/`. **Not
> yet run on the real arm or on a Quest build.** First real test: follow section 6, slow, area clear, hand on the
> robot's physical E-STOP.

## 1. The flow (one panel, ~0.7 m in front of you, at most 3 step buttons)

```
ENTER -> CONNECT -> WHICH HAND -> MOVE TO START -> REAL-TIME CONTROL + SUCTION
```

| Step | What you see | What you do |
|---|---|---|
| Connect | host:port, **Retry**, (Editor only) **Use 127.0.0.1**, the last error | type the PC's LAN IP + port, Retry. It moves on as soon as the server answers `get_config` |
| Which hand | **Left hand** / **Right hand** | pick the steering hand. Remembered; **Change hand** brings this step back |
| Move to start | "The arm will move to the start position. Keep hands clear.", the robot x y z and the start x y z, **Move to start**, **Skip** (only when already there), **Change hand** | press **Move to start** (point at it and press A/X, or poke it). The arm goes to the fixed start pose `maintenance.start_pose` = (-135.5, 333.3, 160.0, r -5.97): first **straight up** to safe_z (160) at its current x,y, then across at safe_z, then the start z and r. The panel shows "Moving to start...", then "Checking...", then **Arrived** - only when the server reported done AND a fresh pose received afterwards shows the arm stopped within 1 mm (and 1 deg) of the start pose. Then **Start control** |
| Control | Mode: **Follow** / **Z jog** / **Stopped**, robot x y z, distance to the floor, Suction ON/OFF, "Limit reached ...", **Flip left/right**, **Flip fwd/back**, **Rotate 90** | point away from the panel and hold A/X to move the arm (**Follow**); with A/X released, the thumbstick moves z only (**Z jog**); trigger or grip toggles suction in either mode |

Header row: red **E-STOP** (Move to start and Control), **Move to start** and **Change hand** (Control), **Exit** (every panel).

After an E-STOP + Reset, or a link drop before control, the flow goes back to **Move to start** (a link drop always
passes through Connect first).

## 2. Controls

| Control | Right hand | Left hand | What it does |
|---|---|---|---|
| Primary (hold), ray NOT on a panel | **A** | **X** | **clutch**: at the press the app takes a FRESH robot pose (robot0, pose < 0.3 s old and read < 200 ms before) and your controller tip (hand0) and your head direction. While held: target = robot0 + M * (hand - hand0), sent at 10 Hz. Release = normal stop. A press that *started* on a panel never starts the follow, even if the ray leaves the panel. A release counts only after 60 ms (one dropped input frame does not stop the arm) |
| Primary (press), ray on a panel | **A** | **X** | **UI click** on the panel button the ray points at |
| Thumbstick Y, A/X **not** held and not following | chosen hand | chosen hand | **Z jog**: stick up = z up, stick down = z down. Dead zone 0.2; speed scales with deflection up to `zjog_max_speed_mm_s` (30 mm/s); within 10 mm of the z floor the max speed drops to 8 mm/s. x, y stay locked (r too unless the stick is pushed sideways) at the last fresh pose. Releasing the stick (back inside the dead zone) stops z immediately; pressing A/X switches straight back to Follow (re-anchoring from a fresh pose) |
| Thumbstick X, A/X **not** held and not following | either hand | either hand | **R jog** (rotate the nozzle): stick left = +r, right = -r. Dead zone 0.2; speed scales with deflection up to `rjog_max_speed_deg_s` (20 deg/s); r is clamped to `rjog_r_min_deg`..`rjog_r_max_deg` (-90..90). Only a mostly-sideways push counts (dominant axis), so z and r never jog by accident together. Sent as `vr` (deg/s) on the same `zjog` message, so the zjog watchdog, E-STOP and busy checks cover it. Release = r holds. Hand tracking has no stick: no r jog there |
| Trigger **or** grip | either | either | toggle suction: OFF->ON pulses DO9 (vacuum), ON->OFF pulses DO10 (release). **2 s** between toggles ("Wait" otherwise); works during Follow or Z jog |
| Secondary | **B** | **Y** | **E-STOP** (either controller, any step) |
| Flip / Rotate buttons | | | Flip left/right, Flip fwd/back, Rotate 90: fix the mapping if the arm moves the wrong way. Saved on the headset and reused next time; the arm stops and you must re-press A/X |

**Directions are relative to your body at each press** (the head yaw at the moment A/X goes down), so there is no fixed
standing spot: hand right/left = robot **+Y/-Y**, forward/back = **+X/-X**, up/down = **+Z/-Z** (the default mapping,
`AxisMap.Default`; Flip/Rotate change it). If you walk around the table, just release and press again.

Tooltips on the Control panel: "A/X hold = follow", "Stick up/down = Z", "Trigger/Grip = suction", "B/Y = E-STOP".
There is no thumbstick locomotion or turning anywhere in Maintenance — the stick only ever jogs z.

## 2b. Following speed/responsiveness tuning (Part B)

The server retargets the nozzle toward your hand with short queued `MovL` segments (the MG400 has no streaming
servo-position command we could find support for, so this is the smoothest supported path). Tuned via
`RobotControl/teleop_benchmark.py --sim`, which replays standard hand trajectories (step, sine, square, z-step)
through the real teleop path and reports lag, overshoot, and alarms per settings variant:

| Setting | Chosen default | Why |
|---|---|---|
| `teleop_send_hz` | 20 | beat 10 Hz on every trajectory (lower lag, same smoothness) |
| `teleop_cp_ratio` | 50 | `CP()` continuous-path blending between segments; already as good as higher/lower |
| `teleop_step_mm` / `teleop_long_step_mm` | 30 / 60 | segment once close to the target / while still far away - commits to a bigger, faster move instead of catching up one short hop at a time |
| `teleop_live_speed_percent` / `teleop_live_speed_cap_percent` | 60 / 80 | live-teleop default and hard ceiling (Part 3); the Unity +/- speed buttons and `set_live_speed` are both clamped to the cap, which the server enforces regardless of what Unity asks for |
| `teleop_live_accel_percent` | 50 | `AccJ`/`AccL` used only for live follow/zjog - separate from the low order-picking `acc_percent` (10%), which used to silently cap every live move's acceleration too |
| `teleop_max_jump_mm` | 80 | a hand target that jumps further than this between two teleop messages stops the follow (release + re-press required) - guards the higher speed against a tracking glitch |
| `follow_edge_slow_mm` / `follow_floor_slow_mm` / `follow_slow_ratio` | 30 / 30 / 0.20 | following slows to 20% within 30 mm of the boundary edge or 30 mm of the z floor, instead of stopping abruptly (widened/lowered in Part 3 for the higher live speed) |

Full table of variants tried vs. lag/overshoot: `Docs/Evidence/teleop_benchmark_sim.csv`. All values live in
`robot_config.json` (keys prefixed `teleop_`/`follow_`/`zjog_`, each with a `_comment` explaining it) and are printed
at server startup.

**Note on the edge/floor slow zones and the benchmark numbers:** `maintenance.start_pose` (where every `--sim`
benchmark run starts) sits only ~25.6 mm from the taught boundary's inset edge - inside the 30 mm
`follow_edge_slow_mm` zone. Any trajectory that starts there spends its first stretch at the 20% slow ratio before
speeding up, so the benchmark's reported lag for a move starting at `start_pose` is slower than the same move run
deep inside the workspace (measured separately: ~194-246 mm/s and ~0.2-0.3 s lag for a 100 mm step away from any
edge/floor, at 40/60/80% respectively - comfortably over the 100 mm/s target). This is the slow-zone feature
working as designed, not a motion-control bug; it's called out here so a future benchmark run isn't misread as a
regression.

**Running the benchmark again (e.g. after a mechanical change):**
```
cd RobotControl
python teleop_benchmark.py --sim
```
Prints a table per trajectory per variant, writes `logs/teleop_benchmark_<timestamp>.csv`, and ends with
`==> recommended default: <variant>` (lowest lag among variants with overshoot <= 10 mm and no alarm).

## 3. Safety

- **E-STOP** (B/Y or the red button): the server tries `ResetRobot()` first and `EmergencyStop()` only if that fails;
  DO9/DO10 go OFF (DO10 is never pulsed automatically - the gem may stay held). Every client gets `estop_state`.
  **Reset** on the banner sends `estop_reset` and the flow goes back to **Move to start**; control needs Move to start
  (or Skip), Start control, and a fresh A/X press.
- The arm moves on its own only after you press **Move to start**. It never moves when the flow enters a step.
- The arm also stops when: you release A/X; tracking is lost for 0.5 s; the app is paused or loses focus; the link
  drops; the **server** receives no teleop message for 0.5 s (measured on receipt time on the server).
- Z jog has its own 0.5 s watchdog (no `zjog` message received in time stops the arm) and is refused by the server
  while following or busy (an order or move_to_start running). Pressing A/X always stops any active z jog first.
- If a follow fails (move refused, or accepted but not started within 0.5 s) the arm stops and the server refuses to
  restart until you **release A/X and press again**.
- Limits are enforced by the server: x,y clamped into a two-ring boundary (re-taught 4 Dec 2026) - inside the outer
  reach ring shrunk inward by `outer_margin_mm` (20 mm) and outside the inner keep-out ring (around the robot body)
  grown outward by `inner_margin_mm` (15 mm); a straight path is also checked against the raw (unmargined) rings
  and shortened rather than crossing either one. z clamped into `teleop_z_min_mm` (-150, config - see below) ..
  safe_z (160) for both follow and z jog. Shown as "Limit reached" with reason `outer limit` / `keep-out zone` /
  `z low` / `z high`. Z jog speed is capped to 8 mm/s within 10 mm of the z floor; follow speed drops to 20% within
  30 mm of either ring's edge or 30 mm of the z floor (section 2b). `python RobotControl/boundary_plot.py` draws
  the current rings + margins + allowed region to `boundary.png`.
- `teleop_z_min_mm` is the lowest z teleop/zjog may send the arm to, independent of `table_z` (which order-picking
  still uses as-is - this key only affects maintenance/live control, never customer orders). Defaults to
  `table_z + 2` if not set; lower it in `robot_config.json` when a real item sits below the taught table surface.
  Currently -150.0, set after a real-arm recording showed an item needing z as low as -145.87.
- A hand target that jumps more than `teleop_max_jump_mm` (80 mm) between two teleop messages is ignored and the
  follow stops normally ("release A/X and press again") instead of chasing what is almost certainly a tracking
  glitch at the higher Part 3 speeds.
- Customer orders and maintenance never run together ("robot busy").

## 4. Passthrough (unchanged by this work)

OpenXR Android features that must stay on: Meta Quest Support, AR Session, AR Camera (passthrough) and
**Composition Layers Support** (checked on 3 Dec 2026: all on). Menu `GemStore/Passthrough/Validate Android` lists the
Project Validation items.

## 5. Testing in the Unity Editor (no robot, no headset)

1. Terminal: `cd RobotControl` then `python robot_server.py --sim` (port 5005; `--port 5055` if taken).
2. Open `Assets/_Project/Scenes/Maintenance.unity`, press Play. The XR Interaction Simulator loads by itself.
3. Panel: **Use 127.0.0.1** (or type `127.0.0.1:5055`), Retry. The panel shows `server: sim`.
4. Keys (help overlay F1, message log F2):

| Key | Action |
|---|---|
| Tab | cycle head / right controller / left controller |
| `]` / `[` | manipulate the right / left controller |
| W A S D Q E | move the selected device; right mouse + drag rotates it |
| 1 / 2 | primary (A/X) / secondary (B/Y) of the simulator; Shift = left controller |
| T / G | trigger / grip |
| **N** (hold) | our fallback for A/X (clutch) |
| **G** | our fallback suction toggle |
| **B** | our fallback E-STOP |

5. Robot ghost (Editor only, never in the headset): red = taught outer boundary, gold = its margin-adjusted inset
   (server clamps here); pink = taught inner keep-out ring, light pink = its grown margin (server clamps outside
   here); green = simulated nozzle, yellow = commanded target (in Move to start: the start pose), cyan = clutch
   anchor, on a virtual table at table_z. It is placed 0.6 m ahead of the camera when the first pose arrives (F3
   re-places it).
6. Debug panel (F2): connection, server mode, teleop sent / s (≈10 while holding), robot_pose / s, A/X input state,
   last 10 messages with timestamps.
7. Automated: `MaintenanceSelfTest` (PlayMode, both hands, against `--sim`) and menu
   `GemStore/Maintenance/Run Control tests` (EditMode, 68 tests).
8. Python: `cd RobotControl` then `python -W ignore -m unittest discover -s tests` (142 tests, includes z-jog and
   follow-slowdown unit tests).
9. Server check: `python server_test.py --auto` against `--sim` (10 steps, now including a z-jog down/up step).
10. Following tuning check: `python teleop_benchmark.py --sim` (section 2b).

## 6. Real-arm checklist (in this order; stop at the first FAIL)

1. PC on the robot subnet (`ping 192.168.1.6`), DobotStudio closed, area clear, hand on the physical E-STOP.
2. `python robot_server.py --arm` (terminal 1). It must connect to the robot without errors and must not print "feedback poller only reaches ... Hz".
3. `python server_test.py` (terminal 2). It asks y/N before every step that moves or toggles. All 10 steps must PASS:
   connect, fresh get_pose, **move_to_start to the fixed start pose** (straight up first, verified within 1 mm with a
   fresh pose), grip on/off with cooldown, z -50 / +50, z jog down/up, lag, boundary clamp, E-STOP/reset, final
   move_to_start. Before this step, check that the straight path at safe z from where the arm is to (-135.5, 333.3)
   is clear.
4. **Before trusting the tuned following speed on the real arm**, do this in order - never jump straight to 80%:
   1. First prove out Z-jog alone (stick up/down, A/X released) at whatever speed is already configured - it does
      not use `teleop_live_speed_percent` at all, so it is safe to try first and confirms the basic link/motion
      path works.
   2. Lower `teleop_live_speed_percent` in `robot_config.json` to **half the chosen default** (60 -> **30**) for the
      first follow (A/X) run, then: stop `robot_server.py --arm`, start it again (it prints the tuning at startup —
      check it says `live speed 30 %`), and run `python teleop_benchmark.py --arm` (terminal 2). It connects to that
      already-running server, asks y/N before *every* trajectory leg, and never spawns or sweeps settings on the
      real robot — it just replays the same step / sine / square / z-step trajectories from `--sim` at the current
      config and reports lag/overshoot/alarms for this one variant, staying inside the inset boundary at safe_z
      throughout.
   3. Only after that run looks clean (no alarms, overshoot small), raise `teleop_live_speed_percent` to **60**
      (the tuned default) and repeat.
   4. Only after 60% looks clean too, raise it to **80** (the hard ceiling, `teleop_live_speed_cap_percent`) and
      repeat once more. Restart `robot_server.py --arm` after every config change — the new speed/accel/cap only
      take effect at the next `--arm` startup (or via the Unity +/- speed buttons while the server is already
      running, which the server clamps to the cap either way).
5. Only then build the APK (File > Build Profiles > Meta Quest), install, and on the Quest type the PC's IP:5005.
   Allow port 5005 in the Windows firewall.
6. First Quest run: Move to start (watch it go up first), Start control, then small slow moves with A/X held; check
   that right/forward/up match the robot's +Y/+X/+Z from where you stand (else Flip/Rotate); test release, B/Y
   E-STOP and Reset once before doing anything else. Also test Z jog with A/X released: small stick deflections up
   and down, confirm it stops the moment the stick returns to center, and confirm A/X immediately takes over from
   a z jog (no jump).
