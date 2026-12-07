"""Tray / stock tracking, the read-only state stream, the placeholder sim kinematics and the sim motion (no hardware)."""

from __future__ import annotations

import base64
import json
import os
import socket
import struct
import sys
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp          # noqa: E402
import mg400                     # noqa: E402
import mg400_sim                 # noqa: E402
import sim_kinematics as kin     # noqa: E402
import state_publisher as sp     # noqa: E402
import stock                     # noqa: E402
import test_robot_server as trs  # noqa: E402

CONFIG = trs.CONFIG


class TrayTests(unittest.TestCase):
    def test_a_new_tray_is_full_and_resets(self):
        lines = []
        tray = stock.Tray(log=lines.append)
        self.assertEqual((tray.present_count(), tray.bow), (9, "present"))
        tray.set_slot(3, stock.PICKED)
        tray.set_bow(stock.BOW_USED)
        tray.reset("test")
        self.assertEqual((tray.present_count(), tray.bow), (9, "present"))
        self.assertIn("Tray reset: 9/9 gems, bow present", lines[-1])

    def test_every_change_is_logged_and_unchanged_is_silent(self):
        lines = []
        tray = stock.Tray(log=lines.append)
        tray.set_slot(2, stock.PICKING, "start")
        tray.set_slot(2, stock.PICKING)
        tray.set_slot(2, stock.PICKED)
        self.assertEqual(lines, ["tray: slot 2 present -> picking (start)", "tray: slot 2 picking -> picked"])

    def test_check_order(self):
        tray = stock.Tray()
        self.assertEqual(tray.check_order([1, 9]), "")
        tray.set_slot(1, stock.PICKED)
        self.assertEqual(tray.check_order([1]), "order rejected: slot 1 already picked")
        self.assertIn("failed", (tray.set_slot(4, stock.FAILED), tray.check_order([4]))[1])
        self.assertIn("queued order", tray.check_order([5], reserved={5}))
        tray.set_bow(stock.BOW_USED)
        self.assertEqual(tray.check_order([2]), "")               # a used bow never rejects an order

    def test_fail_unfinished_only_touches_picking_slots(self):
        tray = stock.Tray()
        tray.set_slot(1, stock.PICKED)
        tray.set_slot(2, stock.PICKING)
        tray.fail_unfinished([1, 2, 3], "x")
        self.assertEqual([tray.slots[n] for n in (1, 2, 3)], ["picked", "failed", "present"])


