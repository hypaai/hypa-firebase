using HypaFirebase.Rest;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace HypaFirebase.Tests
{
    /// <summary>
    /// The live config built into local builds (tools/appcheck-debug.py bake): each app takes its own entry, so a fresh install is
    /// live with nothing pushed to the device.
    /// </summary>
    public class BakedFirebaseConfigTests
    {
        const string Baked = @"{
          ""ios"":     { ""apiKey"": ""k-ios"", ""projectId"": ""p"", ""appId"": ""1:1:ios:a"", ""appCheckDebugToken"": ""t"", ""databaseUrl"": ""https://db"" },
          ""android"": { ""apiKey"": ""k-and"", ""projectId"": ""p"", ""appId"": ""1:1:android:b"", ""appCheckDebugToken"": ""t"", ""databaseUrl"": ""https://db"" },
          ""quest"":   { ""apiKey"": ""k-q"", ""projectId"": ""p"", ""appId"": ""1:1:android:c"", ""appCheckDebugToken"": ""t"", ""databaseUrl"": ""https://db"" }
        }";

        [TestCase("ios", "k-ios", "1:1:ios:a")]
        [TestCase("android", "k-and", "1:1:android:b")]
        [TestCase("quest", "k-q", "1:1:android:c")]
        public void EachApp_TakesItsOwnEntry(string platform, string key, string appId)
        {
            var c = FirebaseStartup.ParseBaked(Baked, platform);
            Assert.AreEqual(key, c.ApiKey);
            Assert.AreEqual(appId, c.AppId);
            Assert.AreEqual("t", c.AppCheckDebugToken);
            Assert.AreEqual("https://db", c.DatabaseUrl);
        }

        [Test] public void AMissingPlatform_IsNull() => Assert.IsNull(FirebaseStartup.ParseBaked(@"{ ""ios"": {} }", "android"));

        [Test] public void AnEntryWithoutItsApiKey_IsNull_AndSaysWhy()
        {
            LogAssert.Expect(LogType.Warning, "Hypa: the Firebase config has no apiKey; playing on local data.");
            Assert.IsNull(FirebaseStartup.ParseBaked(@"{ ""ios"": { ""projectId"": ""p"", ""appId"": ""a"" } }", "ios"));
        }

        [Test] public void AnUnreadableFile_IsNull_AndSaysWhy()
        {
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("built-in Firebase config could not be read"));
            Assert.IsNull(FirebaseStartup.ParseBaked("{ not json", "ios"));
        }

#if !UNITY_IOS
        [TestCase("ai.hypa.stories.hybrid.quest", "quest")]
        [TestCase("ai.hypa.stories.hybrid", "android")]
        [TestCase(null, "android")]
        public void TheAndroidBuilds_PickByPackage(string id, string expected) => Assert.AreEqual(expected, FirebaseStartup.PlatformKey(id));
#endif

        [Test] public void TheBakedFile_IsNeverCommitted()
        {
            var ignore = System.IO.File.ReadAllText(System.IO.Path.Combine(Application.dataPath, "../.gitignore"));
            StringAssert.Contains("Assets/HypaFirebase/Resources/hypa_firebase_local.json", ignore);
            StringAssert.Contains(".appcheck-debug-token", ignore);
        }
    }
}
