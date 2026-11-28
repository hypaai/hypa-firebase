using System;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using UnityEngine;

namespace HypaStories
{
    public enum ProfileSyncAction { None, Pull, Push }

    public static class StoryProfileSync
    {
        /// <summary>The account the character on this device belongs to. Kept next to the profile, so it survives leaving the story.</summary>
        public const string AccountKey = "hypa.stories.profile.account";

        static bool _started;
        static SynchronizationContext _main;
        static string _accountUid;
        static int _generation; // bumps when the signed-in account changes, so a push from the previous account is dropped
        static bool _adopting; // while the new account's character is loading, nothing from this device is uploaded
        static string _switchFrom; // the account we just left, so the pull that follows a switch adopts instead of merging by time

        public static event Action<StoryProfile> Updated;

        /// <summary>The first pull after start-up: a new device waits for it, so a character saved on another device is used, not replaced.</summary>
        public static Task FirstPull { get; private set; } = Task.CompletedTask;

        public static void Start()
        {
            if (_started) return;
            _started = true;
            _main = SynchronizationContext.Current;
            // Firebase often signs in on Home, before this scene exists. That account is the starting point, so the
            // first change we see afterwards is a real switch, not the first sign-in.
            _accountUid = HybridServices.Current.Auth.Uid;
            StoryProfileStore.Saved += OnProfileSaved;
            HybridServices.Upgraded += () => OnMain(() => _ = PullAsync());
            HybridServices.Current.Auth.UidChanged += uid => OnMain(() => AccountChanged(uid));
            FirstPull = PullAsync();
        }

        static void OnProfileSaved(StoryProfile profile)
        {
            // A character saved here belongs to the signed-in account only when that account already owns it.
            // After a switch, the local character stays on this device until the Google one (if any) replaces it.
            if (SwitchedAccount(ProfileAccount, null, _accountUid)) return;
            RememberAccount(_accountUid);
            _ = PushAsync(profile, _generation);
        }

        static void AccountChanged(string uid)
        {
            if (string.IsNullOrEmpty(uid) || uid == _accountUid) return;
            var previous = _accountUid;
            _accountUid = uid;
            if (!SwitchedAccount(ProfileAccount, previous, uid)) { _ = PullAsync(); return; }
            _switchFrom = previous;
            _adopting = true;
            _generation++;
            _ = PullAsync();
        }

        /// <summary>The uid stored beside the local character, or empty when this device has not synced one yet.</summary>
        public static string ProfileAccount => PlayerPrefs.GetString(AccountKey, "");

        static void RememberAccount(string uid)
        {
            if (string.IsNullOrEmpty(uid) || ProfileAccount == uid) return;
            PlayerPrefs.SetString(AccountKey, uid);
            PlayerPrefs.Save();
        }

        /// <summary>
        /// The signed-in account is not the one this device's character belongs to. The owner is remembered across
        /// sessions, so signing in on Home before Stories opens still counts. <paramref name="previousUid"/> is the
        /// account already signed in when sync is running, so that switch is not treated as the first sign-in.
        /// </summary>
        public static bool SwitchedAccount(string ownerUid, string previousUid, string signedInUid)
        {
            if (string.IsNullOrEmpty(signedInUid)) return false;
            if (!string.IsNullOrEmpty(ownerUid) && ownerUid != signedInUid) return true;
            return !string.IsNullOrEmpty(previousUid) && previousUid != signedInUid;
        }

        public static UserProfile ToUser(StoryProfile profile, string device)
        {
            var look = profile.Copy();
            look.localId = null;
            look.username = "";
            look.displayName = "";
            return new UserProfile
            {
                username = profile.username,
                displayName = profile.displayName,
                appearance = JsonUtility.ToJson(look),
                appearanceVersion = StoryProfile.CurrentVersion,
                createdAt = profile.createdAt,
                lastDevice = device,
                lastSeenAt = profile.savedAt,
            };
        }

