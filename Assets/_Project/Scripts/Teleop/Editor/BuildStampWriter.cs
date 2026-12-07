using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace GemStore.Teleop
{
    /// <summary>Writes the build time into Resources/BuildStamp.txt right before every player build (shown on the Maintenance panels).</summary>
    public class BuildStampWriter : IPreprocessBuildWithReport
    {
        public const string Path = "Assets/_Project/Data/Resources/BuildStamp.txt";

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
            File.WriteAllText(Path, DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            AssetDatabase.ImportAsset(Path, ImportAssetOptions.ForceSynchronousImport);
        }
    }
}