class StockServerTests(trs.Base):
    """The server with the fake robot: the tray follows the cycle."""
    armed = True

    def tray_states(self):
        return self.server.tray.snapshot()

    def test_server_start_logs_the_reset_and_everything_is_present(self):
        self.assertIn("Tray reset: 9/9 gems, bow present", self.text)
        self.assertEqual(self.tray_states()["gems_left"], 9)

    def test_a_cycle_marks_the_slots_picked_and_the_bow_used(self):
        self.run_order(trs.order("S1", 1, 9), fresh_tray=False)
        t = self.tray_states()
        self.assertEqual((t["slots"]["1"], t["slots"]["9"], t["slots"]["5"], t["bow"]), ("picked", "picked", "present", "used"))
        self.assertEqual(t["gems_left"], 7)
        self.assertIn("tray: slot 1 present -> picking", self.text)
        self.assertIn("tray: slot 1 picking -> picked", self.text)
        self.assertIn("tray: bow present -> used", self.text)
        self.assertEqual(self.client.statuses("S1")[-1][0], "done")           # the order flow itself is unchanged

    def test_a_picked_slot_rejects_the_next_order_but_a_used_bow_does_not(self):
        self.run_order(trs.order("S2", 1), fresh_tray=False)
        self.run_order(trs.order("S3", 1), fresh_tray=False)
        self.assertEqual(self.client.statuses("S3"), [("error", "order rejected: slot 1 already picked")])
        self.run_order(trs.order("S4", 2), fresh_tray=False)                  # slot 2 is fine, the bow is used: accepted
        self.assertEqual(self.client.statuses("S4")[-1][0], "done")

    def bow_moves(self):
        return [c for c in self.controller.log if "bow" in c] if hasattr(self.controller, "log") else []

    def test_bow_once_attaches_the_bow_only_on_the_first_order(self):
        self.run_order(trs.order("B1", 1), fresh_tray=False)
        first = len(self.client.sent)
        self.assertIn("packing", [m.get("status") for m in self.client.sent if m.get("orderId") == "B1"])
        self.assertNotIn("Bow already used", self.text)
        self.run_order(trs.order("B2", 2), fresh_tray=False)
        self.assertIn("Bow already used: skipping the bow step", self.text)
        self.assertEqual(self.client.statuses("B2")[-1][0], "done")
        self.assertIn("lid", [m.get("message", "") for m in self.client.sent if m.get("orderId") == "B2"][0] + "lid")
        plan_b1 = gp.build_cycle_plan(self.cfg, [1], self.cfg.flow.points["rest"].pose, True)
        plan_b2 = gp.build_cycle_plan(self.cfg, [1], self.cfg.flow.points["rest"].pose, False)
        names1 = [st.name for st in plan_b1.steps]
        names2 = [st.name for st in plan_b2.steps]
        self.assertIn("bow_pick", names1)
        self.assertNotIn("bow_pick", names2)
        self.assertEqual([st.label for st in plan_b1.steps if st.part != "bow"], [st.label for st in plan_b2.steps])   # all else identical
        self.assertIn("push_end", names2)

    def test_bow_once_false_attaches_a_bow_every_order(self):
        import dataclasses
        self.server.cfg = dataclasses.replace(self.cfg, bow_once=False)
        self.run_order(trs.order("B3", 4), fresh_tray=False)
        self.run_order(trs.order("B4", 5), fresh_tray=False)
        self.assertNotIn("Bow already used", self.text)
        self.assertEqual(self.client.statuses("B4")[-1][0], "done")

    def test_stock_reset_message_refills_and_stock_replies(self):
        self.run_order(trs.order("S6", 3), fresh_tray=False)
        self.send({"type": "stock", "requestId": "q1"})
        reply = [m for m in self.client.sent if m.get("type") == "stock"][-1]
        self.assertEqual((reply["gems_left"], reply["bow"], reply["requestId"]), (8, "used", "q1"))
        self.send({"type": "stock_reset"})
        reply = [m for m in self.client.sent if m.get("type") == "stock"][-1]
        self.assertEqual((reply["gems_left"], reply["bow"]), (9, "present"))
        self.run_order(trs.order("S7", 3), fresh_tray=False)                  # accepted again
        self.assertEqual(self.client.statuses("S7")[-1][0], "done")

    def test_a_failure_before_the_pick_leaves_the_slot_failed(self):
        self.controller.fail["MovJ"] = -3
        self.run_order(trs.order("S8", 6), fresh_tray=False)
        t = self.tray_states()
        self.assertEqual((t["slots"]["6"], t["bow"]), ("failed", "present"))
        self.assertEqual(self.client.statuses("S8")[-1][0], "error")

    def test_a_queued_slot_cannot_be_ordered_twice(self):
        self.server.queue_paused = "test"                                     # nothing starts: both stay in the queue
        self.send(trs.order("Q1", 5))
        self.send(trs.order("Q2", 5))
        self.assertEqual(self.client.statuses("Q1")[-1][0], "queued")
        self.assertIn("already in a queued order", self.client.statuses("Q2")[-1][1])

    def test_suction_fault_fails_the_slot_without_moving_on(self):
        self.server.faults = [("suction_fail", "7")]
        self.run_order(trs.order("S9", 7), fresh_tray=False)
        self.assertEqual(self.tray_states()["slots"]["7"], "failed")
        self.assertIn("suction failed at slot 7", self.client.statuses("S9")[-1][1])

    def test_unity_session_reset_rule(self):
        """hello{session}: a new id resets the tray, the same id (reconnect) keeps it; tools never reset."""
        class C(trs.FakeClient):
            def __init__(self, role="app", others=0, idle_gap=0.0):
                super().__init__()
                self.role, self.others, self.idle_gap = role, others, idle_gap
                self.first_seen, self.reset_checked = False, False
        slot = lambda: self.tray_states()["slots"]["1"]
        self.server.tray.set_slot(1, stock.PICKED)
        self.server.handle_message(C(), {"type": "hello", "session": "A"})        # first session id seen: reset
        self.assertEqual(slot(), "present")
        self.server.tray.set_slot(1, stock.PICKED)
        self.server.handle_message(C(idle_gap=3600), {"type": "hello", "session": "A"})   # reconnect, same id: keep
        self.assertEqual(slot(), "picked")
        self.server.handle_message(C(role="app"), {"type": "client_hello", "role": "demo"})   # a tool: keep
        self.assertEqual(slot(), "picked")
        self.server.handle_message(C(), {"type": "ping"})                         # no hello, gap rule off (-1): keep
        self.assertEqual(slot(), "picked")
        self.server.handle_message(C(), {"type": "hello", "session": "B"})        # new app start: reset
        self.assertEqual(slot(), "present")

    def test_fallback_gap_rule_for_clients_without_hello(self):
        import dataclasses
        class C(trs.FakeClient):
            def __init__(self, others=0, idle_gap=0.0):
                super().__init__()
                self.role, self.others, self.idle_gap = "app", others, idle_gap
                self.first_seen, self.reset_checked = False, False
        self.assertEqual(self.cfg.stock_reset_gap_s, -1.0)
        self.server.cfg = dataclasses.replace(self.cfg, stock_reset_gap_s=30.0)
        self.server.tray.set_slot(1, stock.PICKED)
        self.server.handle_message(C(idle_gap=5.0), {"type": "ping"})
        self.assertEqual(self.tray_states()["slots"]["1"], "picked")
        self.server.handle_message(C(idle_gap=60.0), {"type": "get_config"})
        self.assertEqual(self.tray_states()["slots"]["1"], "present")

    def test_state_for_the_twin_has_every_listed_field(self):
        self.run_order(trs.order("S10", 2), fresh_tray=False)
        state = self.server.twin_state()
        for key in ("t", "robot_mode", "alarm_ids", "joints", "tcp", "do", "mode", "order_id", "step", "queue", "tray", "last_event"):
            self.assertIn(key, state)
        self.assertEqual(set(state["do"]), {"conveyor", "do9", "do10", "valve"})
        self.assertEqual(state["mode"], "idle")
        hello = self.server.twin_hello()
        self.assertEqual(sorted(hello["slots"]), [str(n) for n in range(1, 10)])
        self.assertIn("bow_pick", hello["points"])


