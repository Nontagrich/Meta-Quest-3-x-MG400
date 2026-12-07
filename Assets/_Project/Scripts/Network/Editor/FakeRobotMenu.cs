using UnityEditor;
using UnityEngine;

namespace GemStore.Network
{
    /// <summary>
    /// Menu GemStore/Maintenance/Fake Robot: toggles the Editor-only simulated robot (FakeRobot) for Maintenance tests without robot_server.py.
    /// The choice lives in SessionState (this Editor session only) and applies at once in Play Mode.
    /// </summary>
    public static class FakeRobotMenu
    {
        private const string Path = "GemStore/Maintenance/Fake Robot";

        [MenuItem(Path)]
        private static void Toggle()
        {
            bool on = !SessionState.GetBool(RobotLink.FakeKey, false);
            SessionState.SetBool(RobotLink.FakeKey, on);
            if (Application.isPlaying && RobotLink.Instance != null) RobotLink.Instance.SetFakeRobot(on);
            Debug.Log(on ? "[Maintenance] Fake robot ON: a simulated robot answers, nothing is sent to a real robot." : "[Maintenance] Fake robot OFF: connecting to the real address.");
        }

        [MenuItem(Path, true)]
        private static bool Validate()
        {
            Menu.SetChecked(Path, SessionState.GetBool(RobotLink.FakeKey, false));
            return true;
        }
    }
}