        public static StoryProfile FromUser(UserProfile user, string localId)
        {
            if (user == null || string.IsNullOrEmpty(user.appearance)) return null;
            if (user.appearanceVersion < 1 || user.appearanceVersion > StoryProfile.CurrentVersion) return null;
            StoryProfile profile;
            try { profile = JsonUtility.FromJson<StoryProfile>(user.appearance); }
            catch (ArgumentException) { return null; }
            if (profile == null) return null;
            profile.username = user.username ?? "";
            profile.displayName = user.displayName ?? "";
            if (StoryProfile.UsernameError(profile.username) != null) return null;
            profile.localId = localId;
            profile.createdAt = user.createdAt;
            profile.savedAt = user.lastSeenAt;
            profile.Migrate();
            profile.Normalize();
            return profile;
        }

        public static ProfileSyncAction Decide(StoryProfile local, UserProfile remote)
        {
            var usable = remote != null && FromUser(remote, null) != null;
            if (local == null) return usable ? ProfileSyncAction.Pull : ProfileSyncAction.None;
            if (!usable) return ProfileSyncAction.Push;
            if (remote.lastSeenAt > local.savedAt) return ProfileSyncAction.Pull;
            if (local.savedAt > remote.lastSeenAt) return ProfileSyncAction.Push;
            return ProfileSyncAction.None;
        }

        /// <summary>
        /// The signed-in account changed. The Google character is used when it is usable, even if this device's is newer.
        /// Nothing is uploaded: the previous account's character stays on this device only.
        /// </summary>
        public static ProfileSyncAction Adopt(StoryProfile local, UserProfile remote)
        {
            _ = local; // the previous account's character is never uploaded onto the new one
            return FromUser(remote, null) != null ? ProfileSyncAction.Pull : ProfileSyncAction.None;
        }

        public static async Task PullAsync()
        {
            var generation = _generation;
            var uid = _accountUid;
            var from = _switchFrom;
            _switchFrom = null;
            var switched = SwitchedAccount(ProfileAccount, from, uid);
            if (switched) _adopting = true;
            UserProfile remote = null;
            Exception error = null;
            try { remote = await HybridServices.Current.Profiles.LoadAsync(); }
            catch (Exception e) { error = e; }
            if (generation != _generation) return; // a newer switch owns the hold
            OnMain(() =>
            {
                if (generation != _generation) return;
                if (switched) _adopting = false;
                if (error != null) { Debug.LogWarning($"Hypa Stories: profile not loaded ({error.GetType().Name})."); return; }
                Apply(remote, switched);
            });
        }

        static void Apply(UserProfile remote, bool switched)
        {
            var local = StoryProfileStore.Load();
            switch (switched ? Adopt(local, remote) : Decide(local, remote))
            {
                case ProfileSyncAction.Pull:
                    StoryProfileStore.Save(FromUser(remote, local?.localId), false);
                    RememberAccount(_accountUid); // the character on this device is now that account's
                    Updated?.Invoke(StoryProfileStore.Load());
                    break;
                case ProfileSyncAction.Push:
                    RememberAccount(_accountUid);
                    _ = PushAsync(local, _generation);
                    break;
                default:
                    // Already the same, so nothing was saved or loaded. Still record the account: a later sign-in on
                    // Home has to know this character belongs here, or a newer local copy is uploaded over Google.
                    if (!switched) RememberAccount(_accountUid);
                    break;
            }
        }

        static async Task PushAsync(StoryProfile profile, int generation)
        {
            if (_adopting || generation != _generation) return;
            try { await HybridServices.Current.Profiles.SaveAsync(ToUser(profile, HybridStoryQa.Device())); }
            catch (Exception e) { Debug.LogWarning($"Hypa Stories: profile not saved online ({e.GetType().Name})."); }
        }

        static void OnMain(Action action)
        {
            if (_main == null || SynchronizationContext.Current == _main) action();
            else _main.Post(_ => action(), null);
        }
    }
}
