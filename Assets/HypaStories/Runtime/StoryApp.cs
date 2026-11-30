using System;
using System.Collections;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// Hypa Story (tickets 3A-3C), ported from the Three.js prototype (Ideation/). Three screens in one campfire clearing:
    ///  - mode select: you stand back from the fire; the fire is the portal (pinch it);
    ///  - story list: you sit by the fire; story cards to the right, the storyteller across the fire; pick a language;
    ///  - play: the storyteller tells the story (recorded narration or Hypa TTS line by line), with the script beside you, weather
    ///    timed to the words, and raise a hand / Ask to interrupt with a question (Hypa speech-to-text, the story's chat model, TTS answers).
    /// Transitions fade through a warm dark veil and move the world, never the camera. Uses HypaCore only; never references HypaLens.
    /// When the story ends, Try Hypa Translate appears in the panel. It opens there: words from the story, your voice,
    /// and the translation spoken back. Translation and speech go through Hypa's auto router.
    /// Editor: right mouse = look; Enter = choose; arrows = cards / lines; Space = pause; Q = ask; H = raise a hand; T = translate;
    /// 1-3 = suggested question, or a suggested word while translating; V = hide / show the panel; Esc = back (closes Try Hypa first).
    /// </summary>
    public sealed partial class StoryApp : MonoBehaviour
    {
        [SerializeField] StoryAssets assets;
        [Tooltip("Eye height assumed for the scene's own camera when it has no rig (and for eye-level tracking origins).")]
        [SerializeField] float seatedEyeHeight = 1.2f;
        [Tooltip("Walking speed with the left thumbstick (or WASD in the editor), metres per second.")]
        [SerializeField] float moveSpeed = 1.4f;
        [Tooltip("Snap turn with the right thumbstick, degrees.")]
        [SerializeField] float snapTurn = 30f;
        [Tooltip("How far from the fire you can go, metres (walking, or moving your head in the simulator).")]
        [SerializeField] float walkRadius = 18f;
        [Tooltip("Highest your eyes can be above the ground, metres (no flying up out of the forest).")]
        [SerializeField] float maxEyeHeight = 2.2f;

        enum Screen { Splash, List, Play }

        Screen _screen = Screen.Splash;
        bool _busy, _portalHover, _endNoted, _tryOpen;
        bool _elderSession;
        int _active;
        float _boost = 1f, _hover, _gather, _gatherTarget, _restoreReach, _restoreFar;
        Transform _cam, _world, _ui;
        KitGroup _prep;
        TMPro.TextMeshPro _prepText;
        /// <summary>A place row out in the camp's world: at the hut's door (3G), at the village gate (3M).</summary>
        sealed class DoorRow { public Transform Row; public KitGroup Group; public float Shown; public System.Func<Vector2, bool> At; public bool ElderRow; }
        readonly System.Collections.Generic.List<DoorRow> _doorRows = new System.Collections.Generic.List<DoorRow>();
        bool _turnArmed = true;
        Material _veil;
        Renderer _veilR;
        CampWorld _camp;
        StoryAudio _audio;
        StoryVoice _voice;
        MicListener _mic;
        SplashView _splash;
        StoryListView _list;
        PlayerView _player;
        TryHypaView _try;
        TryHypaFlow _tryFlow;
        StoryPlayer _story;
        AskFlow _ask;
        StoryLanguage _lang;     // selection for the next story
        /// <summary>Beside the player, with DEBUG=true only.</summary>
        DebugView _debug;
        readonly RaiseHandGesture _raise = new RaiseHandGesture();
        // Places (3F): away = at another place; the camp stays loaded, hidden and quiet, and picks up when you come back.
        bool _away, _wasPlaying;
        // In my room (3K): the camp in your real room, on the floor you found, with the story going on as before.
        bool _room, _roomBusy;
        // Portal (3L): a doorway on your real door (else a clear wall) that shows where it leads (hut, village or camp); a step in takes you there, a step back brings you home.
        sealed class DoorPortal { public StoryPortal Portal; public PortalPlan Plan; public float Prev = float.NaN; public Transform Chips; public KitButton[] Buttons; }
        readonly System.Collections.Generic.List<DoorPortal> _doors = new System.Collections.Generic.List<DoorPortal>();
        DoorPortal _through;      // the door you stepped through
        RoomScan _roomScan;
        bool _returnToRoom;
        PortalDestination _dest = PortalDestination.Hut;
        float _prevDepth = float.NaN, _portalQuietUntil;
        RoomSpotPlan _roomPlan;
        float _roomFloorY;
        Vector3 _outdoorPosition;
        Quaternion _outdoorRotation;
        KitGroup _roomNote;
        TMPro.TextMeshPro _roomNoteText;
        int _roomNoteId;
        KitGroup _codeChip;                 // the circle's code, on screen for as long as you are in the circle
        ScreenCorner _codeCorner;
        FollowView _codeFollow;
        FollowView _roomNoteFollow;
        TMPro.TextMeshPro _codeChipText;
        KitButton _copyCode, _copyLink;
        int _copiedId;
        const string RejoinPrefKey = "hypa.circle.rejoin";
        // the circle you are in, or left while a friend stayed: kept on the device so a reload or crash offers the way back
        readonly CircleRejoin _rejoin = new CircleRejoin(SaveRejoin);
        bool _rejoining;
        bool _hostResume;
        Coroutine _followHost;
        KitGroup _rejoinChip;
        FollowView _rejoinFollow;
        TMPro.TextMeshPro _rejoinText;
        bool _rejoinShown;
        static long LocalNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static void SaveRejoin(string saved)
        {
            try
            {
                if (saved == null) PlayerPrefs.DeleteKey(RejoinPrefKey); else PlayerPrefs.SetString(RejoinPrefKey, saved);
                PlayerPrefs.Save();
            }
            catch (Exception e) { Debug.LogWarning("Hypa Stories: the circle to rejoin was not kept (" + e.GetType().Name + ")."); }
        }

        /// <summary>When the room was made, on this device's clock (the room keeps server time).</summary>
        static long CreatedLocalMs(CircleSession s) => s?.Info != null && s.Info.createdAt > 0 ? s.Info.createdAt + (LocalNowMs - s.ServerTimeMs) : 0;
        readonly System.Collections.Generic.List<AudioSource> _resumeLoops = new System.Collections.Generic.List<AudioSource>();
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        DodoGame _game;          // the playable scene after Seven Hot Stones
        KitButton _faceDodo;
        const string DodoStory = "seven-hot-stones";
        HatGame _hatGame;        // the playable scene after Eshu at the Crossroads
        KitButton _turnHat;
        const string EshuStory = "eshu-crossroads";
        DrumGame _drumGame;      // the playable scene after The King's Magic Drum
        SpiritBoxingGame _spiritGame;
        KitButton _fightSpirits;
        KitButton _playDrum;
        const string DrumStory = "kings-drum";
        HutVisit _hut;           // the hut's household things, their cards and the old woman who tells you about them
        // the words she teaches in the hut (G10), saved to the player's account (G08)
        readonly UserDataSync _words = new UserDataSync(new CurrentUserData(), NowMs);
        bool Playing => (_game != null && _game.Active) || (_hatGame != null && _hatGame.Active) || (_drumGame != null && _drumGame.Active) || (_spiritGame != null && _spiritGame.Active);
        void EndGames() { if (_game != null) _game.End(); if (_hatGame != null) _hatGame.End(); if (_drumGame != null) _drumGame.End(); if (_spiritGame != null) _spiritGame.End(); }
        bool _resumeAfterGame;
        int _resumeLine = -1;

        /// <summary>A story's game button is on its panel from the moment that panel opens until you leave. It hides only while the game itself is on screen.</summary>
        public static bool GameOfferShown(bool playingGame, bool storyLive, bool thisStory, bool busy)
            => !playingGame && storyLive && thisStory && !busy;

        bool _creatingProfile;

        // ---------- Story Circle (G09) ----------
        CircleSession _circle;
        CircleView _circleView;
        CirclePeer _peer;
        string _peerUid;
        bool _openCircle, _circlePick;
        Task _circleCreate;
        float _poseClock;
        bool InCircle => _circle != null && _circle.Code != null;
        // ---------- the race after the story (G11) ----------
        GameRace _race;
        RaceView _raceView;
        KitButton _playTogether;
        float _raceT0;
        string _raceStory;
        bool CircleGuest => InCircle && !_circle.IsHost;

        void Start()
        {
            if (assets == null || Camera.main == null)
            {
                Debug.LogError("Hypa Stories: a MainCamera and StoryAssets are required.");
                enabled = false;
                return;
            }
            StoryProfileSync.Start();
            _openCircle = AppRouter.Consume(AppRouter.StoryCircle);
            bool editing = AppRouter.Consume(ProfileCreator.EditRoute);
            if (!editing && StoryProfileStore.Load() != null) { BeginStory(); return; }
            _creatingProfile = true;
            if (editing) CreateProfile();
            else StartCoroutine(WaitForSavedProfile());
        }

        /// <summary>
        /// No character on this device yet: wait a moment for one saved on another device (G08), then play with it, else make one.
        /// </summary>
        IEnumerator WaitForSavedProfile()
        {
            var t0 = Time.realtimeSinceStartup;
            while (!StoryProfileSync.FirstPull.IsCompleted && Time.realtimeSinceStartup - t0 < 3f) yield return null;
            yield return null; // the pulled profile is stored on the main thread, a frame later
            if (StoryProfileStore.Load() != null) { _creatingProfile = false; BeginStory(); }
            else CreateProfile();
        }

        void CreateProfile()
        {
            ProfileCreator.Show(assets, saved =>
            {
                _creatingProfile = false;
                if (saved || StoryProfileStore.Load() != null) BeginStory();
                else if (HypaShell.Instance != null) HypaShell.Instance.ExitToHome();
            });
        }

        void BeginStory()
        {
            var cam = Camera.main;
            if (cam == null) { Debug.LogError("Hypa Stories: no MainCamera."); enabled = false; return; }
            if (assets == null) { Debug.LogError("Hypa Stories: no StoryAssets. Run Hypa > Stories > Create Story Scene."); enabled = false; return; }
            _cam = cam.transform;
            _restoreFar = cam.farClipPlane;
            cam.farClipPlane = Mathf.Max(cam.farClipPlane, 200f);
            PinchPointer.EnsureExists();
            _restoreReach = PinchPointer.Instance.MaxDistance;
            PinchPointer.Instance.MaxDistance = 12f; // the fire is the portal, a few metres away
            _lang = StoryLanguages.Current;

            _world = new GameObject("Hypa Stories World").transform;
            _camp = _world.gameObject.AddComponent<CampWorld>();
            _camp.Build(assets); // built at the origin, then moved under the viewer (prop sizing reads world bounds)
            _voice = gameObject.AddComponent<StoryVoice>();
            _voice.Init(_camp.Teller.Mouth);
            _audio = gameObject.AddComponent<StoryAudio>();
            _audio.Init(assets, _camp.Fire.Root, () => _voice.IsSpeaking || (_hut != null && _hut.DuckAmbience));
            _mic = gameObject.AddComponent<MicListener>();
            _story = new StoryPlayer(_voice);
            _story.Thunder += _audio.Thunder;
            _story.Sound += name => { _audio.Effect(name); _camp.Effect(name); };

            Recenter(CampWorld.SplashSeat);
            Kit.Init(assets);
            _ui = new GameObject("Hypa Stories UI").transform; // follows the viewer, not the world (you can walk about)
            // Back (to the Hypa home menu: only under the shell), Hut, Gather round, Village: one row in front of you at the start.
            _splash = new SplashView(_world, _ui, _camp.Fire.Root, assets.logo, () => OpenStories(false), on => _portalHover = on,
                HypaShell.Instance != null ? (System.Action)(() => HypaShell.Instance.ExitToHome()) : null,
                () => Places.GoTo(PlaceIds.Hut), () => Places.GoTo(PlaceIds.Gathering));
            _list = new StoryListView(_ui, assets, Play, () => Go(Screen.Splash), ToggleSound, PickLanguage);
            _player = new PlayerView(_ui, () => { if (!CircleGuest) _story.Jump(-1); }, () => { if (!CircleGuest) _story.TogglePause(); }, () => { if (!CircleGuest) _story.Jump(1); },
                OpenTry, CornerTap, ExitPlay, ToggleSound, q => _ask.SubmitText(q), ToggleRoom);
            _player.SetTransportBlocked(ShowHostOnlyTip); // a guest's tap on the dimmed controls says why
            _player.SetAskBlocked(ShowAskBusyTip);        // so does a tap on Ask while a friend's question is on
            // DEBUG=true in .env only: otherwise the panel is never made and no call is recorded
            if (HypaConfig.Current.DebugMode)
            {
                _debug = new DebugView(_ui, _player, _story, _voice, () => _lang);
            }
            _tryFlow = new TryHypaFlow(new HybridTryApi(new HypaTryApi()), _mic, HypaSettings.TargetLanguage);
            // the same recording as Ask (stops when you stop talking), which is the one proven on the headset; the live
            // stream-until-Done mode gave only silence there
            _tryFlow.LiveText = false;
            _try = new TryHypaView(_player.Body, _tryFlow, CloseTry);
            var qa = new HybridStoryQa();
            qa.Routed += r => Debug.Log($"Hypa Stories answered: {r.Chip()} ({r.Reason})");
            qa.Notice += text => { if (_ask.State == AskState.Thinking) _player.SetState(AskState.Thinking, text); };
            _ask = new AskFlow(_story, _voice, _mic, qa, _player, () => _story.Language, OnAsking);
            _ask.Logged += e => Debug.Log("Hypa Stories " + e);
            _ask.Sentence += (i, text, last) => _circle?.OnLocalSentence(i, text, last);
            _ask.Ended += () => _circle?.OnLocalAskEnded();
            _circleView = new CircleView(_ui, CreateCircle, code => _ = JoinCircleAsync(code), HideCircleLobby);

            var prep = new GameObject("Preparing").transform;
            prep.SetParent(_ui, false);
            _prepText = Kit.Text(prep, "Gathering around the fire…", 0.028f, Vector3.zero, new Vector2(0.8f, 0.05f), KitTheme.Dim, TMPro.TextAlignmentOptions.Center, KitFont.SerifItalic);
            var pf = prep.gameObject.AddComponent<FollowView>();
            pf.Distance = 1.1f; pf.Height = -0.05f;
            _prep = prep.gameObject.AddComponent<KitGroup>();
            _prep.Refresh();
            _prep.Set(0f);

            var note = new GameObject("Room Note").transform;
            note.SetParent(_ui, false);
            _roomNoteText = Kit.Text(note, "", 0.02f, Vector3.zero, new Vector2(0.7f, 0.08f), KitTheme.Paper, TMPro.TextAlignmentOptions.Center, KitFont.SerifItalic);
            var nf = _roomNoteFollow = note.gameObject.AddComponent<FollowView>();
            nf.Distance = 1.0f; nf.Height = -0.12f;
            _roomNote = note.gameObject.AddComponent<KitGroup>();
            _roomNote.Refresh();
            _roomNote.Set(0f);

            var chip = new GameObject("Circle Code").transform;
            chip.SetParent(_ui, false);
            if (PhoneUi.Active)
            {
                // a phone: two rows (the code over its buttons), narrow enough to sit beside the story list, with finger-sized buttons
                Kit.Glass(chip, "Card", Vector3.zero, new Vector2(CodeChipPhoneW, CodeChipPhoneH));
                _codeChipText = Kit.Text(chip, "", 0.022f, new Vector3(0f, 0.032f, 0f), new Vector2(0.3f, 0.035f), KitTheme.Paper, TMPro.TextAlignmentOptions.Center, KitFont.UiBold, 12, false);
                _copyCode = Kit.Button(chip, new Vector3(-0.122f, -0.024f, 0f), new Vector2(0.116f, 0.052f), "Copy code", null, KitStyle.Primary, () => CopyCircle(false), null, 0.016f);
                _copyLink = Kit.Button(chip, new Vector3(0f, -0.024f, 0f), new Vector2(0.116f, 0.052f), "Copy link", null, KitStyle.Ghost, () => CopyCircle(true), null, 0.016f);
                Kit.Button(chip, new Vector3(0.122f, -0.024f, 0f), new Vector2(0.116f, 0.052f), "Leave", null, KitStyle.Ghost, () => _ = LeaveCircleFromChipAsync(), null, 0.016f);
            }
            else
            {
                Kit.Glass(chip, "Card", Vector3.zero, new Vector2(CodeChipW, CodeChipH));
                _codeChipText = Kit.Text(chip, "", 0.02f, new Vector3(-0.21f, 0f, 0f), new Vector2(0.14f, 0.04f), KitTheme.Paper, TMPro.TextAlignmentOptions.Center, KitFont.UiBold, 12, false);
                _copyCode = Kit.Button(chip, new Vector3(-0.065f, 0f, 0f), new Vector2(0.12f, 0.038f), "Copy code", null, KitStyle.Primary, () => CopyCircle(false), null, 0.014f);
                _copyLink = Kit.Button(chip, new Vector3(0.065f, 0f, 0f), new Vector2(0.12f, 0.038f), "Copy link", null, KitStyle.Ghost, () => CopyCircle(true), null, 0.014f);
                // Back keeps you in the circle (the host picks the next story); this is the way out
                Kit.Button(chip, new Vector3(0.2f, 0f, 0f), new Vector2(0.11f, 0.038f), "Leave", "log-out", KitStyle.Ghost, () => _ = LeaveCircleFromChipAsync(), null, 0.014f);
            }
            // On a phone and on the web the bar sits in the top-left corner, out of the way of the story and the race. Quest keeps it
            // floating above the story panel, where it was, and it is not drawn through the world.
            if (CodeInCorner)
            {
                var corner = _codeCorner = chip.gameObject.AddComponent<ScreenCorner>();
                corner.Size = PhoneUi.Active ? new Vector2(CodeChipPhoneW, CodeChipPhoneH) : new Vector2(CodeChipW, CodeChipH);
                corner.Scale = PhoneUi.Active ? PhoneUi.Panel : 1f;
            }
            else
            {
                var cf = _codeFollow = chip.gameObject.AddComponent<FollowView>();
                cf.Distance = 1.0f; cf.Height = 0.17f; // above the story panel, clear of the room note below it
            }
            _codeChip = chip.gameObject.AddComponent<KitGroup>();
            _codeChip.Refresh();
            _codeChip.Set(0f);

            var back = new GameObject("Rejoin Circle").transform;
            back.SetParent(_ui, false);
            // on a phone the bar and its buttons are bigger, so a finger can hit them (a headset's pinch ray can hit the small ones)
            if (PhoneUi.Active)
            {
                // a phone: two rows (the code over its buttons) like the circle bar, so it fits beside the story list too
                Kit.Glass(back, "Card", Vector3.zero, new Vector2(RejoinBarPhoneW, RejoinBarPhoneH));
                _rejoinText = Kit.Text(back, "", 0.022f, new Vector3(0f, 0.032f, 0f), new Vector2(0.28f, 0.035f), KitTheme.Paper, TMPro.TextAlignmentOptions.Center, KitFont.UiBold, 11, false);
                Kit.Button(back, new Vector3(-0.07f, -0.024f, 0f), new Vector2(0.13f, 0.052f), "Rejoin", null, KitStyle.Primary, RejoinCircle, null, 0.017f);
                Kit.Button(back, new Vector3(0.07f, -0.024f, 0f), new Vector2(0.13f, 0.052f), "No thanks", null, KitStyle.Ghost, () => _rejoin.Clear(), null, 0.017f);
            }
            else
            {
                Kit.Glass(back, "Card", Vector3.zero, new Vector2(0.44f, 0.056f));
                _rejoinText = Kit.Text(back, "", 0.018f, new Vector3(-0.13f, 0f, 0f), new Vector2(0.17f, 0.04f), KitTheme.Paper, TMPro.TextAlignmentOptions.Center, KitFont.UiBold, 11, false);
                Kit.Button(back, new Vector3(0.025f, 0f, 0f), new Vector2(0.12f, 0.038f), "Rejoin", null, KitStyle.Primary, RejoinCircle, null, 0.014f);
                Kit.Button(back, new Vector3(0.155f, 0f, 0f), new Vector2(0.12f, 0.038f), "No thanks", null, KitStyle.Ghost, () => _rejoin.Clear(), null, 0.014f);
            }
            var bf = _rejoinFollow = back.gameObject.AddComponent<FollowView>();
            var rp = RejoinBarPlace(false, false);
            bf.Distance = 1.0f; bf.Height = rp.height; bf.YawOffset = rp.yaw; // where the circle's code was
            _rejoinChip = back.gameObject.AddComponent<KitGroup>();
            _rejoinChip.Refresh();
            _rejoinChip.Set(0f);
            back.gameObject.SetActive(false);
            _rejoin.Restore(PlayerPrefs.GetString(RejoinPrefKey, ""), LocalNowMs); // a reload or crash while in a circle

            _list.Root.gameObject.SetActive(false);
            _player.Root.gameObject.SetActive(false);
            _try.Root.gameObject.SetActive(false);
            _camp.Teller.gameObject.SetActive(false);
            BuildVeil();
            BuildDoorRows();
            BuildDodoGame();
            BuildHatGame();
            BuildDrumGame();
            BuildRace();
            BuildSpiritGame();
            BuildHutVisit();
            Places.EnsureRunner();
            Places.Leaving += OnLeavingPlace;
            Places.Arrived += OnArrivedPlace;
            Places.NumberKeysTaken = NumberKeysTaken; // 1-3 pick a suggested question while a story plays
            Places.InCamp = HoldsPlace;
            Places.TravelInCamp = TravelInCamp;
            // Opened from a stand-in (its Hut or Village button): the camp just loaded so you can stand at that place.
            // The places veil is still up, so skip the campfire's own intro.
            if (ApplyCampSpot()) { SetVeil(0f); _splash.SetAlpha(0f); }
            else StartCoroutine(Intro());
            if (_openCircle) StartCoroutine(OpenCircleWhenReady());
            StartSync();
        }

        // ---------- places (3F) ----------

        bool NumberKeysTaken() => !_away && _screen == Screen.Play;

        /// <summary>Leaving the camp: pause the story (it never resumes on its own), stop any question, hide and quiet the camp.</summary>
        void OnLeavingPlace(string id)
        {
            if (id != PlaceIds.Camp || _away) return;
            if (_room) ExitRoomNow(); // the hut and the village are out in the forest: back to it, unseen, before the camp is put away
            else if (_returnToRoom) DestroyDoors();
            _wasPlaying = _story.Live && _story.Running && !_story.Paused && !_story.Ended;
            if (_hut != null && _hut.enabled) _hut.Close();
            _ask.Cancel();
            if (_story.Live) _story.Pause();
            _resumeLoops.Clear();
            foreach (var src in _world.GetComponentsInChildren<AudioSource>(true)) if (src.isPlaying && src.loop) _resumeLoops.Add(src);
            foreach (var src in GetComponentsInChildren<AudioSource>(true)) if (src.isPlaying && src.loop) _resumeLoops.Add(src);
            foreach (var src in _resumeLoops) src.Pause();
            _audio.enabled = false; // no wolves or crickets from the camp while you're in the hut
            _away = true;
            if (Playing) { EndGames(); _player.Root.gameObject.SetActive(true); }
            _resumeAfterGame = false;
            _resumeLine = -1;
            _world.gameObject.SetActive(false);
            _ui.gameObject.SetActive(false);
            foreach (var d in _doorRows) { d.Row.gameObject.SetActive(false); d.Shown = 0f; }
        }

        /// <summary>Back at the camp: show it where you stand, panels in front of you, sound back, story picking up where it was.</summary>
        void OnArrivedPlace(string id)
        {
            if (id != PlaceIds.Camp || !_away) return;
            _away = false;
            _world.gameObject.SetActive(true);
            _ui.gameObject.SetActive(true);
            Recenter(_screen == Screen.Splash ? CampWorld.SplashSeat : CampWorld.StorySeat);
            ApplyCampSpot(); // came back for the hut or the village (a button in another place): straight there
            SnapPanels();
            _audio.enabled = true;
            foreach (var src in _resumeLoops)
            {
                if (src == null || !src.gameObject.activeInHierarchy) continue;
                src.UnPause();
                if (!src.isPlaying) src.Play(); // hiding the camp stopped it outright: start the loop again
            }
            _resumeLoops.Clear();
            if (_wasPlaying && _story.Paused)
            {
                if (CircleGuest) _circle.CatchUp(); // a guest resumes where the host is now, not where they stopped
                else _story.TogglePause();
            }
            _wasPlaying = false;
            Places.NumberKeysTaken = NumberKeysTaken;
        }

        // ---------- placement ----------

        /// <summary>Moves the world so the viewer is at <paramref name="seat"/>, facing the fire. Returns the eye height above the floor.</summary>
        float Recenter(Vector3 seat)
        {
            if (_room) { PlaceInRoom(); return _cam.position.y - _roomFloorY; } // in your room the fire stays where it is on the real floor
            if (_returnToRoom) return _cam.position.y - _world.position.y; // the destination stays lined up with the real door
            var head = _cam.position;
            var fwd = _cam.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            var rot = Quaternion.LookRotation(fwd.normalized);
            // with a rig, the floor is the rig's origin (floor-level tracking); the scene's own camera has none
            var floor = _cam.parent != null ? _cam.root.position.y : head.y - seatedEyeHeight;
            var eye = head.y - floor;
            if (eye < 0.6f) { floor = head.y - seatedEyeHeight; eye = seatedEyeHeight; } // eye-level tracking origin
            _world.SetPositionAndRotation(new Vector3(head.x, floor, head.z) - rot * seat, rot);
            return eye;
        }

        void BuildVeil()
        {
            var go = new GameObject("Story Veil");
            go.transform.SetParent(_cam, false);
            go.transform.localPosition = new Vector3(0f, 0f, 0.15f);
            go.AddComponent<MeshFilter>().sharedMesh = StoryMeshes.Quad(1.5f, 1.5f);
            _veilR = go.AddComponent<MeshRenderer>();
            _veil = new Material(assets.veil) { name = "Veil" };
            _veilR.sharedMaterial = _veil;
            _veilR.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            SetVeil(1f);
        }

        void SetVeil(float a)
        {
            _veil.color = new Color(0.024f, 0.016f, 0.012f, Mathf.Clamp01(a));
            _veilR.enabled = a > 0.001f;
        }

        // ---------- tweens (the prototype used GSAP timelines) ----------

        static float In(float u) => u * u * u;
        static float Out(float u) => 1f - (1f - u) * (1f - u) * (1f - u);
        static float InOut(float u) => u * u * (3f - 2f * u);

        void Run(float delay, float seconds, Action<float> f, Func<float, float> ease = null) => StartCoroutine(Tween(delay, seconds, f, ease ?? InOut));
        void At(float delay, Action a) => StartCoroutine(Tween(delay, 0f, _ => a(), null));

        static IEnumerator Tween(float delay, float seconds, Action<float> f, Func<float, float> ease)
        {
            if (delay > 0f) yield return new WaitForSeconds(delay);
            for (var t = 0f; t < seconds; t += Time.deltaTime)
            {
                f(ease(t / seconds));
                yield return null;
            }
            f(1f);
        }

        IEnumerator Intro()
        {
            _busy = true;
            _splash.SetAlpha(0f);
            Run(0.2f, 2.2f, u => SetVeil(1f - u), Out);
            Run(1.4f, 1.4f, u => _splash.SetAlpha(u), Out);
            _audio.SetScene(StoryAudio.Splash, 2.5f);
            yield return new WaitForSeconds(1.6f);
            _busy = false;
        }

        // ---------- mode select ↔ story list ----------

        Vector2 ViewerOnGround
        {
            get { var p = _world.InverseTransformPoint(_cam.position); return new Vector2(p.x, p.z); }
        }

        void OpenStories(bool elder)
        {
            if (_busy || _screen != Screen.Splash) return;
            if (elder && (_room || !VillageLayout.AtLocal(ViewerOnGround))) return;
            _elderSession = elder;
            UpdateNarrationAudio();
            _list.SetStories(elder ? StoryLibrary.Elder : StoryLibrary.Campfire);
            _prepText.text = elder ? "Preparing the story..." : "Gathering around the fire…";
            Go(Screen.List);
        }

        void Go(Screen target)
        {
            if (_busy || _screen == target || target == Screen.Play) return;
            if (target == Screen.Splash && _room && _elderSession) ExitRoomNow();
            if (target == Screen.Splash) CancelCirclePick(); // back without picking a story: no circle, and no note left behind
            _busy = true;
            var toList = target == Screen.List;
            if (toList) _audio.Cue(); else _audio.Tap();
            _audio.SetScene(toList ? StoryAudio.Story : StoryAudio.Splash, 3f);
            _portalHover = false;

            if (toList) Run(0f, 0.7f, u => _splash.SetAlpha(1f - u), In);
            else
            {
                Run(0f, 0.7f, u => _list.Chrome.Set(1f - u), In);
                for (var i = 0; i < _list.Count; i++) { var c = i; Run(0f, 0.7f, u => _list.SetReveal(c, 1f - u), In); }
            }
            if (toList) Run(0f, 1f, u => _camp.RingBurst = u, Out);
            var peak = toList ? 1.9f : 1.6f;
            Run(0f, 1.1f, u => _boost = Mathf.Lerp(1f, peak, u), In);
            Run(1.1f, 1.6f, u => _boost = Mathf.Lerp(peak, 1f, u), Out);
            var dim0 = _camp.Dim;
            Run(0.6f, 2f, u => _camp.Dim = Mathf.Lerp(dim0, toList ? 1f : 0f, u));
            if (!_elderSession) Run(0.9f, 0.8f, u => SetVeil(u), In);
            At(1.7f, () =>
            {
                if (!_elderSession) Recenter(toList ? CampWorld.StorySeat : CampWorld.SplashSeat);
                _splash.Brand.gameObject.SetActive(!toList);
                _splash.Prompt.gameObject.SetActive(!toList && (_room || ViewerOnGround.magnitude <= 9f));
                _camp.PortalRing.gameObject.SetActive(!toList);
                _camp.RingBurst = 0f;
                _camp.Teller.gameObject.SetActive(toList && !_elderSession);
                _list.Root.gameObject.SetActive(toList);
                if (toList)
                {
                    _list.Follow.Snap();
                    _list.ResetFocus(0);
                    for (var i = 0; i < _list.Count; i++) _list.SetReveal(i, 0f);
                    _list.Chrome.Set(0f);
                }
                else { _splash.SetAlpha(0f); _splash.Follow.Snap(); }
            });
            if (!_elderSession) Run(1.7f, 1.3f, u => SetVeil(1f - u));
            if (toList)
            {
                for (var i = 0; i < _list.Count; i++) { var c = i; Run(2f + i * 0.35f, 2f, u => _list.SetReveal(c, u), Out); }
                Run(2.1f, 1f, u => _list.Chrome.Set(u), Out);
            }
            else Run(2.1f, 1.2f, u => _splash.SetAlpha(u), Out);
            At(3.4f, () => { _busy = false; _screen = target; });
        }

        // ---------- the Dodo game (Seven Hot Stones) ----------

        void BuildDodoGame()
        {
            _game = gameObject.AddComponent<DodoGame>();
            _game.Init(_camp, assets, _audio, StoryMeshes.Glow(), transform, DodoLine, Say, ReplayStoryFromGame, () =>
            {
                _player.Root.gameObject.SetActive(true);
                ExitPlay();
            }, ReturnFromStoryGame, ToggleRoom);
            // above the player panel for the whole story: step in as Auta
            _faceDodo = Kit.Button(_player.Body, new Vector3(0f, 0.255f, -0.01f), new Vector2(0.22f, 0.064f), "Face Dodo", "flame", KitStyle.Primary, FaceDodo, null, 0.022f);
            _faceDodo.gameObject.SetActive(false);
        }

        void FaceDodo() => OpenStoryGame(() => { _game.Fit(CurrentFit()); _game.Begin(); });

        // ---------- the hut's household things ----------

        /// <summary>
        /// Inside the hut: things to pick up, a story card over each and the old woman who tells you about them, through the same
        /// card, voice, panel and questions as the campfire's stories (its own instances: the story by the fire only pauses).
        /// </summary>
        void BuildHutVisit()
        {
            var go = new GameObject("Hut Visit");
            go.transform.SetParent(transform, false);
            _hut = go.AddComponent<HutVisit>();
            try
            {
                _hut.Init(_camp, assets, _mic, new HybridStoryQa(), () => _lang, PickLanguage,
                    () => { if (_story.Live) _story.Pause(); }, ToggleSound, _words, GoToStory);
            }
            catch (Exception e)
            {
                Debug.LogError("Hypa Stories: the hut's things couldn't be built: " + e);
                _hut.enabled = false;
            }
        }

        /// <summary>
        /// The old woman's offer (G10, <c>suggest_story</c>): back through the veil to the fire, the campfire's list, and that story.
        /// A story already open by the fire is left as it is.
        /// </summary>
        void GoToStory(string storyId) => StartCoroutine(GoToStorySequence(storyId));

        IEnumerator GoToStorySequence(string storyId)
        {
            int InList() { for (var k = 0; k < _list.Count; k++) if (_list.StoryAt(k)?.Id == storyId) return k; return -1; }
            var until = Time.time + 10f;
            while (_busy && Time.time < until) yield return null;
            BackToTheFire();
            yield return null;
            while (_busy && Time.time < until) yield return null;
            if (_screen == Screen.Play) yield break;
            if (_screen == Screen.List && InList() < 0) { Go(Screen.Splash); yield return null; while (_busy && Time.time < until) yield return null; }
            if (_screen == Screen.Splash) OpenStories(false);
            while ((_busy || _screen != Screen.List) && Time.time < until) yield return null;
            var i = InList();
            if (_screen == Screen.List && i >= 0) Play(i);
        }

        // ---------- the hat game (Eshu at the Crossroads) ----------

        void BuildHatGame()
        {
            _hatGame = gameObject.AddComponent<HatGame>();
            _hatGame.Init(_camp, assets, _audio, StoryMeshes.Glow(), transform, ReplayStoryFromGame, () =>
            {
                _player.Root.gameObject.SetActive(true);
                ExitPlay();
            }, ReturnFromStoryGame, ToggleRoom);
            _turnHat = Kit.Button(_player.Body, new Vector3(0f, 0.255f, -0.01f), new Vector2(0.22f, 0.064f), "Turn the hat", "rotate-ccw", KitStyle.Primary, TurnHat, null, 0.022f);
            _turnHat.gameObject.SetActive(false);
        }

        void TurnHat() => OpenStoryGame(() => { _hatGame.Fit(CurrentFit()); _hatGame.Begin(); });

        // ---------- the drum game (The King's Magic Drum) ----------

        void BuildDrumGame()
        {
            _drumGame = gameObject.AddComponent<DrumGame>();
            _drumGame.Init(_camp, assets, _audio, StoryMeshes.Glow(), transform, ReplayStoryFromGame, () =>
            {
                _player.Root.gameObject.SetActive(true);
                ExitPlay();
            }, ReturnFromStoryGame, ToggleRoom);
            _playDrum = Kit.Button(_player.Body, new Vector3(0f, 0.255f, -0.01f), new Vector2(0.22f, 0.064f), "Play the drum", "hand", KitStyle.Primary, PlayDrum, null, 0.022f);
            _playDrum.gameObject.SetActive(false);
        }

        void PlayDrum() => OpenStoryGame(() => { _drumGame.Fit(CurrentFit()); _drumGame.Begin(); });

        /// <summary>Hide the story panel and hold the telling where it is. Coming back continues it; a story that had already ended stays ended.</summary>
        void OpenStoryGame(Action begin)
        {
            if (_busy || Playing || _screen != Screen.Play) return;
            if (_tryOpen) HideTryNow();
            _audio.Tap();
            ++_sayGen;
            if (_ask.State != AskState.Idle)
            {
                _resumeLine = _story.LineIndex;
                _ask.Cancel();
                _resumeAfterGame = _story.Live && !_story.Ended;
            }
            else
            {
                _resumeLine = -1;
                _resumeAfterGame = _story.Live && _story.Running && !_story.Ended && !_story.Paused;
                if (_resumeAfterGame) _story.Pause();
                else _voice.StopAll();
            }
            _player.Root.gameObject.SetActive(false);
            begin();
        }

        /// <summary>Dodo's challenge uses the storyteller's voice. Drop it before the story speaks again.</summary>
        void StopGameSpeech() { ++_sayGen; _voice.StopAll(); }

        void ReturnFromStoryGame()
        {
            StopGameSpeech();
            Recenter(CampWorld.StorySeat); // a walk during the game must not leave you out of earshot of the storyteller
            _player.Root.gameObject.SetActive(true);
            _player.Follow.Snap();
            if (!_resumeAfterGame || !_story.Live || _story.Ended) { _resumeAfterGame = false; _resumeLine = -1; return; }
            _resumeAfterGame = false;
            if (_resumeLine >= 0) { var line = _resumeLine; _resumeLine = -1; _story.Resume(line); }
            else _story.TogglePause();
        }

        void ReplayStoryFromGame()
        {
            StopGameSpeech();
            _resumeAfterGame = false;
            _resumeLine = -1;
            Recenter(CampWorld.StorySeat); // a walk during the game must not leave you out of earshot of the storyteller
            _player.Root.gameObject.SetActive(true);
            _player.Follow.Snap();
            _story.Live = true;
            _endNoted = false;
            _story.Start(0f);
        }

        void BuildSpiritGame()
        {
            _spiritGame = gameObject.AddComponent<SpiritBoxingGame>();
            _spiritGame.Init(_camp, assets, _audio, transform, ReturnFromStoryGame, () => _room, ToggleRoom, () => _roomBusy);
            _fightSpirits = Kit.Button(_player.Body, new Vector3(0f, 0.255f, -0.01f), new Vector2(0.3f, 0.064f), "Face the spirits", "hand", KitStyle.Primary, () =>
            {
                if (_story.StoryId != SpiritBoxingGame.StoryId) return;
                OpenStoryGame(() => _spiritGame.Begin(StoryLibrary.Find(SpiritBoxingGame.StoryId), _story.Language ?? _lang));
            }, null, 0.02f);
            _fightSpirits.gameObject.SetActive(false);
        }

        /// <summary>A line of Seven Hot Stones in the listener's language (Dodo's challenge, Auta's "I am."), by its id.</summary>
        string DodoLine(string id)
        {
            var c = System.Linq.Enumerable.FirstOrDefault(StoryLibrary.Find(DodoStory)?.Timeline.Captions ?? new Caption[0], x => x.Id == id);
            return c?.TextFor((_story.Language ?? _lang).Code);
        }

        /// <summary>The storyteller says a line (in the game: Dodo's challenge). Never throws.</summary>
        int _sayGen;

        async void Say(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var gen = ++_sayGen;
            _voice.StopAll(); // a new line replaces the one still being said
            try
            {
                var line = await _voice.PrepareAsync(text, _story.Language ?? _lang, _cts.Token);
                if (gen != _sayGen) return;
                await _voice.PlayAsync(line, null, _cts.Token);
            }
            catch (System.OperationCanceledException) { }
            catch (System.Exception e) { Debug.LogWarning("Hypa Stories: couldn't speak a game line: " + e.Message); }
        }

        // ---------- story list ↔ play ----------

        void Play(int i)
        {
            var resume = _hostResume;
            _hostResume = false;
            if (_busy || _screen != Screen.List) return;
            _busy = true; _active = i;
            var st = _list.StoryAt(i);
            if (CircleGuest && _circle.Info != null && st.Id != _circle.Info.storyId)
            {
                _busy = false;
                ShowRoomNote("Your friend picks the story in a Story Circle.", 3f);
                return;
            }
            if (_circlePick) { _circlePick = false; HideRoomNote(); _circleCreate = CreateCircleRoomAsync(st, _lang); }
            else if (InCircle && _circle.IsHost && !resume) _circleCreate = _circle.ChangeStoryAsync(st.Id, _lang.Code); // the next story, for both
            _audio.Tap();
            _story.Load(st, _lang);
            _audio.Prepare(System.Linq.Enumerable.Select(st.Timeline.Sounds, c => c.Name)); // the story's sounds, made now, not mid-story
            _player.Load(st, _story.Language);
            _endNoted = false;
            _player.SetTryOffer(false);
            MicListener.RequestPermission();
            var ready = _story.PrepareAsync(_cts.Token);
            for (var c = 0; c < _list.Count; c++) { var k = c; Run(0f, 0.9f, u => _list.SetReveal(k, 1f - u), In); }
            Run(0f, 0.8f, u => _list.Chrome.Set(1f - u), In);
            StartCoroutine(PlaySequence(ready));
        }

        IEnumerator PlaySequence(Task ready)
        {
            yield return new WaitForSeconds(0.9f);
            var t0 = Time.time;
            while (!ready.IsCompleted && Time.time - t0 < 6f)
            {
                if (Time.time - t0 > 0.35f && _prep.Alpha < 1f) _prep.Set(1f); // only if it actually takes a moment
                yield return null;
            }
            _prep.Set(0f);
            _list.Root.gameObject.SetActive(false);
            _player.Root.gameObject.SetActive(true);
            _player.Follow.Snap();
            _player.Fade.Set(0f);
            _story.Live = true;
            Run(0.2f, 0.9f, u => _player.Fade.Set(u), Out);
            yield return new WaitForSeconds(0.8f);
            if (_circleCreate != null)
            {
                var t1 = Time.time;
                while (!_circleCreate.IsCompleted && Time.time - t1 < 8f) yield return null;
                _circleCreate = null;
            }
            if (InCircle && !_circle.IsHost)
            {
                _story.StartFollowing(); // the host's clock says which line
                _circle.AttachStory(_story);
            }
            else
            {
                if (InCircle) _circle.AttachStory(_story);
                // A host coming back to a story already under way is already on the room's line (AttachStory). Starting over
                // would pull the friend back to the beginning. A continued story starts at its saved line.
                var carriedOn = InCircle && _circle.IsHost && _story.LineIndex > 0;
                if (InCircle && !carriedOn) _ = _circle.SetStateAsync(RoomStates.Story);
                if (!carriedOn) _story.Start(TakeResumeAt());
            }
            _busy = false;
            _screen = Screen.Play;
            if (InCircle) ShowCircleHint();
        }

        void ExitPlay() => ExitPlay(tellRoom: true);

        /// <param name="tellRoom">False when a returning host is leaving a local story to load the one the room is already telling.
        /// Telling the room would send it back to the lobby.</param>
        void ExitPlay(bool tellRoom)
        {
            _resumeAfterGame = false;
            _resumeLine = -1;
            if (_busy || _screen != Screen.Play) return;
            if (Playing) { EndGames(); _voice.StopAll(); _player.Root.gameObject.SetActive(true); }
            _busy = true;
            if (_tryOpen) HideTryNow();
            _ask.Cancel();
            _story.Stop();
            if (InCircle)
            {
                // Back keeps you in the circle: the host returns to the list (the friend's story stops and waits for the next
                // pick); a guest steps out of the telling and can rejoin it from the list. Leave is on the circle's card.
                if (tellRoom && _circle.IsHost) _ = ObserveCircle(_circle.ReturnToListAsync(), "going back to the list");
                else _circle.DetachStory();
                if (tellRoom && _race != null && Playing) _race.Leave();
                if (tellRoom) ShowRoomNote(_circle.IsHost ? "Still in the circle. Pick the next story to tell together." : "Still in the circle. Your friend picks the story.", 4f);
            }
            else if (_circle != null) _ = LeaveCircleAsync();
            _audio.SetStorm(0f);
            _audio.Tap();
            Run(0f, 0.6f, u => _player.Fade.Set(1f - u), In);
            At(0.7f, () =>
            {
                _camp.SetStory(null);
                _player.Root.gameObject.SetActive(false);
                _list.Root.gameObject.SetActive(true);
                _list.Follow.Snap();
                _list.ResetFocus(_active);
                for (var i = 0; i < _list.Count; i++) _list.SetReveal(i, 0f);
                _list.Chrome.Set(0f);
            });
            for (var i = 0; i < _list.Count; i++) { var c = i; Run(0.8f + i * 0.3f, 2f, u => _list.SetReveal(c, u), Out); }
            Run(0.9f, 1f, u => _list.Chrome.Set(u), Out);
            At(2.2f, () => { _busy = false; _screen = Screen.List; });
        }

        // ---------- language, sound ----------

        void PickLanguage(StoryLanguage lang)
        {
            _lang = lang;
            StoryLanguages.Current = lang;
            _list.SetLanguage(lang);
            _hut?.SetLanguage(lang);
        }

        void ToggleSound()
        {
            var muted = AudioListener.volume > 0.5f;
            AudioListener.volume = muted ? 0f : 1f;
            _list.SetSound(muted);
            _player.SetSound(muted);
            if (_hut != null) _hut.SetSound(muted);
        }

        // ---------- asking ----------

        void OnAsking(bool on)
        {
            _audio.SetHold(on);
            _gatherTarget = on ? 1f : 0f; // fireflies draw in: the storyteller listens
        }

        // ---------- Try Hypa ----------

        /// <summary>The corner button: speak while translating, otherwise Ask.</summary>
        void CornerTap()
        {
            if (_tryOpen) { _ = _tryFlow.DictateAsync(); return; }
            AskTap();
        }

        /// <summary>Opens Hypa Translate in the story panel, after the story. Words come from the lines just told.</summary>
        void OpenTry()
        {
            if (_screen != Screen.Play || _busy || _tryOpen || Playing || !_story.Ended || _ask.State != AskState.Idle) return;
            _tryOpen = true;
            _audio.Tap();
            _tryFlow.Clear();
            var lang = _story.Language;
            _tryFlow.BindStory(lang.HypaLabel, StoryLanguages.All.Select(l => l.HypaLabel).ToArray());
            // the story's chosen words in the language it was told in; a story without them offers its first long words
            var words = _story.Story.WordsFor(lang.Code);
            _tryFlow.SetSuggestions(words.Length > 0 ? words.Take(3).ToArray()
                : TryHypaText.Suggest(_story.Story.Timeline.Captions.Select(c => c.TextFor(lang.Code)), 3));
            _try.Root.gameObject.SetActive(true);
            _try.Show(_story.Story.Accent);
            _player.SetTranslateOpen(true);
            _ = _tryFlow.LoadLanguagesAsync();
        }

        void CloseTry()
        {
            if (!_tryOpen) return;
            _tryOpen = false;
            _tryFlow.Cancel();
            _audio.Tap();
            _try.Root.gameObject.SetActive(false);
            _player.SetTranslateOpen(false);
        }

        /// <summary>Closes Try Hypa at once (leaving the story, or the story starting again).</summary>
        void HideTryNow()
        {
            _tryOpen = false;
            _tryFlow.Cancel();
            if (_try != null) _try.Root.gameObject.SetActive(false);
            _player?.SetTranslateOpen(false);
        }

        /// <summary>Tap Ask (Q in the editor): start a question, or end the recording, or skip the line being said.</summary>
        void AskTap()
        {
            if (_screen != Screen.Play || _tryOpen) return;
            if (_player.OthersAnswering) { _voice.SkipCurrent(); return; } // a friend's answer is being spoken here: skip the sentence
            if (OtherAsking) { ShowAskBusyTip(); return; }
            if (_ask.State == AskState.Idle) StartAsk();
            else if (_ask.State == AskState.Listening) _ask.StopListening();
            else _ask.Skip();
        }

        // ---------- Story Circle (G09) ----------

        /// <summary>Raise a hand / Ask: in a circle the turn is asked for first (the question starts when it is ours).</summary>
        void StartAsk()
        {
            if (!InCircle) { _ = _ask.BeginAsync(); return; }
            if (!_circle.RequestAsk()) ShowRoomNote("Someone else is asking. Your turn next.", 2.5f);
        }

        IEnumerator OpenCircleWhenReady()
        {
            var t0 = Time.time;
            while ((_busy || _screen != Screen.Splash) && Time.time - t0 < 10f) yield return null;
            ShowCircle(RoomCode.FromLink(Application.absoluteURL));
        }

        void CancelCirclePick()
        {
            if (!_circlePick) return;
            _circlePick = false;
            HideRoomNote();
        }

        /// <summary>The lobby. A code (from a share link) is joined straight away.</summary>
        void ShowCircle(string code = null)
        {
            if (_busy || _screen != Screen.Splash || InCircle) return;
            CancelCirclePick();
            HideRoomNote(); // a note floats where the lobby card sits
            _audio.Tap();
            // the raised card sits where the floating "Hypa Stories" title is: fade the title (switching it off would also take away the
            // campfire's row, which TrailPanels shows only while the title is active)
            _splash.Brand.Set(0f);
            _circleView.Show(true);
            _circleView.ShowMenu();
            if (code != null) { _circleView.ShowPad(code); _ = JoinCircleAsync(code); }
        }

        /// <summary>Closes the lobby and brings the floating title back.</summary>
        void HideCircleLobby()
        {
            _circleView.Show(false);
            _splash.Brand.Set(1f);
        }

        void CreateCircle()
        {
            HideCircleLobby();
            _circlePick = true;
            ShowRoomNote("Story Circle: pick the story to tell together", 0f);
            OpenStories(false);
        }

        async Task<CircleSession> NewCircleAsync()
        {
            var services = HybridServices.Current;
            var uid = services.Auth.Uid;
            if (string.IsNullOrEmpty(uid))
            {
                // A failed sign-in must not stop the circle: the room falls back to its own circle identity (IRoomSync.Uid).
                try { uid = await services.Auth.SignInAnonymouslyAsync(); }
                catch (Exception e) { Debug.LogWarning("Hypa Stories: sign-in failed (" + e.GetType().Name + "); the circle uses its own identity."); }
            }
            var s = new CircleSession(services.Rooms, uid, _voice, () => _story.Language);
            s.BeginAsk += () =>
            {
                var started = _ask.BeginAsync();
                if (started.IsCompleted && _ask.State == AskState.Idle) s.OnLocalAskEnded(); // the question could not start
            };
            s.CancelAsk += () => _ask.Cancel();
            s.AnswerShown += text =>
            {
                _player.SetAnswer(text ?? "");
                if (text == null) { _player.EndOthersQuestion(); return; } // the answer is over: back to the story
                if (_circle != null && _circle.Turn != _circle.Uid && _ask.State == AskState.Idle)
                    _player.ShowOthersQuestion(AskerName(), answering: true);
            };
            s.AttendChanged += who =>
            {
                if (who != null && who != s.Uid)
                {
                    _lastAsker = who;
                    if (_ask.State == AskState.Idle) _player.ShowOthersQuestion(NameOf(s, who), answering: false);
                }
                else if (who == s.Uid) _player.EndOthersQuestion(); // our own question takes the panel
                var other = who != null && who != s.Uid;
                _camp.Teller.AttendTarget = other && _peer != null ? _peer.Head : null;
                if (other) OnAsking(true); else if (who == null && _ask.State == AskState.Idle) OnAsking(false);
            };
            s.PlayersChanged += OnCirclePlayers;
            s.InfoChanged += OnCircleInfo;
            s.PoseReceived += (who, pose) => { if (_peer != null && who == _peerUid) _peer.Track.Push(pose); };
            s.Closed += OnCircleClosed;
            _race = new GameRace(s.Room, uid);
            _race.Go += StartRaceGame;
            _race.StateChanged += OnRaceState;
            _circle = s;
            // both players hear one voice: the story is asked of Hypa on one device and the clips go through the room
            EndVoiceShare();
            _voice.Share = new VoiceShare(services.Rooms);
            return s;
        }

        static string NameOf(CircleSession s, string uid)
            => s?.Players != null && uid != null && s.Players.TryGetValue(uid, out var p) && p != null && !string.IsNullOrWhiteSpace(p.name) ? p.name : "Your friend";

        /// <summary>The player whose question is being answered (the turn, or the last asker while their answer finishes).</summary>
        string AskerName() => NameOf(_circle, _circle?.Turn ?? _lastAsker);
        string _lastAsker;
        int _tipId;

        /// <summary>A guest tapped play/pause or skip: only the host moves the story in a circle.</summary>
        void ShowHostOnlyTip() => ShowTipForAWhile("Only the host can control the story");

        /// <summary>Another player's question is on (their turn, or their answer is still being spoken here): Ask waits for them.</summary>
        bool OtherAsking => InCircle && _circle.AskLockedNow(_player != null && _player.ShowingOthersQuestion);

        void ShowAskBusyTip() => ShowTipForAWhile(AskerName() + " is asking. Your turn next.");

        void ShowTipForAWhile(string text)
        {
            _player.ShowTip(text);
            var id = ++_tipId;
            At(2f, () => { if (id == _tipId) _player.ShowTip(""); });
        }

        static RoomPlayer CircleMe()
        {
            var profile = StoryProfileStore.Load();
            var name = profile != null && !string.IsNullOrWhiteSpace(profile.displayName) ? profile.displayName
                : profile != null && !string.IsNullOrWhiteSpace(profile.username) ? profile.username : "Friend";
#if UNITY_WEBGL && !UNITY_EDITOR
            var platform = Platforms.Web;
#elif UNITY_IOS && !UNITY_EDITOR
            var platform = Platforms.Ios;
#elif UNITY_ANDROID && HYPA_FLAT && !UNITY_EDITOR
            var platform = Platforms.Android;
#elif UNITY_ANDROID && !UNITY_EDITOR
            var platform = Platforms.Quest;
#else
            var platform = Platforms.Editor;
#endif
            return new RoomPlayer { name = name.Length > 24 ? name.Substring(0, 24) : name, platform = platform };
        }

        async Task CreateCircleRoomAsync(StoryInfo story, StoryLanguage lang)
        {
            try
            {
                _rejoin.Clear(); // a new circle replaces the offer to go back to the old one
                var s = await NewCircleAsync();
                var code = await s.CreateAsync(story.Id, lang.Code, CircleMe());
                var site = RoomCode.SiteOf(Application.absoluteURL) ?? RoomCode.DefaultSite;
                Debug.Log($"Hypa Stories: Story Circle {code} ({RoomCode.Link(site, code)}) as {s.Room.Identity}");
                // the circle bar shows the code with Copy code and Copy link; on a phone the same words in a note only crowded it
                if (!PhoneUi.Active) ShowRoomNote($"Story Circle {code}\nFriends join with this code, or at {RoomCode.Link(site, code)}", 15f);
                _rejoin.Remember(code, CreatedLocalMs(s), LocalNowMs);
                ShowCircleCode();
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Stories: couldn't start a Story Circle (" + e.GetType().Name + ").");
                EndCircle();
                ShowRoomNote("Couldn't start a circle. Check the connection; the story plays here.", 5f);
            }
        }

        /// <param name="rejoin">Going back to the circle you left (<see cref="CircleRejoin"/>): the lobby is not open, so news goes
        /// to the room note, and a circle nobody is in any more is left again at once.</param>
        async Task JoinCircleAsync(string code, bool rejoin = false)
        {
            if (InCircle) return;
            if (!rejoin) _rejoin.Clear(); // a rejoin keeps its offer until it succeeds, or the circle turns out to be over
            _rejoining = rejoin;
            void Status(string text) { if (rejoin) ShowRoomNote(text, 4f); else _circleView.SetStatus(text); }
            Status((rejoin ? "Rejoining " : "Joining ") + code + "…");
            CircleSession s = null;
            try
            {
                s = await NewCircleAsync();
                var info = await s.JoinAsync(code, CircleMe());
                Debug.Log($"Hypa Stories: {(rejoin ? "rejoined" : "joined")} Story Circle {s.Room.Code} as {s.Room.Identity}");
                if (rejoin && !await AnyoneElseAsync(s))
                {
                    await s.LeaveAsync();
                    EndCircle();
                    _rejoin.Clear();
                    Status("Nobody is left in that circle.");
                    return;
                }
                if (info.state != RoomStates.Lobby && CampfireIndex(info.storyId) < 0)
                {
                    Status("That story isn't in this version of the app.");
                    await s.LeaveAsync(); EndCircle(); return;
                }
                _rejoin.Remember(s.Room.Code, CreatedLocalMs(s), LocalNowMs);
                if (_circleView.Shown) HideCircleLobby();
                OpenStories(false);
                ShowCircleCode();
                if (rejoin) ShowRoomNote("Back in Story Circle " + s.Room.Code + ".", 3f);
                if (info.state == RoomStates.Lobby) ShowRoomNote("In Story Circle " + s.Room.Code + ". Your friend is picking a story.", 5f);
                else FollowHost(info);
            }
            catch (RoomException e)
            {
                Status(e.Error == RoomError.Full ? "That circle is full." : e.Error == RoomError.Expired || (rejoin && e.Error == RoomError.NotFound) ? "That circle has ended." : "No circle with that code.");
                if (rejoin) _rejoin.Clear(); // over, or full: nothing to go back to
                EndCircle();
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Stories: couldn't join a Story Circle (" + e.GetType().Name + ").");
                Status("Couldn't reach the circle. Check the connection."); // a rejoin keeps its offer: try again later
                EndCircle();
            }
            finally { _rejoining = false; }
        }

        int CampfireIndex(string storyId)
        {
            var stories = StoryLibrary.Campfire;
            for (var i = 0; i < stories.Length; i++) if (stories[i].Id == storyId) return i;
            return -1;
        }

        /// <summary>A guest goes wherever the host's room says: back to the list, or into the story the host started.</summary>
        void OnCircleInfo(RoomInfo info)
        {
            if (!InCircle || _circle.IsHost || info == null) return;
            if (info.state == RoomStates.Lobby && _screen == Screen.Play && !Playing) StartCoroutine(GuestBackToList());
            else if (info.state == RoomStates.Story) FollowHost(info);
        }

        IEnumerator GuestBackToList()
        {
            var t0 = Time.time;
            while (_busy && Time.time - t0 < 6f) yield return null;
            if (!CircleGuest || _screen != Screen.Play || (_circle.Info != null && _circle.Info.state != RoomStates.Lobby)) yield break;
            ExitPlay();
            ShowRoomNote("Your friend went back to pick the next story.", 4f);
        }

        void FollowHost(RoomInfo info)
        {
            if (_followHost != null) StopCoroutine(_followHost);
            _followHost = StartCoroutine(FollowHostRoutine(info.storyId, info.language));
        }

        /// <summary>
        /// Loads and plays the room's story, from home, the list, or another story. A guest follows the host. A host who just
        /// came back loads that same story and carries on from the room's line.
        /// </summary>
        IEnumerator FollowHostRoutine(string storyId, string language)
        {
            var t0 = Time.time;
            while (Time.time - t0 < 12f)
            {
                if (!InCircle) yield break;
                if (!_busy)
                {
                    if (_screen == Screen.Play && _story.StoryId == storyId) break; // already in it
                    if (_screen == Screen.Play) ExitPlay(tellRoom: !_circle.IsHost); // another story: back to the list first
                    else if (_screen == Screen.Splash) OpenStories(false);
                    else
                    {
                        _list.SetStories(StoryLibrary.Campfire);
                        var index = -1;
                        for (var i = 0; i < _list.Count; i++) if (_list.StoryAt(i).Id == storyId) { index = i; break; }
                        if (index < 0) { ShowRoomNote("Your friend picked a story that isn't in this version of the app.", 5f); break; }
                        var lang = StoryLanguages.Find(language);
                        if (lang != null) PickLanguage(lang); // one language per room: the host's
                        if (_circle.IsHost) _hostResume = true;
                        Play(index);
                        break;
                    }
                }
                yield return null;
            }
            _followHost = null;
        }

        static Task ObserveCircle(Task t, string what) => t.ContinueWith(x =>
        {
            if (x.IsFaulted) Debug.LogWarning("Hypa Stories: " + what + " failed (" + x.Exception?.GetBaseException().GetType().Name + ").");
        }, TaskContinuationOptions.ExecuteSynchronously);

        async Task LeaveCircleFromChipAsync()
        {
            if (!InCircle) return;
            _audio.Tap();
            var wasPlaying = _screen == Screen.Play;
            await LeaveCircleAsync();
            if (wasPlaying && !_story.Ended) ShowRoomNote("You left the circle. The story carries on here.", 4f);
        }

        /// <summary>Whether another player shows up in the room within a few seconds of joining (REST reads the players a moment later).</summary>
        async Task<bool> AnyoneElseAsync(CircleSession s)
        {
            for (var waited = 0; waited <= 3000; waited += 100)
            {
                if (s.Room.Code == null) return false;
                if (CircleRejoin.AnyoneElse(s.Players, s.Uid)) return true;
                await HypaAsync.Delay(100, _cts.Token);
            }
            return false;
        }

        void RejoinCircle()
        {
            var code = _rejoin.Available(LocalNowMs);
            if (code == null || InCircle || _busy || _rejoining || _screen == Screen.Play) return;
            _audio.Tap();
            _ = JoinCircleAsync(code, rejoin: true);
        }

        /// <summary>The circle code sits in the screen corner on a phone and on the web. Quest keeps it above the story panel.</summary>
        static bool CodeInCorner =>
#if UNITY_WEBGL && !UNITY_EDITOR
            true;
#else
            PhoneUi.Active;
#endif

        /// <summary>The circle bar on a phone: two rows, this wide and tall before the panel scale.</summary>
        public const float CodeChipPhoneW = 0.38f, CodeChipPhoneH = 0.115f;

        /// <summary>The circle bar on Quest and the web: one row, this wide and tall.</summary>
        public const float CodeChipW = 0.58f, CodeChipH = 0.056f;

        /// <summary>
        /// A place beside a phone's story list, 1 m away: how far above the eyes and how far round to the left (negative yaw). The cards
        /// fill the middle of the screen there, so the rejoin bar and the room note go to the open ground left of the language chips,
        /// under the cards. Elsewhere, and on Quest and the web: 0.17 m up, in the middle. Pure, so it is tested.
        /// </summary>
        public static (float height, float yaw) BesideListPlace(bool onList) => PhoneUi.Active && onList ? (-0.3f, -38f) : (0.17f, 0f);

        /// <summary>
        /// The story list is on screen: not only the list screen, which it still is while a picked story is being made ready ("Gathering
        /// around the fire…", the list already gone). The bars beside the list on a phone go back to their own places then.
        /// </summary>
        bool ListShown => _screen == Screen.List && !_busy && _list != null && _list.Root.gameObject.activeSelf;

        /// <summary>Moves the room note when the screen changes (a phone's story list has its own place for it).</summary>
        void UpdateRoomNotePlace()
        {
            if (_roomNoteFollow == null) return;
            var place = RoomNotePlace(ListShown);
            if (Mathf.Approximately(_roomNoteFollow.Height, place.height) && Mathf.Approximately(_roomNoteFollow.YawOffset, place.yaw)) return;
            _roomNoteFollow.Height = place.height; _roomNoteFollow.YawOffset = place.yaw;
            _roomNoteText.rectTransform.sizeDelta = new Vector2(place.width, 0.08f);
            if (_roomNoteFollow.gameObject.activeInHierarchy) _roomNoteFollow.Snap();
        }

        /// <summary>The rejoin bar on a phone: two rows, this wide and tall before the panel scale.</summary>
        public const float RejoinBarPhoneW = 0.32f, RejoinBarPhoneH = 0.115f;
        /// <summary>The gap kept between the campfire row and the rejoin bar under it on a phone.</summary>
        const float RejoinBarGap = 0.03f;

        /// <summary>
        /// Where the rejoin bar sits, 1 m away: how far above (or below) the eyes, and how far round (negative: left). On Quest and a
        /// desktop browser: 0.17 m up, where the circle's code was. On a phone at the campfire that is where the floating "Hypa Stories"
        /// title shows, so it sits under the Gather round row instead; on a phone's story list the cards fill the middle, so it takes
        /// the circle bar's place beside them (the two are never shown together). Pure, so it is tested.
        /// </summary>
        public static (float height, float yaw) RejoinBarPlace(bool atCamp, bool onList)
        {
            if (!PhoneUi.Active) return (0.17f, 0f);
            if (onList) return BesideListPlace(true);
            if (!atCamp) return (0.17f, 0f);
            var s = PhoneUi.Panel;
            // the row is 0.95 m away and the bar 1 m: bring the row's bottom edge out to the bar's distance so they line up on screen
            var rowBottom = (SplashView.RowHeight - PlaceButtons.Height / 2f * s) * (1.0f / SplashView.RowDistance);
            return (rowBottom - RejoinBarGap - RejoinBarPhoneH / 2f * s, 0f);
        }

        /// <summary>
        /// Where a room note ("pick the story to tell together") sits: under the story panel's place everywhere, except on a phone's story
        /// list, where that is over the pager: there it goes above the circle bar's place, beside the cards, and wraps narrower. Pure.
        /// </summary>
        public static (float height, float yaw, float width) RoomNotePlace(bool onList)
        {
            if (!PhoneUi.Active || !onList) return (-0.12f, 0f, 0.7f);
            var chip = BesideListPlace(true);
            return (chip.height + RejoinBarPhoneH / 2f * PhoneUi.Panel + 0.07f, chip.yaw, 0.3f);
        }

        /// <summary>Shows the offer to rejoin on the story list and at home, never during a story or while in a circle.</summary>
        void UpdateRejoinOffer()
        {
            if (_rejoinChip == null) return;
            UpdateRoomNotePlace();
            var rp = RejoinBarPlace(_screen == Screen.Splash, ListShown);
            if (!Mathf.Approximately(_rejoinFollow.Height, rp.height) || !Mathf.Approximately(_rejoinFollow.YawOffset, rp.yaw))
            {
                _rejoinFollow.Height = rp.height; _rejoinFollow.YawOffset = rp.yaw;
                if (_rejoinShown) _rejoinFollow.Snap();
            }
            var code = _rejoin.Available(LocalNowMs);
            var show = code != null && !InCircle && !_busy && !_rejoining && _screen != Screen.Play && !(_circleView != null && _circleView.Shown);
            if (show == _rejoinShown) return;
            _rejoinShown = show;
            _rejoinChip.gameObject.SetActive(show);
            if (show)
            {
                _rejoinText.text = "Circle " + code;
                _rejoinChip.Refresh();
                _rejoinChip.Set(1f);
                _rejoinChip.GetComponent<FollowView>().Snap();
            }
        }

        void OnCirclePlayers(System.Collections.Generic.IReadOnlyDictionary<string, RoomPlayer> players)
        {
            string other = null;
            RoomPlayer them = null;
            foreach (var pair in players) if (pair.Key != _circle.Uid) { other = pair.Key; them = pair.Value; break; }
            if (other == null)
            {
                if (_peer != null) { ShowRoomNote("Your friend left the circle.", 3f); Destroy(_peer.gameObject); _peer = null; _peerUid = null; }
                return;
            }
            if (_peer == null || _peerUid != other)
            {
                if (_peer != null) Destroy(_peer.gameObject);
                _peer = CirclePeer.Create(_world, assets.lit, CirclePeer.SeatColours[Mathf.Clamp(them.seat, 0, CirclePeer.SeatColours.Length - 1)], them.name);
                _peerUid = other;
                ShowRoomNote((string.IsNullOrEmpty(them.name) ? "A friend" : them.name) + " joined the circle.", 3f);
            }
            _peer.SetPlayer(them.name, !them.online);
        }

        void OnCircleClosed()
        {
            if (_circle == null) return;
            _rejoin.Clear(); // the room is gone
            var wasGuest = !_circle.IsHost;
            EndCircle();
            if (_screen != Screen.Play) return;
            ShowRoomNote("The circle has ended. The story carries on here.", 4f);
            // a guest waiting for the host's next line carries on alone
            if (wasGuest && !_story.Narrating && !_story.Paused && !_story.Ended) _story.FollowTo(Mathf.Min(_story.LineIndex + 1, _story.LineCount - 1));
        }

        async Task LeaveCircleAsync()
        {
            var s = _circle;
            if (s != null && s.Code != null)
            {
                // someone is still there: offer the way back (optional; it lapses with the room)
                var createdLocal = s.Info != null && s.Info.createdAt > 0 ? s.Info.createdAt + (LocalNowMs - s.ServerTimeMs) : 0;
                if (_rejoin.Offer(s.Code, s.Players, s.Uid, createdLocal, LocalNowMs))
                    ShowRoomNote("You left the circle. You can rejoin while your friend is still there.", 4f);
            }
            EndCircle();
            if (s == null) return;
            try { await s.LeaveAsync(); } catch (Exception e) { Debug.LogWarning("Hypa Stories: leaving the circle failed (" + e.GetType().Name + ")."); }
        }

        void EndVoiceShare()
        {
            if (_voice == null) return;
            var share = _voice.Share;
            _voice.Share = null;
            share?.Dispose();
        }

        void EndCircle()
        {
            var s = _circle;
            _circle = null;
            EndVoiceShare(); // the story carries on alone: its own voice, asked for here
            _player?.EndOthersQuestion();
            _player?.ShowTip("");
            _lastAsker = null;
            if (s != null) { s.Closed -= OnCircleClosed; s.Dispose(); }
            if (_race != null) { _race.Dispose(); _race = null; _raceView?.Hide(); }
            if (_peer != null) { Destroy(_peer.gameObject); _peer = null; _peerUid = null; }
            if (_camp != null) _camp.Teller.AttendTarget = null;
            _circlePick = false;
            _player?.SetNote("");
            _codeChip?.Set(0f);
        }

        // ---------- the race after the story (G11) ----------

        bool HasGame(string storyId) => storyId == DodoStory || storyId == EshuStory || storyId == DrumStory;

        void BuildRace()
        {
            _raceView = new RaceView(_ui, RaceRematch, RaceBack);
            // where the story's own game button sits when the story ends
            _playTogether = Kit.Button(_player.Body, new Vector3(0f, 0.255f, -0.01f), new Vector2(0.26f, 0.064f), "Play together", "users", KitStyle.Primary, PlayTogether, null, 0.022f);
            _playTogether.gameObject.SetActive(false);
        }

        void PlayTogether()
        {
            if (_race == null || !_race.CanStart || _busy || Playing || _screen != Screen.Play) return;
            _audio.Tap();
            _race.Start();
        }

        void RaceRematch()
        {
            if (_race == null || !_race.CanStart) return;
            _audio.Tap();
            _race.Start();
        }

        void RaceBack()
        {
            _audio.Tap();
            _race?.Leave();
            _raceView.Hide();
            EndGames();
            _voice.StopAll();
            _player.Root.gameObject.SetActive(true);
            _player.Follow.Snap();
        }

        /// <summary>The count reached zero on this device: play the story's game here, on its own (no physics is shared).</summary>
        void StartRaceGame()
        {
            if (_screen != Screen.Play) { _race.Leave(); return; }
            EndGames(); // a rematch restarts the game
            _ask.Cancel();
            if (_tryOpen) HideTryNow();
            _raceStory = _story.StoryId;
            _player.Root.gameObject.SetActive(false);
            if (_raceStory == DodoStory) { _game.Fit(CurrentFit()); _game.Begin(); }
            else if (_raceStory == EshuStory) { _hatGame.Fit(CurrentFit()); _hatGame.Begin(); }
            else if (_raceStory == DrumStory) { _drumGame.Fit(CurrentFit()); _drumGame.Begin(); }
            else { _player.Root.gameObject.SetActive(true); _race.Leave(); return; }
            _raceT0 = Time.realtimeSinceStartup;
            _raceView.SetCount("Go!");
            At(0.8f, () => { if (_race != null && _race.State != RaceState.Countdown) _raceView.SetCount(null); });
        }

        void OnRaceState(RaceState state)
        {
            switch (state)
            {
                case RaceState.Countdown: _raceView.HideResult(); _player.SetNote(""); break;
                case RaceState.Idle: _raceView.Hide(); break;
                case RaceState.Result: ShowRaceResult(); break;
            }
        }

        /// <summary>The game's points so far and whether it is over, from its own rules (never from the network).</summary>
        (int score, bool over) RaceProgress()
        {
            if (_raceStory == DodoStory) return (RaceScore.Dodo(_game.Rules), RaceScore.DodoOver(_game.Rules));
            if (_raceStory == EshuStory) return (RaceScore.Hat(_hatGame.Rules), RaceScore.HatOver(_hatGame.Rules));
            if (_raceStory == DrumStory) return (RaceScore.Drum(_drumGame.Rules), RaceScore.DrumOver(_drumGame.Rules));
            return (0, false);
        }

        void UpdateRace()
        {
            if (_race == null) return;
            _race.Tick();
            switch (_race.State)
            {
                case RaceState.Countdown:
                    var n = _race.CountdownSeconds;
                    _raceView.SetCount(n > 0 ? n.ToString() : null);
                    break;
                case RaceState.Playing:
                    // Back, Stories, or Escape ends the game without a result. That is a forfeit, the same as Back to the fire.
                    if (!Playing) { _race.Leave(); break; }
                    var (score, over) = RaceProgress();
                    if (over) _race.Finish(score, (long)((Time.realtimeSinceStartup - _raceT0) * 1000f));
                    else _race.Report(score);
                    break;
            }
            if (_race.State == RaceState.Playing || _race.State == RaceState.Waiting) _raceView.SetBar(RaceBar());
            else if (_race.State != RaceState.Result) _raceView.SetBar(null);
        }

        /// <summary>"Ada 12 · You 9": the other player first, then you; a tick for a finished game.</summary>
        string RaceBar()
        {
            var s = _race.Standings();
            string One(RaceStanding r, bool you) => (you ? "You" : r.Name) + " " + r.Score + (r.Finished ? " ✓" : r.Left ? " (left)" : "");
            return s.Count > 1 ? One(s[1], false) + "  ·  " + One(s[0], true) : One(s[0], true);
        }

        void ShowRaceResult()
        {
            var r = _race.Result;
            if (r == null) return;
            var s = _race.Standings();
            string Secs(long ms) => (ms / 1000f).ToString(ms < 10000 ? "0.0" : "0") + " s";
            var title = r.Draw ? "A draw: " + Secs(r.WinnerMs) : (r.YouWon ? "You win" : r.WinnerName + " wins") + ": " + Secs(r.WinnerMs);
            var sub = r.ByDefault ? "Your friend left the race." : s.Count > 1 ? $"{s[1].Name} {s[1].Score} · You {s[0].Score}" : "";
            _raceView.SetBar(null);
            _raceView.ShowResult(title, sub);
            _ = RecordBestAsync(_raceStory, s[0].Score);
        }

        /// <summary>The best result goes to stories/{id}.bestGameScore (G08: the higher is kept).</summary>
        async Task RecordBestAsync(string storyId, int score)
        {
            try
            {
                var caps = _story.Story?.Timeline.Captions;
                var last = caps != null && caps.Length > 0 ? caps[caps.Length - 1].Id : null;
                var saved = await new UserDataSync(HybridServices.Current.UserData, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    .RecordStoryAsync(storyId, true, score, last, playedGame: true);
                Debug.Log($"Hypa Stories: race over, {score} points (best {saved.bestGameScore}, {saved.gamePlays} plays).");
            }
            catch (Exception e) { Debug.LogWarning("Hypa Stories: couldn't save the game result (" + e.GetType().Name + ")."); }
        }

        void ShowCircleHint() => _player.SetNote($"Circle {_circle.Code} · raise a hand to ask");

        /// <summary>Each frame in a circle: send our head (and hands on Quest) 10 times a second, and play the other player's back.</summary>
        void UpdateCircle(float dt)
        {
            if (!InCircle) return;
            // while a race is on the friend stands up and plays far off, instead of sitting at the fire
            if (_peer != null) { _peer.SetPlaying(_race != null && _race.State == RaceState.Playing, _room); _peer.Tick(_circle.ServerTimeMs, _cam, dt); }
            if (_screen != Screen.Play || _world == null) return;
            _poseClock += dt;
            if (_poseClock < PoseFrame.IntervalMs / 1000f) return;
            _poseClock = 0f;
            var rot = Quaternion.Inverse(_world.rotation) * _cam.rotation; // the camp's space: facing the fire is +z
            var pos = _world.InverseTransformPoint(_cam.position);
            var frame = new PoseFrame { h = PoseFrame.Pack(pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w) };
            if (StoryInput.Hand != null)
            {
                var l = StoryInput.Hand(0); var r = StoryInput.Hand(1);
                if (l.HasValue) { var p = _world.InverseTransformPoint(l.Value); frame.l = PoseFrame.Pack(p.x, p.y, p.z, 0, 0, 0, 1); }
                if (r.HasValue) { var p = _world.InverseTransformPoint(r.Value); frame.r = PoseFrame.Pack(p.x, p.y, p.z, 0, 0, 0, 1); }
            }
            _circle.SendPose(frame);
        }

        // ---------- frame ----------

        static float Approach(float cur, float target, float rate, float dt) => cur + (target - cur) * (1f - Mathf.Exp(-rate * dt));

        public static bool NeedsVillageQuiet(bool elder, bool live, bool ended, bool speaking, bool asking, bool translating)
            => elder && ((live && !ended) || speaking || asking || translating);

        /// <summary>Hut and village rows stay while you stand there. Only the elder's row hides once his list or story is open.</summary>
        public static bool PlaceRowShown(bool inRoom, bool atSpot, bool elderRow, bool elderUiOpen)
            => !inRoom && atSpot && !(elderRow && elderUiOpen);

        /// <summary>Walking off outdoors, or stepping back out through the village door, stops a story the elder is still telling. In your room he is already with you.</summary>
        public static bool ElderTellingShouldStop(bool elderSession, bool telling, bool left, bool inRoom = false)
            => elderSession && telling && left && !inRoom;

        void UpdateNarrationAudio()
        {
            _voice.SetOrigin(_elderSession ? _camp.Village.ElderMouth : _camp.Teller.Mouth);
            if (_room && _elderSession) _camp.Village.UpdateRoomElder(_cam, Time.deltaTime);
            _camp.Village.SetNarrationFocus((_spiritGame != null && _spiritGame.Active) || NeedsVillageQuiet(_elderSession, _story.Live, _story.Ended,
                _voice.IsSpeaking, _ask.State != AskState.Idle,
                _tryOpen && (_tryFlow.Status != TryStatus.Idle || _tryFlow.ActiveAudio != null)));
        }

        void Update()
        {
            if (_creatingProfile || _camp == null) return;
            UpdateSync();
            if (_away) return; // at another place: the camp waits, hidden
            UpdateNarrationAudio();
            var dt = Time.deltaTime;
            _hover = Approach(_hover, _portalHover && _screen == Screen.Splash && !_busy ? 1f : 0f, 5f, dt);
            _camp.Boost = _boost * (1f + 0.3f * _hover);
            _camp.SetPortalLit(_hover);
            _gather = Approach(_gather, _gatherTarget, 2.5f, dt);
            _camp.Gather = _gather;

            _splash.Update(_cam);
            _list.Update(dt);
            if (!_busy && !_room && !_returnToRoom)
            {
                Locomotion(dt);
                KeepInBounds();
            }
            TrailPanels(dt);
            // Let the room transition finish before ending an outdoor visit based on distance.
            if (!_busy && !_roomBusy && ElderTellingShouldStop(_elderSession, _screen == Screen.Play && _story.Live && !_story.Ended,
                VillageLayout.LeftElder(ViewerOnGround), _room))
                EndElderVisit();

            UpdateRejoinOffer();

            // a story's own game is offered on its panel; in a Story Circle the host gets Play together instead (G11)
            if (_hatGame != null) _turnHat.gameObject.SetActive(!InCircle && GameOfferShown(Playing, _story.Live, _story.StoryId == EshuStory, _busy));
            if (_game != null) _faceDodo.gameObject.SetActive(!InCircle && GameOfferShown(Playing, _story.Live, _story.StoryId == DodoStory, _busy));
            if (_drumGame != null) _playDrum.gameObject.SetActive(!InCircle && GameOfferShown(Playing, _story.Live, _story.StoryId == DrumStory, _busy));
            if (_spiritGame != null)
            {
                var available = !InCircle && GameOfferShown(Playing, _story.Live, _story.StoryId == SpiritBoxingGame.StoryId, _busy)
                    && (StoryInput.Hand != null || Application.isEditor || !UnityEngine.XR.XRSettings.isDeviceActive); // tracked hands, or a screen
                _fightSpirits.gameObject.SetActive(available);
                if (available) _fightSpirits.SetLabel(StoryLibrary.Find(SpiritBoxingGame.StoryId).GameText("offer", (_story.Language ?? _lang).Code));
            }
            if (_playTogether != null) _playTogether.gameObject.SetActive(InCircle && _circle.IsHost && !Playing && _story.Live && _story.Ended && HasGame(_story.StoryId)
                && !_busy && _race != null && _race.CanStart);
            if (_story.Live && !Playing)
            {
                var s = _story.Update(dt);
                _camp.SetStory(s);
                _audio.SetStorm(_room ? 0f : s.Rain); // no storm in your room (the fire, the story and the thunder carry on)
                _player.ShowLine(s.Index, s.T);
                _player.SetProgress(s.T, _story.Duration);
                _player.SetPauseLabel(_story.Ended ? "Replay" : _story.Paused ? "Resume" : "Pause");
                _player.SetTransport(!CircleGuest); // the host leads a circle: a guest cannot pause, resume or skip
                _player.SetAskEnabled(_tryOpen || !OtherAsking || _player.OthersAnswering); // one question at a time: Ask is off while a friend's is on
                if (_story.Ended && !_endNoted)
                {
                    _endNoted = true;
                    _ = RecordFinishedAsync(_story.StoryId, _story.Story.Timeline.Captions.LastOrDefault()?.Id);
                    _player.SetNote(!InCircle || !HasGame(_story.StoryId) ? "The end. Try Hypa Translate, or replay."
                        : _circle.IsHost ? "The end. Play together: race for the best result." : "The end. The host can start the game for you both.");
                }
                if (!_story.Ended) _endNoted = false;
                _player.SetTryOffer(_story.Ended && !_tryOpen && _ask.State == AskState.Idle);
                if (_tryOpen && !_story.Ended) HideTryNow();
            }
            _debug?.Update();
            _camp.Teller.Level = _voice.Level;
            _camp.Teller.Attend = _ask.State != AskState.Idle || (_circle != null && _circle.Turn != null) ? 1f : 0f;
            UpdateCircle(dt);
            UpdateRace();

            if (_tryOpen)
            {
                _try.Update(dt);
                _player.SetCorner(_tryFlow.Listening ? "Done" : "Speak", _tryFlow.Listening ? "check" : "mic");
            }
            UpdatePortal(dt);
            var raised = RaiseHand.Probe != null && RaiseHand.Probe();
            if (_raise.Update(raised, dt) && _screen == Screen.Play && !_busy && !_tryOpen && (InCircle ? _ask.State == AskState.Idle : _ask.CanBegin) && !Playing && !InHutTelling()) StartAsk();
            if (Application.isEditor) EditorKeys();
        }

        void LateUpdate()
        {
            // the lobby card covers the floating title: keep it faded while the lobby is open (the campfire's intro fades it back in)
            if (_circleView != null && _circleView.Shown && _splash != null) _splash.Brand.Set(0f);
            if (_camp == null || _camp.Village == null || _voice == null) return;
            var speaking = _elderSession && !_away && _voice.IsSpeaking
                && _ask.State != AskState.Listening && !(_tryOpen && _tryFlow.Listening);
            _camp.Village.UpdateElderSpeech(_voice.Level, speaking, Time.unscaledDeltaTime);
        }

        void EditorKeys()
        {
            if (Input.GetKeyDown(KeyCode.R)) ToggleRoom(); // In my room / back to the forest
            if (Input.GetKeyDown(KeyCode.P)) { if (_room) UseDoor(null); else ToggleRoom(); } // editor: step through the door (into your room first)
            if (Input.GetKeyDown(KeyCode.C) && _screen == Screen.Splash) ShowCircle(); // editor: Story Circle lobby
            if (Input.GetKeyDown(KeyCode.G)) StepThroughPortal(); // editor: step through the door, or back out (you can't walk here)
            if (Input.GetKeyDown(KeyCode.V) && _screen == Screen.Play) _player.SetHidden(!_player.Hidden); // hide / show the story panel
            switch (_screen)
            {
                case Screen.Splash:
                    if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.Space))
                    {
                        var p = ViewerOnGround;
                        if (!_room && VillageLayout.AtLocal(p)) OpenStories(true);
                        else if (_room || p.magnitude <= 9f) OpenStories(false);
                    }
                    break;
                case Screen.List:
                    if (_busy) break;
                    if (Input.GetKeyDown(KeyCode.RightArrow)) _list.Step(1);
                    if (Input.GetKeyDown(KeyCode.LeftArrow)) _list.Step(-1);
                    if (Input.GetKeyDown(KeyCode.Return)) _list.BeginFocused();
                    if (Input.GetKeyDown(KeyCode.Escape)) Go(Screen.Splash);
                    break;
                case Screen.Play:
                    if (_busy) break;
                    if (_tryOpen)
                    {
                        if (Input.GetKeyDown(KeyCode.Escape)) CloseTry();
                        for (var k = 0; k < 3; k++)
                            if (Input.GetKeyDown(KeyCode.Alpha1 + k))
                            {
                                var words = _tryFlow.Suggestions;
                                if (words != null && k < words.Length) _ = _tryFlow.UseWordAsync(words[k]);
                            }
                        break;
                    }
                    if (Playing)
                    {
                        if (Input.GetKeyDown(KeyCode.Escape)) { EndGames(); ReturnFromStoryGame(); }
                        break; // Space is the shout; P, T and M belong to the fight
                    }
                    if (!CircleGuest) // as the buttons: the host leads a circle
                    {
                        if (Input.GetKeyDown(KeyCode.Space)) _story.TogglePause();
                        if (Input.GetKeyDown(KeyCode.RightArrow)) _story.Jump(1);
                        if (Input.GetKeyDown(KeyCode.LeftArrow)) _story.Jump(-1);
                    }
                    else if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.RightArrow) || Input.GetKeyDown(KeyCode.LeftArrow)) ShowHostOnlyTip();
                    if (Input.GetKeyDown(KeyCode.H) && (InCircle ? _ask.State == AskState.Idle : _ask.CanBegin) && !InHutTelling()) StartAsk();
                    if (Input.GetKeyDown(KeyCode.T)) OpenTry();
                    if (Input.GetKeyDown(KeyCode.Q)) { _qDown = Time.time; AskTap(); }
                    if (Input.GetKeyUp(KeyCode.Q) && Time.time - _qDown > 0.5f && _ask.State == AskState.Listening) _ask.StopListening(); // hold-to-talk
                    for (var k = 0; k < 3; k++)
                        if (Input.GetKeyDown(KeyCode.Alpha1 + k))
                        {
                            var qs = _ask.Suggestions;
                            if (k < qs.Length) _ask.SubmitText(qs[k]);
                        }
                    if (Input.GetKeyDown(KeyCode.Escape))
                    {
                        if (_ask.State != AskState.Idle) { var line = _story.LineIndex; _ask.Cancel(); _story.Resume(line); }
                        else ExitPlay();
                    }
                    break;
            }
        }

        float _qDown;

        /// <summary>The old woman in the hut is telling you about a thing, or you're out on the trails: a raised hand is not for the fire.</summary>
        bool InHutTelling() => (_hut != null && _hut.Telling) || !_ui.gameObject.activeSelf;

        // Headset off, system menu or app switch: pause the story. It never resumes on its own.
        void OnApplicationPause(bool paused)
        {
            if (paused) _story?.Pause();
            else if (CircleGuest) _circle.CatchUp(); // back from the background: straight to where the host is now
        }
        void OnApplicationFocus(bool focus) { if (!focus && !Application.isEditor) _story?.Pause(); }

        void OnDestroy()
        {
            StopSync();
            Places.Leaving -= OnLeavingPlace;
            Places.Arrived -= OnArrivedPlace;
            if (Places.InCamp == (System.Func<string, bool>)HoldsPlace) { Places.InCamp = null; Places.TravelInCamp = null; }
            if (Places.NumberKeysTaken == (System.Func<bool>)NumberKeysTaken) Places.NumberKeysTaken = null;
            StoryRoom.Depth?.Invoke(false);
            DestroyDoors();
            _cts.Cancel();
            _cts.Dispose();
            _ask?.Cancel();
            if (_circle != null) { _ = _circle.LeaveAsync(); _circle.Dispose(); _circle = null; }
            EndVoiceShare();
            _tryFlow?.Cancel();
            _story?.Stop();
            AudioListener.volume = 1f;
            if (PinchPointer.Instance != null && _restoreReach > 0f) PinchPointer.Instance.MaxDistance = _restoreReach;
            if (_cam != null)
            {
                var cam = _cam.GetComponent<Camera>();
                if (cam != null && _restoreFar > 0f) cam.farClipPlane = _restoreFar;
            }
            if (_veilR != null) Destroy(_veilR.gameObject); // hangs off the camera, which the shell keeps alive
            if (_world != null) Destroy(_world.gameObject);
            if (_ui != null) Destroy(_ui.gameObject);
        }

        // ---------- in my room (3K) ----------

        /// <summary>
        /// The room button (or R in the editor): bring the current storyteller into the room, then return to the outdoor session.
        /// Elder sessions bring only the elder; fireside sessions keep the fire and its storyteller. Playback continues.
        /// </summary>
        void ToggleRoom()
        {
            if (_busy || _roomBusy || _away) return;
            StartCoroutine(_room ? LeaveRoom() : EnterRoom());
        }

        /// <summary>The floor under you: the rig's origin, or an eye height below the head when the tracking origin is at the eyes.</summary>
        float FloorHeight()
        {
            var head = _cam.position;
            var floor = _cam.parent != null ? _cam.root.position.y : head.y - seatedEyeHeight;
            return head.y - floor < 0.6f ? head.y - seatedEyeHeight : floor;
        }

        IEnumerator EnterRoom()
        {
            _roomBusy = true;
            // Check see-through can run without turning it on: it comes on behind the veil, once the forest goes. Toggling it
            // here would flicker it, and turning it off would blank a door that still looks back into the room.
            if (StoryRoom.Passthrough != null && !StoryRoom.Passthrough())
            {
                ShowRoomNote("This headset can't show see-through here, so your room can't show.", 5f);
                _roomBusy = false;
                yield break;
            }

            // read the room (Meta's scan; with none, Meta's own set-up flow asks the player to scan it, and we wait for them to come back)
            Task<RoomScan> scan = null;
            if (!_elderSession && StoryRoom.Scan != null)
            {
                try { scan = StoryRoom.Scan(); } catch (Exception e) { Debug.LogWarning("Hypa Stories: room scan: " + e.Message); }
            }
            if (scan != null)
            {
                ShowRoomNote("Looking at your room…", 0f);
                var t0 = Time.realtimeSinceStartup;
                while (!scan.IsCompleted && Time.realtimeSinceStartup - t0 < 600f) yield return null;
            }
            if (_away || _busy) { HideRoomNote(); _roomBusy = false; yield break; } // gone elsewhere meanwhile
            var found = scan != null && scan.Status == TaskStatus.RanToCompletion && scan.Result != null ? scan.Result : null;
            _roomScan = found;

            string note = null;
            RoomSpotPlan plan = default;
            float floorY = 0f;
            if (!_elderSession)
            {
                // where the fire goes: an open spot in the scanned room, else in front of you
                var head = _cam.position;
                var user = new Vector2(head.x, head.z);
                var fwd3 = _cam.forward; fwd3.y = 0f;
                var fwd = new Vector2(fwd3.x, fwd3.z);
                floorY = FloorHeight();
                if (found != null && found.Result == RoomScanResult.Found && found.Clearance != null)
                {
                    floorY = found.FloorY;
                    var spot = RoomSpot.Find(user, fwd, found.Clearance, found.Floor);
                    Debug.Log("Hypa Stories room: " + (spot.HasValue ? $"fire at {spot.Value.Fire}, gap {spot.Value.Gap:0.0} m, clearance {found.Clearance(spot.Value.Fire):0.00} m" : "no open spot found") + $", you at {user}, floor y {found.FloorY:0.00}");
                    if (spot.HasValue) plan = spot.Value;
                    else
                    {
                        plan = RoomSpot.InFront(user, fwd, RoomSpot.MinGap);
                        note = "There's no open floor in your room, so the fire is just in front of you.";
                    }
                }
                else
                {
                    plan = RoomSpot.InFront(user, fwd);
                    var why = found != null ? found.Result : RoomScanResult.Unavailable;
                    if (why == RoomScanResult.NoScan) note = "No room scan yet, so the fire is just in front of you. Scan your room in your headset's settings, then try again.";
                    else if (why == RoomScanResult.NoPermission) note = "Allow Hypa to see your room and the fire will find its spot. For now it's just in front of you.";
                }
            }

            // through the veil: the forest goes, your room shows, the fire is on its floor
            Run(0f, 0.45f, u => SetVeil(u), In);
            yield return new WaitForSeconds(0.5f);
            if (_away) { SetVeil(0f); _roomBusy = false; yield break; }
            StoryRoom.SetPassthrough?.Invoke(true);
            _room = true;
            _outdoorPosition = _world.position; _outdoorRotation = _world.rotation;
            _returnToRoom = false;
            _roomPlan = plan;
            _roomFloorY = floorY;
            _voice.SetOrigin(_elderSession ? _camp.Village.ElderMouth : _camp.Teller.Mouth);
            _spiritGame?.LetGoOfWorld(); // a fight going on hands the camp back first, then takes it again for the room
            _camp.SetRoom(true, _elderSession);
            StoryRoom.Depth?.Invoke(true);
            PlaceInRoom();
            SetRoomButtons(true);
            RefitGames();
            // The elder's room has no doorway. A portal left over from the village trip is removed; the fireside room gets a fresh one.
            string doorNote = null;
            if (_elderSession) DestroyDoors();
            else doorNote = ArmPortal();
            SnapPanels();
            Run(0.05f, 0.7f, u => SetVeil(1f - u), Out);
            if (note != null) ShowRoomNote(note, 7f); else ShowRoomNote(doorNote, 8f);
            yield return new WaitForSeconds(0.8f);
            _roomBusy = false;
        }

        IEnumerator LeaveRoom()
        {
            _roomBusy = true;
            Run(0f, 0.45f, u => SetVeil(u), In);
            yield return new WaitForSeconds(0.5f);
            if (_room)
            {
                ExitRoomNow();
                if (!_elderSession) Recenter(_screen == Screen.Splash ? CampWorld.SplashSeat : CampWorld.StorySeat);
                RefitGames();
                SnapPanels();
            }
            Run(0.05f, 0.7f, u => SetVeil(1f - u), Out);
            yield return new WaitForSeconds(0.8f);
            _roomBusy = false;
        }

        /// <summary>Back to the forest at once (the world around the fire returns; where the camp stands is the caller's to set).</summary>
        void ExitRoomNow(bool keepPortal = false)
        {
            if (!_room) return;
            if (!keepPortal) DestroyDoors();
            _room = false;
            _spiritGame?.LetGoOfWorld();
            _camp.SetRoom(false);
            if (!keepPortal) StoryRoom.SetPassthrough?.Invoke(false);
            if (_elderSession) _world.SetPositionAndRotation(_outdoorPosition, _outdoorRotation);
            StoryRoom.Depth?.Invoke(false);
            SetRoomButtons(false);
            HideRoomNote();
        }

        /// <summary>Every In my room button: the story panel, and the panels of the games after a story.</summary>
        void SetRoomButtons(bool inRoom)
        {
            _player.SetRoom(inRoom);
            _game?.SetInRoom(inRoom);
            _hatGame?.SetInRoom(inRoom);
            _drumGame?.SetInRoom(inRoom);
            _spiritGame?.SetInRoom(inRoom);
        }

        /// <summary>Place the fire and its storyteller on the scanned room floor.</summary>
        void PlaceInRoom()
        {
            if (_elderSession) return; // the elder keeps his outdoor pose in passthrough
            var away = new Vector3(_roomPlan.Away.x, 0f, _roomPlan.Away.y);
            _world.SetPositionAndRotation(new Vector3(_roomPlan.Fire.x, _roomFloorY, _roomPlan.Fire.y), Quaternion.LookRotation(away));
            _camp.SetTellerGap(_roomPlan.Gap);
            _camp.FaceTeller(_cam.position);
        }

        // ---------- portal: hut, village or camp (3L) ----------

        /// <summary>
        /// A doorway on every real door the scan found, each open and showing where it leads (live). With no door in the scan, one on a clear
        /// stretch of wall; with no scan, one in front of you. Three chips beside each switch the place. A step through goes in; a step back
        /// brings you home. Returns a line to show.
        /// </summary>
        string ArmPortal()
        {
            DestroyDoors();
            var head = _cam.position;
            var user = new Vector2(head.x, head.z);
            var fwd3 = _cam.forward; fwd3.y = 0f;
            var fwd = new Vector2(fwd3.x, fwd3.z);
            var fire = _roomPlan.Fire;
            var plans = new System.Collections.Generic.List<PortalPlan>();
            var note = "Step through the door to go where it shows.";
            var scanned = _roomScan != null && _roomScan.Result == RoomScanResult.Found && _roomScan.Surfaces != null && _roomScan.Surfaces.Count > 0 && _roomScan.Clearance != null;
            if (scanned)
            {
                plans = PortalSpot.Doors(user, _roomScan.Surfaces, _roomFloorY);
                if (plans.Count == 0)
                {
                    var found = PortalSpot.Find(user, fwd, _roomScan.Surfaces, _roomFloorY, _roomScan.Clearance, fire);
                    if (found.HasValue) { plans.Add(found.Value); note = "Your scan has no door, so there's a doorway on your wall. Step through it to go where it shows."; }
                    else { plans.Add(PortalSpot.InFront(user, fwd, _roomFloorY, fire)); note = "Your scan has no door and no clear wall, so the doorway is just in front of you. Step through it."; }
                }
            }
            else plans.Add(PortalSpot.InFront(user, fwd, _roomFloorY, fire));
            foreach (var plan in plans)
            {
                Debug.Log($"Hypa Stories portal: {plan.Kind}{(plan.Scanned ? "" : " (in front of you)")} at {plan.Base}, facing {plan.Normal}, {plan.Width:0.00} x {plan.Height:0.00} m");
                AddDoor(plan);
            }
            PaintChips();
            _portalQuietUntil = Time.time + 1.5f;
            _audio.PortalOpen();
            return note;
        }

        void AddDoor(PortalPlan plan)
        {
            var d = new DoorPortal { Plan = plan };
            d.Portal = StoryPortal.Create(assets.portal != null ? assets.portal : Shader.Find("HypaStories/Portal"),
                assets.portalHole != null ? assets.portalHole : Shader.Find("HypaStories/PortalHole"), plan, () => UseDoor(d), CycleDestination);
            d.Portal.Link = () => PortalLink(d);
            d.Portal.Fog = () => _camp.ForestFog;
            d.Portal.Show();
            BuildChips(d);
            _doors.Add(d);
        }

        /// <summary>The real doorway linked to the chosen place's doorway in the camp's world (null when there is nothing to show).</summary>
        Matrix4x4? PortalLink(DoorPortal d)
        {
            if (!_room || d.Portal == null || !d.Portal.Opening) return null;
            var real = PortalDestinations.Frame(d.Plan.Base, d.Plan.Normal);
            return PortalDestinations.Link(real, PortalDestinations.DoorWorld(_world.localToWorldMatrix, _dest));
        }

        // the sign over a door: Hut, Village, Campfire (solid glass, like the other menus), mounted just above the door. It turns to face you.
        void BuildChips(DoorPortal d)
        {
            var p = d.Plan;
            const float W = 0.64f, H = 0.17f;
            d.Chips = new GameObject("Portal Bar").transform;
            d.Chips.SetParent(d.Portal.transform, false);
            d.Chips.localPosition = new Vector3(0f, p.Height + 0.1f + H * 0.5f, 0.04f); // a sign over the door (FaceBars keeps it just above the top)
            Kit.Panel(d.Chips, "Bar", Vector3.zero, new Vector2(W, H), 0.05f, KitTheme.GlassTop, KitTheme.GlassBottom, KitTheme.Hairline, 10, 0.5f);
            Kit.Text(d.Chips, "Where to?", 0.02f, new Vector3(0f, 0.056f, -0.004f), new Vector2(0.5f, 0.035f), KitTheme.Dim);
            d.Buttons = new KitButton[PortalDestinations.All.Length];
            for (var i = 0; i < d.Buttons.Length; i++)
            {
                var dest = PortalDestinations.All[i];
                d.Buttons[i] = Kit.Button(d.Chips, new Vector3((i - 1) * 0.205f, -0.012f, -0.004f), new Vector2(0.195f, 0.075f), PortalDestinations.Label(dest),
                    PortalDestinations.Icon(dest), KitStyle.Ghost, () => ChooseDestination(dest), null, 0.022f);
            }
        }

        void ChooseDestination(PortalDestination dest)
        {
            if (_busy || _roomBusy || !_room || _dest == dest) return;
            _dest = dest;
            _audio.Tap();
            foreach (var d in _doors) if (d.Portal != null) d.Portal.Dip();
            PaintChips();
        }

        /// <summary>Turns each bar toward you (level) and makes it bigger the further you are, so it reads from across the room.</summary>
        void FaceBars()
        {
            var head = _cam.position;
            foreach (var d in _doors)
            {
                if (d.Chips == null || !d.Chips.gameObject.activeInHierarchy) continue;
                var to = d.Chips.position - head;
                var dist = to.magnitude;
                to.y = 0f;
                if (to.sqrMagnitude > 1e-4f) d.Chips.rotation = Quaternion.LookRotation(to.normalized);
                var k = Mathf.Clamp(dist / 2.5f, 0.85f, 1.4f);                     // about the door's width at a few metres
                d.Chips.localScale = Vector3.one * k;
                var lp = d.Chips.localPosition;
                d.Chips.localPosition = new Vector3(0f, d.Plan.Height + 0.1f + 0.085f * k, lp.z);   // its bottom edge stays just over the door
            }
        }

        /// <summary>The door itself was pinched: the next place (hut, village, campfire, round again).</summary>
        void CycleDestination()
        {
            if (_busy || _roomBusy || !_room) return;
            var all = PortalDestinations.All;
            _dest = all[(System.Array.IndexOf(all, _dest) + 1) % all.Length];
            _audio.Tap();
            foreach (var d in _doors) if (d.Portal != null) d.Portal.Dip();
            PaintChips();
        }

        void PaintChips()
        {
            foreach (var d in _doors)
            {
                if (d.Buttons == null) continue;
                for (var i = 0; i < d.Buttons.Length; i++)
                {
                    if (d.Buttons[i] == null) continue;
                    var on = PortalDestinations.All[i] == _dest;
                    d.Buttons[i].Style = on ? KitStyle.Primary : KitStyle.Ghost;
                    d.Buttons[i].Selected = on;
                }
            }
        }

        void DestroyDoors()
        {
            _returnToRoom = false;
            _prevDepth = float.NaN;
            _through = null;
            foreach (var d in _doors) if (d.Portal != null) Destroy(d.Portal.gameObject);
            _doors.Clear();
            _camp?.SetViewer(null);
            if (!_room) StoryRoom.SetPassthrough?.Invoke(false); // no door looks back into the room any more: the forest draws its own sky
        }

        /// <summary>The door nearest your head.</summary>
        DoorPortal NearestDoor()
        {
            DoorPortal best = null; var bd = float.MaxValue;
            foreach (var d in _doors)
            {
                var dist = (d.Plan.Base - _cam.position).sqrMagnitude;
                if (dist < bd) { bd = dist; best = d; }
            }
            return best;
        }

        /// <summary>Per frame: the pull as you near a doorway, the camp's draw distance for the view through it, and the step in or back.</summary>
        void UpdatePortal(float dt)
        {
            var head = _cam.position;
            if (_room && _doors.Count > 0)
            {
                FaceBars();
                var near = NearestDoor();
                var link = near != null ? PortalLink(near) : null;
                _camp.SetViewer(link.HasValue ? _world.InverseTransformPoint(link.Value.MultiplyPoint(head)) : (Vector3?)null);
            }
            if (_busy || _roomBusy) return;
            if (_room)
            {
                foreach (var d in _doors)
                {
                    if (d.Portal == null || !d.Portal.Opening) continue;
                    var l = PortalSpot.Local(d.Plan, head);
                    d.Portal.SetPull(PortalSpot.Pull(l.z, l.x, d.Plan.Width));
                    if (Time.time < _portalQuietUntil || Playing) { d.Prev = l.z; continue; }
                    if (!float.IsNaN(d.Prev) && PortalSpot.SteppedIn(d.Prev, l.z, l.x, l.y, d.Plan.Width, d.Plan.Height, -PortalSpot.Through)) { d.Prev = float.NaN; UseDoor(d, steppedThrough: true); return; }
                    d.Prev = l.z;
                }
            }
            else if (_returnToRoom && _through != null)
            {
                var here = _world.InverseTransformPoint(head);
                var v = new Vector2(here.x, here.z) - PortalDestinations.Door(_dest);
                var dir = PortalDestinations.DoorDir(_dest);
                var depth = Vector2.Dot(v, dir);                          // + = outside, the room's side
                var across = Vector2.Dot(v, new Vector2(dir.y, -dir.x));
                if (Time.time >= _portalQuietUntil && !float.IsNaN(_prevDepth) && PortalSpot.SteppedOut(_prevDepth, depth, across, _through.Plan.Width)) { _prevDepth = float.NaN; UseDoor(null); return; }
                _prevDepth = depth;
            }
        }

        /// <summary>
        /// A step through a door (or pinching its glass, or P in the editor): into the place it shows. From inside, a step back (or G) brings you
        /// home. <paramref name="door"/> null = the nearest.
        /// </summary>
        void UseDoor(DoorPortal door, bool steppedThrough = false)
        {
            if (_busy || _roomBusy || _away || Playing) return;
            if (_room)
            {
                door = door ?? NearestDoor();
                if (door != null && door.Portal != null && door.Portal.Opening) StartCoroutine(EnterDestination(door, steppedThrough));
            }
            else if (_returnToRoom) StartCoroutine(BackToTheRoom());
        }

        void StepThroughPortal() => UseDoor(null);

        /// <summary>
        /// A soft flash and you are in the place, just inside its doorway, which is laid on the real door: you see your room through it, and
        /// stepping back over it takes you home. (Pinched from afar or by key, the doorway comes to you, a step in front of your head.)
        /// </summary>
        IEnumerator EnterDestination(DoorPortal door, bool steppedThrough)
        {
            _roomBusy = true;
            _audio.PortalPass();
            Run(0f, 0.22f, u => SetVeil(u), In);
            yield return new WaitForSeconds(0.26f);
            if (_away) { SetVeil(0f); _roomBusy = false; yield break; }
            ExitRoomNow(keepPortal: true);
            var at = door.Plan;
            if (!steppedThrough)
            {
                var depth = PortalSpot.Local(at, _cam.position).z;
                at.Base += at.Normal * (depth + PortalSpot.Through); // bring the doorway to a seated player
            }
            var pose = PortalSpot.WorldPose(at, PortalDestinations.Door(_dest), PortalDestinations.DoorDir(_dest));
            _world.SetPositionAndRotation(pose.position, pose.rotation);
            _through = door;
            foreach (var d in _doors)
            {
                if (d != door) { d.Portal.gameObject.SetActive(false); continue; }
                d.Portal.transform.position = at.Base;
                d.Portal.SetHole(true);
                if (d.Chips != null) d.Chips.gameObject.SetActive(false); // the plate
            }
            _returnToRoom = true; _prevDepth = float.NaN; _portalQuietUntil = Time.time + 0.8f;
            SnapPanels();
            Run(0.05f, 0.5f, u => SetVeil(1f - u), Out);
            yield return new WaitForSeconds(0.6f);
            _roomBusy = false;
        }

        /// <summary>Stop the elder's visit and return to the camp splash. He stays in the village.</summary>
        void EndElderVisit()
        {
            if (!_elderSession) return;
            _elderSession = false;
            if (_tryOpen) HideTryNow();
            _ask.Cancel();
            _voice.StopAll();
            if (_story.Live) _story.Stop();
            _audio.SetStorm(0f);
            _audio.SetScene(StoryAudio.Splash, 0.6f);
            _camp.SetStory(null);
            _camp.Dim = 0f;
            _boost = 1f;
            _gatherTarget = 0f;
            _player.Root.gameObject.SetActive(false);
            _list.Root.gameObject.SetActive(false);
            _prep.Set(0f);
            _splash.Brand.gameObject.SetActive(true);
            _splash.SetAlpha(1f);
            _splash.Follow.Snap();
            // In the room the fire and its ring were already put away with the village. Outside, the splash shows the ring, not the storyteller.
            if (!_room)
            {
                _camp.Teller.gameObject.SetActive(false);
                _camp.PortalRing.gameObject.SetActive(true);
            }
            _camp.RingBurst = 0f;
            _screen = Screen.Splash;
            _busy = false;
            UpdateNarrationAudio();
        }

        IEnumerator BackToTheRoom()
        {
            if (_elderSession) EndElderVisit(); // his story does not follow you home
            _roomBusy = true;
            _audio.PortalPass();
            Run(0f, 0.22f, u => SetVeil(u), In);
            yield return new WaitForSeconds(0.26f);
            if (_away) { SetVeil(0f); _roomBusy = false; yield break; }
            _returnToRoom = false;
            _room = true;
            StoryRoom.SetPassthrough?.Invoke(true);
            _camp.SetRoom(true);
            StoryRoom.Depth?.Invoke(true);
            PlaceInRoom();
            SetRoomButtons(true);
            RefitGames();
            foreach (var d in _doors)
            {
                d.Portal.gameObject.SetActive(true);
                d.Portal.transform.position = d.Plan.Base;
                d.Portal.SetHole(false);
                d.Portal.Show();
                d.Prev = float.NaN;
                if (d.Chips != null) d.Chips.gameObject.SetActive(true);
            }
            _through = null;
            _prevDepth = float.NaN; _portalQuietUntil = Time.time + 1.2f;
            SnapPanels();
            Run(0.05f, 0.5f, u => SetVeil(1f - u), Out);
            yield return new WaitForSeconds(0.6f);
            _roomBusy = false;
        }

        /// <summary>
        /// How a game should lay itself out now: as built in the forest, or pulled in to your room's real distances. If you've walked
        /// well round the fire since it was placed, the camp turns (round the fire, which stays put) so the game is in front of you.
        /// </summary>
        GameFit CurrentFit()
        {
            if (!_room) return GameFit.Forest;
            var head = new Vector2(_cam.position.x, _cam.position.z);
            var toFire = _roomPlan.Fire - head;
            if (toFire.sqrMagnitude > 0.04f && Vector2.Angle(toFire, _roomPlan.Away) > 30f)
            {
                _roomPlan = new RoomSpotPlan(_roomPlan.Fire, toFire.normalized, _roomPlan.Gap, _roomPlan.Scanned);
                PlaceInRoom();
            }
            return GameFit.InRoom(toFire.magnitude, _roomPlan.Gap);
        }

        /// <summary>A game going on when you switch worlds carries on, laid out for the new one.</summary>
        void RefitGames()
        {
            if (_game != null && _game.Active) _game.Fit(CurrentFit());
            if (_hatGame != null && _hatGame.Active) _hatGame.Fit(CurrentFit());
            if (_drumGame != null && _drumGame.Active) _drumGame.Fit(CurrentFit());
        }

        /// <summary>A line in front of you for <paramref name="seconds"/> (0 = until hidden).</summary>
        void ShowRoomNote(string text, float seconds)
        {
            _roomNoteText.text = text;
            _roomNote.Refresh();
            _roomNote.Set(1f);
            var id = ++_roomNoteId;
            if (seconds > 0f) At(seconds, () => { if (id == _roomNoteId) HideRoomNote(); });
        }

        string CircleLink() => RoomCode.Link(RoomCode.SiteOf(Application.absoluteURL) ?? RoomCode.DefaultSite, _circle.Code);

        /// <summary>Keeps the circle's code in front of you until you leave, with buttons to copy it (or its join link) to send to a friend.</summary>
        void ShowCircleCode()
        {
            if (!InCircle) return;
            _codeChipText.text = "Circle " + _circle.Code;
            _copyCode.SetLabel("Copy code");
            _copyLink.SetLabel("Copy link");
            _codeChip.Refresh();
            _codeChip.Set(1f);
            if (_codeCorner != null)
            {
                var view = _cam != null ? _cam.GetComponent<Camera>() : null;
                if (view != null) _codeCorner.Place(view);
            }
            else _codeFollow.Snap();
        }

        void CopyCircle(bool link)
        {
            if (!InCircle) return;
            GUIUtility.systemCopyBuffer = link ? CircleLink() : _circle.Code;
            (link ? _copyLink : _copyCode).SetLabel("Copied");
            var id = ++_copiedId;
            At(1.5f, () => { if (id == _copiedId && _copyCode != null) { _copyCode.SetLabel("Copy code"); _copyLink.SetLabel("Copy link"); } });
        }

        void HideRoomNote()
        {
            _roomNoteId++;
            _roomNote.Set(0f);
        }

        // ---------- walking about ----------

        /// <summary>
        /// Left thumbstick walks (where you look), right thumbstick snap-turns; WASD in the editor. The world moves, not the rig, so
        /// it works under the shell too. You stay within <see cref="walkRadius"/> of the fire and can't walk into it.
        /// </summary>
        void Locomotion(float dt)
        {
            if (Playing) return; // the fight is staged at the seat
            var move = StoryInput.Move?.Invoke() ?? Vector2.zero;
            if (Application.isEditor)
            {
                if (Input.GetKey(KeyCode.W)) move.y += 1f;
                if (Input.GetKey(KeyCode.S)) move.y -= 1f;
                if (Input.GetKey(KeyCode.D)) move.x += 1f;
                if (Input.GetKey(KeyCode.A)) move.x -= 1f;
            }
            if (move.sqrMagnitude > 0.02f)
            {
                move = Vector2.ClampMagnitude(move, 1f);
                var yaw = Quaternion.Euler(0f, _cam.eulerAngles.y, 0f);
                _world.position -= yaw * new Vector3(move.x, 0f, move.y) * moveSpeed * dt;
            }
            var turn = StoryInput.Turn?.Invoke() ?? 0f;
            if (_turnArmed && Mathf.Abs(turn) > 0.7f)
            {
                _turnArmed = false;
                _world.RotateAround(new Vector3(_cam.position.x, _world.position.y, _cam.position.z), Vector3.up, -Mathf.Sign(turn) * snapTurn);
            }
            else if (Mathf.Abs(turn) < 0.3f) _turnArmed = true;
        }

        /// <summary>
        /// Keeps the viewer inside the clearing: within <see cref="walkRadius"/> of the fire, out of the fire itself, and between
        /// just above the ground and <see cref="maxEyeHeight"/>. Moves the world, so it holds however the head got there.
        /// </summary>
        void KeepInBounds()
        {
            var local = _world.InverseTransformPoint(_cam.position);
            if (local.y > maxEyeHeight) _world.position += Vector3.up * (local.y - maxEyeHeight);
            else if (local.y < 0.3f) _world.position -= Vector3.up * (0.3f - local.y);
            // the clearing (out of the fire), the trail to the hut, its doorway and the inside; never through the hut's walls
            var p = new Vector2(local.x, local.z);
            var q = Grounds.Clamp(p, walkRadius);
            if ((q - p).sqrMagnitude < 1e-8f) return;
            _world.position += _world.TransformVector(new Vector3(p.x - q.x, 0f, p.y - q.y));
        }

        // ---------- the trail to the hut (3G) ----------

        /// <summary>
        /// Out on a trail the campfire's panels step aside (they belong to the fire). At the hut's door and the village gate the
        /// place row shows, the way Gather round greets you at the fire: Back, the other places, and the one you're at in the middle.
        /// </summary>
        void BuildDoorRows()
        {
            System.Action back = HypaShell.Instance != null ? (System.Action)(() => HypaShell.Instance.ExitToHome()) : null;
            AddDoorRow(HutDoorRow, "The hut", HutTrailLayout.AtDoor, row =>
                PlaceButtons.Add(row, PlaceIds.Hut, back, BackToTheFire, StepInside, () => Places.GoTo(PlaceIds.Gathering)));
            AddDoorRow("Village Gate Buttons", "The village", VillageLayout.AtGate, row =>
                PlaceButtons.Add(row, PlaceIds.Gathering, back, BackToTheFire, () => Places.GoTo(PlaceIds.Hut), MeetTheLocals));
            AddDoorRow("Elder Buttons", "Stories with the elder", VillageLayout.AtLocal, row =>
                PlaceButtons.Add(row, PlaceIds.Gathering, back, BackToTheFire, () => Places.GoTo(PlaceIds.Hut), () => OpenStories(true), "Narrate story"), true);
        }

        const string HutDoorRow = "Hut Door Buttons";

        void AddDoorRow(string name, string title, System.Func<Vector2, bool> at, System.Action<Transform> buttons, bool elderRow = false)
        {
            var row = new GameObject(name).transform;
            row.SetParent(transform, false);
            Kit.Text(row, title, 0.02f, new Vector3(0f, 0.058f, 0f), new Vector2(0.5f, 0.03f), KitTheme.Dim);
            buttons(row);
            var f = row.gameObject.AddComponent<FollowView>();
            f.Distance = SplashView.RowDistance; f.Height = SplashView.RowHeight; // the same place as the campfire's row
            var g = row.gameObject.AddComponent<KitGroup>();
            g.Refresh();
            g.Set(0f);
            row.gameObject.SetActive(false);
            _doorRows.Add(new DoorRow { Row = row, Group = g, At = at, ElderRow = elderRow });
        }

        /// <summary>The places the camp holds in its own world: the fire, the hut and the village, at the ends of their trails.</summary>
        static bool HoldsPlace(string id) => id == PlaceIds.Camp || id == PlaceIds.Hut || id == PlaceIds.Gathering;

        /// <summary>A place button pressed while you're in the camp's world: through the veil to the fire, the hut's door or the village gate.</summary>
        void TravelInCamp(string id)
        {
            if (id == PlaceIds.Hut) TravelTo(HutTrailLayout.FrontOfDoor, HutTrailLayout.Hut);
            else if (id == PlaceIds.Gathering) TravelTo(VillageLayout.FrontOfGate, VillageLayout.Plaza);
            else BackToTheFire();
        }

        /// <summary>Step inside, at the door: a step into the room, facing the old woman and her household things (<see cref="HutVisit"/>).</summary>
        void StepInside() => TravelTo(HutTrailLayout.Hut + HutTrailLayout.DoorDir * 1.15f, HutTrailLayout.Hut - HutTrailLayout.DoorDir);

        /// <summary>Meet the locals, at the gate: in front of the elder by the fence, where the story prompt appears.</summary>
        void MeetTheLocals() => TravelTo(VillageLayout.MeetSpot, VillageLayout.Local);

        /// <summary>Through the veil, stand at <paramref name="at"/> looking toward <paramref name="look"/> (camp ground, x and z).</summary>
        void TravelTo(Vector2 at, Vector2 look)
        {
            if (_busy) return;
            _busy = true;
            _audio.Tap();
            Run(0f, 0.45f, u => SetVeil(u), In);
            At(0.5f, () => { StandAt(at, look); SnapPanels(); });
            Run(0.55f, 0.6f, u => SetVeil(1f - u), Out);
            At(1.2f, () => _busy = false);
        }

        void SnapPanels()
        {
            if (_screen == Screen.Splash) _splash.Follow.Snap();
            else if (_screen == Screen.List) _list.Follow.Snap();
            else _player.Follow.Snap();
            foreach (var d in _doorRows) if (d.Row.gameObject.activeSelf) d.Row.GetComponent<FollowView>().Snap();
        }

        /// <summary>
        /// A button in another place asked for the hut or the village: stand there. Returns true when a spot was waiting.
        /// The camp's own arrival (the seat by the fire) leaves it false.
        /// </summary>
        bool ApplyCampSpot()
        {
            var spot = Places.TakeCampSpot();
            if (spot == PlaceIds.Hut) { StandAt(HutTrailLayout.FrontOfDoor, HutTrailLayout.Hut); return true; }
            if (spot == PlaceIds.Gathering) { StandAt(VillageLayout.FrontOfGate, VillageLayout.Plaza); return true; }
            return false;
        }

        /// <summary>Put the head at <paramref name="at"/> on the camp ground, looking toward <paramref name="look"/>. The world moves, not the rig.</summary>
        void StandAt(Vector2 at, Vector2 look)
        {
            if (_room) ExitRoomNow(); // out on the trails you're in the forest
            else if (_returnToRoom) DestroyDoors();
            var head = _cam.position;
            var floor = _cam.parent != null ? _cam.root.position.y : head.y - seatedEyeHeight;
            if (head.y - floor < 0.6f) floor = head.y - seatedEyeHeight;
            var headFwd = _cam.forward; headFwd.y = 0f;
            if (headFwd.sqrMagnitude < 1e-4f) headFwd = Vector3.forward;
            var want = new Vector3(look.x - at.x, 0f, look.y - at.y);
            if (want.sqrMagnitude < 1e-6f) want = Vector3.forward;
            var worldRot = Quaternion.LookRotation(headFwd.normalized) * Quaternion.Inverse(Quaternion.LookRotation(want.normalized));
            _world.SetPositionAndRotation(new Vector3(head.x, floor, head.z) - worldRot * new Vector3(at.x, 0f, at.y), worldRot);
        }

        /// <summary>Campfire, from the hut's door or the village gate: through the veil, back to your spot facing the fire.</summary>
        void BackToTheFire()
        {
            if (_busy) return;
            _busy = true;
            _audio.Tap();
            Run(0f, 0.45f, u => SetVeil(u), In);
            At(0.5f, () =>
            {
                if (_returnToRoom) DestroyDoors();
                Recenter(_screen == Screen.Splash ? CampWorld.SplashSeat : CampWorld.StorySeat);
                SnapPanels();
            });
            Run(0.55f, 0.6f, u => SetVeil(1f - u), Out);
            At(1.2f, () => _busy = false);
        }

        void TrailPanels(float dt)
        {
            var v = ViewerOnGround;
            // the fire's panels: shown in the clearing, put away out on the trails
            var far = !_room && v.magnitude > 9f;
            var showUi = !far || _elderSession;
            if (_ui.gameObject.activeSelf != showUi)
            {
                _ui.gameObject.SetActive(showUi);
                if (showUi) SnapPanels();
            }
            // The list and player may follow an elder session; Gather round still belongs to the clearing.
            _splash.PromptAway = far;
            // shown with the floating title, and under the Story Circle lobby (which fades the title away)
            _splash.Prompt.gameObject.SetActive(!far && (_splash.Brand.gameObject.activeSelf || (_circleView != null && _circleView.Shown)));
            // a place's row, at its door
            var elderUiOpen = _elderSession && (_screen != Screen.Splash || _busy);
            foreach (var d in _doorRows)
            {
                d.Shown = Approach(d.Shown, PlaceRowShown(_room, d.At(v), d.ElderRow, elderUiOpen) ? 1f : 0f, 6f, dt);
                var on = d.Shown > 0.01f;
                if (d.Row.gameObject.activeSelf != on)
                {
                    d.Row.gameObject.SetActive(on);
                    if (on) d.Row.GetComponent<FollowView>().Snap();
                }
                if (on) d.Group.Set(d.Shown);
                // the hut's language chips sit under its door row on a phone, centred on it (the row is not centred on its origin)
                if (d.Row.name == HutDoorRow && _hut != null)
                    _hut.SetDoorRow(d.Shown > 0.5f, PlaceButtons.CenterX(PlaceIds.Hut, HypaShell.Instance != null));
            }
        }
    }
}
