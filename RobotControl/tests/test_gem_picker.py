"""Unit tests for gem_picker / mg400 against a fake robot. Run:  python -m unittest discover -s tests -v"""

from __future__ import annotations

import dataclasses
import json
import math
import os
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp          # noqa: E402
import mg400                     # noqa: E402
from fake_robot import FakeController, factory   # noqa: E402

CONFIG = os.path.join(os.path.dirname(HERE), "robot_config.json")
LOG_DIR = tempfile.mkdtemp(prefix="robotcontrol_test_")


def cfg() -> gp.Config:
    return gp.load_config(CONFIG)


class Run:
    """Run the CLI against a fake robot; collect the output."""

    def __init__(self, argv, controller=None, answers=("y",)):
        self.controller = controller or FakeController()
        self.lines = []
        self.answers = list(answers)
        self.prompts = []
        argv = list(argv) + ["--log-dir", LOG_DIR]
        self.code = gp.run(argv, link_factory=factory(self.controller), input_fn=self._input, out=self._out,
                           sleep=lambda s: None)

    def _input(self, prompt):
        self.prompts.append(prompt)
        return self.answers.pop(0) if self.answers else "n"

    def _out(self, text="", end="\n"):
        self.lines.append(text + end)

    @property
    def text(self):
        return "".join(self.lines)


