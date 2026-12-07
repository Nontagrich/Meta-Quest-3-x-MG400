"""Maintenance limits, config validation and plans (pure functions, no robot, no server).
Run:  python -m unittest discover -s tests -v"""

from __future__ import annotations

import json
import math
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp              # noqa: E402
import maintenance as mt             # noqa: E402

CONFIG = os.path.join(os.path.dirname(HERE), "robot_config.json")
TAUGHT = [[-468.9, 413.13], [-117.5, 372.55], [25.925, 230.63], [47.794, 41.185],
          [-5.067, -272.0], [-197.3, -350.5], [-435.8, -347.1]]
# a C shape (non-convex), clockwise: the notch is x 100..300, y 100..300 open to the right
NOTCHED = [(0.0, 0.0), (0.0, 400.0), (400.0, 400.0), (400.0, 300.0), (100.0, 300.0), (100.0, 100.0),
           (400.0, 100.0), (400.0, 0.0)]


def cfg():
    return gp.load_config(CONFIG)


def raw_config() -> dict:
    with open(CONFIG, encoding="utf-8") as fh:
        return json.load(fh)


def maint(**over):
    raw = raw_config()
    raw.update(over)
    return mt.build(cfg(), raw)


class BoundaryTests(unittest.TestCase):
    def test_reported_bug_pose_is_inside_and_may_start_teleop(self):
        m, c = maint(), cfg()
        b = m.boundary
        self.assertTrue(mt.region_inside(b.outer_allowed, b.inner_allowed, -135.5, 333.3))
        self.assertTrue(mt.region_inside(b.outer_raw, b.inner_raw, -135.5, 333.3))
        self.assertEqual(mt.start_problem(m, c, (-135.5, 333.3, 160.0, -5.97)), "")

    def test_far_outside_the_outer_ring_is_outside_and_the_reason_names_the_failing_test(self):
        m, c = maint(), cfg()
        b = m.boundary
        self.assertFalse(mt.inside(b.outer_allowed, 500.0, 500.0))
        self.assertFalse(mt.inside(b.outer_raw, 500.0, 500.0))
        reason = mt.start_problem(m, c, (500.0, 500.0, 100.0, 0.0))
        self.assertIn("outside the taught maintenance_boundary", reason)

    def test_inside_the_keep_out_zone_is_refused_with_its_own_reason(self):
        m, c = maint(), cfg()
        b = m.boundary
        # the robot base, deep inside the inner (keep-out) ring taught around it
        x, y = -280.0, 0.0
        self.assertTrue(mt._point_in_poly(b.inner_raw, x, y))
        reason = mt.start_problem(m, c, (x, y, 100.0, 0.0))
        self.assertIn("inside the taught keep-out zone", reason)

    def test_z_limits_are_inclusive_with_1mm_tolerance_for_the_arm_pose(self):
        m, c = maint(), cfg()
        for z in (c.safe_z, c.safe_z + 0.9, mt.z_low(m), mt.z_low(m) - 0.9):
            self.assertEqual(mt.start_problem(m, c, (-150.0, 300.0, z, 0.0)), "", z)
        self.assertIn("above safe_z", mt.start_problem(m, c, (-150.0, 300.0, c.safe_z + 1.5, 0.0)))
        self.assertIn("below the teleop z floor", mt.start_problem(m, c, (-150.0, 300.0, mt.z_low(m) - 1.5, 0.0)))

    def test_arm_in_the_outer_margin_band_may_still_start(self):
        m, c = maint(), cfg()
        x, y = -401.79, 430.77                          # inside the raw outer ring, outside its 20 mm margin
        b = m.boundary
        self.assertTrue(mt.inside(b.outer_raw, x, y))
        self.assertFalse(mt.inside(b.outer_allowed, x, y))
        self.assertEqual(mt.start_problem(m, c, (x, y, 100.0, 0.0)), "")

    def test_taught_rings_are_simple_and_the_allowed_region_sits_between_them(self):
        m = maint()
        b = m.boundary
        self.assertTrue(mt.is_simple(b.outer_raw))
        self.assertTrue(mt.is_simple(b.outer_allowed))
        self.assertTrue(mt.is_simple(b.inner_raw))
        self.assertTrue(mt.is_simple(b.inner_allowed))
        for x, y in b.outer_allowed[::20]:
            self.assertTrue(mt.inside(b.outer_raw, x, y))
            self.assertGreater(mt.distance_to_edge(b.outer_raw, x, y), 0.0)
        for x, y in b.inner_allowed[::20]:
            self.assertTrue(mt.inside(b.outer_allowed, x, y))
            self.assertFalse(mt._point_in_poly(b.inner_raw, x, y))

    def test_winding_does_not_change_the_inset(self):
        cw = mt.inset_polygon(TAUGHT, 15.0)
        ccw = mt.inset_polygon(list(reversed(TAUGHT)), 15.0)
        self.assertEqual(sorted((round(x, 6), round(y, 6)) for x, y in cw),
                         sorted((round(x, 6), round(y, 6)) for x, y in ccw))

    def test_non_convex_inside_and_inset(self):
        self.assertFalse(mt.is_convex(NOTCHED))
        self.assertTrue(mt.is_simple(NOTCHED))
        self.assertTrue(mt.inside(NOTCHED, 50.0, 200.0))       # the spine of the C
        self.assertFalse(mt.inside(NOTCHED, 250.0, 200.0))     # in the notch
        self.assertTrue(mt.inside(NOTCHED, 250.0, 350.0))      # upper arm
        inset = mt.inset_polygon(NOTCHED, 15.0)
        self.assertTrue(mt.is_simple(inset))
        self.assertTrue(mt.inside(inset, 50.0, 200.0))
        self.assertFalse(mt.inside(inset, 10.0, 200.0))        # within 15 mm of the outer edge
        self.assertFalse(mt.inside(inset, 250.0, 290.0))       # within 15 mm of the notch edge
        self.assertFalse(mt.inside(inset, 250.0, 200.0))
        # the spine x 0..100 shrinks to 15..85, the arms y 300..400 / 0..100 to 315..385 / 15..85
        expected = {(15.0, 15.0), (15.0, 385.0), (385.0, 385.0), (385.0, 315.0), (85.0, 315.0), (85.0, 85.0),
                    (385.0, 85.0), (385.0, 15.0)}
        self.assertEqual({(round(x, 6), round(y, 6)) for x, y in inset}, expected)

    def test_straight_path_across_the_notch_is_not_inside(self):
        self.assertTrue(mt.inside(NOTCHED, 250.0, 350.0) and mt.inside(NOTCHED, 250.0, 50.0))
        self.assertFalse(mt.segment_inside(NOTCHED, 250.0, 350.0, 250.0, 50.0))
        self.assertTrue(mt.segment_inside(NOTCHED, 50.0, 350.0, 50.0, 50.0))

    def test_a_path_straight_across_the_keep_out_zone_is_not_safe_and_is_shortened(self):
        m = maint()
        b = m.boundary
        self.assertTrue(mt.region_segment_safe(b.outer_raw, b.inner_raw, -300.0, 300.0, -300.0, 250.0))
        self.assertFalse(mt.region_segment_safe(b.outer_raw, b.inner_raw, -300.0, 300.0, -300.0, -300.0))
        safe_x, safe_y = mt.region_safe_point_along(b.outer_raw, b.inner_raw, -300.0, 300.0, -300.0, -300.0)
        self.assertEqual(safe_x, -300.0)
        self.assertTrue(mt.region_inside(b.outer_raw, b.inner_raw, safe_x, safe_y))
        self.assertTrue(mt.region_segment_safe(b.outer_raw, b.inner_raw, -300.0, 300.0, safe_x, safe_y))

    def test_clamp_goes_to_the_nearest_edge_point_also_for_non_convex(self):
        x, y, clamped = mt.clamp_to_area(NOTCHED, 250.0, 280.0)   # in the notch, nearest the upper arm's edge
        self.assertTrue(clamped)
        self.assertEqual((round(x, 6), round(y, 6)), (250.0, 300.0))
        x, y, clamped = mt.clamp_to_area(NOTCHED, 50.0, 50.0)
        self.assertEqual((x, y, clamped), (50.0, 50.0, False))


