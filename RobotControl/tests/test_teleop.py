"""robot_server maintenance against the simulated MG400 (mg400_sim.py) - the same armed code path as the real arm.
Run:  python -m unittest discover -s tests -v"""

from __future__ import annotations

import json
import math
import os
import socket
import sys
import threading
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp              # noqa: E402
import maintenance as mt             # noqa: E402
import robot_server as rs            # noqa: E402
from test_robot_server import FakeClient, order   # noqa: E402

CONFIG = os.path.join(os.path.dirname(HERE), "robot_config.json")
BUG_POSE = (-135.5, 333.3, 160.0, -5.97)
X0, Y0 = -300.0, 300.0                # well inside the allowed region: ~110 mm from the outer ring, ~55 mm from
                                       # the inner keep-out ring, with room to move +200/-40 mm x and -20 mm y


def wait_for(predicate, timeout=5.0, step=0.005):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if predicate():
            return True
        time.sleep(step)
    return False


class SimBase(unittest.TestCase):
    start = (X0, Y0, 100.0, -5.97)
    latency = (0.0, 0.0)
    query_latency = (0.0, 0.002)
    fault = 0
    ticker = True

    def setUp(self):
        self.cfg = gp.load_config(CONFIG)
        self.m = mt.load(CONFIG, self.cfg)
        self.robot = rs.make_sim_robot(self.cfg, self.m, self.start, self.latency, self.query_latency, self.fault, seed=1)
        self.robot.connect()
        self.sim = self.robot.sim
        self.lines = []
        self.server = rs.Server(self.cfg, self.robot, out=self.lines.append, maint=self.m)
        self.client = FakeClient()
        self.server.clients.append(self.client)
        self.server.start_worker(ticker=self.ticker)
        self.assertTrue(wait_for(lambda: self.server._cached()[0] is not None, 2.0))
        self.seq = 0

    def tearDown(self):
        self.server.stop()
        time.sleep(0.05)

    def send(self, msg):
        self.server.handle_message(self.client, msg)

    def teleop(self, x, y, z):
        self.seq += 1
        self.send({"type": "teleop", "seq": self.seq, "enable": True, "x": x, "y": y, "z": z, "mode": "live"})

    def stream(self, fn, seconds, hz=10.0, watch=None):
        """Sends teleop(fn(t)) at hz for seconds (like Unity does). watch(t) is called every 5 ms in between."""
        t0 = time.monotonic()
        next_send = t0
        while True:
            t = time.monotonic() - t0
            if t > seconds:
                break
            if time.monotonic() >= next_send:
                self.teleop(*fn(t))
                next_send += 1.0 / hz
            if watch:
                watch(t)
            time.sleep(0.005)

    def release(self):
        self.send({"type": "teleop", "enable": False})
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None and not self.server.following, 5.0))

    def errors(self, cmd=None):
        return [m for m in self.client.sent if m.get("type") == "cmd_error" and (cmd is None or m["cmd"] == cmd)]

    def pose(self):
        return self.sim.snapshot()["pose"]

    def commands(self, name):
        return [c for _, _, c in self.sim.log if c.startswith(name)]


class TeleopStartTests(SimBase):
    start = BUG_POSE

    def test_arm_at_the_reported_bug_pose_starts_following(self):
        self.teleop(-135.5, 333.3, 160.0)
        self.assertTrue(wait_for(lambda: self.server.following, 1.0))
        self.assertEqual(self.errors("teleop"), [])
        self.stream(lambda t: (-135.5 + 30.0 * t, 333.3, 160.0), 1.0)
        self.assertGreater(self.pose()[0], -135.5 + 15.0)
        self.release()
        self.assertIn("SpeedFactor(60)", self.commands("SpeedFactor"))         # live speed 60 % was accepted
        self.assertEqual(self.sim.errors, [])