class ConfigTests(unittest.TestCase):
    def test_loads_all_values_from_the_brief(self):
        c = cfg()
        self.assertEqual(c.robot_ip, "192.168.1.6")
        self.assertEqual((c.user_frame, c.tool_frame), (1, 1))
        self.assertEqual((c.speed_percent, c.acc_percent, c.safe_z), (30, 10, 160.0))
        self.assertEqual(sorted(c.picks), list(range(1, 10)))
        self.assertEqual(c.picks[1], (-190.6, 261.31, -20.18, 151.86))
        self.assertEqual(c.picks[9], (-110.9837, 341.8391, -20.18, 205.326))
        self.assertEqual((c.vacuum_do, c.blow_do, c.vacuum_pulse_s, c.release_pulse_s), (9, 10, 0.5, 0.5))
        self.assertFalse(hasattr(c, "grip_wait_s"))

    def test_limits_cover_every_taught_point(self):
        c = cfg()
        zs = [p[2] for p in c.picks.values()] + [p.pose[2] for p in c.flow.points.values()] + [-66.24]
        self.assertLessEqual(c.z_min, min(zs) - 5 + 1e-6)
        self.assertGreaterEqual(c.z_max, max(zs))                    # rest / drop are at z 217.01

    def test_flow_points_are_exactly_as_taught(self):
        pts = cfg().flow.points
        self.assertEqual(pts["rest"].pose, (-156.87, 297.05, 217.01, 183.75))
        self.assertEqual(pts["rest"].joints, (56.29, 27.82, -22.24, 127.47))
        self.assertEqual(pts["drop"].pose, (-3.89, 56.69, 217.01, 136.13))
        self.assertEqual(pts["drop"].joints, (8.66, 27.82, -22.24, 127.47))
        self.assertEqual(pts["bow_ready"].joints, (77.34, 5.78, 32.19, 130.47))
        self.assertEqual(pts["bow_pick"].pose, (-292.37, 272.06, -65.83, 207.81))
        self.assertEqual(pts["bow_preplace"].pose, (-125.92, 62.58, 132.56, 216.22))
        self.assertEqual(pts["bow_place"].pose, (14.85, 62.58, 132.56, 216.22))
        self.assertEqual(pts["push_ready"].joints, (12.89, -15.17, 30.22, 116.48))
        self.assertEqual(pts["push_end"].pose, (-44.51, 51.55, 76.70, 129.37))
        f = cfg().flow
        self.assertEqual((f.gem_grip_delay_s, f.bow_grip_delay_s, f.release_wait_s, cfg().conveyor_run_s), (0, 0, 0, 5.0))
        self.assertEqual(sorted(cfg().picks), list(range(1, 10)))              # P10 is stored, not an order slot

    def test_speed_above_cap_is_refused(self):
        with self.assertRaises(gp.ConfigError):
            gp.validate_config(dataclasses.replace(cfg(), speed_percent=31))

    def test_pose_outside_z_limits_is_refused(self):
        c = cfg()
        bad = dict(c.picks)
        bad[1] = (0.0, 0.0, c.z_min - 1, 0.0)
        with self.assertRaises(gp.ConfigError):
            gp.validate_config(dataclasses.replace(c, picks=bad))

    def test_bad_json_and_missing_key(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = os.path.join(tmp, "c.json")
            with open(path, "w") as f:
                f.write("{not json")
            with self.assertRaises(gp.ConfigError):
                gp.load_config(path)
            with open(path, "w") as f:
                json.dump({"robot_ip": "1.2.3.4"}, f)
            with self.assertRaises(gp.ConfigError):
                gp.load_config(path)


class PlannerTests(unittest.TestCase):
    def test_store_flow_for_one_gem(self):
        c = cfg()
        steps = gp.build_pick_plan(c, 3, c.flow.points["rest"].pose).steps
        self.assertEqual([s.kind for s in steps],
                         ["setup", "movj", "movl", "grip_on", "movl", "movl", "jointmovj", "jointmovj", "grip_off", "jointmovj"])
        p = c.picks[3]
        self.assertEqual(steps[1].target, (p[0], p[1], -17.0, p[3]))        # first at z -17
        self.assertEqual(steps[2].target, p)                                 # then straight down to the slot
        self.assertEqual(steps[4].target, (p[0], p[1], -17.0, p[3]))        # first back up to z -17 after the pick
        self.assertEqual(steps[5].target, (p[0], p[1], p[2] + 30, p[3]))   # then straight up 30 mm
        self.assertEqual([s.name for s in steps[6:8] + steps[9:]], ["rest", "drop", "rest"])
        for s in steps[6:8] + steps[9:]:
            self.assertEqual(s.joints, c.flow.points[s.name].joints)
        self.assertTrue(all(s.phase == "picking" for s in steps[1:]))

    def test_nothing_is_added_to_the_flow(self):
        c = cfg()
        plan = gp.build_cycle_plan(c, [1, 9], c.flow.points["rest"].pose)
        moves = [(s.kind, s.name) for s in plan.steps if s.kind in ("movl", "movj", "jointmovj")]
        gem = [("movj", "P1_above"), ("movl", "P1"), ("movl", "P1_after"), ("movl", "gem_lift"), ("jointmovj", "rest"), ("jointmovj", "drop"), ("jointmovj", "rest")]
        gem9 = [("movj", "P9_above"), ("movl", "P9"), ("movl", "P9_after")] + gem[3:]
        after = [("jointmovj", "bow_ready"), ("jointmovj", "bow_pick"), ("movl", "bow_lift"), ("jointmovj", "bow_preplace"),
                 ("movl", "bow_place"), ("movl", "bow_preplace"), ("jointmovj", "bow_ready"), ("jointmovj", "bow_pick"),
                 ("jointmovj", "bow_ready"), ("jointmovj", "push_ready"), ("movl", "push_end"),
                 ("movl", "push_ready")]
        self.assertEqual(moves, gem + gem9 + after)
        kinds = [s.kind for s in plan.steps]
        self.assertEqual(kinds.count("grip_on"), 3)
        self.assertEqual(kinds.count("grip_off"), 3)
        self.assertEqual(kinds[-2:], ["settle", "conveyor"])
        self.assertEqual(plan.steps[-1].arg, 5.0)
        self.assertEqual([s.phase for s in plan.steps if s.part], ["packing"] * 14)

    def test_every_move_uses_the_order_speed_and_capped_acceleration(self):
        c = cfg()
        for s in gp.build_cycle_plan(c, [5], c.flow.points["rest"].pose).steps:
            if s.kind in ("movl", "movj", "jointmovj"):
                self.assertEqual(s.speed, c.order_speed_percent)
                self.assertLessEqual(s.acc, gp.ORDER_ACC_CAP)
                self.assertFalse(s.travel)                                   # no CP blending
        steps = gp.build_pick_plan(c, 5, c.safe_pose).steps
        self.assertEqual([s.acc for s in steps if s.speed], [60, 60, 40, 40, 40, 40, 60])   # empty (above, down), carry (lift, rest, drop), empty

    def test_lifts_after_the_gem_pick_30_and_after_the_bow_pick_40(self):
        c = cfg()
        plan = gp.build_cycle_plan(c, [5], c.flow.points["rest"].pose)
        lifts = {s.name: s for s in plan.steps if s.name.endswith("_lift")}
        p, b = c.picks[5], c.flow.points["bow_pick"].pose
        self.assertEqual(lifts["gem_lift"].target, (p[0], p[1], p[2] + 30, p[3]))
        self.assertEqual(lifts["bow_lift"].target, (b[0], b[1], b[2] + 40, b[3]))
        names = [s.name or s.kind for s in plan.steps]
        self.assertEqual(names[names.index("grip_on") + 2], "gem_lift")        # right after the suction, before the next point
        self.assertEqual(names[names.index("bow_pick") + 2], "bow_lift")

    def test_delays_are_config_values_and_zero_by_default(self):
        c = cfg()
        fl = dataclasses.replace(c.flow, gem_grip_delay_s=3.0, bow_grip_delay_s=2.0, release_wait_s=0.5)
        c2 = dataclasses.replace(c, flow=fl)
        waits = [s.arg for s in gp.build_cycle_plan(c2, [5], c.safe_pose).steps if s.kind == "wait"]
        self.assertEqual(waits, [3.0, 0.5, 2.0, 0.5])
        self.assertFalse([s for s in gp.build_cycle_plan(c, [5], c.safe_pose).steps if s.kind == "wait"])

    def test_order_config_caps(self):
        for field, bad in (("order_speed_percent", 101), ("order_speed_percent", 0), ("order_acc_carry_percent", 100),
                           ("order_acc_empty_percent", 71), ("order_cp_ratio", 101)):
            with self.assertRaises(gp.ConfigError):
                gp.validate_config(dataclasses.replace(cfg(), **{field: bad}))

    def test_every_target_is_inside_the_z_limits(self):
        c = cfg()
        for n in range(1, 10):
            for step in gp.build_cycle_plan(c, [n], c.safe_pose).steps:
                if step.target:
                    self.assertTrue(c.z_min <= step.target[2] <= c.z_max)

    def test_target_outside_z_limits_is_refused(self):
        c = cfg()
        bad = dict(c.picks)
        bad[2] = (-113.32, 303.0, c.z_min - 0.01, -12.1)
        with self.assertRaises(gp.LimitError):
            gp.build_pick_plan(dataclasses.replace(c, picks=bad), 2, c.safe_pose)
        with self.assertRaises(gp.LimitError):
            gp.check_target(c, (0, 0, c.z_max + 1, 0))

    def test_unknown_pick_number(self):
        with self.assertRaises(gp.PickerError):
            gp.build_pick_plan(cfg(), 10, cfg().safe_pose)

    def test_goto_variants(self):
        c = cfg()
        cur = (0.0, 0.0, 0.0, 0.0)
        for name, point in c.flow.points.items():
            step = gp.build_goto_plan(c, [name], cur).steps
            self.assertEqual([s.kind for s in step], ["setup", "jointmovj"])
            self.assertEqual((step[-1].target, step[-1].joints), (point.pose, point.joints))
        for tokens in (["pick", "4"], ["p4"], ["slot", "4"]):
            step = gp.build_goto_plan(c, tokens, cur).steps[-1]
            self.assertEqual((step.kind, step.target), ("movj", c.picks[4]))
        for bad in (["pick"], ["above", "1"], ["pick", "12"], ["fly"], ["safe"]):
            with self.assertRaises(gp.PickerError):
                gp.build_goto_plan(c, bad, cur)


class PlanTextTests(unittest.TestCase):
    def test_grip_step_texts_describe_the_latching_pulses(self):
        steps = gp.build_pick_plan(cfg(), 1, cfg().safe_pose).steps
        on = next(s for s in steps if s.kind == "grip_on").label
        off = next(s for s in steps if s.kind == "grip_off").label
        self.assertEqual(on, "grip on (DO10 OFF, DO9 ON for 0.5 s, DO9 OFF; the valve latches vacuum)")
        self.assertEqual(off, "release (DO9 OFF, DO10 ON for 0.5 s, DO10 OFF; the valve latches release)")

    def test_pulse_times_are_validated(self):
        for field in ("vacuum_pulse_s", "release_pulse_s"):
            for bad in (0.0, 99.0):
                with self.assertRaises(gp.ConfigError):
                    gp.validate_config(dataclasses.replace(cfg(), **{field: bad}))


class GripTests(unittest.TestCase):
    def _gripper(self):
        controller = FakeController()
        robot = mg400.MG400(link_factory=factory(controller))
        robot.connect()
        return controller, robot, gp.Gripper(robot, cfg(), sleep=lambda s: None)

    def test_grip_on_order_is_a_latching_vacuum_pulse(self):
        controller, robot, grip = self._gripper()
        waits = []
        grip.sleep = waits.append
        grip.on()
        self.assertEqual(controller.do_history, [(10, 0), (9, 1), (9, 0)])   # DO10 OFF, DO9 ON, wait, DO9 OFF
        self.assertEqual(waits, [0.5])                                       # vacuum_pulse_s, no extra grip wait
        self.assertTrue(robot.gem_possibly_held)

    def test_release_order_and_pulse(self):
        controller, robot, grip = self._gripper()
        waits = []
        grip.on()
        controller.do_history.clear()
        grip.sleep = waits.append
        grip.off()
        self.assertEqual(controller.do_history, [(9, 0), (10, 1), (10, 0)])  # DO9 OFF, DO10 ON, wait, DO10 OFF
        self.assertEqual(waits, [0.5])                                       # release_pulse_s
        self.assertFalse(robot.gem_possibly_held)

    def test_never_both_on(self):
        controller, _, grip = self._gripper()
        for _ in range(3):
            grip.on()
            grip.off()
        self.assertFalse(controller.both_on_ever())

    def test_refuses_vacuum_while_blow_is_not_confirmed_off(self):
        controller, robot, grip = self._gripper()
        robot.set_do(10, True)
        with self.assertRaises(gp.GripError):
            grip._set(9, True)
        self.assertNotIn((9, 1), controller.do_history)

    def test_outputs_are_off_even_if_a_pulse_is_interrupted(self):
        controller, robot, grip = self._gripper()

        def boom(seconds):
            raise KeyboardInterrupt
        grip.sleep = boom
        with self.assertRaises(KeyboardInterrupt):
            grip.on()
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))
        self.assertTrue(robot.gem_possibly_held)              # the valve is latched on vacuum: still holding
        with self.assertRaises(KeyboardInterrupt):
            grip.off()
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))
        self.assertFalse(controller.both_on_ever())


