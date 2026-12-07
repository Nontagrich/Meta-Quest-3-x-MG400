# RobotControl - standalone MG400 pick-and-place

Our own program: no teammate bridge, no Unity. Python 3, standard library only.
`mg400.py` is the driver, `gem_picker.py` is the CLI + planner, `robot_config.json` holds every number.

## Protocol chosen: "cr" profile (dashboard 29999 + motion 30003)
Learned from `External/MG400_Unity_Control/Python_Automation/mg400_driver.py` and `bridge_server.py`
(their files are not imported; the code here is new):

| Item | Value | Why |
|------|-------|-----|
| Dashboard | TCP **29999**, plain ASCII, no checksum | The bridge connected to this robot with profile `cr` and read a real pose; the other profile (29900 + CRC16, "mg400") was not what answered. |
| Motion | TCP **30003**, `MovJ(x,y,z,r)` / `MovL(...)` / `Sync()` | The bridge sends motion commands here for the `cr` profile. |
| Feedback | Poll `GetPose()` / `GetAngle()` on the dashboard | No usable feedback port in this profile (30004 is not used). |
| Reply | `<code>,{payload},Command(args);` code 0 = OK, else the error id | Same format the bridge parses; `RobotMode()` 5 = enabled idle, 7 = running, 9 = error. |
| Wait for arrival | Poll `GetPose()` + `RobotMode()` every 0.1 s: the arm must **start moving within 2 s** (else the run stops with a clear message), then reach the target within 1 mm / 1 deg and stand still | A blocking `Sync()` hung forever when an accepted `MovL` never started (see the logs of 24 Nov, 14:43-14:47), so `Sync()` is no longer used. |
| Stop | Normal stop first: `ResetRobot()` (fallback `Pause()`), confirmed by polling; only if that fails: `EmergencyStop()` | `EmergencyStop()` latches alarm 85 (run `clear`). `ResetRobot()/Pause()` are **not yet verified** on this firmware. |

Not verified on this arm: `AccJ()/AccL()` (a refusal is logged, not fatal), `User()/Tool()` effect on the motion port
(see "Frames"), and whether `EmergencyStop()` stops a moving arm quickly. Keep a hand on the physical E-STOP.

