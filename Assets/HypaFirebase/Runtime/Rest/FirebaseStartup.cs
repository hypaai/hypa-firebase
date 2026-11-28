using System;
using System.IO;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace HypaFirebase.Rest
{
    public static class FirebaseStartup
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Start()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            _ = FetchFlags();
#else
            if (HybridServices.NativeFactory != null)
            {
                _ = FetchFlags();
                return;
            }
            var config = LoadConfig(Application.persistentDataPath) ?? LoadBaked(PlatformKey(Application.identifier));
            if (config == null)
            {
                Debug.Log($"Hypa: no {QuestRestSpike.ConfigFile} in the app's data folder and none built in; playing on local data (docs/quest-path.md).");
                return;
            }
            HybridServices.Upgraded += () => _ = FetchFlags();
            _ = HybridServices.UpgradeAsync(() => QuestRestServices.CreateAsync(config));
#endif
        }

        /// <summary>
        /// The live config built into a local development build (tools/appcheck-debug.py bake, git-ignored, never in CI): one entry
        /// per app ("ios", "android", "quest"), so a fresh install is live with nothing pushed to the device. A file in the app's
        /// data folder still wins. It carries the App Check debug token: never in a store build (HypaBuild warns).
        /// </summary>
        public const string BakedResource = "hypa_firebase_local";

        static FirebaseRestConfig LoadBaked(string platform)
        {
            var asset = Resources.Load<TextAsset>(BakedResource);
            if (asset == null) return null;
            var config = ParseBaked(asset.text, platform);
            if (config != null) Debug.Log($"Hypa: using the live config built into this development build ({platform}).");
            return config;
        }

        /// <summary>The baked file's entry for one platform, or null. Public for tests.</summary>
        public static FirebaseRestConfig ParseBaked(string json, string platform)
        {
            try
            {
                if (!(JObject.Parse(json)[platform] is JObject entry)) return null;
                return FromJson(entry);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Hypa: the built-in Firebase config could not be read ({e.GetType().Name}).");
                return null;
            }
        }

        /// <summary>"ios", "quest" or "android": which entry of the baked config this app uses.</summary>
        public static string PlatformKey(string applicationIdentifier)
        {
#if UNITY_IOS
            return "ios";
#else
            return applicationIdentifier != null && applicationIdentifier.EndsWith(".quest", StringComparison.Ordinal) ? "quest" : "android";
#endif
        }

        static FirebaseRestConfig FromJson(JObject json)
        {
            var config = new FirebaseRestConfig((string)json["apiKey"], (string)json["projectId"], (string)json["appId"], (string)json["appCheckDebugToken"], (string)json["databaseUrl"]);
            var missing = string.IsNullOrEmpty(config.ApiKey) ? "apiKey" : string.IsNullOrEmpty(config.ProjectId) ? "projectId" : string.IsNullOrEmpty(config.AppId) ? "appId" : null;
            if (missing == null) return config;
            // found, but not usable: say so, or it reads as if the config were not there at all
            Debug.LogWarning($"Hypa: the Firebase config has no {missing}; playing on local data.");
            return null;
        }

        public static FirebaseRestConfig LoadConfig(string folder)
        {
            var path = Path.Combine(folder, QuestRestSpike.ConfigFile);
            if (!File.Exists(path)) return null;
            try
            {
                return FromJson(JObject.Parse(File.ReadAllText(path)));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Hypa: {QuestRestSpike.ConfigFile} could not be read ({e.GetType().Name}).");
                return null;
            }
        }

        static async Task FetchFlags()
        {
            try { await HybridServices.Current.Flags.FetchAsync(); }
            catch (Exception e) { Debug.LogWarning($"Hypa: Remote Config not fetched ({e.GetType().Name}); using defaults."); }
        }
    }
}