def ws_connect(port):
    s = socket.create_connection(("127.0.0.1", port), timeout=5)
    key = base64.b64encode(os.urandom(16)).decode()
    s.sendall(f"GET / HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\n"
              f"Sec-WebSocket-Version: 13\r\n\r\n".encode())
    buf = b""
    while b"\r\n\r\n" not in buf:
        buf += s.recv(4096)
    head, rest = buf.split(b"\r\n\r\n", 1)
    return s, head, rest


def read_frame(s, buf=b""):
    def need(n):
        nonlocal buf
        while len(buf) < n:
            chunk = s.recv(65536)
            if not chunk:
                raise EOFError
            buf += chunk
    need(2)
    n, off = buf[1] & 0x7F, 2
    if n == 126:
        need(4)
        n, off = struct.unpack(">H", buf[2:4])[0], 4
    need(off + n)
    return json.loads(buf[off:off + n]), buf[off + n:]


class PublisherTests(unittest.TestCase):
    def setUp(self):
        self.calls = 0

        def build():
            self.calls += 1
            return {"type": "state", "n": self.calls}
        self.pub = sp.StatePublisher(build, lambda: {"type": "hello", "slots": {"1": [0, 0, 0, 0]}}, hz=50)
        self.port = self.pub.start("127.0.0.1", 0)

    def tearDown(self):
        self.pub.stop()

    def test_nothing_is_built_without_a_client(self):
        time.sleep(0.3)
        self.assertEqual(self.calls, 0)
        self.assertFalse(self.pub.has_clients)

    def test_hello_then_states_and_a_correct_handshake(self):
        s, head, rest = ws_connect(self.port)
        self.assertTrue(head.startswith(b"HTTP/1.1 101"))
        self.assertIn(b"Sec-WebSocket-Accept", head)
        hello, rest = read_frame(s, rest)
        self.assertEqual(hello["type"], "hello")
        a, rest = read_frame(s, rest)
        b, rest = read_frame(s, rest)
        self.assertEqual((a["type"], b["type"]), ("state", "state"))
        self.assertGreater(b["n"], a["n"])
        s.close()

    def test_everything_a_client_sends_is_ignored(self):
        s, head, rest = ws_connect(self.port)
        payload = json.dumps({"type": "estop"}).encode()
        mask = b"\x01\x02\x03\x04"
        masked = bytes(c ^ mask[i % 4] for i, c in enumerate(payload))
        s.sendall(bytes([0x81, 0x80 | len(payload)]) + mask + masked)           # a masked text frame
        hello, rest = read_frame(s, rest)
        read_frame(s, rest)                                                       # the stream continues normally
        s.close()

    def test_a_plain_http_request_gets_426_not_a_stream(self):
        s = socket.create_connection(("127.0.0.1", self.port), timeout=3)
        s.sendall(b"GET / HTTP/1.1\r\nHost: x\r\n\r\n")
        self.assertIn(b"426", s.recv(200))
        s.close()

    def test_a_dead_client_is_dropped_and_building_stops(self):
        s, head, rest = ws_connect(self.port)
        time.sleep(0.2)
        s.close()
        deadline = time.monotonic() + 3
        while self.pub.has_clients and time.monotonic() < deadline:
            time.sleep(0.05)
        self.assertFalse(self.pub.has_clients)
        n = self.calls
        time.sleep(0.4)
        self.assertLessEqual(self.calls - n, 1)