## Network
1. PC Ethernet: static IP in the robot's subnet, e.g. `192.168.1.100`, mask `255.255.255.0`, no gateway. Robot: `192.168.1.6`.
2. `ping 192.168.1.6` must answer.
3. **Close DobotStudio** (and the teammate's bridge/console) before connecting: only one client can hold the dashboard.
4. The robot must be enabled-capable: no alarm, physical E-STOP released.

## Run
```powershell
cd "D:\unity assignment\Diamond shop2\RobotControl"
python gem_picker.py --dry-run pick 1        # no connection: print the plan
python gem_picker.py status                  # pose / mode / alarms, selects User 1 / Tool 1, no motion
python gem_picker.py grip on                 # DO10 OFF, DO9 ON for 0.5 s, DO9 OFF (valve latches vacuum)
python gem_picker.py grip off                # DO9 OFF, DO10 ON for 0.5 s, DO10 OFF (valve latches release)
python gem_picker.py goto rest --step          # ask before every step
python gem_picker.py pick 1                  # full sequence, prints the plan then "Run? [y/N]"
python gem_picker.py clear                   # ClearError() after an alarm / E-STOP
```
`--yes` skips the `Run?` question, `--step` asks before each step, `--speed P` overrides the speed for this run (`pick`: order speed, max 100; `goto`: max 30),
`--config FILE`, `-v` echoes every request/reply. Every request and reply is always written to `logs/robot_<time>.log`.

`goto <point>` moves to one taught point with exactly one move: `rest`, `drop`, `bow_ready`, `bow_pick`, `bow_preplace`,
`bow_place`, `push_ready`, `push_end` (JointMovJ with the taught joints), or `goto pick N` (MovJ to gem slot PN). There are
no lifts or approach points. Example: `python gem_picker.py goto rest --step`.

### The taught order flow (every move waits for arrival, speed = order speed)
Store flow per gem (status `picking`): MovJ to the slot's x, y, r at z `gem_approach_z` (-17) - MovL straight down to slot PN - suction ON (DO10 OFF, DO9 pulse, DO9 OFF) - MovL up to z `gem_approach_z` (-17) - MovL straight up `gem_lift_mm` (30) - JointMovJ rest -
JointMovJ drop (J1 decreases) - release (DO9 OFF, DO10 pulse, DO10 OFF) - JointMovJ rest (J1 increases).
After the order (status `packing`): 1 bow_ready - 2 bow_pick + suction, then MovL straight up `bow_lift_mm` (40) - 3 bow_preplace -
4 MovL +x to bow_place (no release) - 5 MovL back to bow_preplace - 6 JointMovJ back to bow_ready (still holding) -
7 JointMovJ to bow_pick + release - 8 JointMovJ bow_ready - 9 JointMovJ push_ready -
10 MovL +x to push_end - 11 MovL back to push_ready. Then the conveyor
(DO2) for `conveyor_run_s`, status `delivering`, then `done`. All points and joint values are in the `flow` block of
robot_config.json (P10 is stored in `extra_poses` and is not used). CLI: `pick N [--step]`, `pack [--step]` (steps 1-8),
`conveyor --seconds 5`, `cycle N [--step]`, `goto <point>`; `--step` waits for Enter before every move.


## Safety rules (enforced in code, covered by the tests)
* The whole plan is printed first and `Run? [y/N]` is asked (unless `--yes`); `--step` asks before each step.
* Setup / goto speed above **30 %** is refused (config, `--speed`, and again in the driver). Order picking (`pick N`,
  robot_server orders) may run up to `order_speed_percent` (max 100 %) but always with the slow zones near the gem and
  the box, and acceleration capped at 70 % (defaults 40 % carrying a gem / 60 % empty; never 100: alarm 98 + 8992 J2
  overcurrent). Only the safe-height travel MovJ moves are CP-blended; vertical moves never are.
* A target with z outside `limits.z_min .. z_max` is refused before anything is sent.
* The arm must be free of alarms, not busy, and `GetPose()` must return a real pose, else nothing is sent.
* Ctrl+C or **any** error (if a move was ever sent): a normal stop (`ResetRobot()`, which also clears the queued move),
  confirmed by polling; `EmergencyStop()` only if no normal stop is accepted/confirmed. Then DO9 OFF and DO10 OFF, then exit.
  A failed stop is reported ("use the physical E-STOP").
* Before every move `RobotMode()` must be 5 (enabled, idle); `EnableRobot()` is always sent in the setup step and the
  program waits for mode 5. If an accepted move does not start within 2 s the run stops and prints mode, alarms and pose.
* The suction valve **latches**: a DO9 pulse switches it to vacuum, a DO10 pulse switches it to release. DO9 and DO10 are
  never ON together (each ON is only sent after the other is confirmed OFF), and both are OFF again after every grip step.
* Stop / Ctrl+C / error: DO9 and DO10 are switched OFF but **DO10 is never pulsed automatically** (it would drop the gem
  wherever the arm is). If a vacuum pulse was done and no release completed, the program prints a warning that the gem
  may still be held. To release it: move the arm over a safe place and run `python gem_picker.py grip off`.
* Declining `Run?` / a `--step` question stops without any stop command; the suction output is left as it is.

## robot_config.json (all values editable; JSON has no comments, so they are explained here)
| Key | Meaning |
|-----|---------|
| `robot_ip`, `dashboard_port`, `motion_port` | `192.168.1.6`, 29999, 30003 |
| `user_frame`, `tool_frame` | frames selected with `User(n)` / `Tool(n)`; all poses were read in User 1 / Tool 1 |
| `inline_frame_args` | `false`: only `User()/Tool()` select frames. `true`: also append `,User=1,Tool=1` to every MovJ/MovL (use it if `status` shows a pose that differs from DobotStudio, or if you want the frame stated in every move; the firmware may refuse the syntax) |
| `speed_percent` | `SpeedFactor`, default 20, hard cap 30 |
| `acc_percent` | `AccJ`/`AccL` (setup / goto) |
| `order_speed_percent` | order-picking travel speed, default 100, cap 100 (`pick N --speed P`, `robot_server.py --order-speed P`) |
| `order_pick_zone_mm`, `order_pick_speed_percent` | last 30 mm down to the gem and first 30 mm of the lift-off at 20 % |
| `order_acc_carry_percent`, `order_acc_empty_percent` | `AccJ`/`AccL` with a gem on the nozzle (40) / without (60), cap 70 |
| `order_cp_ratio` | `CP()` blending of the safe-height travel moves, default 50, 0 = off (a firmware refusal just disables blending) |
| `safe_z` | travel height 160.0 (safe pose, above drop) |
| `pick_poses` | `"N": [x, y, z, r]` for gems 1..9 (mm, deg) |
| `drop_pose` | `[5.36, 32.36, 90.58, -53.26]` |
| `safe_pose` | **DEFAULT - replace with a taught pose**: centre of the 9 picks at `safe_z`, R of pick 5 |
| `vacuum_do`, `blow_do` | 9 and 10 |
| `vacuum_pulse_s`, `release_pulse_s` | length of the DO9 vacuum pulse (0.5 s, replaces the old grip wait) and of the DO10 release pulse (0.5 s) |
| `limits.z_min`, `limits.z_max` | lowest pick/drop z - 5 = -24.60, safe_z + 50 = 210.0 |
| `arrive_tol_mm`, `arrive_tol_deg`, `move_timeout_s` | arrival check 1 mm / 1 deg, 60 s per move |

## Frames
`User(1)` and `Tool(1)` set the robot's global frames, and `GetPose()` reports in them. This program reads the pose
after selecting them and relies on the firmware using the same frames for `MovJ/MovL`. Nothing here proves that on
your robot: that is what checklist items 3-4 are for. The poses are Cartesian values in User 1, so the plan makes no
claim about the distance to the robot base or about reachability: the drop pose is far from the pick area and
`MovJ` to it may be refused by the firmware (an error is reported and the arm stops). Test it with `goto drop --step` first.

## First-run checklist for the taught flow (stop at the first surprise)
1. `python gem_picker.py --dry-run cycle 1`: read every move; the joints and poses must match what you taught.
2. DobotStudio closed, physical E-STOP within reach, area clear, suction empty, conveyor safe to start.
3. `python gem_picker.py status`: no alarms; compare x, y, z, r with DobotStudio (User 1 / Tool 1); more than 1 mm difference: stop.
4. Run slowly first: `--speed 10` on the CLI (the order speed in the config is 100).
5. The arm does not lift before the first move: start from a pose close to `rest`, with nothing in the way of a MovJ to the slot.
6. `python gem_picker.py goto rest --step`, then `goto drop --step`, `goto rest --step` (one move per Enter).
7. `python gem_picker.py pick 1 --step` (slot MovJ, suction, rest, drop, release, rest), checking each point.
8. `python gem_picker.py pack --step` (steps 1-8 of the bow and push), then `conveyor --seconds 5` (the arm does not move).
9. `python gem_picker.py cycle 1 --step`, then without `--step`, then through `robot_server.py` (not `--sim`).
10. Test the stop once at low risk: press Ctrl+C during a move; the arm stops with `ResetRobot()`; DO2, DO9 and DO10 end OFF.

After a stop or alarm: fix the cause, release the E-STOP if pressed, then `python gem_picker.py clear`
(the next `pick/goto` re-enables the robot). Commands answering `-1` usually mean the robot is in that alarm state.

## Slot mapping: Unity cabinet -> physical pick pose

The cabinet slots `Slot_0 .. Slot_8` in Unity (`GemShowcase`, prefab `ShowcaseCabinet`) are the physical pick poses #1 .. #9:
**pick N = slot index + 1**. Every order item carries `"slot": N` (1..9). Put the real gems in the cabinet like this:

| Unity slot | Slot # in order JSON | Gem id | Name | Shape | Color | `gem_picker.py pick N` | Pick pose x, y, z, r (mm/deg) |
|---|---|---|---|---|---|---|---|
| Slot_0 | 1 | gem_ruby_round | Ruby Round | round | red | pick 1 | -114.2, 263.2, -19.6, -16.04 |
| Slot_1 | 2 | gem_sapphire_round | Sapphire Round | round | blue | pick 2 | -113.32, 303.0, -19.6, -12.1 |
| Slot_2 | 3 | gem_amethyst_round | Amethyst Round | round | purple | pick 3 | -112.16, 338.15, -19.6, -17.01 |
| Slot_3 | 4 | gem_tsavorite_emerald | Tsavorite Emerald | emerald | green | pick 4 | -148.15, 266.61, -19.6, -11.33 |
| Slot_4 | 5 | gem_diamond_emerald | Diamond Emerald | emerald | white | pick 5 | -154.45, 306.39, -19.6, -5.97 |
| Slot_5 | 6 | gem_morganite_emerald | Morganite Emerald | emerald | pink | pick 6 | -154.92, 339.21, -19.6, -3.28 |
| Slot_6 | 7 | gem_peridot_round | Peridot Round | round | green | pick 7 | -194.18, 262.76, -19.6, -4.22 |
| Slot_7 | 8 | gem_sapphire_emerald | Sapphire Emerald | emerald | blue | pick 8 | -193.73, 301.8, -19.6, -0.76 |
| Slot_8 | 9 | gem_citrine_round | Citrine Round | round | yellow | pick 9 | -195.57, 340.97, -19.6, 2.32 |

Rules: one gem per slot (an order that asks for the same slot twice is rejected). The pick poses are the ones in
`robot_config.json`. If you change the gems in the Unity `GemShowcase`, change this table and the real cabinet too.

## robot_server.py: pay in Unity -> the arm picks (no bridge)

```powershell
cd "D:\unity assignment\Diamond shop2\RobotControl"
python robot_server.py --sim      # DEFAULT: simulated MG400 (mg400_sim.py), same code path as --arm, no robot contact
python robot_server.py --dry-run  # orders are only logged and answered; no robot, no maintenance motion
python robot_server.py --arm      # ARMED: the real robot at robot_ip moves (order speed capped at 30 %)
```

Without a flag the server starts in `--sim`. Simulator options: `--sim-latency 20,80` (ms per motion command),
`--sim-query-latency 3,10` (ms per GetPose / RobotMode), `--sim-start x,y,z,r`, `--sim-fault-notstart N` (the Nth move
is accepted but never starts, to test the start check). `--port`, `--host`, `--log-dir`, `--max-age` as before.

Threads: one reader per client (stamps the receipt time, never waits for the robot), one `robot` worker (the only thread
sending motion), a `feedback` poller (GetPose + RobotMode at ~25 Hz into a cache with a timestamp), a 10 Hz `pose`
ticker (teleop watchdog + `robot_pose` broadcast), and a short-lived thread for E-STOP I/O.

### server_test.py - check the server before the Quest
```powershell
python server_test.py --auto      # against --sim: every step, no questions, prints a PASS/FAIL summary
python server_test.py             # against --arm: asks y/N before every step that moves or toggles
```
Steps: connect + get_config, fresh get_pose (< 50 ms, age < 200 ms), grip on / early refusal / off, move_to_start,
teleop z -50 / +50 (each >= 40 mm), lag over 100 mm, boundary clamp, E-STOP + reset, final move_to_start.
`--host`, `--port`, `--quiet`. If a step fails here, the problem is not in Unity.

TCP `0.0.0.0:5005`, one JSON per line, the protocol Unity's `RobotLink` speaks (`Docs/Robot_TCP_Interface.md`):
`ping` -> `pong`; `order` -> `ack` at once, then `status` `picking` / `packing` per gem and `done` after the last gem.
The sequence is the same code as `gem_picker.py cycle N`: setup once, then per gem the store flow (= `picking`), then bow, push
(= `packing`), the conveyor (= `delivering`) and `done`.

- Orders run one at a time in arrival order. The queue lives in memory only (nothing is written to disk).
- Rejected with status `error` (after the `ack`): slot missing or not 1..9, empty or 10+ items, the same slot twice, an
  order older than 10 minutes (`createdAt`, unix seconds; `--max-age` changes it; no `createdAt` = accepted), any order while
  E-STOP is active, a full queue (50). The same `orderId` again is acked again but run only once.
- `{"type":"estop"}` from Unity, or Ctrl+C on the server: normal stop first (`ResetRobot()`, `EmergencyStop()` only if that
  fails), DO9/DO10 OFF **without pulsing DO10**, queued orders cancelled (`error`), new orders rejected until
  `{"type":"estop_reset"}`. If a gem may still be gripped the server says so: move the arm over a safe place and run
  `python gem_picker.py grip off`.
- A robot error during an order (alarm, move refused, move not started, link lost): stop as above, status `error` with the
  robot's text, the server keeps running.
- Console: one line per step like `gem_picker.py`. Logs go to `logs/`.
- Unity path: `OrderEvents.OnOrderPaid` -> `OrderSender` -> `RobotLink` (host/port from the in-headset RobotAddress setting,
  default `127.0.0.1:5005` in the Editor; on the Quest use this PC's Wi-Fi IP and allow port 5005 in the firewall).
- The server refuses to start if the port is already in use (Windows `SO_EXCLUSIVEADDRUSE`) and prints the PID to stop
  (`Stop-Process -Id <pid>`). Only one server at a time; stop it when you are done testing.
- Close DobotStudio and the teammate's bridge before `--arm`.

## Maintenance (AR, Unity Maintenance scene)

Same server, same port 5005. Commands: `get_config`, `get_pose`, `move_to_start`, `teleop` (3D clutch follow), `grip`
(suction on/off), `estop`, `estop_reset`, plus the `robot_pose` stream (10 Hz) and the `estop_state` broadcast. Format:
`Docs/Robot_TCP_Interface.md` section 2c; usage: `Docs/Maintenance_Guide.md`. The old commands `pick_here`, `place_here`,
`maint_info`, `calib_goto`, `goto_xy` and `set_work_area` were removed (answered as unknown).

- The user touches the real nozzle once (`get_pose` reads the robot's position for that anchor), then steers with a clutch: hold a
  button, the arm follows the hand 1:1 from the anchor; release, the arm stops. Sent as `teleop` {enable,x,y,z} at up to 10 Hz, latest
  target wins; each tick sends at most `teleop_step_mm` toward the (clamped) target, never the whole distance in one MovL.
- `grip` {"on":true|false} pulses the suction valve (DO9 vacuum / DO10 release) on its own thread, so it works **while the arm is
  following** and never stops it. Answered with `grip_state`.
- Limits (server side): xy = a two-ring maintenance boundary taught on the real arm (`maintenance_boundary.outer` / `.inner`,
  XY only): `outer` is the farthest reach before the controller's own alarm (arm must stay INSIDE it), `inner` is a keep-out
  zone around the robot body (arm must stay OUTSIDE it). Each ring becomes a smooth closed curve (`curve_type`: `"spline"` =
  centripetal Catmull-Rom sampled every ~5 mm, or `"polygon"` = straight edges), general non-convex point-in-polygon either
  way. Teleop targets are clamped into outer shrunk inward by `outer_margin_mm` and outside inner grown outward by
  `inner_margin_mm`; a straight path is checked against the RAW (unmargined) rings and shortened rather than crossing either
  one. z = `teleop_z_min_mm` .. `safe_z`. Reported as `clamped` with reason `"outer limit"` / `"keep-out zone"` / `"z low"` /
  `"z high"`.
- Speed: `teleop_live_speed_percent` (default 60, capped at `teleop_live_speed_cap_percent`, default 80, hard ceiling 80); setup
  speed capped at 20. No teleop message for `teleop_timeout_s` (default 0.5 s) stops the arm.
- Orders and maintenance never run together ("robot busy"). E-STOP / estop_reset apply to both, including `grip`. Every command is logged.
- Config keys: `table_z`, `teleop_z_min_mm`, `maintenance_boundary` (`outer`/`inner`/`curve_type`), `outer_margin_mm`,
  `inner_margin_mm`, `pick_z`, `hover_z`, `teleop_speed_percent`, `teleop_live_speed_percent`, `teleop_r`, `teleop_timeout_s`,
  `teleop_min_move_mm`, `teleop_step_mm`, `pick_slow_mm`, `pick_slow_speed_percent`.
- `maintenance_boundary.outer`/`.inner` in the repo are the points taught on the real MG400 (User Frame 1 / Tool Frame 1, XY
  only) - outer is the farthest XY reached before the controller's own emergency/limit alarm, inner is a keep-out ring walked
  around the robot body, both in order. Re-teach and replace these if the robot is remounted or the table changes; `python
  boundary_plot.py` draws the current rings + margins + allowed region to `boundary.png` for a quick sanity check.
- Test without the robot: `python robot_server.py --sim`, then `python server_test.py --auto`.
- Current flow details (start check, re-press rule, `estop_state`, `age_ms`, removed commands): `Docs/Robot_TCP_Interface.md` 2c.

## Tests (no robot needed)
```powershell
python -W ignore -m unittest discover -s tests -v
```
147 tests (4 Dec 2026, all pass), including `tests/test_teleop.py` (follow, clamp, watchdog on receipt time, start-check
stall, re-press rule, grip cooldown, E-STOP, get_pose latency, poll rate) against `mg400_sim.py`. The older tests run against a fake controller: config limits, the planner (step list and targets, z limits, lift skipping),
grip order and "never both ON", error ids, arrival check, `--dry-run` (no connection), declining, `--step`, errors and
Ctrl+C (stop + both outputs OFF). They do not prove the real firmware accepts the commands.

## Order cycle (taught flow)
One order = one cycle, run by `robot_server.py` from a FIFO queue: store each gem (`picking`), bow and push (`packing`),
conveyor DO2 for `conveyor_run_s` (`delivering`), then `done`. The bow is attached only on the first order after a tray reset (`bow_once`, see below).
The motion is exactly the hand-taught flow described above; nothing is added (no approach points, lifts, transit heights,
angle unwrapping, rotation limits or reachability refusals). Speeds: `order_speed_percent` (100) with acceleration
`order_acc_carry_percent` (40) while holding a gem or bow and `order_acc_empty_percent` (60) otherwise (acceleration is capped at 70).
In the `flow` block, `gem_lift_mm` (30) and `bow_lift_mm` (40) are the straight-up MovL lifts after the gem and bow suction (0 = off). Delays default to 0: `gem_grip_delay_s`, `bow_grip_delay_s`, `release_wait_s`.
Every move is printed before it is sent (step, command, target, joints). The arrival check (1 mm / 1 deg against the taught
Cartesian pose) is kept.
Statuses to Unity: `queued` (+ `position`), `picking`, `packing`, `delivering`, `done`; a failure sends `error` with message
`failed: <step> - <reason>` and field `step`, and PAUSES the queue until `{"type":"resume"}` or `estop_reset`.
Safety that does not change the motion: DO2 is switched OFF at server start, shutdown, on any error and on E-STOP; when the
robot goes into alarm the cycle stops, DO2 / DO9 / DO10 go OFF and the queue pauses; no EmergencyStop is sent when the robot is
already in alarm and standing still; orders are rejected while maintenance is active. The conveyor starts only after the arm
stands still (RobotMode idle, pose stable) and is read back with `GetDO` when the firmware supports it. The arm ends the cycle at
`push_ready` and the first move of the next order is a MovJ to the slot from there.
The simulator (`robot_server.py --sim`) computes joints with the Digital Twin kinematics (see "Richer --sim").

## Tray / stock tracking (server side, in memory only)
`robot_server.py` is the source of truth for the physical tray: gem slots P1-P9 (`present` / `picking` / `picked` / `failed`) and
the bow (`present` / `used`). Nothing is written to a file: every server start logs `Tray reset: 9/9 gems, bow present`.
* A slot becomes `picking` when its pick starts, `picked` when the suction is on and the move from the slot to the rest point
  has finished (the next step, the move to the drop point, begins), and `failed` if the cycle fails before that.
* The bow becomes `used` when it has been released (at the bow point in the current flow) and the arm has moved on.
* **Bow once** (`bow_once` true, the default): the bow is attached only on the FIRST order after a tray reset. Later orders skip the
  whole bow part (bow ready, bow pick, bow place, back) and continue with the push (closing the bag) and the conveyor; the log says
  `Bow already used: skipping the bow step`. There is no waiting state and an order is never rejected because the bow is used.
  `bow_once` false attaches a bow on every order. A tray reset makes the bow present again.
* Orders are rejected with status `error` only for gem slots: `order rejected: slot N already picked` (also for `picking` /
  `failed` slots, and for a slot that is already in a queued order).
* Reset: server start, `{"type":"stock_reset"}`, `python gem_picker.py stock reset [--server-port P]`, and a new Unity session.
  Unity sends `{"type":"hello","session":"<id created at app start>"}` on every (re)connect: a session id different from the last
  one resets the tray, the same id (a reconnect) keeps it. For clients that send no hello there is the fallback
  `stock_reset_gap_s` (default -1 = never; N = a client connecting after N s without any client resets). Tools that announce
  themselves with `{"type":"client_hello","role":"tool"}` (demo_orders.py, the stock CLI) never reset.
* `python gem_picker.py stock [--server-port P]` prints the tray (it asks the running server, it never touches the robot);
  `{"type":"stock"}` answers `{"type":"stock","slots":{"1":"present",...},"bow":"present","gems_left":9}`.
  Unity ignores that message type; the new statuses `queued` and `delivering` are logged and ignored by Unity's
  `OrderStatusMessage.TryGetStatus` (only picking / packing / done / error are known), a failed cycle arrives as `error`.

## Read-only state stream for the Digital Twin
`ws://127.0.0.1:8765` (`--twin-host`, `--twin-port`, `--twin-hz 15`, `--twin-port 0` = off). A plain WebSocket (standard library
only) that sends one `hello` frame on connect (taught slot poses P1-P9, bow and flow points with joints, drop, conveyor) and then
about 15 `state` frames per second: timestamp, `robot_mode` / `robot_mode_name`, `alarm_ids`, `joints` (J1-J4, from `GetAngle`,
polled only while a client is connected), `tcp` (x, y, z, r), `do` (`conveyor`, `do9`, `do10`, `valve` = latched
vacuum / release / off), `mode` (idle / order / maintenance), `order_id`, `step` (`picking P5`, `to drop`, `bow pick`, `bow push`,
`bow release`, `lid push`, `conveyor`, `failed`, `idle`) with `step_label` / `step_index` / `step_total`, `queue`, `queue_paused`,
`estopped`, `tray` and `last_event`. Everything a client sends is ignored: no control, no reset. The twin never opens its own
connection to the robot. With no client connected nothing is built; a slow client is dropped after 1 s without delaying the robot code.

## Richer --sim and fault injection
`--sim` moves over time: MovL is a straight TCP line at 600 mm/s x speed %, MovJ / JointMovJ interpolate in joint space (300 deg/s
x speed %), `GetAngle` returns J1-J4, DO9/DO10 latch the suction with a 0.3 s vacuum delay, DO2 runs the 5 s conveyor.
The joint kinematics (`sim_kinematics.py`) are now the Digital Twin kinematics (`twin_kinematics.py`, geometry from the Dobot CAD,
validated on the taught poses with `python DigitalTwin/tools/validate_fk.py`, worst error 0.02 mm); the earlier fitted model stays as a
fallback (`SIM_KINEMATICS=fitted`). During an order the sim answers error 17 for a target outside the joint limits or the reach (maintenance moves are never
refused by it). `--sim-fault alarm17@<step number or text>` injects alarm 17 before that order step (the cycle fails with
`failed: <step>`, queue paused), `--sim-fault suction_fail@<slot>` fails the suction at that slot (the slot becomes `failed`); each
fires once, the option may be repeated. `DigitalTwin/demo_orders.py 1 9 [--port P]` sends an order like Unity and prints the statuses.

### Demo on this PC only (no hardware)
```
cd RobotControl
python robot_server.py --sim --host 127.0.0.1 --port 5016          # server + twin stream ws://127.0.0.1:8765
python DigitalTwin/demo_orders.py 1 9 --port 5016                    # order 1, then (while it runs) 5, then 1 again (rejected)
python DigitalTwin/demo_orders.py 5 --port 5016
python gem_picker.py stock --server-port 5016                        # show the tray;  ... stock reset  after refilling
```
From the Unity Editor (XR Interaction Simulator) point the app at the same server: set `GemStore.Editor.RobotHost` /
`GemStore.Editor.RobotPort` to `127.0.0.1` / `5016` (Maintenance Settings or the `GemStore/...` menus), then press Play and
pay for an order. Port 5005 stays free for a real `--arm` server.

## Digital Twin web page
See `DigitalTwin/README.md`: `python DigitalTwin/serve.py` then open http://localhost:8080 (read-only, offline, three.js vendored).
