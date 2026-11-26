using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif

namespace HypaCore.EditorTools
{
    /// <summary>
    /// Adds speech recognition and microphone usage descriptions to the generated Xcode Info.plist
    /// so iOS on-device speech recognition (SFSpeechRecognizer) can prompt the user cleanly.
    /// </summary>
    public static class HypaIosSpeechPostProcess
    {
        const string SpeechUsageDescription = "Hypa uses on-device speech recognition so you can ask the storyteller questions offline.";
        const string MicrophoneUsageDescription = "Hypa uses the microphone so you can ask the storyteller questions.";

        [PostProcessBuild(100)]
        public static void OnPostProcessBuild(BuildTarget target, string pathToBuiltProject)
        {
#if UNITY_IOS
            if (target != BuildTarget.iOS) return;

            var plistPath = Path.Combine(pathToBuiltProject, "Info.plist");
            if (!File.Exists(plistPath)) return;

            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            var root = plist.root;

            if (!root.values.ContainsKey("NSSpeechRecognitionUsageDescription"))
                root.SetString("NSSpeechRecognitionUsageDescription", SpeechUsageDescription);

            if (!root.values.ContainsKey("NSMicrophoneUsageDescription"))
                root.SetString("NSMicrophoneUsageDescription", MicrophoneUsageDescription);

            plist.WriteToFile(plistPath);
#endif
        }
    }
}