class ClampTests(unittest.TestCase):
    def test_inside_target_is_unchanged(self):
        m, c = maint(), cfg()
        self.assertEqual(mt.clamp_target(m, c, -150.0, 300.0, 50.0), (-150.0, 300.0, 50.0, []))

    def test_outside_the_outer_ring_is_clamped_onto_its_allowed_edge(self):
        m, c = maint(), cfg()
        b = m.boundary
        x, y, z, reasons = mt.clamp_target(m, c, 500.0, 500.0, 50.0)
        self.assertEqual(reasons, ["outer limit"])
        self.assertTrue(mt.inside(b.outer_allowed, x, y))
        self.assertLess(mt.distance_to_edge(b.outer_allowed, x, y), 1e-6)

    def test_inside_the_keep_out_zone_is_clamped_onto_its_allowed_edge(self):
        m, c = maint(), cfg()
        b = m.boundary
        x, y, z, reasons = mt.clamp_target(m, c, -280.0, 0.0, 50.0)
        self.assertEqual(reasons, ["keep-out zone"])
        self.assertFalse(mt._point_in_poly(b.inner_allowed, x, y))
        self.assertLess(mt.distance_to_edge(b.inner_allowed, x, y), 1e-6)

    def test_z_is_clamped_never_rejected_and_both_ends_are_inclusive(self):
        m, c = maint(), cfg()
        self.assertEqual(mt.clamp_target(m, c, -150.0, 300.0, 500.0)[2:], (c.safe_z, ["z high"]))
        self.assertEqual(mt.clamp_target(m, c, -150.0, 300.0, -500.0)[2:], (mt.z_low(m), ["z low"]))
        self.assertEqual(mt.clamp_target(m, c, -150.0, 300.0, c.safe_z)[2:], (c.safe_z, []))
        self.assertEqual(mt.clamp_target(m, c, -150.0, 300.0, mt.z_low(m))[2:], (mt.z_low(m), []))

    def test_next_segment_is_at_most_step_mm_and_none_within_min_move(self):
        m = maint()
        # far target (> step_mm): Part 3 commits to the bigger long_step_mm segment
        seg_far = mt.next_segment(m, (0.0, 0.0, 0.0), (200.0, 0.0, 0.0))
        self.assertAlmostEqual(math.dist(seg_far, (0.0, 0.0, 0.0)), m.long_step_mm)
        self.assertEqual(mt.next_segment(m, (0.0, 0.0, 0.0), (5.0, 0.0, 0.0)), (5.0, 0.0, 0.0))
        self.assertIsNone(mt.next_segment(m, (0.0, 0.0, 0.0), (m.min_move_mm * 0.5, 0.0, 0.0)))