class OutsideStartTests(SimBase):
    start = (200.0, 0.0, 100.0, 0.0)        # outside the taught outer ring (put there by hand)

    def test_teleop_is_rejected_with_the_failing_test(self):
        self.teleop(200.0, 0.0, 100.0)
        self.assertTrue(wait_for(lambda: self.errors("teleop"), 1.0))
        self.assertIn("outside the taught maintenance_boundary", self.errors("teleop")[0]["reason"])
        self.assertFalse(self.server.following)
        self.assertEqual(self.commands("MovL"), [])

    def test_move_to_start_lifts_then_crosses_into_the_boundary_at_safe_z(self):
        self.send({"type": "move_to_start", "requestId": "s1"})
        self.assertTrue(wait_for(lambda: any(m.get("type") == "move_to_start_done" for m in self.client.sent), 15))
        done = [m for m in self.client.sent if m.get("type") == "move_to_start_done"][0]
        self.assertTrue(done["at_start"])
        self.assertEqual((done["x"], done["y"], done["z"], done["r"]), self.m.start_pose)
        moves = self.commands("MovL")
        self.assertEqual(moves[0], f"MovL(200.00,0.00,{self.cfg.safe_z:.2f},0.00)")          # straight up first
        self.assertEqual(self.sim.errors, [])


class MoveToStartTests(SimBase):
    start = (X0, Y0, 20.0, 0.0)

    def test_lifts_straight_up_first_then_goes_to_the_fixed_start_pose_and_never_descends(self):
        lowest = [self.pose()[2]]
        left_xy_below_safe_z = []
        self.send({"type": "move_to_start", "requestId": "s1"})

        def done():
            x, y, z = self.pose()[:3]
            lowest[0] = min(lowest[0], z)
            if z < self.cfg.safe_z - 0.5 and math.dist((x, y), (X0, Y0)) > 0.01:
                left_xy_below_safe_z.append((x, y, z))
            return any(m.get("type") == "move_to_start_done" for m in self.client.sent)
        self.assertTrue(wait_for(done, 20))
        reply = [m for m in self.client.sent if m.get("type") == "move_to_start_done"][0]
        self.assertEqual((reply["x"], reply["y"], reply["z"], reply["r"]), self.m.start_pose)
        self.assertTrue(reply["at_start"])
        self.assertEqual(reply["requestId"], "s1")
        self.assertEqual(left_xy_below_safe_z, [], "the arm moved sideways before reaching safe z")
        self.assertGreaterEqual(lowest[0], 20.0 - 0.01)
        moves = self.commands("MovL")
        self.assertEqual(moves[0], f"MovL({X0:.2f},{Y0:.2f},{self.cfg.safe_z:.2f},0.00)")
        self.assertEqual(moves[-1], "MovL(-135.50,333.30,160.00,-5.97)")
        self.assertEqual(self.sim.errors, [])


