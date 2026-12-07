using System.Text;
using UnityEditor;
using UnityEngine;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Unit tests for the Maintenance maths that has no Unity objects in it: the clutch mapping, the axis flips and
    /// the 90 degree rotation, the suction debounce and the server-side clamping rule.
    /// Menu: GemStore/Maintenance/Run Control tests.
    /// </summary>
    public static class ClutchTests
    {
        private static int failed, total;
        private static StringBuilder log;

        [MenuItem("GemStore/Maintenance/Run Control tests")]
        public static void Run() => Debug.Log(RunAll());

        public static string RunAll()
        {
            failed = 0;
            total = 0;
            log = new StringBuilder();
            MappingDefault();
            MappingFlips();
            MappingRotation();
            ClutchAnchors();
            ClutchYawFrame();
            DebounceIgnoresBounce();
            SuctionCooldownTwoSeconds();
            InverseMappingRoundTrip();
            GateHoldKeepsFollowing();
            GatePressOverUiNeverFollows();
            GateRepressAfterStop();
            GateBlockedNeedsRepress();
            ClampKeepsTargetInside();
            StartPoseTolerance();
            YawTakenAtEachPress();
            string head = failed == 0 ? "Control tests: all " + total + " passed." : "Control tests: " + failed + " of " + total + " FAILED.";
            return head + "\n" + log;
        }

        private static void Ok(bool condition, string what)
        {
            total++;
            if (!condition) failed++;
            log.AppendLine((condition ? "  ok   " : "  FAIL ") + what);
        }

        private static void Near(Vector3 got, Vector3 want, float tolerance, string what) =>
            Ok((got - want).magnitude <= tolerance, what + " (want " + want + ", got " + got + ")");

        // ---- axis map ------------------------------------------------------------------------------------------
        private static void MappingDefault()
        {
            AxisMap m = AxisMap.Default;
            Near(m.ToRobotMm(new Vector3(0.05f, 0f, 0f)), new Vector3(0f, 50f, 0f), 0.01f, "hand right 50 mm -> robot +Y");
            Near(m.ToRobotMm(new Vector3(0f, 0f, 0.05f)), new Vector3(50f, 0f, 0f), 0.01f, "hand forward 50 mm -> robot +X");
            Near(m.ToRobotMm(new Vector3(0f, 0.05f, 0f)), new Vector3(0f, 0f, 50f), 0.01f, "hand up 50 mm -> robot +Z");
            Near(m.ToRobotMm(Vector3.zero), Vector3.zero, 0.0001f, "no hand movement -> no robot movement");
        }

        private static void MappingFlips()
        {
            AxisMap lr = AxisMap.Default.WithFlipLeftRight(true);
            Near(lr.ToRobotMm(new Vector3(0.05f, 0f, 0f)), new Vector3(0f, -50f, 0f), 0.01f, "flip left/right mirrors Y");
            Near(lr.ToRobotMm(new Vector3(0f, 0f, 0.05f)), new Vector3(50f, 0f, 0f), 0.01f, "flip left/right leaves X alone");

            AxisMap fb = AxisMap.Default.WithFlipForwardBack(true);
            Near(fb.ToRobotMm(new Vector3(0f, 0f, 0.05f)), new Vector3(-50f, 0f, 0f), 0.01f, "flip forward/back mirrors X");
            Near(fb.ToRobotMm(new Vector3(0f, 0.05f, 0f)), new Vector3(0f, 0f, 50f), 0.01f, "a flip never changes the height");

            AxisMap both = AxisMap.Default.WithFlipLeftRight(true).WithFlipForwardBack(true);
            Near(both.ToRobotMm(new Vector3(0.05f, 0f, 0.05f)), new Vector3(-50f, -50f, 0f), 0.01f, "both flips mirror both axes");
            Ok(AxisMap.Default.WithFlipLeftRight(true).WithFlipLeftRight(false).Equals(AxisMap.Default), "flipping twice is the default again");
        }

        private static void MappingRotation()
        {
            AxisMap once = AxisMap.Default.Rotated();
            Near(once.ToRobotMm(new Vector3(0f, 0f, 0.05f)), new Vector3(0f, 50f, 0f), 0.01f, "90 deg: forward -> +Y");
            Near(once.ToRobotMm(new Vector3(0.05f, 0f, 0f)), new Vector3(-50f, 0f, 0f), 0.01f, "90 deg: right -> -X");

            AxisMap twice = once.Rotated();
            Near(twice.ToRobotMm(new Vector3(0f, 0f, 0.05f)), new Vector3(-50f, 0f, 0f), 0.01f, "180 deg: forward -> -X");

            AxisMap four = twice.Rotated().Rotated();
            Ok(four.Turns == 0, "four rotations are back to 0 degrees");
            Near(four.ToRobotMm(new Vector3(0.05f, 0f, 0.05f)), AxisMap.Default.ToRobotMm(new Vector3(0.05f, 0f, 0.05f)), 0.01f, "360 deg maps like the default");
            Near(once.ToRobotMm(new Vector3(0f, 0.05f, 0f)), new Vector3(0f, 0f, 50f), 0.01f, "a rotation never changes the height");
        }

        // ---- clutch --------------------------------------------------------------------------------------------
        private static void ClutchAnchors()
        {
            var robot0 = new Vector3(-160f, 300f, 20f);
            var hand0 = new Vector3(0.2f, 1.1f, 0.4f);
            Near(Clutch.Target(robot0, hand0, hand0, 0f, AxisMap.Default), robot0, 0.001f, "at the anchor the target is the robot pose");
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0f, 0.1f, 0f), 0f, AxisMap.Default), robot0 + new Vector3(0f, 0f, 100f), 0.01f,
                 "hand 100 mm up -> target 100 mm higher");
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0.03f, 0f, 0.02f), 0f, AxisMap.Default), robot0 + new Vector3(20f, 30f, 0f), 0.01f,
                 "the mapping is 1:1 in millimetres");
        }

        private static void ClutchYawFrame()
        {
            var robot0 = new Vector3(-160f, 300f, 20f);
            var hand0 = new Vector3(0.2f, 1.1f, 0.4f);
            // the user stands turned 90 degrees to the left: their "forward" is world -X
            Vector3 world = new Vector3(-0.05f, 0f, 0f);
            Near(Clutch.Target(robot0, hand0, hand0 + world, -90f, AxisMap.Default), robot0 + new Vector3(50f, 0f, 0f), 0.01f,
                 "with the head turned, forward is still robot +X");
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0f, 0f, -0.05f), -90f, AxisMap.Default), robot0 + new Vector3(0f, -50f, 0f), 0.01f,
                 "with the head turned, the user's right is still robot +Y");
        }

        // ---- debounce ------------------------------------------------------------------------------------------
        private static void DebounceIgnoresBounce()
        {
            var d = new Debounce(0.4f);
            Ok(d.Fired(true, 0f), "the first press fires");
            Ok(!d.Fired(true, 0.1f), "holding the button does not fire again");
            d.Fired(false, 0.15f);
            Ok(!d.Fired(true, 0.2f), "a second press inside 0.4 s is ignored");
            d.Fired(false, 0.25f);
            Ok(d.Fired(true, 0.7f), "a press after the dead time fires");
            d.Reset();
            Ok(d.Fired(true, 0.75f), "after Reset the next press fires again");
        }

        private static void SuctionCooldownTwoSeconds()
        {
            var d = new Debounce(2f);    // MaintenanceFlow's suction cooldown
            Ok(d.Fired(true, 10f), "suction: the first press toggles");
            d.Fired(false, 10.1f);
            Ok(!d.Fired(true, 11.5f, out bool suppressed) && suppressed, "suction: a press 1.5 s later is refused and reported (\"Wait\")");
            Ok(Mathf.Abs(d.SecondsLeft(11.5f) - 0.5f) < 0.01f, "suction: 0.5 s left to wait");
            d.Fired(false, 11.6f);
            Ok(d.Fired(true, 12.05f), "suction: a press after 2 s toggles again");
        }

        // ---- inverse mapping (Editor robot ghost) --------------------------------------------------------------
        private static void InverseMappingRoundTrip()
        {
            var delta = new Vector3(0.031f, -0.017f, 0.052f);
            foreach (AxisMap m in new[] { AxisMap.Default, AxisMap.Default.WithFlipLeftRight(true), AxisMap.Default.WithFlipForwardBack(true),
                                          AxisMap.Default.Rotated(), AxisMap.Default.Rotated().Rotated().WithFlipLeftRight(true),
                                          AxisMap.Default.Rotated().Rotated().Rotated().WithFlipForwardBack(true) })
                Near(m.ToHandMetres(m.ToRobotMm(delta)), delta, 1e-5f, "ToHandMetres undoes ToRobotMm (" + m.Describe() + ")");

            var robot0 = new Vector3(-160f, 300f, 20f);
            var hand0 = new Vector3(0.2f, 1.1f, 0.4f);
            var tip = hand0 + new Vector3(0.04f, -0.02f, 0.03f);
            AxisMap map = AxisMap.Default.Rotated().WithFlipLeftRight(true);
            Vector3 robot = Clutch.Target(robot0, hand0, tip, 37f, map);
            Near(Clutch.HandFor(robot0, hand0, robot, 37f, map), tip, 1e-5f, "Clutch.HandFor inverts Clutch.Target (yaw 37 deg, rotated + flipped)");
        }

        // ---- hold detection (ClutchGate) --------------------------------------------------------------------------
        private static void GateHoldKeepsFollowing()
        {
            var g = new ClutchGate();
            bool all = true;
            float t = 0f;
            Ok(g.Update(true, false, false, t), "gate: a press off any panel follows on the first frame");
            Ok(g.Pressed, "gate: Pressed is reported on the first frame");
            for (int i = 1; i < 300; i++)                       // 300 frames ~ 3.3 s at 90 fps
            {
                t += 1f / 90f;
                all &= g.Update(true, i % 50 == 0, false, t);   // the ray crossing a panel while held changes nothing
            }

            Ok(all, "gate: holding the button follows on every frame for 3.3 s (no one-frame drop), even when the ray crosses a panel");
            Ok(g.Update(false, false, false, t + 0.011f), "gate: ONE frame of 'up' (input glitch) does not stop the follow");
            Ok(g.Update(true, false, false, t + 0.022f) && !g.Pressed, "gate: ... and does not count as a new press (no re-anchor)");
            g.Update(false, false, false, t + 0.03f);
            Ok(!g.Update(false, false, false, t + 0.10f) && g.Released, "gate: a real release (> 60 ms up) stops the follow");
        }

        private static void GatePressOverUiNeverFollows()
        {
            var g = new ClutchGate();
            Ok(!g.Update(true, true, false, 0f) && g.StartedOnUi, "gate: a press that starts on a panel is a UI click, not a follow");
            Ok(!g.Update(true, false, false, 0.2f), "gate: ... and still not a follow after the ray leaves the panel while held");
            g.Update(false, false, false, 0.3f);
            g.Update(false, false, false, 0.4f);
            Ok(g.Update(true, false, false, 0.5f), "gate: the next press off the panel follows");
        }

        private static void GateRepressAfterStop()
        {
            var g = new ClutchGate();
            g.Update(true, false, false, 0f);
            g.RequireRepress();                                   // e.g. E-STOP reset / mapping change while held
            Ok(!g.Update(true, false, false, 0.1f), "gate: after RequireRepress the still-held button does not follow");
            g.Update(false, false, false, 0.2f);
            g.Update(false, false, false, 0.3f);
            Ok(g.Update(true, false, false, 0.4f), "gate: release + press again follows");
            var idle = new ClutchGate();
            idle.RequireRepress();
            Ok(idle.Update(true, false, false, 0f), "gate: RequireRepress with the button up does not block the next press");
        }

        private static void GateBlockedNeedsRepress()
        {
            var g = new ClutchGate();
            Ok(g.Update(true, false, false, 0f), "gate: following");
            Ok(!g.Update(true, false, true, 0.1f), "gate: blocked (E-STOP / tracking lost 0.5 s) stops the follow");
            Ok(!g.Update(true, false, false, 0.2f), "gate: unblocked while still held does NOT resume by itself");
            g.Update(false, false, false, 0.3f);
            g.Update(false, false, false, 0.4f);
            Ok(g.Update(true, false, false, 0.5f), "gate: a fresh press resumes");
        }

        // ---- clamping (the rule the server enforces) ----------------------------------------------------------
        private static void ClampKeepsTargetInside()
        {
            var area = new[] { new Vector2(-250f, 230f), new Vector2(-70f, 230f), new Vector2(-70f, 375f), new Vector2(-250f, 375f) };
            const float tableZ = -19.6f, safeZ = 160f;

            Vector3 inside = WorkAreaMath.ClampTarget(area, tableZ, safeZ, new Vector3(-160f, 300f, 20f), out string why);
            Ok(why.Length == 0, "a target inside the area is not clamped");
            Near(inside, new Vector3(-160f, 300f, 20f), 0.01f, "an untouched target keeps its value");

            Vector3 outside = WorkAreaMath.ClampTarget(area, tableZ, safeZ, new Vector3(100f, 300f, 20f), out string whyXy);
            Ok(whyXy.Length > 0, "a target outside the area is reported as clamped");
            Ok(WorkAreaMath.Inside(area, outside), "the clamped target is inside the area");

            Vector3 low = WorkAreaMath.ClampTarget(area, tableZ, safeZ, new Vector3(-160f, 300f, -500f), out string whyLow);
            Ok(whyLow.Length > 0 && low.z >= tableZ + 1.9f, "below the table is lifted to table + 2 mm");

            Vector3 high = WorkAreaMath.ClampTarget(area, tableZ, safeZ, new Vector3(-160f, 300f, 900f), out _);
            Ok(Mathf.Approximately(high.z, safeZ), "above the safe height is pulled down to safe z");
        }

        // ---- MOVE TO START: "at the start pose" (1 mm per axis, 1 deg) -----------------------------------------
        private static void StartPoseTolerance()
        {
            Vector3 start = new Vector3(-135.5f, 333.3f, 160f);
            Ok(StartPosition.Near(start + new Vector3(0.9f, -0.9f, 0.9f), -5.97f + 0.9f, start, -5.97f), "within 1 mm / 1 deg -> at the start pose");
            Ok(!StartPosition.Near(start + new Vector3(1.2f, 0f, 0f), -5.97f, start, -5.97f), "1.2 mm off in x -> not at the start pose");
            Ok(!StartPosition.Near(start + new Vector3(0f, 0f, -1.2f), -5.97f, start, -5.97f), "1.2 mm low -> not at the start pose");
            Ok(!StartPosition.Near(start, -5.97f + 1.5f, start, -5.97f), "r 1.5 deg off -> not at the start pose");
            Ok(StartPosition.Near(new Vector3(0f, 0f, 0f), 179.5f, Vector3.zero, -179.8f), "r compared across +-180 deg");
        }

        // ---- directions follow the body at EACH press (head yaw at the press, no fixed standing spot) ----------
        private static void YawTakenAtEachPress()
        {
            AxisMap m = AxisMap.Default;
            Vector3 robot0 = new Vector3(-135.5f, 333.3f, 160f);
            Vector3 hand0 = new Vector3(1f, 1f, 1f);
            // user faces tracking +Z: moving the hand along +X (their right) -> robot +Y
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0.05f, 0f, 0f), 0f, m), robot0 + new Vector3(0f, 50f, 0f), 0.01f, "yaw 0: hand right -> robot +Y");
            // the user turned 90 deg to face tracking +X: their right is now tracking -Z, their forward tracking +X
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0f, 0f, -0.05f), 90f, m), robot0 + new Vector3(0f, 50f, 0f), 0.01f, "yaw 90: hand to the body's right -> robot +Y");
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0.05f, 0f, 0f), 90f, m), robot0 + new Vector3(50f, 0f, 0f), 0.01f, "yaw 90: hand to the body's front -> robot +X");
            Near(Clutch.Target(robot0, hand0, hand0 + new Vector3(0f, -0.05f, 0f), 90f, m), robot0 + new Vector3(0f, 0f, -50f), 0.01f, "yaw 90: hand down -> robot -Z");
        }
    }
}
