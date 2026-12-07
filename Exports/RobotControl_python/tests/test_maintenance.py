"""Tests for the maintenance (AR teleop) commands: geometry/config/plans, and robot_server with a fake robot.
Run:  python -m unittest discover -s tests -v"""

from __future__ import annotations

import math
import os
import sys
import threading
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp              # noqa: E402
import maintenance as mt             # noqa: E402
from test_robot_server import Base, CONFIG, order   # noqa: E402


def cfg():
    return gp.load_config(CONFIG)


def wait_for(predicate, timeout=5.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if predicate():
            return True
        time.sleep(0.005)
    return False


class GeometryTests(unittest.TestCase):
    def test_default_area_contains_every_pick_and_a_40mm_margin(self):
        c = cfg()
        area = mt.default_area(c.picks, 40.0)
        for pose in c.picks.values():
            self.assertTrue(mt.inside(area, pose[0], pose[1]))
        xs = [p[0] for p in c.picks.values()]
        self.assertTrue(mt.inside(area, min(xs) - 39.0, c.picks[9][1]))
        self.assertFalse(mt.inside(area, min(xs) - 45.0, c.picks[9][1]))

    def test_convex_hull_drops_interior_points(self):
        hull = mt.convex_hull([(0, 0), (10, 0), (10, 10), (0, 10), (5, 5), (5, 0.0)])
        self.assertEqual(sorted(hull), [(0, 0), (0, 10), (10, 0), (10, 10)])

    def test_clamp_moves_an_outside_point_to_the_edge_and_keeps_inside_points(self):
        area = ((0.0, 0.0), (100.0, 0.0), (100.0, 100.0), (0.0, 100.0))
        self.assertEqual(mt.clamp_to_area(area, 50, 50), (50, 50, False))
        x, y, clamped = mt.clamp_to_area(area, 150, 50)
        self.assertTrue(clamped)
        self.assertAlmostEqual(x, 100.0)
        self.assertAlmostEqual(y, 50.0)
        x, y, clamped = mt.clamp_to_area(area, -30, -40)
        self.assertEqual((round(x, 6), round(y, 6), clamped), (0.0, 0.0, True))
        self.assertTrue(mt.inside(area, x, y))


class ConfigTests(unittest.TestCase):
    def test_defaults_from_the_config_file(self):
        c = cfg()
        m = mt.load(CONFIG, c)
        self.assertAlmostEqual(m.hover_z, m.pick_z + 40.0)
        self.assertLessEqual(m.speed_percent, 20)
        self.assertEqual(len(m.calib_points), 4)
        for pose in m.calib_points:
            self.assertAlmostEqual(pose[2], m.pick_z + 20.0)
            self.assertTrue(mt.inside(m.area, pose[0], pose[1]))

    def test_teleop_speed_above_20_is_refused(self):
        with self.assertRaises(gp.ConfigError):
            mt.build(cfg(), {"teleop_speed_percent": 25})

    def test_calibration_points_must_be_four_spanning_an_area_inside_the_area(self):
        with self.assertRaises(gp.ConfigError):      # on one line
            mt.build(cfg(), {"calib_points": [[-114, 263, 0, 0], [-150, 263, 0, 0], [-170, 263, 0, 0], [-190, 263, 0, 0]]})
        with self.assertRaises(gp.ConfigError):      # one outside the area
            mt.build(cfg(), {"calib_points": [[-114, 263, 0, 0], [-194, 262, 0, 0], [-150, 330, 0, 0], [500, 500, 0, 0]]})
        with self.assertRaises(gp.ConfigError):      # three is not enough any more
            mt.build(cfg(), {"calib_points": [[-114, 263, 0, 0], [-194, 262, 0, 0], [-150, 330, 0, 0]]})

    def test_default_calibration_points_are_the_inset_corners_of_the_gem_area(self):
        c = cfg()
        m = mt.build(c, {})
        self.assertEqual(len(m.calib_points), 4)
        xs = [p[0] for p in c.picks.values()]
        ys = [p[1] for p in c.picks.values()]
        for x, y, z, _r in m.calib_points:
            self.assertAlmostEqual(z, m.pick_z + 20.0)
            self.assertTrue(min(xs) < x < max(xs) and min(ys) < y < max(ys))      # inside the grid (inset)
        # the four are spread: each pair is far apart and the polygon they span is big
        for i in range(4):
            for j in range(i + 1, 4):
                self.assertGreater(math.hypot(m.calib_points[i][0] - m.calib_points[j][0], m.calib_points[i][1] - m.calib_points[j][1]), 40.0)
        # the shipped config lists the same four
        shipped = mt.load(CONFIG, c).calib_points
        for a, b in zip(shipped, m.calib_points):
            self.assertAlmostEqual(a[0], b[0], delta=0.1)
            self.assertAlmostEqual(a[1], b[1], delta=0.1)

    def test_pick_here_plan_descends_slowly_and_reuses_the_drop_steps(self):
        c = cfg()
        m = mt.load(CONFIG, c)
        plan = mt.pick_here_plan(c, m, (-150.0, 300.0, m.hover_z, -5.0))
        kinds = [s.kind for s in plan.steps]
        self.assertEqual(kinds[:7], ["setup", "movl", "speed", "movl", "grip_on", "speed", "movl"])
        self.assertAlmostEqual(plan.steps[1].target[2], m.pick_z + 10.0)       # fast to +10 mm
        self.assertEqual(plan.steps[2].arg, m.slow_speed_percent)               # last 10 mm at 5 %
        self.assertAlmostEqual(plan.steps[3].target[2], m.pick_z)
        self.assertEqual(plan.steps[5].arg, c.speed_percent)                     # speed back
        self.assertEqual(plan.steps[6].target, (-150.0, 300.0, c.safe_z, -5.0))  # up to safe_z at the same x, y
        self.assertEqual([(s.kind, s.target) for s in plan.steps[7:]],
                         [(s.kind, s.target) for s in gp.drop_steps(c)])         # shared, not copied
        self.assertTrue(all(s.item == 1 for s in plan.steps))

    def test_pick_here_outside_the_area_is_refused(self):
        c = cfg()
        m = mt.load(CONFIG, c)
        with self.assertRaises(mt.MaintError):
            mt.pick_here_plan(c, m, (500.0, 0.0, m.hover_z, 0.0))


class ServerBase(Base):
    def gated(self):
        """Make dry-run steps wait for the test (so a command stays 'running')."""
        gate, started = threading.Event(), threading.Event()

        def sleep(_s):
            started.set()
            gate.wait(10)
        self.server.sleep = sleep
        return gate, started

    def last(self, kind):
        found = [m for m in self.client.sent if m.get("type") == kind]
        return found[-1] if found else None

    def wait_owner_free(self):
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None), "maintenance never finished")