class FollowTests(SimBase):
    def test_z_up_50mm_over_3s_moves_at_least_40mm(self):
        z0 = self.pose()[2]
        self.stream(lambda t: (X0, Y0, z0 + 50.0 * min(t / 3.0, 1.0)), 3.3)
        self.assertGreaterEqual(self.pose()[2] - z0, 40.0)
        self.release()

    def test_streaming_keeps_the_motion_continuous_and_lag_small(self):
        lags = []
        x0 = self.pose()[0]

        def target(t):
            return x0 + 100.0 * min(t / 2.0, 1.0), Y0, 100.0

        def watch(t):
            if 0.5 < t < 2.0:
                lags.append(target(t)[0] - self.pose()[0])
        self.stream(target, 2.5, watch=watch)
        self.assertLess(max(lags), 60.0, f"max lag {max(lags):.1f} mm")
        self.assertAlmostEqual(self.pose()[0], x0 + 100.0, delta=self.m.min_move_mm + 0.5)
        self.release()
        self.assertGreaterEqual(self.server.stats["segments"], 5)

    def test_latest_target_wins_and_the_arm_turns_after_at_most_one_segment(self):
        x0 = self.pose()[0]
        self.teleop(x0 + 30.0, Y0, 100.0)                  # to +x ...
        self.assertTrue(wait_for(lambda: self.pose()[0] > x0 + 3.0, 2.0))
        # within max_jump_mm of the +30 target, so this is a direction reversal, not a guarded jump
        self.teleop(x0 - 40.0, Y0, 100.0)                  # ... then the hand goes back to -x
        furthest = [x0]

        def back():
            self.teleop(x0 - 40.0, Y0, 100.0)
            furthest[0] = max(furthest[0], self.pose()[0])
            return abs(self.pose()[0] - (x0 - 40.0)) < self.m.min_move_mm + 0.5
        self.assertTrue(wait_for(back, 5.0, 0.05))
        self.assertLess(furthest[0] - x0, 2 * self.m.step_mm + 1.0)      # never chased the stale +150 target
        self.release()

    def test_far_outside_targets_are_clamped_and_the_arm_never_leaves_the_boundary(self):
        outside = []

        def watch(_t):
            x, y = self.pose()[:2]
            if not mt.region_inside(self.m.boundary.outer_allowed, self.m.boundary.inner_allowed, x, y, 0.5):
                outside.append((x, y))
        self.stream(lambda t: (500.0, 800.0, 100.0), 3.0, watch=watch)
        states = [m for m in self.client.sent if m.get("type") == "teleop_state" and m.get("clamped")]
        self.assertTrue(states)
        self.assertIn("Limit reached", states[0]["reason"])
        self.assertTrue(mt.inside(self.m.boundary.outer_allowed, states[0]["x"], states[0]["y"], 0.01))   # rounded to 0.01 mm in the message
        self.assertEqual(outside, [])
        self.assertLess(mt.distance_to_edge(self.m.boundary.outer_allowed, *self.pose()[:2]), self.m.min_move_mm + 0.5)
        self.assertEqual(self.sim.errors, [])
        self.release()

    def test_z_targets_out_of_range_are_clamped_never_rejected(self):
        self.stream(lambda t: (X0, Y0, 900.0), 1.5)
        self.assertEqual(self.errors("teleop"), [])
        self.assertAlmostEqual(self.pose()[2], self.cfg.safe_z, delta=self.m.min_move_mm + 0.5)
        self.stream(lambda t: (X0, Y0, -900.0), 2.0)
        self.assertGreaterEqual(self.pose()[2], mt.z_low(self.m) - 0.01)
        self.release()

    def test_release_stops_with_reset_robot_and_clears_the_queue(self):
        self.stream(lambda t: (X0 + 200.0 * t, Y0, 100.0), 0.6)
        self.send({"type": "teleop", "enable": False})
        self.assertTrue(wait_for(lambda: "ResetRobot()" in self.commands("ResetRobot"), 2.0))
        self.assertTrue(wait_for(lambda: self.sim.snapshot()["queue"] == 0, 1.0))
        self.assertNotIn("EmergencyStop()", self.commands("EmergencyStop"))


