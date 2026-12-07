"""Unit tests for robot_server message handling with a fake robot. Run:  python -m unittest discover -s tests -v"""

from __future__ import annotations

import json
import os
import socket
import sys
import threading
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import gem_picker as gp          # noqa: E402
import maintenance as mt         # noqa: E402
import mg400                     # noqa: E402
import robot_server as rs        # noqa: E402
from fake_robot import FakeController, factory   # noqa: E402

CONFIG = os.path.join(os.path.dirname(HERE), "robot_config.json")


class FakeClient:
    def __init__(self):
        self.sent = []
        self.alive = True
        self.addr = ("test", 0)

    def send(self, obj):
        self.sent.append(obj)
        return True

    def close(self):
        self.alive = False

    def statuses(self, order_id=None):
        return [(m["status"], m["message"]) for m in self.sent
                if m.get("type") == "status" and (order_id is None or m["orderId"] == order_id)]


def item(slot, gem="gem_x"):
    return {"gemId": gem, "slot": slot, "shape": "round", "color": "red", "setting": "loose", "metal": "none"}


def order(oid, *slots, **extra):
    msg = {"type": "order", "orderId": oid, "items": [item(s) for s in slots]}
    msg.update(extra)
    return msg


class Base(unittest.TestCase):
    armed = False

    def setUp(self):
        self.cfg = gp.load_config(CONFIG)
        self.lines = []
        self.controller = FakeController()
        self.robot = None
        if self.armed:
            self.robot = mg400.MG400(link_factory=factory(self.controller))
            self.robot.connect()
            self.robot.poll_s = 0.001
        self.now = 1_700_000_000.0
        self.server = rs.Server(self.cfg, self.robot, dry_delay=0.0, out=self.lines.append,
                                clock=lambda: self.now, sleep=lambda s: None, maint=mt.load(CONFIG, self.cfg))
        self.client = FakeClient()
        self.server.clients.append(self.client)
        self.server.start_worker()

    def tearDown(self):
        self.server.stop()

    def send(self, msg):
        self.server.handle_message(self.client, msg)

    def run_order(self, msg, fresh_tray=True):
        if fresh_tray:                       # each order of the older tests starts with a refilled tray (stock tests do not)
            self.server.tray.reset("test refill")
        self.send(msg)
        self.assertTrue(self.server.wait_idle(20), "worker did not finish")
        self.server.join_safety_io()

    @property
    def text(self):
        return "\n".join(self.lines)