class PoseAndCalibrationTests(ServerBase):
    def test_robot_pose_message_fields_and_stream(self):
        msg = self.server.pose_message()
        self.assertEqual(sorted(msg), ["grip", "mode", "moving", "r", "type", "x", "y", "z"])
        self.assertEqual(msg["type"], "robot_pose")
        self.assertEqual((msg["x"], msg["y"], msg["z"], msg["r"]), tuple(round(v, 2) for v in self.cfg.safe_pose))
        self.assertFalse(msg["grip"])
        self.server.tick()
        self.assertEqual(self.client.sent[-1]["type"], "robot_pose")

    def test_calib_goto_moves_to_the_point_and_replies_calib_ready(self):
        m = self.server.maint
        for index in range(4):
            self.send({"type": "calib_goto", "index": index})
            self.assertTrue(wait_for(lambda i=index: any(x.get("type") == "calib_ready" and x["index"] == i
                                                          for x in self.client.sent)))
            ready = self.last("calib_ready")
            self.assertEqual((ready["x"], ready["y"], ready["z"]), tuple(round(v, 2) for v in m.calib_points[index][:3]))
            self.wait_owner_free()
        self.assertEqual(self.server.pose_message()["z"], round(m.calib_points[3][2], 2))

    def test_calib_goto_bad_index_is_rejected_without_motion(self):
        before = self.server.sim_pose
        for bad in (4, -1, "1", None, True):
            self.send({"type": "calib_goto", "index": bad})
        errors = [m for m in self.client.sent if m.get("type") == "cmd_error"]
        self.assertEqual(len(errors), 5)
        self.assertEqual(self.server.sim_pose, before)
        self.assertIsNone(self.last("calib_ready"))

    def test_goto_xy_inside_goes_to_hover_z_and_outside_is_rejected(self):
        m = self.server.maint
        x, y = self.cfg.picks[5][0], self.cfg.picks[5][1]
        self.send({"type": "goto_xy", "x": x, "y": y})
        self.assertTrue(wait_for(lambda: self.last("goto_done") is not None))
        self.assertEqual(self.server.sim_pose[:3], (x, y, m.hover_z))
        self.wait_owner_free()
        pose = self.server.sim_pose
        self.send({"type": "goto_xy", "x": 400.0, "y": 0.0})
        self.assertEqual(self.last("cmd_error")["cmd"], "goto_xy")
        self.assertIn("outside the maintenance area", self.last("cmd_error")["reason"])
        self.assertEqual(self.server.sim_pose, pose)
        self.send({"type": "goto_xy", "x": "a", "y": 1})
        self.assertEqual(len([m for m in self.client.sent if m.get("type") == "cmd_error"]), 2)