class ZjogServerTests(SimBase):
    """Part A: thumbstick Z jog through the server (the same code path server_test.py's zjog step uses)."""

    def zjog(self, vz):
        self.seq += 1
        self.send({"type": "zjog", "seq": self.seq, "vz": vz})

    def stream_zjog(self, vz, seconds, hz=10.0, watch=None):
        """Sends zjog(vz) at hz for seconds (like Unity's thumbstick), mirroring SimBase.stream for teleop."""
        t0 = time.monotonic()
        next_send = t0
        while True:
            t = time.monotonic() - t0
            if t > seconds:
                break
            if time.monotonic() >= next_send:
                self.zjog(vz)
                next_send += 1.0 / hz
            if watch:
                watch(t)
            time.sleep(0.005)

    def release_zjog(self):
        self.zjog(0.0)
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None, 3.0))

    def test_xy_and_r_stay_locked_while_z_moves(self):
        x0, y0, z0, r0 = self.pose()
        self.stream_zjog(-10.0, 1.0)
        x, y, z, r = self.pose()
        self.assertAlmostEqual(x, x0, delta=0.5)
        self.assertAlmostEqual(y, y0, delta=0.5)
        self.assertAlmostEqual(r, r0, delta=0.5)
        self.assertLess(z, z0 - 3.0)
        self.release_zjog()

    def test_dead_zone_does_not_move(self):
        z0 = self.pose()[2]
        self.stream_zjog(0.0, 0.6)       # inside the dead zone (0): the job runs, but z never moves
        self.assertAlmostEqual(self.pose()[2], z0, delta=0.5)
        self.release_zjog()

    def test_floor_slowdown_still_reaches_and_stops_at_the_floor(self):
        self.stream(lambda t: (X0, Y0, mt.z_low(self.m) + 5.0), 2.0)   # get close to the floor first
        self.release()
        self.stream_zjog(-30.0, 3.0)
        self.assertAlmostEqual(self.pose()[2], mt.z_low(self.m), delta=0.6)
        states = [m for m in self.client.sent if m.get("type") == "zjog_state" and m.get("reason")]
        self.assertTrue(any("Limit reached" in m["reason"] for m in states))
        self.release_zjog()

    def test_rejected_while_following(self):
        self.stream(lambda t: (X0, Y0, 120.0), 0.3)
        self.assertTrue(self.server.following)
        self.zjog(-10.0)
        self.assertTrue(wait_for(lambda: self.errors("zjog"), 2.0))
        self.assertIn("follow", self.errors("zjog")[-1]["reason"])
        self.release()

    def test_pressing_primary_switches_from_zjog_back_to_follow(self):
        self.stream_zjog(-10.0, 0.5)
        self.assertTrue(self.server.zjogging)
        self.teleop(X0, Y0, 120.0)
        self.assertTrue(wait_for(lambda: self.server.following and not self.server.zjogging, 2.0))
        self.release()

    def test_busy_with_move_to_start_or_an_order(self):
        self.stream_zjog(-10.0, 0.5)
        self.assertTrue(self.server.zjogging)
        self.send(order("o1", 1))
        self.assertEqual(self.client.statuses("o1")[-1][0], "error")
        self.release_zjog()


class ZjogWatchdogTests(SimBase):
    ticker = False

    def setUp(self):
        self.now = [1000.0]
        super().setUp()
        self.server.clock = lambda: self.now[0]

    def zjog(self, vz):
        self.seq += 1
        self.send({"type": "zjog", "seq": self.seq, "vz": vz})

    def test_watchdog_uses_receipt_time_not_processing_time(self):
        original = self.server._on_zjog

        def slow(client, msg):
            self.now[0] += 1.0
            original(client, msg)
        self.server._on_zjog = slow
        self.zjog(-10.0)
        self.assertEqual(self.server.last_zjog_receipt, 1000.0)
        self.assertTrue(wait_for(lambda: self.server.zjogging, 1.0))
        self.now[0] = 1000.0 + 0.45
        self.server.tick()
        self.assertTrue(self.server.zjogging)
        self.now[0] = 1000.0 + 0.55
        self.server.tick()
        self.assertFalse(self.server.zjogging)
        reasons = [m.get("reason", "") for m in self.client.sent if m.get("type") == "zjog_state"]
        self.assertTrue(any("watchdog" in r for r in reasons))