class DryRunTests(Base):
    def test_ping_pong(self):
        self.send({"type": "ping"})
        self.assertEqual(self.client.sent, [{"type": "pong"}])

    def test_one_gem_acks_first_then_picking_packing_done(self):
        self.run_order(order("1234", 3))
        self.assertEqual(self.client.sent[0], {"type": "ack", "orderId": "1234"})
        statuses = self.client.statuses("1234")
        self.assertEqual([s for s, _ in statuses], ["queued", "picking", "packing", "packing", "delivering", "done"])
        self.assertIn("pick 3", statuses[1][1])
        self.assertIn("MovJ to gem slot P3", self.text)          # the planned steps are printed
        self.assertIn("DRY RUN (not sent)", self.text)
        self.assertEqual(self.controller.log, [])                  # the robot was never contacted

    def test_two_gems_statuses_per_item_and_correct_pick_numbers(self):
        self.run_order(order("2000", 2, 7))
        self.assertEqual([s for s, _ in self.client.statuses()], ["queued", "picking", "picking", "packing", "packing", "delivering", "done"])
        self.assertIn("gem 1/2", self.client.statuses()[1][1])
        self.assertIn("gem 2/2", self.client.statuses()[2][1])
        self.assertIn("MovJ to gem slot P2", self.text)
        self.assertIn("MovJ to gem slot P7", self.text)
        self.assertLess(self.text.index("gem slot P2"), self.text.index("gem slot P7"))
        self.assertIn("slot 2 -> pick 2", self.text)
        self.assertIn("slot 7 -> pick 7", self.text)

    def test_setup_runs_once_per_order(self):
        self.run_order(order("2001", 1, 2))
        self.assertEqual(self.text.count("enable, User 1 / Tool 1"), 1)

    def test_bad_slots_are_acked_then_rejected_with_error(self):
        cases = {
            "3001": order("3001", 0), "3002": order("3002", 10), "3003": order("3003", -1),
            "3004": {"type": "order", "orderId": "3004", "items": [{"gemId": "x"}]},
            "3005": {"type": "order", "orderId": "3005", "items": [{"gemId": "x", "slot": "3"}]},
            "3006": {"type": "order", "orderId": "3006", "items": [{"gemId": "x", "slot": 2.5}]},
            "3007": order("3007", 4, 4), "3008": {"type": "order", "orderId": "3008", "items": []},
            "3009": order("3009", *([1] * 10)), "3010": {"type": "order", "orderId": "3010"},
        }
        for oid, msg in cases.items():
            self.client.sent.clear()
            self.send(msg)
            self.assertEqual(self.client.sent[0], {"type": "ack", "orderId": oid}, oid)
            self.assertEqual(self.client.statuses(oid)[0][0], "error", oid)
        self.assertTrue(self.server.wait_idle(5))
        self.assertEqual(self.server.jobs.qsize(), 0)
        self.assertIn("unknown slot 0", self.text)
        self.assertIn("unknown slot 10", self.text)

    def test_all_nine_slots_are_valid(self):
        self.run_order(order("4000", *range(1, 10)))
        self.assertEqual(self.client.statuses()[-1][0], "done")
        for n in range(1, 10):
            self.assertIn(f"MovJ to gem slot P{n}", self.text)

    def test_old_order_is_rejected_fresh_and_undated_are_accepted(self):
        self.run_order(order("5001", 1, createdAt=self.now - 11 * 60))
        self.assertEqual(self.client.statuses("5001")[0][0], "error")
        self.assertIn("too old", self.client.statuses("5001")[0][1])
        self.run_order(order("5002", 1, createdAt=self.now - 5 * 60))
        self.assertEqual(self.client.statuses("5002")[-1][0], "done")
        self.run_order(order("5003", 1))
        self.assertEqual(self.client.statuses("5003")[-1][0], "done")

    def test_duplicate_order_is_acked_twice_but_runs_once(self):
        self.run_order(order("6000", 5))
        self.run_order(order("6000", 5))
        acks = [m for m in self.client.sent if m["type"] == "ack"]
        self.assertEqual(len(acks), 2)
        self.assertEqual([s for s, _ in self.client.statuses("6000")].count("done"), 1)

    def test_orders_run_one_at_a_time_in_order(self):
        self.send(order("7001", 1))
        self.send(order("7002", 2))
        self.assertTrue(self.server.wait_idle(20))
        done = [m["orderId"] for m in self.client.sent if m.get("status") == "done"]
        self.assertEqual(done, ["7001", "7002"])

    def test_unknown_type_is_rejected_with_a_cmd_error_but_garbage_is_silently_ignored(self):
        # an unknown message type is now a visible, reported rejection (so a mismatched Unity build / server
        # version shows up on the console instead of silently doing nothing); non-dict garbage still has no
        # "type" to report and stays silently ignored.
        self.send({"type": "mystery"})
        self.assertEqual(self.client.sent, [{"type": "cmd_error", "cmd": "mystery", "reason": "unknown message type 'mystery'"}])
        self.client.sent.clear()
        self.send(["not", "a", "dict"])
        self.assertEqual(self.client.sent, [])

    def test_estop_stops_a_running_order_and_blocks_new_ones_until_reset(self):
        calls = {"n": 0}

        def sleep(seconds):
            calls["n"] += 1
            if calls["n"] == 3:
                self.server.estop("test")
        self.server.sleep = sleep
        self.run_order(order("8001", 1))
        self.assertEqual(self.client.statuses("8001")[-1][0], "error")
        self.assertIn("E-STOP", self.client.statuses("8001")[-1][1])
        self.run_order(order("8002", 2))
        self.assertIn("E-STOP active", self.client.statuses("8002")[0][1])
        self.send({"type": "estop_reset"})
        self.server.sleep = lambda s: None
        self.run_order(order("8003", 3))
        self.assertEqual(self.client.statuses("8003")[-1][0], "done")

    def test_estop_cancels_queued_orders(self):
        gate = threading.Event()
        started = threading.Event()

        def sleep(seconds):
            started.set()
            gate.wait(5)
        self.server.sleep = sleep
        self.send(order("9001", 1))
        self.send(order("9002", 2))
        self.assertTrue(started.wait(5))
        self.send({"type": "estop"})
        gate.set()
        self.assertTrue(self.server.wait_idle(10))
        self.assertEqual(self.client.statuses("9001")[-1][0], "error")
        self.assertEqual(self.client.statuses("9002")[-1], ("error", "cancelled by E-STOP"))
        self.assertNotIn("done", [s for s, _ in self.client.statuses()])

    def test_repeated_estop_is_harmless(self):
        self.send({"type": "estop"})
        self.send({"type": "estop"})
        self.assertIn("already stopped", self.text)