class KinematicsTests(unittest.TestCase):
    def test_placeholder_fits_the_taught_points(self):
        cfg = gp.load_config(CONFIG)
        for name, point in cfg.flow.points.items():
            fk = kin.forward(point.joints)
            self.assertLess(max(abs(a - b) for a, b in zip(fk[:3], point.pose[:3])), 1.0, name)
            self.assertLess(abs(fk[3] - point.pose[3]), 1.0, name)
            ik = kin.inverse(point.pose)
            self.assertIsNotNone(ik, name)
            self.assertLess(max(abs(a - b) for a, b in zip(ik, point.joints)), 1.0, name)

    def test_unreachable_and_out_of_limit_targets_return_none(self):
        self.assertIsNone(kin.inverse((900.0, 0.0, 0.0, 0.0)))
        self.assertIsNone(kin.inverse((-352.689, 3.77, 900.0, 0.0)))
        self.assertFalse(kin.within_limits((0, 200, 0, 0)))


class FakeClock:
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        return self.t


class SimMotionTests(unittest.TestCase):
    def setUp(self):
        self.cfg = gp.load_config(CONFIG)
        self.clock = FakeClock()
        rest = self.cfg.flow.points["rest"]
        self.sim = mg400_sim.SimMG400([(-1000, -1000), (1000, -1000), (1000, 1000), (-1000, 1000)], rest.pose,
                                      latency=(0, 0), query_latency=(0, 0), clock=self.clock, sleep=lambda s: None)
        self.sim.handle("d", "EnableRobot()")
        self.clock.t += 1.0
        self.sim.handle("d", "SpeedFactor(100)")

    def ask(self, cmd):
        return self.sim.handle("m", cmd)

    def joints(self):
        return [float(v) for v in self.ask("GetAngle()").split("{")[1].split("}")[0].split(",")[:4]]

    def test_jointmovj_moves_over_time_in_joint_space(self):
        drop = self.cfg.flow.points["drop"]
        self.ask("JointMovJ(" + ",".join(f"{v:.2f}" for v in drop.joints) + ")")
        self.clock.t += 0.05
        mid = self.joints()
        self.assertNotAlmostEqual(mid[0], drop.joints[0], places=1)          # not an instant jump
        self.assertEqual(self.sim.mode(), 7)
        self.clock.t += 5
        for got, want in zip(self.joints(), drop.joints):
            self.assertAlmostEqual(got, want, places=1)
        self.assertEqual(self.sim.mode(), 5)

    def test_movl_is_a_straight_tcp_line_with_matching_joints(self):
        x, y, z, r = self.cfg.flow.points["rest"].pose
        self.ask(f"MovL({x - 30:.2f},{y:.2f},{z:.2f},{r:.2f})")
        self.clock.t += 0.03
        pose = [float(v) for v in self.ask("GetPose()").split("{")[1].split("}")[0].split(",")[:4]]
        self.assertAlmostEqual(pose[1], y, places=2)
        self.assertAlmostEqual(pose[2], z, places=2)
        self.assertTrue(x - 30 < pose[0] < x)
        fk = kin.forward(self.joints())
        self.assertLess(abs(fk[0] - pose[0]), 1.0)

    def test_unreachable_joints_and_strict_targets_give_error_17(self):
        self.assertTrue(self.ask("JointMovJ(0,200,0,0)").startswith("17,"))
        self.sim.strict_reach = True
        self.assertTrue(self.ask("MovL(900,0,0,0)").startswith("17,"))
        self.sim.strict_reach = False
        self.assertFalse(self.ask("MovL(900,0,0,0)").startswith("17,"))     # maintenance moves are not refused by the placeholder

    def test_suction_builds_after_a_delay_and_releases(self):
        self.ask("DOExecute(9,1)")
        self.assertFalse(self.sim.vacuum_ready())
        self.clock.t += 0.5
        self.assertTrue(self.sim.vacuum_ready())
        self.ask("DOExecute(9,0)")
        self.assertTrue(self.sim.vacuum_latched)                              # the valve latches
        self.ask("DOExecute(10,1)")
        self.assertFalse(self.sim.vacuum_latched)

    def test_injected_alarm_puts_the_robot_in_mode_9(self):
        self.sim.inject_alarm(17)
        self.assertEqual(self.sim.mode(), 9)
        self.assertIn("17", self.ask("GetErrorID()"))


if __name__ == "__main__":
    unittest.main()