class RjogServerTests(SimBase):
    """R jog: thumbstick X rides on the zjog stream as vr (deg/s)."""

    def jog(self, vz=0.0, vr=0.0):
        self.seq += 1
        self.send({"type": "zjog", "seq": self.seq, "vz": vz, "vr": vr})

    def stream_jog(self, seconds, vz=0.0, vr=0.0, hz=10.0):
        t0 = time.monotonic()
        next_send = t0
        while time.monotonic() - t0 <= seconds:
            if time.monotonic() >= next_send:
                self.jog(vz, vr)
                next_send += 1.0 / hz
            time.sleep(0.005)

    def release_jog(self):
        self.jog(0.0, 0.0)
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None, 3.0))

    def test_plus_and_minus_r_rotate_with_xyz_locked(self):
        x0, y0, z0, r0 = self.pose()
        self.stream_jog(1.5, vr=20.0)            # ~0.5 s of it is the first-move setup
        x, y, z, r1 = self.pose()
        self.assertGreater(r1, r0 + 8.0)
        self.assertAlmostEqual(x, x0, delta=0.5)
        self.assertAlmostEqual(y, y0, delta=0.5)
        self.assertAlmostEqual(z, z0, delta=0.5)
        self.stream_jog(1.0, vr=-20.0)
        self.assertLess(self.pose()[3], r1 - 8.0)
        self.release_jog()
        text = "\n".join(self.lines)
        self.assertIn("<- rjog: +r (vr +20.0 deg/s)", text)
        self.assertIn("<- rjog: -r (vr -20.0 deg/s)", text)
        self.assertEqual(self.errors("zjog"), [])

    def test_release_holds_r_and_old_messages_without_vr_keep_r_locked(self):
        self.stream_jog(0.5, vr=20.0)
        self.stream_jog(0.4, vr=0.0)
        r_hold = self.pose()[3]
        self.send({"type": "zjog", "seq": 999, "vz": 0.0})       # no vr at all (older client): r must not move
        self.stream_jog(0.5, vr=0.0)
        self.assertAlmostEqual(self.pose()[3], r_hold, delta=0.3)
        self.release_jog()
        self.assertIn("<- rjog: released (vr 0) - r holds", "\n".join(self.lines))

    def test_speed_is_capped(self):
        r0 = self.pose()[3]
        self.stream_jog(1.0, vr=500.0)
        self.release_jog()
        self.assertLess(self.pose()[3] - r0, self.m.rjog_max_speed_deg_s * 1.3 + 1.0)

    def test_clamped_at_the_r_limit(self):
        self.stream_jog(7.0, vr=self.m.rjog_max_speed_deg_s)    # -5.97 + ~130 > r max 90
        self.assertTrue(wait_for(lambda: abs(self.pose()[3] - self.m.rjog_r_max_deg) < 0.6, 2.0))
        self.assertIn(f"rjog: r clamped (r max) to {self.m.rjog_r_max_deg:.1f}", "\n".join(self.lines))
        states = [m for m in self.client.sent if m.get("type") == "zjog_state" and m.get("reason")]
        self.assertTrue(any("r max" in m["reason"] for m in states))
        self.release_jog()

    def test_rejected_while_estop_is_active(self):
        self.send({"type": "estop"})
        self.assertTrue(wait_for(lambda: self.server.estopped, 2.0))
        r0 = self.pose()[3]
        self.jog(vr=20.0)
        self.assertTrue(wait_for(lambda: self.errors("zjog"), 2.0))
        self.assertIn("E-STOP", self.errors("zjog")[-1]["reason"])
        self.assertIn("!! rjog rejected: E-STOP active", "\n".join(self.lines))
        time.sleep(0.3)
        self.assertFalse(self.server.zjogging)
        self.assertAlmostEqual(self.pose()[3], r0, delta=0.1)

    def test_rejected_while_following(self):
        self.stream(lambda t: (X0, Y0, 120.0), 0.3)
        self.assertTrue(self.server.following)
        self.jog(vr=20.0)
        self.assertTrue(wait_for(lambda: self.errors("zjog"), 2.0))
        self.assertIn("follow", self.errors("zjog")[-1]["reason"])
        self.assertIn("!! rjog rejected: rejected: real-time follow is active", "\n".join(self.lines))
        self.release()

    def test_bad_vr_is_rejected(self):
        self.jog(vr="fast")
        self.assertTrue(wait_for(lambda: self.errors("zjog"), 2.0))
        self.assertIn("vr must be a number", self.errors("zjog")[-1]["reason"])
        self.assertFalse(self.server.zjogging)


class RjogWatchdogTests(SimBase):
    ticker = False

    def setUp(self):
        self.now = [1000.0]
        super().setUp()
        self.server.clock = lambda: self.now[0]

    def test_watchdog_stops_the_rotation_when_messages_stop(self):
        self.send({"type": "zjog", "seq": 1, "vz": 0.0, "vr": 20.0})
        self.assertTrue(wait_for(lambda: self.server.zjogging, 1.0))
        r_start = self.pose()[3]
        self.assertTrue(wait_for(lambda: self.pose()[3] > r_start + 2.0, 2.0))   # rotating
        self.now[0] = 1000.0 + self.m.zjog_timeout_s + 0.05
        self.server.tick()
        self.assertFalse(self.server.zjogging)
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None, 3.0))
        time.sleep(0.3)
        r_stop = self.pose()[3]
        time.sleep(0.5)
        self.assertAlmostEqual(self.pose()[3], r_stop, delta=0.1)               # nothing more is sent
        reasons = [m.get("reason", "") for m in self.client.sent if m.get("type") == "zjog_state"]
        self.assertTrue(any("watchdog" in r for r in reasons))


