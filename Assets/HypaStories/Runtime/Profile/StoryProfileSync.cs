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
        static bool _started;
        static SynchronizationContext _main;
        static string _accountUid;
        static int _generation; // bumps when the signed-in account changes, so a push from the previous account is dropped
        static bool _adopting; // while the new account's character is loading, nothing from this device is uploaded

        public static event Action<StoryProfile> Updated;

        /// <summary>The first pull after start-up: a new device waits for it, so a character saved on another device is used, not replaced.</summary>
        public static Task FirstPull { get; private set; } = Task.CompletedTask;

        public static void Start()
        {
            if (_started) return;
            _started = true;
            _main = SynchronizationContext.Current;
            StoryProfileStore.Saved += profile => _ = PushAsync(profile, _generation);
            HybridServices.Upgraded += () => OnMain(() => _ = PullAsync());
            // The first sign-in syncs normally. A later change is Sign in to sync switching to an account that already
            // has a player: that account's character is used, and this device's is not uploaded over it.
            HybridServices.Current.Auth.UidChanged += uid => OnMain(() => AccountChanged(uid));
            FirstPull = PullAsync();
        }

        static void AccountChanged(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return;
            var first = _accountUid == null;
            _accountUid = uid;
            if (first) { _ = PullAsync(); return; }
            _adopting = true;
            _ = AdoptAccountAsync(++_generation);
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
            UserProfile remote;
            try { remote = await HybridServices.Current.Profiles.LoadAsync(); }
            catch (Exception e) { Debug.LogWarning($"Hypa Stories: profile not loaded ({e.GetType().Name})."); return; }
            OnMain(() =>
            {
                var local = StoryProfileStore.Load();
                switch (Decide(local, remote))
                {
                    case ProfileSyncAction.Pull:
                        var pulled = FromUser(remote, local?.localId);
                        StoryProfileStore.Save(pulled, false);
                        Updated?.Invoke(StoryProfileStore.Load());
                        break;
                    case ProfileSyncAction.Push:
                        _ = PushAsync(local, _generation);
                        break;
                }
            });
        }

        static async Task AdoptAccountAsync(int generation)
        {
            UserProfile remote = null;
            Exception error = null;
            try { remote = await HybridServices.Current.Profiles.LoadAsync(); }
            catch (Exception e) { error = e; }
            if (generation != _generation) return; // a newer switch owns the hold
            OnMain(() =>
            {
                if (generation != _generation) return;
                _adopting = false;
                if (error != null) { Debug.LogWarning($"Hypa Stories: profile not loaded ({error.GetType().Name})."); return; }
                var local = StoryProfileStore.Load();
                if (Adopt(local, remote) != ProfileSyncAction.Pull) return;
                StoryProfileStore.Save(FromUser(remote, local?.localId), false);
                Updated?.Invoke(StoryProfileStore.Load());
            });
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
