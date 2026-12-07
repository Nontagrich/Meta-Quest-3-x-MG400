using System;
using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// How a hand movement becomes a robot movement. The hand delta arrives in the user's head-yaw frame
    /// (x = right, y = up, z = forward, metres); the robot wants millimetres in its own frame.
    /// Default (from robot_config): user right = robot +Y, user forward = robot +X, user up = robot +Z.
    /// The user can correct the two horizontal axes with the panel buttons; the result is saved in PlayerPrefs.
    /// Pure maths: no Unity objects, so the Editor tests can run it.
    /// </summary>
    [Serializable]
    public struct AxisMap : IEquatable<AxisMap>
    {
        public bool flipLeftRight;
        public bool flipForwardBack;
        public int quarterTurns;        // extra 90 degrees turns of the horizontal plane, 0..3

        public static AxisMap Default => new AxisMap { flipLeftRight = false, flipForwardBack = false, quarterTurns = 0 };

        public int Turns => ((quarterTurns % 4) + 4) % 4;

        public AxisMap WithFlipLeftRight(bool on) => new AxisMap { flipLeftRight = on, flipForwardBack = flipForwardBack, quarterTurns = Turns };

        public AxisMap WithFlipForwardBack(bool on) => new AxisMap { flipLeftRight = flipLeftRight, flipForwardBack = on, quarterTurns = Turns };

        public AxisMap Rotated() => new AxisMap { flipLeftRight = flipLeftRight, flipForwardBack = flipForwardBack, quarterTurns = (Turns + 1) % 4 };

        /// <summary>Hand delta in the head-yaw frame (metres) -> robot delta (mm). Height is always 1:1 up = +Z.</summary>
        public Vector3 ToRobotMm(Vector3 handDeltaMetres)
        {
            float right = handDeltaMetres.x * 1000f;
            float forward = handDeltaMetres.z * 1000f;
            float up = handDeltaMetres.y * 1000f;
            if (flipLeftRight) right = -right;
            if (flipForwardBack) forward = -forward;

            // default orientation: forward -> robot +X, right -> robot +Y
            float x = forward, y = right;
            for (int i = 0; i < Turns; i++)
            {
                float previousX = x;
                x = -y;
                y = previousX;
            }

            return new Vector3(x, y, up);
        }

        /// <summary>Inverse of <see cref="ToRobotMm"/>: robot delta (mm) -> hand delta in the head-yaw frame (metres).
        /// Used by the Editor robot ghost to draw robot positions where the hand would have to be.</summary>
        public Vector3 ToHandMetres(Vector3 robotDeltaMm)
        {
            float x = robotDeltaMm.x, y = robotDeltaMm.y;
            for (int i = 0; i < Turns; i++)
            {
                // undo one turn: (x, y) <- (-y, x) was applied, so x_prev = y, y_prev = -x
                float previousX = y;
                y = -x;
                x = previousX;
            }

            float forward = x, right = y;
            if (flipLeftRight) right = -right;
            if (flipForwardBack) forward = -forward;
            return new Vector3(right, robotDeltaMm.z, forward) * 0.001f;
        }

        public string Describe() => (flipLeftRight ? "flip L/R, " : string.Empty) + (flipForwardBack ? "flip F/B, " : string.Empty) + (Turns * 90) + " deg";

        public bool Equals(AxisMap other) => flipLeftRight == other.flipLeftRight && flipForwardBack == other.flipForwardBack && Turns == other.Turns;

        public override bool Equals(object obj) => obj is AxisMap other && Equals(other);

        public override int GetHashCode() => (flipLeftRight ? 1 : 0) | (flipForwardBack ? 2 : 0) | (Turns << 2);
    }

    /// <summary>
    /// The "clutch": while the button is held the arm copies the hand 1:1. On press the hand position and the robot
    /// pose are remembered (the anchor); every frame the target is anchor + mapped hand delta. Releasing stops the arm;
    /// pressing again anchors afresh, so the user can reposition their arm like a mouse being lifted.
    /// </summary>
    public static class Clutch
    {
        /// <summary>
        /// target (robot mm) = robotAnchor + M * R(-yaw) * (tipNow - handAnchor).
        /// handAnchor / tipNow are in tracking space (metres), yawDegrees is the head yaw at the moment of the press.
        /// </summary>
        public static Vector3 Target(Vector3 robotAnchorMm, Vector3 handAnchor, Vector3 tipNow, float yawDegrees, AxisMap map)
        {
            Vector3 world = tipNow - handAnchor;
            Vector3 inYawFrame = Quaternion.Euler(0f, -yawDegrees, 0f) * world;
            return robotAnchorMm + map.ToRobotMm(inYawFrame);
        }

        /// <summary>Inverse of <see cref="Target"/>: where (tracking space, metres) the hand would be for this robot pose.</summary>
        public static Vector3 HandFor(Vector3 robotAnchorMm, Vector3 handAnchor, Vector3 robotMm, float yawDegrees, AxisMap map) =>
            handAnchor + Quaternion.Euler(0f, yawDegrees, 0f) * map.ToHandMetres(robotMm - robotAnchorMm);
    }

    /// <summary>
    /// Hold detection for the clutch button (A right / X left). Pure logic, no Unity objects, so EditMode tests run it.
    /// Rules:
    ///  * a press that STARTS while the ray points at a panel is a UI click: it never starts the follow, even if the
    ///    ray then leaves the panel while the button is still held;
    ///  * a release only counts after the button has been up for <see cref="ReleaseDebounceS"/> (one dropped frame
    ///    of input must not stop the arm and re-anchor it);
    ///  * <see cref="RequireRepress"/> (after E-STOP reset, a mapping change, a stop for lost tracking, ...) blocks the
    ///    current press: the user must release and press again;
    ///  * while <c>blocked</c> (E-STOP, no nozzle point, ...) nothing follows, and a press that was held across a
    ///    block needs a fresh press.
    /// </summary>
    public sealed class ClutchGate
    {
        public const float ReleaseDebounceS = 0.06f;

        private bool down;               // debounced button state
        private float upSince = -1f;     // when the raw button went up (debounce)
        private bool startedOnUi, needRepress;

        /// <summary>The debounced button state (true from the first pressed frame until the release is confirmed).</summary>
        public bool Down => down;

        /// <summary>True on the frame the (debounced) press began.</summary>
        public bool Pressed { get; private set; }

        /// <summary>True on the frame the release was confirmed.</summary>
        public bool Released { get; private set; }

        /// <summary>The current press began over a panel (a UI click).</summary>
        public bool StartedOnUi => startedOnUi;

        public bool WaitingForRepress => needRepress;

        /// <summary>Feed one frame. Returns true while the arm should follow.</summary>
        public bool Update(bool rawPressed, bool rayOverUi, bool blocked, float now)
        {
            Pressed = Released = false;
            if (rawPressed)
            {
                upSince = -1f;
                if (!down)
                {
                    down = true;
                    Pressed = true;
                    startedOnUi = rayOverUi;
                }
            }
            else if (down)
            {
                if (upSince < 0f) upSince = now;
                if (now - upSince >= ReleaseDebounceS)
                {
                    down = false;
                    Released = true;
                    upSince = -1f;
                }
            }

            if (!down)
            {
                startedOnUi = false;
                needRepress = false;
                return false;
            }

            if (blocked)
            {
                needRepress = true;
                return false;
            }

            return !startedOnUi && !needRepress;
        }

        /// <summary>The current press (if any) must be released before the arm follows again.</summary>
        public void RequireRepress()
        {
            if (down) needRepress = true;
        }

        public void Reset()
        {
            down = startedOnUi = needRepress = false;
            upSince = -1f;
            Pressed = Released = false;
        }
    }

    /// <summary>
    /// "The arm is at the start pose" (maintenance.start_pose), used by the MOVE TO START step for "Arrived" and "Skip":
    /// every axis within <see cref="ToleranceMm"/> and r within <see cref="ToleranceDeg"/>. The caller adds "pose fresh
    /// and the arm not moving". Pure logic, so EditMode tests run it. Mirrors maintenance.at_start() on the server.
    /// </summary>
    public static class StartPosition
    {
        public const float ToleranceMm = 1f;
        public const float ToleranceDeg = 1f;

        public static bool Near(Vector3 poseMm, float r, Vector3 startMm, float startR) =>
            Mathf.Abs(poseMm.x - startMm.x) <= ToleranceMm && Mathf.Abs(poseMm.y - startMm.y) <= ToleranceMm &&
            Mathf.Abs(poseMm.z - startMm.z) <= ToleranceMm && Mathf.Abs(Mathf.DeltaAngle(r, startR)) <= ToleranceDeg;
    }

    /// <summary>Edge trigger with a dead time: the suction toggle must not fire twice on one squeeze.</summary>
    public class Debounce
    {
        private readonly float seconds;
        private float lastFire = float.NegativeInfinity;
        private bool wasDown;

        public Debounce(float seconds = 0.4f)
        {
            this.seconds = seconds;
        }

        /// <summary>True exactly once per press, and never again within the dead time.</summary>
        public bool Fired(bool isDown, float now) => Fired(isDown, now, out _);

        /// <summary>Same as <see cref="Fired(bool, float)"/>; `suppressed` is true when this was a fresh press
        /// that got rejected only because the dead time had not elapsed yet (so the caller can tell the user to
        /// wait, instead of the press silently doing nothing).</summary>
        public bool Fired(bool isDown, float now, out bool suppressed)
        {
            bool rising = isDown && !wasDown;
            wasDown = isDown;
            suppressed = false;
            if (!rising) return false;
            if (now - lastFire < seconds) { suppressed = true; return false; }
            lastFire = now;
            return true;
        }

        /// <summary>How much longer until the dead time since the last fire has elapsed (0 if it already has).</summary>
        public float SecondsLeft(float now) => Mathf.Max(0f, seconds - (now - lastFire));

        public void Reset()
        {
            wasDown = false;
            lastFire = float.NegativeInfinity;
        }
    }
}