class StartCheckTests(SimBase):
    fault = 1

    def test_a_move_that_is_accepted_but_never_starts_is_reported_within_a_second(self):
        t0 = time.monotonic()
        self.stream(lambda t: (X0 + 30.0, Y0, 100.0), 1.2)
        errors = self.errors("teleop")
        self.assertTrue(errors, "no error reported")
        self.assertIn("did not start within 0.5 s", errors[0]["reason"])
        self.assertLess(time.monotonic() - t0, 2.0)
        self.assertGreaterEqual(self.sim.moves_dropped, 1)
        self.assertIn("ResetRobot()", self.commands("ResetRobot"))      # stopped normally, no EmergencyStop
        self.assertEqual(self.commands("EmergencyStop"), [])
        self.assertFalse(self.server.following)            # still held: no automatic restart after a failure
        reasons = [m.get("reason", "") for m in self.client.sent if m.get("type") == "teleop_state"]
        self.assertTrue(any("release A/X and press again" in r for r in reasons))
        self.release()
        self.stream(lambda t: (X0 + 30.0, Y0, 100.0), 1.0)    # re-press: the controller was reset, it moves now
        self.assertGreater(self.pose()[0], X0 + 25.0)
        self.release()


class WatchdogTests(SimBase):
    ticker = False

    def setUp(self):
        self.now = [1000.0]
        super().setUp()
        self.server.clock = lambda: self.now[0]

    def test_watchdog_uses_receipt_time_not_processing_time(self):
        original = self.server._on_teleop

        def slow(client, msg):                 # processing takes "1 s" of server time
            self.now[0] += 1.0
            original(client, msg)
        self.server._on_teleop = slow
        self.teleop(X0, Y0, 100.0)
        self.assertEqual(self.server.last_teleop_receipt, 1000.0)      # stamped BEFORE processing
        self.assertTrue(wait_for(lambda: self.server.following, 1.0))
        self.now[0] = 1000.0 + 0.45
        self.server.tick()
        self.assertTrue(self.server.following)
        self.now[0] = 1000.0 + 0.55
        self.server.tick()
        self.assertFalse(self.server.following)
        reasons = [m.get("reason", "") for m in self.client.sent if m.get("type") == "teleop_state"]
        self.assertTrue(any("watchdog" in r for r in reasons))


class RealTimeWatchdogTests(SimBase):
    def test_stops_within_watchdog_plus_one_tick_after_messages_stop(self):
        self.stream(lambda t: (X0 + 20 * t, Y0, 100.0), 0.5)
        t_last = time.monotonic()
        self.assertTrue(self.server.following)
        self.assertTrue(wait_for(lambda: not self.server.following, 2.0))
        self.assertLess(time.monotonic() - t_last, self.m.timeout_s + 0.25)


class GripTests(SimBase):
    def grip(self, on, rid):
        self.send({"type": "grip", "on": on, "requestId": rid})

    def states(self):
        return [m for m in self.client.sent if m.get("type") == "grip_state"]

    def test_sequence_cooldown_and_never_both_on(self):
        self.grip(True, "g1")
        self.assertTrue(wait_for(lambda: self.states(), 3.0))
        self.assertEqual([(i, v) for _, i, v in self.sim.do_history], [(10, 0), (9, 1), (9, 0)])
        (t_on, _, _), (t_off, _, _) = self.sim.do_history[1], self.sim.do_history[2]
        self.assertGreaterEqual(t_off - t_on, self.cfg.vacuum_pulse_s - 0.01)
        self.assertTrue(self.server.pose_message()["grip"])
        self.grip(False, "g2")                                  # too soon
        self.assertIn("Wait", self.errors("grip")[0]["reason"])
        time.sleep(self.m.grip_cooldown_s)
        self.grip(False, "g3")
        self.assertTrue(wait_for(lambda: len(self.states()) == 2, 3.0))
        self.assertEqual([(i, v) for _, i, v in self.sim.do_history[3:]], [(9, 0), (10, 1), (10, 0)])
        self.assertFalse(self.server.pose_message()["grip"])
        self.assertEqual(self.sim.valve_violations, 0)

    def test_grip_while_following_does_not_stop_the_arm(self):
        x0 = self.pose()[0]
        sent = [False]

        def watch(t):
            if t > 0.3 and not sent[0]:
                sent[0] = True
                self.grip(True, "g1")
        self.stream(lambda t: (x0 + 60.0 * t, Y0, 100.0), 1.5, watch=watch)
        self.assertTrue(self.states())
        self.assertGreater(self.pose()[0], x0 + 50.0)
        self.assertTrue(self.server.following)
        self.release()