class ConfigValidationTests(unittest.TestCase):
    def test_shipped_config_loads_with_live_speed_60(self):
        m = mt.load(CONFIG, cfg())
        self.assertEqual(m.live_speed_percent, 60)
        self.assertEqual(m.live_speed_cap, 80)
        self.assertEqual(len(m.boundary.outer_points), 8)
        self.assertEqual(len(m.boundary.inner_points), 7)

    def assert_refused(self, key, **over):
        with self.assertRaises(gp.ConfigError) as ctx:
            maint(**over)
        self.assertIn(key, str(ctx.exception))

    def test_every_error_names_the_key(self):
        self.assert_refused("teleop_live_speed_percent", teleop_live_speed_percent=90)
        self.assert_refused("teleop_live_speed_percent", teleop_live_speed_percent="fast")
        self.assert_refused("teleop_live_speed_cap_percent", teleop_live_speed_cap_percent=90)
        self.assert_refused("teleop_live_accel_percent", teleop_live_accel_percent=0)
        self.assert_refused("teleop_max_jump_mm", teleop_max_jump_mm=5.0)
        self.assert_refused("teleop_speed_percent", teleop_speed_percent=25)
        self.assert_refused("teleop_step_mm", teleop_step_mm=0.5)
        self.assert_refused("teleop_timeout_s", teleop_timeout_s=True)
        self.assert_refused("grip_cooldown_s", grip_cooldown_s=0.1)
        self.assert_refused("boundary_margin_mm", boundary_margin_mm=400.0)
        self.assert_refused("outer_margin_mm", outer_margin_mm=400.0)
        self.assert_refused("maintenance_boundary", maintenance_boundary=TAUGHT)  # old flat-list format
        self.assert_refused("maintenance_boundary.outer", maintenance_boundary={"outer": TAUGHT[:2], "inner": NOTCHED})
        self.assert_refused("maintenance_boundary.outer[1]",
                            maintenance_boundary={"outer": [[0, 0], ["a", 1], [1, 1]], "inner": NOTCHED})
        self.assert_refused("maintenance_boundary.outer",
                            maintenance_boundary={"outer": [[0, 0], [100, 100], [100, 0], [0, 100]], "inner": NOTCHED})
        self.assert_refused("curve_type",
                            maintenance_boundary={"outer": TAUGHT, "inner": NOTCHED, "curve_type": "bogus"})
        self.assert_refused("table_z", table_z=1000.0)

    def test_missing_boundary_and_old_keys_are_named(self):
        raw = raw_config()
        del raw["maintenance_boundary"]
        with self.assertRaisesRegex(gp.ConfigError, "maintenance_boundary"):
            mt.build(cfg(), raw)
        self.assert_refused("work_area", work_area=[[0, 0], [1, 0], [1, 1]])

    def test_grown_keep_out_must_stay_inside_the_shrunk_outer_ring(self):
        self.assert_refused("inner_margin_mm/outer_margin_mm",
                            maintenance_boundary={"outer": TAUGHT, "inner": NOTCHED, "curve_type": "polygon"},
                            outer_margin_mm=20.0, inner_margin_mm=15.0)

    def test_the_speed_caps_match_the_brief(self):
        self.assertEqual((mt.LIVE_SPEED_PERCENT, mt.LIVE_SPEED_CAP, gp.HARD_SPEED_CAP), (60, 80, 30))