class DriverTests(unittest.TestCase):
    def test_parse_reply(self):
        self.assertEqual(mg400.parse_reply("0,{1.5,2,3,4},GetPose();"), (0, "1.5,2,3,4"))
        self.assertEqual(mg400.parse_reply("-1,{},User(1);"), (-1, ""))
        with self.assertRaises(ValueError):
            mg400.parse_reply("garbage")

    def test_error_reply_raises_with_the_error_id(self):
        controller = FakeController()
        controller.fail["EnableRobot"] = -7
        robot = mg400.MG400(link_factory=factory(controller))
        robot.connect()
        with self.assertRaises(mg400.RobotError) as ctx:
            robot.enable()
        self.assertEqual(ctx.exception.code, -7)

    def test_speed_cap(self):
        robot = mg400.MG400(link_factory=factory(FakeController()))
        robot.connect()
        for bad in (0, 31, 100):
            with self.assertRaises(mg400.MG400Error):
                robot.set_speed(bad)

    def test_all_zero_pose_is_unreadable(self):
        controller = FakeController()
        controller.zero_pose = True
        robot = mg400.MG400(link_factory=factory(controller))
        robot.connect()
        with self.assertRaises(mg400.MG400Error):
            robot.get_pose()

    def test_angle_wrap(self):
        self.assertAlmostEqual(mg400.angle_diff(179.5, -179.5), 1.0)

    def test_inline_frame_args(self):
        controller = FakeController()
        robot = mg400.MG400(link_factory=factory(controller), inline_frame_args=True)
        robot.connect()
        controller.mode = 5
        robot.select_frames(1, 1)
        robot.mov_l(1, 2, 3, 4)
        self.assertIn("MovL(1.00,2.00,3.00,4.00,User=1,Tool=1)", controller.log)