class ArmedTests(Base):
    armed = True

    def test_order_moves_the_fake_robot_through_the_pick_sequence(self):
        self.run_order(order("1111", 3))
        self.assertEqual([s for s, _ in self.client.statuses()], ["queued", "picking", "packing", "packing", "delivering", "done"])
        c = self.cfg
        log = self.controller.log
        self.assertIn("EnableRobot()", log)
        self.assertIn(f"SpeedFactor({c.speed_percent})", log)
        self.assertIn(f"MovJ({c.picks[3][0]:.2f},{c.picks[3][1]:.2f},-17.00,{c.picks[3][3]:.2f})", log)   # first at z -17
        self.assertIn(f"MovL({c.picks[3][0]:.2f},{c.picks[3][1]:.2f},{c.picks[3][2]:.2f},{c.picks[3][3]:.2f})", log)  # then down
        self.assertTrue(any(x.startswith("JointMovJ(") for x in log))
        suction = [d for d in self.controller.do_history if d[0] in (9, 10)]
        self.assertEqual(suction, [(10, 0), (9, 1), (9, 0), (9, 0), (10, 1), (10, 0)] * 2)   # gem, then bow
        self.assertEqual([d for d in self.controller.do_history if d[0] == 2], [(2, 0), (2, 1), (2, 0)][-2:])
        self.assertFalse(self.controller.both_on_ever())
        for got, want in zip(self.controller.pose, c.flow.points["push_ready"].pose):   # the cycle ends at push_ready
            self.assertAlmostEqual(got, want, places=1)
        self.assertNotIn("EmergencyStop()", log)

    def test_two_gems_pick_in_order_with_one_setup(self):
        self.run_order(order("1112", 8, 1))
        log = self.controller.log
        self.assertEqual(log.count("EnableRobot()"), 1)
        c = self.cfg

        def down(n):
            return f"MovL({c.picks[n][0]:.2f},{c.picks[n][1]:.2f},{c.picks[n][2]:.2f},{c.picks[n][3]:.2f})"
        self.assertLess(log.index(down(8)), log.index(down(1)))
        self.assertEqual(self.client.statuses()[-1][0], "done")

    def test_robot_error_stops_reports_error_and_keeps_the_server_running(self):
        self.controller.fail["MovJ"] = -3
        self.run_order(order("2222", 1))
        status, message = self.client.statuses("2222")[-1]
        self.assertEqual(status, "error")
        self.assertIn("-3", message)
        self.assertIn("ResetRobot()", self.controller.log)           # normal stop first
        self.assertNotIn("EmergencyStop()", self.controller.log)
        self.assertEqual((self.controller.do[9], self.controller.do[10]), (0, 0))
        self.assertIn("failed: ", message)
        self.assertTrue(self.server.queue_paused)                     # the queue waits for resume
        self.controller.fail.clear()
        self.send({"type": "resume"})
        self.run_order(order("2223", 2))                              # still alive
        self.assertEqual(self.client.statuses("2223")[-1][0], "done")

    def test_alarm_before_the_order_is_reported_without_motion(self):
        self.controller.errors = [17]
        self.run_order(order("3333", 1))
        status, message = self.client.statuses("3333")[-1]
        self.assertEqual(status, "error")
        self.assertIn("alarm", message)
        self.assertFalse([c for c in self.controller.log if c.startswith(("MovJ", "MovL"))])

    def test_estop_before_the_grip_stops_normally_and_does_not_pulse_do10(self):
        done = {"x": False}

        def hook(cmd):
            if cmd.startswith("MovJ") and not done["x"]:
                done["x"] = True
                self.server.estop("test")
        self.controller.hook = hook
        self.run_order(order("4444", 1))
        self.assertEqual(self.client.statuses("4444")[-1][0], "error")
        self.assertIn("ResetRobot()", self.controller.log)
        self.assertNotIn((9, 1), self.controller.do_history)       # stopped before the suction
        self.assertEqual((self.controller.do[9], self.controller.do[10]), (0, 0))
        self.run_order(order("4445", 2))                              # rejected while stopped
        self.assertIn("E-STOP active", self.client.statuses("4445")[0][1])

    def test_estop_while_the_gem_is_held_does_not_pulse_do10_and_warns(self):
        moves = {"l": 0}

        def hook(cmd):
            if cmd.startswith("JointMovJ"):
                moves["l"] += 1
                if moves["l"] == 1:                                   # the move to the rest point right after the vacuum pulse
                    self.server.estop("test")
        self.controller.hook = hook
        self.run_order(order("5555", 1))
        self.assertEqual(self.controller.do_history[:3], [(10, 0), (9, 1), (9, 0)])
        self.assertNotIn((10, 1), self.controller.do_history)
        self.assertIn("gem may STILL BE HELD", self.text)
        self.assertEqual((self.controller.do[9], self.controller.do[10]), (0, 0))

    def test_gift_fields_are_logged_and_do_not_change_the_motion(self):
        gift = dict(giftWrap=True, boxStyle="velvet", ribbonColor="gold", message="Happy\nbirthday", giftPrice=120)
        self.run_order(order("7777", 1, **gift))
        self.assertEqual([s for s, _ in self.client.statuses("7777")], ["queued", "picking", "packing", "packing", "delivering", "done"])
        self.assertIn("gift (logged only, no effect on the motion): giftWrap=True, boxStyle='velvet', "
                      "ribbonColor='gold', message='Happy birthday', giftPrice=120", self.text)
        self.assertIn("cycle time", self.text)
        with_gift = [c for c in self.controller.log if c.startswith(("Mov", "SpeedFactor", "Acc"))]
        self.controller.log.clear()
        self.run_order(order("7778", 1))
        self.assertEqual([c for c in self.controller.log if c.startswith(("Mov", "SpeedFactor", "Acc"))], with_gift)

    def test_estop_reset_sends_clear_error(self):
        self.send({"type": "estop"})
        self.send({"type": "estop_reset"})
        self.server.join_safety_io()
        self.assertIn("ClearError()", self.controller.log)