START = (-135.5, 333.3, 160.0, -5.97)


class MoveToStartPlanTests(unittest.TestCase):
    def test_start_pose_is_read_and_inside_the_inset_boundary(self):
        m = maint()
        b = m.boundary
        self.assertEqual(m.start_pose, START)
        self.assertTrue(mt.region_inside(b.outer_allowed, b.inner_allowed, START[0], START[1]))
        self.assertTrue(any("start pose" in line and "inside the inset boundary: True" in line for line in mt.describe(m, cfg())))

    def test_a_bad_start_pose_is_refused_at_load(self):
        for bad in ([500.0, 500.0, 160.0, 0.0],         # outside the outer ring
                    [-280.0, 0.0, 160.0, 0.0],           # inside the keep-out zone
                    [-401.79, 430.77, 160.0, 0.0],       # inside the raw outer ring but not inside its margin
                    [-135.5, 333.3, -30.0, 0.0],         # below table_z + 2
                    [-135.5, 333.3, 160.0]):             # not x, y, z, r
            with self.assertRaisesRegex(gp.ConfigError, "maintenance.start_pose"):
                maint(maintenance={"start_pose": bad})

    def test_inside_lifts_straight_up_then_travels_at_safe_z_then_sets_r(self):
        m, c = maint(), cfg()
        plan = mt.move_to_start_plan(c, m, (-150.0, 300.0, 20.0, -5.0))
        moves = [s.target for s in plan.steps if s.target]
        self.assertEqual(moves, [(-150.0, 300.0, c.safe_z, -5.0),          # 1 straight up at the current xy
                                 (-135.5, 333.3, c.safe_z, -5.0),          # 2 across at safe z
                                 START])                                    # 3 the start z and r
        self.assertTrue(all(s.kind == "movl" for s in plan.steps if s.target))

    def test_outside_the_inset_lifts_crosses_inside_then_goes_to_start(self):
        m, c = maint(), cfg()
        b = m.boundary
        plan = mt.move_to_start_plan(c, m, (-401.79, 430.77, 30.0, -5.0))
        moves = [s.target for s in plan.steps if s.target]
        self.assertEqual(moves[0], (-401.79, 430.77, c.safe_z, -5.0))
        x, y, z, r = moves[1]
        self.assertEqual(z, c.safe_z)
        self.assertTrue(mt.region_inside(b.outer_allowed, b.inner_allowed, x, y))
        self.assertEqual(moves[-1], START)

    def test_already_at_start_plans_no_motion(self):
        m, c = maint(), cfg()
        self.assertEqual([s for s in mt.move_to_start_plan(c, m, (-135.3, 333.5, 160.2, -5.9)).steps if s.target], [])

    def test_without_a_start_pose_it_only_lifts(self):
        raw = raw_config()
        del raw["maintenance"]
        m, c = mt.build(cfg(), raw), cfg()
        self.assertIsNone(m.start_pose)
        moves = [s.target for s in mt.move_to_start_plan(c, m, (-150.0, 300.0, 20.0, -5.0)).steps if s.target]
        self.assertEqual(moves, [(-150.0, 300.0, c.safe_z, -5.0)])

    def test_at_start_tolerance_is_1_mm(self):
        m = maint()
        self.assertTrue(mt.at_start(m, (-135.5 + 0.9, 333.3 - 0.9, 160.9, -5.97 + 0.9)))
        self.assertFalse(mt.at_start(m, (-135.5 + 1.2, 333.3, 160.0, -5.97)))
        self.assertFalse(mt.at_start(m, (-135.5, 333.3, 158.8, -5.97)))

    def test_never_descends_near_the_tray(self):
        m, c = maint(), cfg()
        for start in ((-150.0, 300.0, -19.0, 0.0), (-150.0, 300.0, 160.0, 0.0), (-401.79, 430.77, 0.0, 0.0)):
            for step in mt.move_to_start_plan(c, m, start).steps:
                if step.target:
                    self.assertEqual(step.target[2], c.safe_z)