class RunTests(unittest.TestCase):
    def test_dry_run_pick_1_and_9_do_not_touch_the_robot(self):
        for n in (1, 9):
            lines = []
            code = gp.run(["--dry-run", "pick", str(n)], link_factory=lambda *a: self.fail("connected"),
                          out=lambda t="", end="\n": lines.append(t))
            self.assertEqual(code, 0)
            text = "\n".join(lines)
            self.assertIn(f"MovJ to gem slot P{n}", text)
            self.assertIn("nothing was sent", text)

    def test_status(self):
        r = Run(["status"])
        self.assertEqual(r.code, 0)
        self.assertIn("pose", r.text)
        self.assertEqual(r.controller.frames, {"user": 1, "tool": 1})

    def test_pick_runs_the_store_flow_and_ends_at_the_rest_point(self):
        c = cfg()
        r = Run(["pick", "5"], FakeController(pose=(0.0, 400.0, 20.0, 0.0)))
        self.assertEqual(r.code, 0, r.text)
        self.assertIn("[10/10] JointMovJ back to the rest point (J1 increases) -> ", r.text)
        self.assertIn("joints (56.29, 27.82, -22.24, 127.47)", r.text)
        self.assertIn("[JointMovJ, speed 100 %, acc 60 %] ... OK", r.text)
        self.assertIn("total time", r.text)
        self.assertEqual(r.controller.speed, 100)
        self.assertEqual(r.controller.frames, {"user": 1, "tool": 1})
        for got, want in zip(r.controller.pose, c.flow.points["rest"].pose):
            self.assertAlmostEqual(got, want, places=1)
        self.assertFalse(r.controller.both_on_ever())
        self.assertEqual((r.controller.do[9], r.controller.do[10]), (0, 0))
        names = r.controller.names()
        self.assertEqual((names.count("MovJ"), names.count("JointMovJ"), names.count("MovL")), (1, 3, 3))
        self.assertIn("JointMovJ(8.66,27.82,-22.24,127.47)", r.controller.log)    # exactly the taught joints
        self.assertIn("AccL(40)", r.controller.log)                       # gem held
        self.assertIn("AccL(60)", r.controller.log)
        self.assertFalse([cmd for cmd in r.controller.log if cmd.startswith(("AccJ(100", "AccL(100"))])
        self.assertNotIn("Sync", names)                        # arrival is watched by polling, never a blocking Sync
        self.assertNotIn("ResetRobot", names)
        self.assertEqual(names.count("EnableRobot"), 1)
        self.assertNotIn("EmergencyStop", names)
        self.assertEqual(r.prompts, ["Run? [y/N] "])

    def test_declining_sends_no_motion(self):
        r = Run(["pick", "1"], answers=("n",))
        self.assertEqual(r.code, 2)
        self.assertNotIn("MovL", r.controller.names())
        self.assertNotIn("MovJ", r.controller.names())
        self.assertNotIn("EnableRobot", r.controller.names())

    def test_yes_skips_the_question(self):
        r = Run(["pick", "1", "--yes"], answers=())
        self.assertEqual(r.code, 0, r.text)
        self.assertEqual(r.prompts, [])

    def test_step_mode_asks_before_every_step_and_stops_on_no(self):
        r = Run(["pick", "1", "--step"], answers=("y", "y", "y", "n"))
        self.assertEqual(r.code, 2)
        self.assertEqual(len(r.prompts), 4)
        self.assertIn("step 3/10", r.prompts[3])                # robot starts at the safe pose: no lift step
        self.assertEqual(r.controller.names().count("MovJ"), 1)  # setup and MovJ above the slot ran, step 3 (MovL down) declined
        self.assertEqual(r.controller.names().count("MovL"), 0)
        self.assertEqual(r.controller.names().count("JointMovJ"), 0)

    def test_speed_above_the_caps_is_refused_before_connecting(self):
        for argv in (["pick", "1", "--speed", "101"], ["goto", "rest", "--speed", "31"]):
            r = Run(argv)
            self.assertEqual(r.code, 1)
            self.assertEqual(r.controller.log, [])

    def test_pick_speed_override_sets_the_order_speed_only(self):
        r = Run(["pick", "1", "--speed", "50"])
        self.assertEqual(r.code, 0, r.text)
        self.assertIn("SpeedFactor(50)", r.controller.log)
        self.assertIn("SpeedFactor(30)", r.controller.log)               # setup speed unchanged
        self.assertNotIn("SpeedFactor(100)", r.controller.log)

    def test_no_cp_blending_is_requested(self):
        r = Run(["pick", "1"])
        self.assertEqual(r.code, 0, r.text)
        self.assertNotIn("CP blend into next", r.text)
        self.assertFalse([c for c in r.controller.log if c.startswith("CP(") and c != "CP(0)"])

    def test_unreadable_pose_refuses_to_run(self):
        controller = FakeController()
        controller.zero_pose = True
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 1)
        self.assertNotIn("MovL", controller.names())
        self.assertNotIn("EmergencyStop", controller.names())    # nothing was moving: no latching stop
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))

    def test_alarm_refuses_to_run_and_points_to_clear(self):
        controller = FakeController()
        controller.errors = [17]
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 1)
        self.assertIn("clear", r.text)
        self.assertNotIn("EnableRobot", controller.names())

    def test_error_during_a_move_stops_and_switches_outputs_off(self):
        controller = FakeController()
        controller.fail["MovJ"] = -3
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 1)
        self.assertIn("FAILED", r.text)
        names = controller.names()
        self.assertIn("ResetRobot", names)
        self.assertNotIn("EmergencyStop", names)               # normal stop first, no alarm latched
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))
        self.assertIn("-3", r.text)

    def test_ctrl_c_during_motion_does_a_normal_stop_first(self):
        controller = FakeController()
        controller.interrupt_on = "MovJ"
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 130)
        names = controller.names()
        self.assertIn("ResetRobot", names)
        self.assertNotIn("EmergencyStop", names)
        self.assertLess(names.index("ResetRobot"), names.index("DOExecute"))
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))
        self.assertFalse(controller.both_on_ever())
        self.assertNotIn("latched", r.text)
        self.assertNotIn("STILL BE HELD", r.text)             # interrupted before the vacuum pulse: nothing held

    def test_ctrl_c_escalates_to_emergency_stop_when_the_normal_stop_is_refused(self):
        controller = FakeController()
        controller.interrupt_on = "MovJ"
        controller.fail["ResetRobot"] = -1
        controller.fail["Pause"] = -1
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 130)
        self.assertIn("EmergencyStop", controller.names())
        self.assertIn("latched", r.text)
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))

    def test_ctrl_c_while_holding_the_gem_turns_the_suction_off(self):
        controller = FakeController()
        original = controller.handle
        seen = {"movl": 0}

        def handle(command):
            if command.startswith("JointMovJ"):
                seen["movl"] += 1
                if seen["movl"] == 1:                  # the move to the rest point right after grip on
                    raise KeyboardInterrupt
            return original(command)
        controller.handle = handle
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 130)
        self.assertEqual(controller.do[9], 0)
        self.assertEqual(controller.do[10], 0)
        self.assertEqual(controller.do_history[:3], [(10, 0), (9, 1), (9, 0)])   # the vacuum pulse completed
        self.assertNotIn((10, 1), controller.do_history)       # DO10 is NOT pulsed automatically: the gem is kept
        self.assertEqual(controller.do_history[-2:], [(9, 0), (10, 0)])         # abort: both OFF
        self.assertIn("gem may STILL BE HELD", r.text)
        self.assertIn("grip off", r.text)

    def _fast_clock(self):
        class Clock:
            def __enter__(inner):
                inner.sleep, inner.mono = mg400.time.sleep, mg400.time.monotonic
                ticks = iter(range(0, 100000))
                mg400.time.sleep = lambda s: None
                mg400.time.monotonic = lambda: next(ticks) * 0.1
                return inner

            def __exit__(inner, *a):
                mg400.time.sleep, mg400.time.monotonic = inner.sleep, inner.mono
        return Clock()

    def test_move_that_never_starts_stops_with_a_clear_message_instead_of_hanging(self):
        controller = FakeController()
        controller.ignore_moves = True                 # MovL/MovJ reply 0 but the arm does not move
        with self._fast_clock():
            r = Run(["goto", "rest"], controller)
        self.assertEqual(r.code, 1)
        self.assertIn("did NOT start moving", r.text)
        self.assertIn("RobotMode=5", r.text)
        names = controller.names()
        self.assertIn("ResetRobot", names)             # the queued command is cancelled
        self.assertNotIn("EmergencyStop", names)
        self.assertNotIn("Sync", names)

    def test_move_that_stops_half_way_is_an_arrival_error(self):
        controller = FakeController()
        controller.partial = True
        with self._fast_clock():
            r = Run(["goto", "rest"], controller)
        self.assertEqual(r.code, 1)
        self.assertIn("not at target", r.text)
        self.assertIn("ResetRobot", controller.names())

    def test_move_is_refused_when_robot_mode_is_not_5(self):
        controller = FakeController()
        robot = mg400.MG400(link_factory=factory(controller))
        robot.connect()
        controller.mode = 4
        with self.assertRaises(mg400.MG400Error) as ctx:
            robot.mov_l(0, 0, 0, 0)
        self.assertIn("RobotMode=4", str(ctx.exception))
        self.assertNotIn("MovL", controller.names())

    def test_enable_is_always_sent_and_waits_for_mode_5(self):
        controller = FakeController()
        controller.mode = 5                            # already enabled, like in the hanging runs
        r = Run(["goto", "rest"], controller)
        self.assertEqual(r.code, 0, r.text)
        names = controller.names()
        self.assertLess(names.index("EnableRobot"), names.index("JointMovJ"))

    def test_enable_refused_while_already_in_mode_5_continues(self):
        controller = FakeController()
        controller.mode = 5
        controller.fail["EnableRobot"] = -1
        r = Run(["goto", "rest"], controller)
        self.assertEqual(r.code, 0, r.text)
        self.assertIn("EnableRobot refused", r.text)

    def test_grip_commands(self):
        r = Run(["grip", "on"])
        self.assertEqual(r.code, 0, r.text)
        self.assertEqual(r.controller.do_history, [(10, 0), (9, 1), (9, 0)])
        r = Run(["grip", "off", "--yes"], answers=())
        self.assertEqual(r.controller.do_history, [(9, 0), (10, 1), (10, 0)])

    def test_clear(self):
        controller = FakeController()
        controller.errors = [5]
        r = Run(["clear"], controller)
        self.assertEqual(r.code, 0)
        self.assertIn("ClearError() ok", r.text)

    def test_goto_pick_from_safe_pose(self):
        r = Run(["goto", "pick", "2"])
        self.assertEqual(r.code, 0, r.text)
        self.assertAlmostEqual(r.controller.pose[2], cfg().picks[2][2], places=1)

    def test_nothing_is_sent_outside_limits(self):
        c = cfg()
        controller = FakeController(pose=(0.0, 300.0, c.z_max + 30, 0.0))
        r = Run(["goto", "rest"], controller)
        # robot is above z_max: no lift, targets are inside, so the plan still runs and ends inside the limits
        self.assertEqual(r.code, 0, r.text)