def wait_for(cond, timeout=20.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if cond():
            return True
        time.sleep(0.01)
    return False


class CycleQueueTests(Base):
    """Order cycle queue, conveyor DO2 safety and the failure pause (fake robot)."""
    armed = True

    def test_three_orders_are_queued_fifo_and_run_one_full_cycle_each(self):
        z_at_on = []

        def hook(cmd):
            if cmd == "DOExecute(2,1)":
                z_at_on.append((self.controller.pose[2], self.controller.mode))
        self.controller.hook = hook
        for oid, slot in (("A", 1), ("B", 5), ("C", 9)):
            self.send(order(oid, slot))
        self.assertTrue(self.server.wait_idle(30), "worker did not finish")
        flow = [(m["orderId"], m["status"]) for m in self.client.sent if m.get("type") == "status"]
        for oid in "ABC":      # bow_once: only the first order attaches the bow (packing: bow, lid); later ones push the lid only
            packing = ["packing", "packing"] if oid == "A" else ["packing"]
            self.assertEqual([s for o, s in flow if o == oid], ["queued", "picking", *packing, "delivering", "done"])
        positions = [m["position"] for m in self.client.sent if m.get("status") == "queued"]
        self.assertEqual(positions[-1], 3)
        self.assertLess(flow.index(("A", "done")), flow.index(("B", "picking")))   # one by one
        self.assertLess(flow.index(("B", "done")), flow.index(("C", "picking")))
        self.assertEqual([d for d in self.controller.do_history if d[0] == 2], [(2, 1), (2, 0)] * 3)
        for z, mode in z_at_on:                                                    # at push_ready, never moving
            self.assertAlmostEqual(z, self.cfg.flow.points["push_ready"].pose[2], places=1)
            self.assertEqual(mode, 5)
        self.assertEqual(self.text.count("Refill the bow and place an empty bag"), 3)

    def test_failure_stops_reports_the_step_turns_do2_off_and_pauses_the_queue(self):
        self.controller.fail["MovJ"] = -3
        self.send(order("F1", 1))
        self.send(order("F2", 2))
        self.assertTrue(wait_for(lambda: self.client.statuses("F1")[-1:] and self.client.statuses("F1")[-1][0] == "error"))
        error = [m for m in self.client.sent if m.get("orderId") == "F1" and m.get("status") == "error"][-1]
        self.assertTrue(error["message"].startswith("failed: MovJ to gem slot P1 at z -17"), error["message"])
        self.assertEqual(error["step"], "MovJ to gem slot P1 at z -17")
        self.assertIn("DOExecute(2,0)", self.controller.log)
        self.assertNotIn((2, 1), self.controller.do_history)
        self.server.join_safety_io()
        time.sleep(0.2)
        self.assertEqual([s for s, _ in self.client.statuses("F2")], ["queued"])       # paused, not started
        self.assertTrue(self.server.queue_paused)
        self.controller.fail.clear()
        self.send({"type": "resume"})
        self.assertTrue(self.server.wait_idle(30))
        self.assertEqual(self.client.statuses("F2")[-1][0], "done")

    def test_estop_during_the_conveyor_switches_do2_off(self):
        def hook(cmd):
            if cmd == "DOExecute(2,1)":
                self.server.estop("test")
        self.controller.hook = hook
        self.server.sleep = lambda s: time.sleep(0.01)
        self.send(order("E1", 3))

        def final():
            st = self.client.statuses("E1")
            return bool(st) and st[-1][0] in ("error", "done")
        self.assertTrue(wait_for(final))
        self.server.join_safety_io()
        status, message = self.client.statuses("E1")[-1]
        self.assertEqual(status, "error")
        self.assertIn("conveyor", message)
        conveyor = [d for d in self.controller.do_history if d[0] == 2]
        self.assertIn((2, 1), conveyor)
        self.assertEqual(conveyor[-1], (2, 0))
        self.assertEqual(self.controller.do[2], 0)

    def test_maintenance_is_refused_while_a_cycle_runs(self):
        gate, started = threading.Event(), threading.Event()

        def hook(cmd):
            if cmd.startswith("MovJ") and not started.is_set():
                started.set()
                gate.wait(5)
        self.controller.hook = hook
        self.send(order("M1", 1))
        self.assertTrue(started.wait(5))
        self.send({"type": "move_to_start", "requestId": "r1"})
        gate.set()
        self.assertTrue(self.server.wait_idle(30))
        refusal = [m for m in self.client.sent if m.get("type") == "cmd_error" and m.get("cmd") == "move_to_start"]
        self.assertTrue(refusal and "order" in refusal[0]["reason"], self.client.sent[-3:])


class SocketTests(unittest.TestCase):
    def test_end_to_end_over_tcp_in_dry_run(self):
        cfg = gp.load_config(CONFIG)
        lines = []
        server = rs.Server(cfg, None, dry_delay=0.0, out=lines.append, maint=mt.load(CONFIG, cfg))
        sock = server.listen("127.0.0.1", 0)
        port = sock.getsockname()[1]
        server.start_worker()
        threading.Thread(target=server.accept_loop, args=(sock,), daemon=True).start()
        try:
            conn = socket.create_connection(("127.0.0.1", port), timeout=5)
            f = conn.makefile("rwb")

            def send(obj):
                f.write((json.dumps(obj) + "\n").encode())
                f.flush()

            def recv():
                return json.loads(f.readline().decode())
            send({"type": "ping"})
            self.assertEqual(recv(), {"type": "pong"})
            send(order("1234", 4, 9))
            self.assertEqual(recv(), {"type": "ack", "orderId": "1234"})
            seen = []
            while True:
                msg = recv()
                seen.append(msg["status"])
                if msg["status"] in ("done", "error"):
                    break
            self.assertEqual(seen, ["queued", "picking", "picking", "packing", "packing", "delivering", "done"])
            f.write(b"this is not json\n")
            f.flush()
            send({"type": "ping"})
            self.assertEqual(recv(), {"type": "pong"})                # a bad line does not kill the link
            f.close()
            conn.close()
        finally:
            server.stop()
            sock.close()


class PortInUseTests(Base):
    def test_second_listener_on_same_port_is_refused_and_names_the_pid(self):
        first = self.server.listen("127.0.0.1", 0)
        port = first.getsockname()[1]
        try:
            other = rs.Server(self.cfg, None, dry_delay=0.0, out=lambda m: None, maint=mt.load(CONFIG, self.cfg))
            for host in ("127.0.0.1", "0.0.0.0"):
                with self.assertRaises(OSError) as ctx:
                    other.listen(host, port)
                if os.name == "nt":
                    text = rs.listen_error_text(host, port, ctx.exception)
                    self.assertIn(f"PID {os.getpid()}", text)
                    self.assertIn("Stop-Process", text)
        finally:
            first.close()


if __name__ == "__main__":
    unittest.main()