# -- Part A: z jog ---------------------------------------------------------------------------------------------
class ZjogTests(unittest.TestCase):
    def test_dead_zone_gives_zero_speed(self):
        m = maint()
        self.assertEqual(mt.zjog_from_stick(m, 0.0), 0.0)
        self.assertEqual(mt.zjog_from_stick(m, 0.2), 0.0)       # exactly at the dead zone edge
        self.assertEqual(mt.zjog_from_stick(m, -0.19), 0.0)

    def test_full_deflection_reaches_max_speed_with_correct_sign(self):
        m = maint()
        self.assertAlmostEqual(mt.zjog_from_stick(m, 1.0), m.zjog_max_speed_mm_s)
        self.assertAlmostEqual(mt.zjog_from_stick(m, -1.0), -m.zjog_max_speed_mm_s)

    def test_speed_is_proportional_past_the_dead_zone(self):
        m = maint()
        half = mt.zjog_from_stick(m, 0.6)        # half-way between the dead zone (0.2) and full (1.0)
        self.assertAlmostEqual(half, 0.5 * m.zjog_max_speed_mm_s, places=5)

    def test_floor_slowdown_caps_speed_near_the_z_floor(self):
        m, c = maint(), cfg()
        lo = mt.z_low(m)
        self.assertEqual(mt.zjog_speed_cap(m, lo + m.zjog_floor_slow_mm - 0.1), m.zjog_floor_speed_mm_s)
        self.assertEqual(mt.zjog_speed_cap(m, lo + m.zjog_floor_slow_mm + 5.0), m.zjog_max_speed_mm_s)

    def test_zjog_step_clamps_to_the_z_floor_and_stops_there(self):
        m, c = maint(), cfg()
        lo = mt.z_low(m)
        nz, reasons = mt.zjog_step(m, c, lo + 1.0, -100.0, 1.0)      # huge downward vz, far beyond the cap
        self.assertEqual(nz, lo)
        self.assertEqual(reasons, ["z low"])

    def test_zjog_step_clamps_to_safe_z(self):
        m, c = maint(), cfg()
        nz, reasons = mt.zjog_step(m, c, c.safe_z - 1.0, 100.0, 1.0)
        self.assertEqual(nz, c.safe_z)
        self.assertEqual(reasons, ["z high"])

    def test_zjog_step_integrates_speed_over_time_away_from_any_limit(self):
        m, c = maint(), cfg()
        mid = (mt.z_low(m) + c.safe_z) / 2.0
        nz, reasons = mt.zjog_step(m, c, mid, -5.0, 1.0)
        self.assertAlmostEqual(nz, mid - 5.0)
        self.assertEqual(reasons, [])

    def test_zjog_config_validation_names_the_key(self):
        def assert_refused(key, **over):
            with self.assertRaises(gp.ConfigError) as ctx:
                maint(**over)
            self.assertIn(key, str(ctx.exception))
        assert_refused("zjog_deadzone", zjog_deadzone=1.5)
        assert_refused("zjog_max_speed_mm_s", zjog_max_speed_mm_s=0.0)
        assert_refused("zjog_floor_speed_mm_s", zjog_floor_speed_mm_s=0.0)
        assert_refused("zjog_floor_speed_mm_s", zjog_max_speed_mm_s=10.0, zjog_floor_speed_mm_s=20.0)
        assert_refused("zjog_timeout_s", zjog_timeout_s=10.0)