if __name__ == "__main__":
    unittest.main()






class FlowRunTests(unittest.TestCase):
    """CLI: pack / cycle / conveyor / goto against the fake robot."""

    def test_cycle_runs_everything_and_leaves_do2_off(self):
        r = Run(["cycle", "5"])
        self.assertEqual(r.code, 0, r.text)
        history = r.controller.do_history
        self.assertEqual([d for d in history if d[0] == 2], [(2, 1), (2, 0)])
        self.assertFalse(r.controller.both_on_ever())
        self.assertEqual((history.count((9, 1)), history.count((10, 1))), (2, 2))      # gem + bow
        names = r.controller.names()
        self.assertEqual((names.count("MovJ"), names.count("JointMovJ"), names.count("MovL")), (1, 10, 8))
        for line in ("JointMovJ(77.34,5.78,32.19,130.47)", "JointMovJ(77.34,50.90,79.96,130.47)",
                     "JointMovJ(14.59,-15.76,10.46,201.63)", "JointMovJ(12.89,-15.17,30.22,116.48)"):
            self.assertIn(line, r.controller.log)
        self.assertIn("MovL(-44.51,51.55,76.70,129.37", " ".join(r.controller.log))
        self.assertNotIn("EmergencyStop", names)

    def test_pack_is_steps_1_to_8_without_the_conveyor(self):
        r = Run(["pack", "--yes"], answers=())
        self.assertEqual(r.code, 0, r.text)
        self.assertEqual(r.controller.do_history.count((2, 1)), 0)
        self.assertEqual(r.controller.names().count("JointMovJ"), 7)
        self.assertEqual(r.controller.names().count("MovL"), 5)

    def test_conveyor_runs_where_the_arm_stands_even_when_low(self):
        r = Run(["conveyor", "--seconds", "1", "--yes"], FakeController(pose=(-142.93, 51.55, 76.70, 129.37)),
                answers=())
        self.assertEqual(r.code, 0, r.text)
        self.assertEqual([d for d in r.controller.do_history if d[0] == 2], [(2, 1), (2, 0)])
        self.assertNotIn("MovL", r.controller.names())

    def test_conveyor_refused_while_the_arm_moves(self):
        moving = FakeController()
        moving.mode = 7
        r = Run(["conveyor", "--yes"], moving)
        self.assertEqual(r.code, 1)
        self.assertNotIn((2, 1), moving.do_history)

    def test_step_mode_asks_before_every_move(self):
        r = Run(["cycle", "5", "--step"], answers=["y"] * 100)
        self.assertEqual(r.code, 0, r.text)
        self.assertEqual(len(r.prompts), 1 + 26)                 # Run? + one question per step (setup .. conveyor)

    def test_error_17_is_explained_and_nothing_else_is_sent(self):
        controller = FakeController()
        controller.joint_map = {}                                # the controller rejects every JointMovJ with 17
        r = Run(["pick", "1"], controller)
        self.assertEqual(r.code, 1)
        self.assertIn("controller rejected the target (check reach / joint limits)", r.text)
        self.assertEqual((controller.do[9], controller.do[10]), (0, 0))

    def test_alarm_and_not_moving_sends_no_emergency_stop(self):
        controller = FakeController()
        robot = mg400.MG400(link_factory=factory(controller))
        robot.connect()
        robot.motion_sent = True
        controller.mode = 9
        lines = []
        gp.abort_safely(robot, cfg(), lines.append, "error: stopping")
        names = controller.names()
        self.assertNotIn("EmergencyStop", names)
        self.assertNotIn("ResetRobot", names)
        self.assertTrue({(2, 0), (9, 0), (10, 0)} <= set(controller.do_history))

    def test_dry_run_cycle_prints_every_move_with_target_and_joints(self):
        lines = []
        code = gp.run(["--dry-run", "cycle", "5"], link_factory=lambda *a: self.fail("connected"),
                      out=lambda t="", end="\n": lines.append(t))
        text = "\n".join(lines)
        self.assertEqual(code, 0)
        self.assertIn("JointMovJ to the ready-to-push point -> (-142.93, 51.55, 76.70, 129.37) joints "
                      "(12.89, -15.17, 30.22, 116.48)", text)
        self.assertIn("MovL +x to push -> (-44.51, 51.55, 76.70, 129.37)", text)