class PickHereTests(ServerBase):
    def go_to(self, x, y):
        self.send({"type": "goto_xy", "x": x, "y": y})
        self.assertTrue(wait_for(lambda: self.last("goto_done") is not None))
        self.wait_owner_free()

    def test_pick_here_acks_reports_picking_packing_done_and_ends_parked(self):
        self.go_to(-150.0, 300.0)
        self.send({"type": "pick_here", "requestId": "P1"})
        self.assertTrue(wait_for(lambda: any(s[0] == "done" for s in self.client.statuses("P1"))))
        self.assertIn({"type": "ack", "requestId": "P1", "orderId": "P1"}, self.client.sent)
        self.assertEqual([s for s, _ in self.client.statuses("P1")], ["picking", "packing", "done"])
        self.assertEqual(self.server.sim_pose, tuple(self.cfg.safe_pose))
        self.assertFalse(self.server.sim_grip)
        self.assertIn("MovL down to -19.6 (slow", self.text)
        self.wait_owner_free()

    def test_pick_here_outside_the_area_is_rejected(self):
        self.server.sim_pose = (300.0, 0.0, 20.0, 0.0)
        self.send({"type": "pick_here", "requestId": "P2"})
        self.assertTrue(wait_for(lambda: self.client.statuses("P2")))
        self.assertEqual(self.client.statuses("P2")[-1][0], "error")
        self.assertIn("outside the maintenance area", self.client.statuses("P2")[-1][1])
        self.wait_owner_free()

    def test_place_here_lowers_releases_and_lifts(self):
        self.go_to(-150.0, 300.0)
        self.server.sim_grip = True
        self.send({"type": "place_here", "requestId": "L1"})
        self.assertTrue(wait_for(lambda: any(s[0] == "done" for s in self.client.statuses("L1"))))
        self.assertFalse(self.server.sim_grip)
        self.assertAlmostEqual(self.server.sim_pose[2], self.server.maint.hover_z)
        self.assertEqual((self.server.sim_pose[0], self.server.sim_pose[1]), (-150.0, 300.0))


class BusyTests(ServerBase):
    def test_maintenance_is_rejected_while_a_customer_order_runs(self):
        gate, started = self.gated()
        self.send(order("8001", 1))
        self.assertTrue(started.wait(5))
        for message in ({"type": "goto_xy", "x": -150.0, "y": 300.0}, {"type": "calib_goto", "index": 0},
                        {"type": "pick_here", "requestId": "B1"}, {"type": "teleop", "enable": True, "x": -150, "y": 300}):
            self.send(message)
        reasons = [m["reason"] for m in self.client.sent if m.get("type") == "cmd_error"]
        self.assertEqual(len(reasons), 4)
        self.assertTrue(all("robot busy" in r for r in reasons), reasons)
        self.assertFalse(self.server.following)
        gate.set()
        self.assertTrue(self.server.wait_idle(10))

    def test_an_order_is_rejected_while_maintenance_runs(self):
        gate, started = self.gated()
        self.send({"type": "goto_xy", "x": -150.0, "y": 300.0})
        self.assertTrue(started.wait(5))
        self.send(order("8002", 1))
        self.assertEqual(self.client.statuses("8002")[-1][0], "error")
        self.assertIn("robot busy", self.client.statuses("8002")[-1][1])
        self.send({"type": "pick_here", "requestId": "B2"})
        self.assertIn("another maintenance command", self.last("cmd_error")["reason"])
        gate.set()
        self.assertTrue(wait_for(lambda: self.last("goto_done") is not None))
        self.wait_owner_free()
        self.run_order(order("8003", 2))
        self.assertEqual(self.client.statuses("8003")[-1][0], "done")