# -- R jog (thumbstick X, either hand) ------------------------------------------------------------------------
class RjogTests(unittest.TestCase):
    def test_dead_zone_and_proportional_speed(self):
        m = maint()
        self.assertEqual(mt.rjog_from_stick(m, 0.0), 0.0)
        self.assertEqual(mt.rjog_from_stick(m, 0.2), 0.0)
        self.assertEqual(mt.rjog_from_stick(m, -0.19), 0.0)
        self.assertAlmostEqual(mt.rjog_from_stick(m, 1.0), m.rjog_max_speed_deg_s)
        self.assertAlmostEqual(mt.rjog_from_stick(m, -1.0), -m.rjog_max_speed_deg_s)
        self.assertAlmostEqual(mt.rjog_from_stick(m, 0.6), 0.5 * m.rjog_max_speed_deg_s, places=5)

    def test_step_integrates_and_caps_speed(self):
        m = maint()
        nr, reasons = mt.rjog_step(m, 0.0, 10.0, 0.5)
        self.assertAlmostEqual(nr, 5.0)
        self.assertEqual(reasons, [])
        nr, _ = mt.rjog_step(m, 0.0, -500.0, 1.0)           # far beyond the cap
        self.assertAlmostEqual(nr, -m.rjog_max_speed_deg_s)
        self.assertEqual(mt.rjog_step(m, 12.0, 0.0, 1.0), (12.0, []))

    def test_step_clamps_at_both_r_limits(self):
        m = maint()
        nr, reasons = mt.rjog_step(m, m.rjog_r_max_deg - 1.0, 20.0, 1.0)
        self.assertEqual(nr, m.rjog_r_max_deg)
        self.assertEqual(reasons, ["r max"])
        nr, reasons = mt.rjog_step(m, m.rjog_r_min_deg + 1.0, -20.0, 1.0)
        self.assertEqual(nr, m.rjog_r_min_deg)
        self.assertEqual(reasons, ["r min"])

    def test_r_outside_the_limits_only_moves_back_toward_them(self):
        m = maint()
        out = m.rjog_r_max_deg + 10.0
        nr, reasons = mt.rjog_step(m, out, 20.0, 1.0)       # further out: refused, holds
        self.assertEqual(nr, out)
        self.assertEqual(reasons, ["r max"])
        nr, reasons = mt.rjog_step(m, out, -5.0, 1.0)       # back in: allowed, no jump to the limit
        self.assertAlmostEqual(nr, out - 5.0)
        self.assertEqual(reasons, [])

    def test_rjog_config_validation_names_the_key(self):
        def assert_refused(key, **over):
            with self.assertRaises(gp.ConfigError) as ctx:
                maint(**over)
            self.assertIn(key, str(ctx.exception))
        assert_refused("rjog_deadzone", rjog_deadzone=1.5)
        assert_refused("rjog_max_speed_deg_s", rjog_max_speed_deg_s=0.0)
        assert_refused("rjog_max_speed_deg_s", rjog_max_speed_deg_s=90.0)
        assert_refused("rjog_r_min_deg", rjog_r_min_deg=50.0, rjog_r_max_deg=10.0)
        assert_refused("rjog_r_min_deg", rjog_r_max_deg=200.0)


# -- Part B item 3: follow edge/floor slowdown -----------------------------------------------------------------
class FollowSlowdownTests(unittest.TestCase):
    def test_full_speed_away_from_any_limit(self):
        m, c = maint(), cfg()
        self.assertEqual(mt.follow_speed_ratio(m, c, -150.0, 300.0, 50.0), 1.0)

    def test_slows_near_the_boundary_edge(self):
        m, c = maint(), cfg()
        x, y = mt.nearest_edge_point(m.boundary.outer_allowed, -150.0, 300.0)
        self.assertEqual(mt.follow_speed_ratio(m, c, x, y, 50.0), m.follow_slow_ratio)

    def test_slows_near_the_keep_out_edge(self):
        m, c = maint(), cfg()
        x, y = mt.nearest_edge_point(m.boundary.inner_allowed, -150.0, 300.0)
        self.assertEqual(mt.follow_speed_ratio(m, c, x, y, 50.0), m.follow_slow_ratio)

    def test_slows_near_the_z_floor(self):
        m, c = maint(), cfg()
        lo = mt.z_low(m)
        self.assertEqual(mt.follow_speed_ratio(m, c, -150.0, 300.0, lo + 1.0), m.follow_slow_ratio)
        self.assertEqual(mt.follow_speed_ratio(m, c, -150.0, 300.0, lo + m.follow_floor_slow_mm + 5.0), 1.0)

    def test_next_segment_step_scale_shortens_the_segment(self):
        m = maint()
        full = mt.next_segment(m, (0.0, 0.0, 0.0), (100.0, 0.0, 0.0))
        half = mt.next_segment(m, (0.0, 0.0, 0.0), (100.0, 0.0, 0.0), step_scale=0.5)
        self.assertAlmostEqual(math.dist(full, (0.0, 0.0, 0.0)), m.long_step_mm)
        self.assertAlmostEqual(math.dist(half, (0.0, 0.0, 0.0)), m.long_step_mm * 0.5)


if __name__ == "__main__":
    unittest.main()