class EStopTests(SimBase):
    def test_estop_latches_until_reset_and_stops_the_arm(self):
        self.stream(lambda t: (X0 + 100 * t, Y0, 100.0), 0.5)
        self.send({"type": "estop"})
        self.server.join_safety_io()
        self.assertFalse(self.server.following)
        self.assertIn("ResetRobot()", self.commands("ResetRobot"))
        self.assertEqual(self.sim.snapshot()["queue"], 0)
        self.assertEqual((self.sim.do.get(9), self.sim.do.get(10)), (0, 0))
        self.teleop(X0, Y0, 100.0)
        self.assertIn("E-STOP active", self.errors("teleop")[-1]["reason"])
        self.send({"type": "grip", "on": True})
        self.assertIn("E-STOP active", self.errors("grip")[-1]["reason"])
        self.send({"type": "estop_reset"})
        self.server.join_safety_io()
        self.stream(lambda t: (X0, Y0 - 20.0, 100.0), 1.0)
        self.assertTrue(self.server.following)
        self.release()


class BusyTests(SimBase):
    def test_orders_and_maintenance_are_mutually_exclusive(self):
        self.stream(lambda t: (X0, Y0, 120.0), 0.3)
        self.send(order("o1", 1))
        self.assertEqual(self.client.statuses("o1")[-1][0], "error")
        self.assertIn("busy", self.client.statuses("o1")[-1][1])
        self.release()


class SlowRobotResponsivenessTests(SimBase):
    """A slow controller (100-150 ms per reply) must never slow down get_pose: it is answered from the cache."""
    latency = (0.10, 0.15)
    query_latency = (0.10, 0.15)

    def test_get_pose_over_tcp_answers_under_50ms_while_a_move_runs(self):
        sock = self.server.listen("127.0.0.1", 0)
        port = sock.getsockname()[1]
        threading.Thread(target=self.server.accept_loop, args=(sock,), daemon=True).start()
        conn = socket.create_connection(("127.0.0.1", port), timeout=5)
        conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        reader = conn.makefile("rb")
        try:
            def call(obj, want):
                t0 = time.perf_counter()
                conn.sendall((json.dumps(obj) + "\n").encode())
                while True:
                    reply = json.loads(reader.readline())
                    if reply.get("requestId") == want:
                        return reply, time.perf_counter() - t0
            conn.sendall(b'{"type":"move_to_start","requestId":"m1"}\n')
            self.assertTrue(wait_for(lambda: self.server.maint_owner == "oneshot", 2.0))
            times = []
            for i in range(20):
                pose, dt = call({"type": "get_pose", "requestId": f"p{i}"}, f"p{i}")
                times.append(dt)
                time.sleep(0.02)
            self.assertLess(max(times), 0.050, f"slowest get_pose {max(times) * 1000:.1f} ms")
        finally:
            conn.close()
            sock.close()


class PollRateTests(SimBase):
    query_latency = (0.003, 0.010)       # the --sim default

    def test_feedback_poller_reaches_20_hz(self):
        time.sleep(2.0)
        self.assertGreaterEqual(self.server.poll_rate(), 20.0)
        _, _, age, _ = self.server._cached()
        self.assertLess(age, 0.1)


if __name__ == "__main__":
    unittest.main()