class FollowTests(ServerBase):
    def setUp(self):
        super().setUp()
        self.moves = []
        original = self.server._arm_move

        def recording(kind, target):
            self.moves.append(target)
            return original(kind, target)
        self.server._arm_move = recording
        self.server.dry_delay = 0.0

    def teleop(self, x, y, seq=1):
        self.send({"type": "teleop", "seq": seq, "enable": True, "x": x, "y": y, "z": 99, "r": 0, "grip": False})

    def test_follow_moves_to_hover_z_with_fixed_r_and_ignores_z_from_the_message(self):
        m = self.server.maint
        self.teleop(-150.0, 300.0)
        self.assertTrue(wait_for(lambda: self.moves))
        self.assertEqual(self.moves[0], (-150.0, 300.0, m.hover_z, m.teleop_r))
        self.assertTrue(self.server.following)
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()
        self.assertFalse(self.server.following)

    def test_latest_target_wins(self):
        gate = threading.Event()
        original = self.server._arm_move

        started = []

        def slow(kind, target):
            started.append(target)
            gate.wait(5)
            return original(kind, target)
        self.server._arm_move = slow
        self.teleop(-140.0, 280.0, 1)
        self.assertTrue(wait_for(lambda: len(started) == 1))
        for seq, (x, y) in enumerate([(-150.0, 290.0), (-160.0, 300.0), (-170.0, 310.0)], 2):
            self.teleop(x, y, seq)
        gate.set()
        self.assertTrue(wait_for(lambda: len(started) == 2))
        self.assertTrue(wait_for(lambda: len(self.moves) == 2))
        self.assertEqual(self.moves[1][:2], (-170.0, 310.0))      # the two in-between targets were skipped
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()

    def test_targets_closer_than_3mm_to_the_goal_are_ignored(self):
        self.teleop(-150.0, 300.0)
        self.assertTrue(wait_for(lambda: len(self.moves) == 1))
        self.teleop(-150.0, 302.0, 2)
        time.sleep(0.15)
        self.assertEqual(len(self.moves), 1)
        self.teleop(-150.0, 304.0, 3)
        self.assertTrue(wait_for(lambda: len(self.moves) == 2))
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()

    def test_no_teleop_message_for_half_a_second_stops_following(self):
        self.teleop(-150.0, 300.0)
        self.assertTrue(wait_for(lambda: self.moves))
        self.now += 0.3
        self.server.tick()
        self.assertTrue(self.server.following)
        self.now += 0.3                       # 0.6 s since the last message
        self.server.tick()
        self.assertFalse(self.server.following)
        states = [m for m in self.client.sent if m.get("type") == "teleop_state" and not m["following"]]
        self.assertTrue(states and "no teleop message" in states[0]["reason"])
        self.wait_owner_free()

    def test_a_message_every_100ms_keeps_following(self):
        self.teleop(-150.0, 300.0)
        for i in range(6):
            self.now += 0.1
            self.teleop(-150.0, 300.0 + i, i + 2)
            self.server.tick()
        self.assertTrue(self.server.following)
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()

    def test_targets_outside_the_area_are_clamped_and_reported(self):
        self.teleop(400.0, 0.0)
        self.assertTrue(wait_for(lambda: self.moves))
        x, y = self.moves[0][:2]
        self.assertTrue(mt.inside(self.server.maint.area, x, y))
        self.assertTrue(any(m.get("type") == "teleop_state" and m.get("clamped") for m in self.client.sent))
        self.assertIn("clamped", self.text)
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()

    def test_pick_here_while_following_stops_the_follow_first(self):
        self.teleop(-150.0, 300.0)
        self.assertTrue(wait_for(lambda: self.moves))
        self.send({"type": "pick_here", "requestId": "F1"})
        self.assertTrue(wait_for(lambda: any(s[0] == "done" for s in self.client.statuses("F1"))))
        self.assertFalse(self.server.following)
        self.wait_owner_free()

    def test_estop_stops_following_and_blocks_maintenance_until_reset(self):
        self.teleop(-150.0, 300.0)
        self.assertTrue(wait_for(lambda: self.moves))
        self.send({"type": "estop"})
        self.assertTrue(wait_for(lambda: not self.server.following))
        self.wait_owner_free()
        n = len(self.moves)
        self.teleop(-160.0, 310.0, 9)
        self.send({"type": "goto_xy", "x": -150.0, "y": 300.0})
        self.send({"type": "pick_here", "requestId": "E1"})
        self.assertEqual(len(self.moves), n)
        reasons = [m["reason"] for m in self.client.sent if m.get("type") == "cmd_error"]
        self.assertEqual(len(reasons), 3)
        self.assertTrue(all("E-STOP" in r for r in reasons))
        self.send({"type": "estop_reset"})
        self.teleop(-150.0, 300.0, 10)
        self.assertTrue(wait_for(lambda: len(self.moves) > n))
        self.send({"type": "teleop", "enable": False})
        self.wait_owner_free()


class ArmedMaintenanceTests(Base):
    armed = True

    def setUp(self):
        super().setUp()
        self.server.dry_delay = 0.0

    def test_goto_xy_sends_one_movl_at_hover_z_at_teleop_speed(self):
        m = self.server.maint
        self.send({"type": "goto_xy", "x": -150.0, "y": 300.0})
        self.assertTrue(wait_for(lambda: any(x.get("type") == "goto_done" for x in self.client.sent)))
        log = self.controller.log
        self.assertIn(f"SpeedFactor({m.speed_percent})", log)
        moves = [c for c in log if c.startswith(("MovL", "MovJ"))]
        self.assertEqual(moves, [f"MovL(-150.00,300.00,{m.hover_z:.2f},{self.cfg.safe_pose[3]:.2f})"])

    def test_pick_here_slows_to_5_percent_for_the_last_10mm_and_pulses_the_valve(self):
        m, c = self.server.maint, self.cfg
        self.controller.pose = [-150.0, 300.0, m.hover_z, -5.0]
        self.send({"type": "pick_here", "requestId": "A1"})
        self.assertTrue(wait_for(lambda: any(s[0] == "done" for s in self.client.statuses("A1")), 20))
        log = self.controller.log
        fast = log.index(f"MovL(-150.00,300.00,{m.pick_z + 10:.2f},-5.00)")
        slow_speed = log.index("SpeedFactor(5)")
        down = log.index(f"MovL(-150.00,300.00,{m.pick_z:.2f},-5.00)")
        self.assertLess(fast, slow_speed)
        self.assertLess(slow_speed, down)
        self.assertEqual(self.controller.do_history, [(10, 0), (9, 1), (9, 0), (9, 0), (10, 1), (10, 0)])
        self.assertFalse(self.controller.both_on_ever())
        self.assertEqual(log[slow_speed:].count(f"SpeedFactor({c.speed_percent})"), 1)
        self.assertNotIn("EmergencyStop()", log)

    def test_follow_sends_movl_and_a_disable_stops_the_arm_normally(self):
        m = self.server.maint
        self.send({"type": "teleop", "seq": 1, "enable": True, "x": -150.0, "y": 300.0})
        self.assertTrue(wait_for(lambda: any(c.startswith("MovL") for c in self.controller.log), 10))
        self.send({"type": "teleop", "enable": False})
        self.assertTrue(wait_for(lambda: self.server.maint_owner is None, 10))
        self.assertIn(f"MovL(-150.00,300.00,{m.hover_z:.2f},{m.teleop_r:.2f})", self.controller.log)
        self.assertNotIn("EmergencyStop()", self.controller.log)


if __name__ == "__main__":
    unittest.main()
