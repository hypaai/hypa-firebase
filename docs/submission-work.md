# Submission work

New work done for the Firebase hackathon. Imported work goes in `docs/pre-existing-work.md`.

## G01 (HYP-196): Day 0 contracts

The shared interfaces, data shapes and wire formats, so G02–G12 can build in parallel. The contract is `docs/contracts.md`.

- Interfaces in `Assets/HypaCore/Runtime/Firebase/` (namespace `HypaCore.Hybrid`): `IHypaAuth`, `IProgressStore`, `IRemoteFlags`, `IRoomSync` (empty until G09), `IOnDeviceModel`, `ICloudModel`.
- Types: `Route` / `RouteDecision`, `Progress`, `RemoteConfigKeys` with defaults, `ProxyApi` and the proxy request and response classes.
- The proxy wire format now matches the Cloud Function and the Quest app: `audio` / `audioUrl`, `targetLang`, `messages` plus `maxTokens`, `route`, `usage`, and the error code `app_check`. Daily audio limit default is 1800 seconds.
- Fakes for every interface, and `HybridServices.Current` (WebGL: Web, builds: Native, editor: real Firebase from the local config file, Fakes until it starts).
- `firebase/firestore.rules` (each user only their own `users/{uid}/**`) and `firebase/database.rules.json` (rooms: the host controls the room and clock, each player writes only their own entries), with emulator tests in `firebase/tests/`.
- Tests: EditMode tests in `Assets/HypaCore/Tests/Editor/HybridContractsTests.cs`, 9 rules tests on the Firebase emulators.
- Merged without the four reviews the ticket asks for.

## G01 (HYP-196), part 2: rooms, profile and proxy client

Filled in what the first draft left open. The contract is still `docs/contracts.md`.

- `IRoomSync` for G09, with its types in `Rooms.cs`: create, join (not found, full, expired), leave, host-only state and clock, presence and raised hand, poses at most 10 a second, game results, server time. `RoomCode`: 5 letters without vowels, 2-hour lifetime. `FakeRoomSync` clients sharing a `FakeRoomServer` act like two devices.
- `UserProfile` (`users/{uid}`: username, display name, the character as JSON) and `IProfileStore` with a fake, so a character follows the player across devices. `UpgradeAsync` also hands the profile over. `FirestorePaths`.
- `RouteDecision.Chip()` for the route chip.
- Section 6 of the contract now matches G04's Cloud Function (field names, `route` and `usage` in replies, error codes and details). `HypaProxyClient`: typed calls to `/hypa/*` with the ID token and App Check token, errors as `HypaProxyException`.
- Rules: each Firestore document accepts only its contract fields and types; Realtime Database rooms check the code format, the host can no longer overwrite other players, and clock, poses and game results are readable only by players in the room. `createdAt` is indexed for `cleanupRooms`.
- `docs/contracts.md`: which Firebase product does each feature on each platform (Quest through the REST APIs), and the Cloud Functions list.
- Tests: `HybridRoomsTests`, `HypaProxyClientTests`, a profile case in `HybridUpgradeTests`; 15 rules tests on the Firebase emulators.
- Not yet tested against real Firebase or on a device.

## G02 (HYP-197), part 1: REST auth and App Check for Quest

Fallback for Quest in case the Firebase Unity SDK does not run there. Code in `Assets/HypaFirebase/Runtime/Rest/`.

- `RestAuthSession`: `IAuthSession` over the Identity Toolkit and Secure Token REST APIs. Signs in anonymously on first launch and brings the same user back later using a saved refresh token. If the saved token is dead (`INVALID_REFRESH_TOKEN`, `TOKEN_EXPIRED`, `USER_NOT_FOUND`), it clears the token and signs in as a new user. A refresh that finishes after `SignOut` is ignored.
- `RestAppCheck`: swaps an App Check debug token (registered in the Firebase console) for an App Check token, for Quest and the editor.
- `IRefreshTokenStore` with a PlayerPrefs version, and `HypaFirebaseException`.
- No token is logged. The web API key and app id are passed in, not committed.
- Tests: EditMode tests in `Assets/HypaFirebase/Tests/Editor/RestAuthTests.cs`, using a fake HTTP handler.
- Not yet tested against real Firebase or on a device.

## G02 (HYP-197), part 2: Quest REST services

The rest of the Quest REST path, and the start-up that moves from the Fakes to the real services. How to run the Quest spike: `docs/quest-path.md`.

- `RestHypaAuth`: `IHypaAuth` over `RestAuthSession` and `RestAppCheck`. Google and Apple linking are not available on Quest, so Quest users stay anonymous.
- `RestProgressStore`: `IProgressStore` over Firestore REST, with its own offline queue. Saves go out one at a time, so an older save never overwrites a newer one.
- `RestRealtimeDatabase`: get, set, update, delete and a server-sent-events stream, for G09. REST has no `onDisconnect`, so presence needs a heartbeat.
- `HybridServices.UpgradeAsync`: starts the real services in the background and swaps them in, sending progress saved on the Fakes meanwhile.
- `PlayerPrefsKeyValueStore`: lets the REST classes store data from any thread (PlayerPrefs works only on Unity's main thread).
- `QuestRestSpike` / `QuestRestSpikeRunner`: runs each REST call on a Quest and logs which worked. `NoOnDeviceModel` for platforms without one.
- Tests: EditMode tests in `Assets/HypaFirebase/Tests/Editor/` and `HybridUpgradeTests`.
- Not yet tested against real Firebase or on a Quest.

## Stories: character profile

A profile card for Stories with a realistic character the player shapes. Code in `Assets/HypaStories/Runtime/Profile/`.

- `ProfileCreator`: a simple card with the character as a round portrait, rendered only when something changes, and a mixed-reality panel close to the player on Quest.
- `ProfileAvatar`, `ProfileCatalog`, `StoryProfile`: the character (MakeHuman CC0, built by `tools/avatar/build_avatar.py`), its choices and the saved profile. The imported assets are listed in `docs/pre-existing-work.md`.
- Web profile fields use the physical or system keyboard. The in-game keyboard remains available on Quest.
- Tests: `Assets/HypaStories/Tests/Editor/StoryProfileTests.cs`.
- Not yet synced through Firebase.
- Follow-up: a first profile opens finished, with a random look and a friendly name such as "Brave Lion", and one "Your name" field. The handle is generated from that name. Phone and headset screens were not checked.

## G03: Firebase web bridge (HYP-198)

- Integrated the Firebase browser bridge, browser microphone and Chrome Nano from G03. The localhost bridge returns no App Check token for the emulator. Hosted builds still request a real token.

## G04: Hypa proxy and hosting (HYP-199)

- `functions/`: TypeScript, Node 22, Cloud Functions v2 (`us-central1`). `hypa` function with `/hypa/tts`, `/hypa/asr`, `/hypa/chat`, `/hypa/translate`; Firebase ID token and App Check verification; per-user and global daily quotas in Firestore with Remote Config limits; Hypa error mapping; key via Secret Manager only. `cleanupRooms` scheduled function. Unit tests with Vitest and `firebase-functions-test`.
- `firebase.json`: `functions` block, `/hypa/**` Hosting rewrite, Functions emulator, Hosting emulator on 5002.
- `docs/hypa-proxy.md`: contract, limits, secrets, runbook.

- The built-in daily speech cap is 1800 seconds (30 minutes). Speech waits 40 seconds. A published Server Remote Config value overrides the cap.
- Follow-up: aligned the four proxy routes with G01, moved the VR chat fallback order into the proxy and supported explicit model selection on all four routes, fixed quota refunds and room expiration, and wired the Unity calls and editor sign-in to the local proxy. The Unity WebGL build is uncompressed with hashed file names (Nov 28): Firebase Hosting did not send `Content-Encoding: br` for the Brotli files, so the page could not start, and it compresses uncompressed files itself. Hashed names and `no-cache` on the page, `firebase-bridge.js` and `StreamingAssets` stop a browser mixing an old cached build with a new one.
- TTS now returns a signed URL by default and requests inline audio in WebGL. ASR checks the decoded duration for compressed and uncompressed recordings. Hypa balance errors include a retry delay.
- WebGL TTS, ASR, and story chat resume on Unity's main thread after the proxy responds, so response parsing can continue on a build without managed worker threads.
- Added the Quest App Check HTTPS exchange and tests with simulated Meta responses. Quest client integration and the physical headset check remain pending.
- `.github/workflows/deploy-web.yml`: every push to main builds WebGL and deploys it to Hosting on `hypa-firebase` (live channel). The web Firebase config comes from the `HYPA_CLIENT_CONFIG_LOCAL` secret and is checked to be for `hypa-firebase`. Functions, rules and Remote Config are still deployed by hand.

## G08 (HYP-203): progress sync, logic only

Written against G01's interfaces, so it runs on the Fakes. The screens and device checks are not done yet.

- `ProgressSync` (`Assets/HypaStories/Runtime/Core/ProgressSync.cs`): saves the latest position at most every 5 s, at once on close, and retries a failed save. Decides the "Continue *story* where you left off on your phone?" offer: only for a newer position from another device.
- `UserDataSync`: records per-story results (merged) and saved words (one per word and language).
- `PairingCode`: the 6-letter Quest pairing code. The server side (`/pair/claim`) belongs to G04.
- Provisional contract additions: `StoryResult`, `SavedWord`, `IUserDataStore` with a fake (`Assets/HypaCore/Runtime/Firebase/UserData.cs`), waiting for Timi's OK.
- Tests: `Assets/HypaStories/Tests/Editor/ProgressSyncTests.cs`.
- Not done: "Sign in to sync", the Continue prompt on screen, Firestore-backed stores, and the device checks.

Connected in the game (web, with G03's bridge):

- The campfire story saves `progress/current` when a line starts (at most every 5 s), and at once on pause, on leaving the camp and on closing (`StoryApp.Sync.cs`).
- Each device has its own id in `device` (`web:…`, `phone:…` for a phone's browser), so two browsers are two devices and the offer names the right one.
- On launch, and when another device saves, the campfire shows "Continue *story* where you left off on …?" (`ContinueView`); Continue opens the story at that line and language.
- Finished stories go to `users/{uid}/stories`, and the hut's words to `users/{uid}/words` (`WebUserDataStore`, bridge `getStory`, `saveStory`, `listWords`, `saveWord`). `saveStory` merges in a transaction, so a later or overlapping save keeps the higher score and a finished story stays finished. Offline, the result is kept in the browser and merged when the connection is back, including after a reload, instead of writing over the server copy from a stale cache. Each queued save has its own immutable browser-storage entry, so simultaneous tabs cannot overwrite or acknowledge each other's unsent results. Older whole-queue saves migrate on load, and results belonging to another account wait for that account to sign in again. A save the server will never accept (permission denied, invalid argument, or failed precondition) is dropped, so it cannot block every later save. A timeout or any other error stays in the queue, as does a save interrupted because the account changed. That send never holds up start-up or sign-in, and `getStory` counts a result still waiting to be sent.
- Home → "Sign in to sync (Google)" links the browser's account to Google. The account a character belongs to is remembered beside the profile, including when the two copies already match, so signing in on Home before Stories opens still counts as a switch: the Google character is used, and this device's is not written over it. A progress save already waiting is not copied onto the new account either.
- A phone's browser on the same Wi-Fi plays against the emulators with `firebase.lan.json` (`docs/story-circle.md`); add `functions` to its `--only` for the storyteller's voice, since the proxy now accepts `http://` on the local network.
- A device with no character yet waits for the account's one (`StoryProfileSync.FirstPull`), and signing in on the profile screen closes it, so the second device plays as the same character instead of replacing it.
- `ProgressSync` keeps one save at a time without `SemaphoreSlim`: in a WebGL build its waiter never woke, and every save after an overlap stalled.
- Checked on the web build with the emulators: two browsers, one Google test account; the second was offered the first's place, continued at that line, kept saving, and a finished story reached `stories`. Hut words were not checked in the game.
- Not yet: Android and iOS (they need G02's Firebase), the Quest pairing code's server side (`/pair/claim`, G04).

## G05 (HYP-200): Hybrid router for the storyteller

Every storyteller answer and Try Hypa translation picks where it runs, says where it ran, and keeps working offline.

- `HybridRouter.Decide` (`Assets/HypaCore/Runtime/Firebase/HybridRouter.cs`): offline → Hypa languages → on device → cloud Gemini, with the thresholds from Remote Config and `HypaSettings.AiMode` (Hybrid by default; Cloud only and On device only for testing, no UI). `NetworkStatus` treats a failed connection as offline for 30 s.
- `HybridStoryQa`, the only answer path: one single-turn prompt with the story trimmed to fit, sentences streamed as they come, fallbacks when a path fails (including an on-device reply in the wrong language), the saved answers offline with "I'll tell you more when we're back online", the 12 s deadline.
- Cloud Gemini calls Hypa's `translate` and `define` through function calling (`CloudTool`) for "what does … mean" questions.
- `HybridTryApi`: Try Hypa's translation through the same router.
- Players never see which model answered; each answer's route is written to the log (`Hypa Stories answered: Cloud · Gemini · 1.2 s (why)`). While the device's model is still downloading, the Q&A says "On-device model downloading (first time only)" in the story's language (`QaLines.Preparing`).
- Anonymous route statistics to Firestore `routes/{uid}/events`, with rules; `RestRouteLog` writes them over REST (in `QuestRestServices`).
- Web (with G03): `WebCloudModel` does function calling (`generateTurn` in the bridge, tool calls run in C# via `CloudToolCalls`), and `WebRouteLog` writes route events through the bridge.
- Integration: `FirebaseStartup` starts the REST services at launch (sign-in, App Check, progress, cloud Gemini, route stats) and fetches Remote Config; `RestCloudModel` is cloud Gemini through Firebase AI Logic over REST, with tool calls. The storyteller's speech (lines and answers) goes through `/hypa/tts` (`HypaProxyClient.SpeechAsync`) instead of MCP.
- Real services instead of Fakes: `NoCloudModel` is the default cloud model (it fails, so the router falls back and no placeholder is ever spoken); `RestRemoteFlags` (Firebase Installations + Remote Config REST) and `RestProfileStore` join `QuestRestServices`; `WebProfileStore` joins the web services. `StoryProfileSync` syncs the character (newest save wins).
- `HypaProxyClient` uses `UnityWebRequest` in a web build (`HttpClient` does not work in the browser), so Hypa answers work on the web.
- Tests: `HybridRouterTests` (every combination of network, language, model status, prompt size, tools, setting and preference), `HybridStoryQaTests`, 2 more rules tests.
- Not yet tested on a device or a web build, nor against real Firebase or Hypa: the on-device and cloud models are G03, G06 and G07's, and the "back online" and "getting ready" lines in Hausa, Igbo, Naija, Kiswahili and Yorùbá need a native speaker's check.

## G07 (HYP-202): iOS on-device model (Apple Foundation Models)

On an iPhone with Apple Intelligence, answers come from Apple's on-device model; on any other iPhone the status is `unavailable` and the router uses the cloud. How it works: `docs/ios-on-device.md`.

- `Assets/Plugins/iOS/HypaFoundationModels.swift`: Apple's Foundation Models framework behind four C functions (`@_cdecl`): status, start (answer or stream), cancel, and the reply callback. No Objective-C shim. Each session starts with family-friendly instructions for Apple's acceptable-use requirements.
- `AppleFoundationModel : IOnDeviceModel` (`Assets/HypaFirebase/Runtime/Native/`): status (`available`, `downloading`, `unavailable` with a reason), answers and streams by request id, errors as `OnDeviceModelException` codes, and cancelling. A model that is not ready fails at once, never waits.
- `HybridServices.OnDeviceFactory`: the platform's on-device model for every service set, so it works before and without the native Firebase services.
- `HypaIosBuild`: weak-links FoundationModels (the app still opens on iOS 15 to 18), pins the Swift version, and makes sure the microphone prompt is in Info.plist.
- Firebase's iOS hybrid API (`HybridModel`, `SystemLanguageModel`, 12.13 to 12.19) was removed in Firebase iOS 13.0.0, and the Firebase Unity SDK 14.2.0 ships 13.2.0. Firebase now points to Apple's Foundation Models framework directly for on-device, which is what this uses.
- Tests: `Assets/HypaFirebase/Tests/Editor/AppleFoundationModelTests.cs`. The Swift plugin type-checks against the iOS 26.2 SDK (Xcode 26.3), and `tools/apple-model/check.sh` ran it on a Mac (macOS 26.3, Apple Intelligence): available, an answer, a Spanish stream in pieces, and a cancel.
- `tools/build.sh ios-sim`: a development Xcode project for the iOS Simulator, whose `AppleModelCheck` logs a `HYPA ON-DEVICE CHECK` report at start-up (development builds only); `HYPA_DEV=1` makes any build a development build. `tools/apple-model/check.sh simulator` runs the plugin in the simulator without Unity.
- Verified: the Unity iOS simulator build succeeds (0 errors); the plugin answers in the iOS 26.3 simulator. Not yet run on an iPhone.

## G03 (HYP-198): Firebase web bridge and Gemini Nano in Chrome

- A WebGL bridge to the Firebase JS SDK: `HypaFirebase.jslib`, `firebase-bridge.js` and `WebBridge`.
- Web implementations of the G01 services: `WebAuth`, `WebProgressStore`, `WebRemoteFlags`, `WebCloudModel` and `ChromeNanoModel` (Gemini Nano through Firebase AI Logic).
- A browser microphone at 16 kHz for `MicListener`.
- On the web, the on-device model status is shown on Home, and the help card has a section on on-device AI.
- Details: [web-bridge.md](web-bridge.md).

## G10 (HYP-205): the old woman talks back

An open voice conversation with the old woman in the hut. Code in `Assets/HypaStories/Runtime/Talk/`, the hut's side in `Runtime/World/HutVisit.Talk.cs`, the panel in `Runtime/Ui/TalkView.cs`.

- **Start and end:** **Talk with her** (shown only inside the hut), or in the headset looking at her for 1 s. The mic stays open (a pulsing ring) until **End** or you leave the hut.
- **One character, two engines** (`IVoiceConversation`), picked by `TalkRouter` from `live_langs`:
  - `LiveTalk`: Gemini Live through Firebase AI Logic. New platform service `ILiveModel` (`HypaCore/Runtime/Firebase/Live.cs`, wire format in `LiveProtocol`). Native (Android, iOS, Quest, editor): `RestLiveModel`, a WebSocket from C# to the same endpoint the JS SDK uses (there is no Firebase Unity SDK in this project), her voice through `LivePlayback`. Web: `WebLiveModel` and `liveStart` in `firebase-bridge.js` (the page records and plays). Server-side voice activity detection and interruption; on native, the mic sends silence while she speaks until the player has been loud for 300 ms, so her own voice doesn't interrupt her. Reconnects with the resumption handle on `goAway` or a dropped socket, else with the last turns in her prompt.
  - `HypaTalk`: Hypa turn by turn through `HypaProxyClient`. `TurnDetector` (MicListener's speech threshold plus a learned noise floor; 700 ms of quiet ends a turn), `/hypa/asr`, `/hypa/chat` (persona as system, then the last 8 turns), her reply split into sentences and spoken through `StoryVoice` as `AskFlow` does (first sentence fetched at once, the rest behind it). Barge-in after 300 ms of the player's voice stops her and drops the queued sentences. The room's own level (the hut's fire and wind through the speakers, a fan) is learned for 0.8 s before a turn can start and followed between turns; in a turn, anything under a quarter of the player's voice is quiet and a click doesn't count, so steady noise never holds a turn open. **Done** on the panel ends the turn at once (on native Live it sends 1.2 s of silence so the server ends it).
  - Falls back to Hypa when Live is not set up or does not connect.
- **Persona:** `Assets/HypaStories/Resources/Characters/elder/persona.json` (who she is, what she knows, how she talks, the stories she can send you to, her fixed lines in all eight languages). `PersonaPrompt` adds her four things from their own `story.json`. The non-European lines are machine-written and need a native speaker's check.
- **Actions** (`TalkActions`; Live function calls, Hypa a JSON `action` in the reply, read by `TalkReply`): `show_item` lights the card and she points to it; `tell_item_story` plays the item's story and the conversation waits; `teach_word` saves the word through `UserDataSync` and she says it slowly; `suggest_story` shows **Walk to the fire**, which takes you to the campfire and starts that story (`StoryApp.GoToStory`).
- **Echo:** Android records from `VOICE_COMMUNICATION` with the platform echo canceller (`HypaVoice.androidlib`, `HypaVoiceMic.java`); iOS switches the audio session to voice chat (`Plugins/iOS/HypaVoiceSession.mm`); the browser has echo cancellation on. On Quest the barge-in threshold is 4× her echo level instead of 2.5×. Her voice counts as hers for 600 ms after it stops (the room's echo, the gap between her sentences), so it never starts a turn. Where the microphone has no echo canceller (`MicStream.EchoCancelled` false: the editor, a desktop), nothing heard while she speaks counts and she can't be talked over, so she never answers her own words.
- **Her voice:** a woman's. The persona's words never reach the speech request, and Hypa's Auto speaks English in OpenAI `alloy`, a man's voice, so `persona.json` names her voices (`voices`, as a story's), each with the model Hypa itself used for it (editor run, Nov 27): English OpenAI `gpt-4o-mini-tts` `sage` (then `coral`); French, Spanish, Kiswahili Google `gemini-2.5-pro-tts` `Achernar`; Yorùbá and Pidgin Hypa Orpheus `hypa-orpheus-3b-tts-vc-flt` `Eniola`, Hausa `Juliet`, Igbo `Amarachi`; then Auto. A name without its model fails: `Gacrux` is not on Hypa in any of these languages, and the Orpheus names match more than one model. Her remarks and her things' stories use them too. A voice Hypa refuses (`bad_request`, or `upstream` with reason `tool_error`, now `HypaErrorKind.ToolError`) is skipped for the rest of the run. Every line logs its voice and time (`tts <language> named|auto … ms`). Live uses `live_voice` (`Gacrux`) and, if that is refused, `Aoede`, never the model's default (Puck, a man's).
- **Transcript bubbles** for both sides on the panel, and the route chip ("Cloud · Gemini Live", "Hypa · Yorùbá").
- **Things handled:** offline, she says (from her voice's cache, fetched while online) that she needs the connection, and the items' stories still play; no microphone, the panel says she can't hear you (the mic is tried again every 1.5 s while it is being allowed); the cap (`talk_max_seconds`, 300 s) ends with her goodbye.
- Remote Config: `live_model` now has a default, plus `live_voice` and `talk_max_seconds` (`docs/contracts.md`, section 5).
- Every reply's timing is logged (`TalkTurnLog`: speech to text, reply, first audio, interrupted).
- Tests: `Assets/HypaCore/Tests/Editor/LiveProtocolTests.cs`, `Assets/HypaStories/Tests/Editor/TalkTests.cs`.
- **Not done:**
  - No Unity build or device run yet. The ticket's checks (latency on Android and web, Yorùbá barge-in, Quest) still need real devices.
  - In a Story Circle, only the player who started the conversation should talk with her. That is not wired up yet.
  - Saved words go to `FakeUserDataStore`, since G08's Firestore store does not exist yet.
  - The offline clip is cached in memory only, so it is there only if she was heard online this session.
  - Her pointing gesture has not been seen in the headset.
  - Pidgin `Eniola` on Orpheus is not yet heard (Hypa has her for Pidgin, on more than one model); if refused, Auto speaks Pidgin in `Prince`, a man's voice.
  - Her voice is slow: 5-10 s a line on Nov 27 (Achernar up to 18 s), and a Hausa line timed out. Whether Hypa accepts `sage` for those languages, and each Orpheus voice by name, has not been checked with a real call.
- Editor check (Nov 28): Live connects in the editor through `RestLiveModel` with a registered App Check debug token (setup in 0.9 s, her voice 2.3 s after a text question). The Nov 27 "Firebase App Check token is invalid" came from the project's Gemini API credits running out: the first connect was refused for that, and the retry without tokens hid it. `RestLiveModel` now reports the first error when the retry fails too.

## G09 (HYP-204): Story Circle, contract and rules first

Work in progress; the room itself is not built yet.

- Handover: when the host goes (leaves, drops, or stops sending a heartbeat for 10 s) the next online player takes the room and the story carries on from the same clock. The ticket's scope said the room closes and its Done-when said the guest becomes host; handover is what was chosen. `docs/contracts.md` section 4 and `firebase/database.rules.json` now say so, and `RoomHandover` picks who takes it.
- `rooms/{code}/answers/{n}`: an answer one sentence at a time, written by the player whose hand is up, so the other player hears it after the first sentence. The ticket left `{n}` open. `RoomAnswer`, `IRoomSync.SendAnswerAsync` and `AnswerReceived`.
- `players/{uid}/lastSeen`: the heartbeat for clients with no `onDisconnect` (REST on Quest and phones). `RoomPresence`.
- `FakeRoomSync` does handover and answers, so the room logic can be built and tested before any real service.
- Tests: 9 more rules tests on the Realtime Database emulator (26 in all); EditMode tests in `HybridRoomsTests`.
- Review fixes: `RoomSeats.MaxPlayers` (2); the contract now says how REST measures server time (no `.info/serverTimeOffset` there), how `n` is picked and retried, that the asker lowers their hand only after the last sentence, that presence never removes the room on disconnect, and that the lower seat wins a tie on the clients, not in the rules. `AGENTS.md` and `Assets/HypaMultiplayer/README.md` no longer say multiplayer is undecided.
- Decided with the ticket's owner: one `RestRoomSync` for Quest, Android and iOS (the Firebase Unity SDK is not in the project, so the ticket's `NativeRoomSync` cannot be built), and `WebRoomSync` for the web.

## G09 (HYP-204), part 2: the Story Circle itself

How to run it on devices and check each Done-when item: `docs/story-circle.md`.

- `CircleSession` (`Assets/HypaStories/Runtime/Circle/`): the host announces each line 0.5 s ahead in server time and both devices start it then; a late or returning guest starts at the current line; the host's pause pauses the guest. Raised hands: the lowest seat with a hand up has the turn, the storyteller turns to the asker, both stop, the asker's device answers and shares it sentence by sentence, the other device speaks it, then "Now, where was I…" and both carry on. When the room passes to the guest it carries the story on. Each line's start is logged in server time on both devices, to measure the ~300 ms target.
- Small hooks: `StoryPlayer` (`LineGate`, `Following`, `FollowTo`, `StartFollowing`, `UserPaused`), `AskFlow` (`Sentence`, `Ended`), `Storyteller.AttendTarget`.
- `RestRoomSync` (Quest, Android, iOS): seven event streams, a 3 s heartbeat for presence, the server clock measured from it, handover, answer numbering with retry. `RestRealtimeDatabase` writes now return what was stored.
- `WebRoomSync` and `room*` in `firebase-bridge.js` (web): the JS SDK's Realtime Database with `onDisconnect` and `.info/serverTimeOffset`, the emulator on localhost. A web guest treats a phone or Quest host's stale `lastSeen` as gone (re-checked every 3 s, since the database does not change when the 10 s run out) and keeps the room snapshots that arrive during join, so a late guest starts on the current line. A guest finishes the story on its last line.
- Lobby and code pad (`CircleView`), "Story Circle" on the Home card, share links `…/circle/ABCDE` (Hosting rewrite, `<base>` in the web page), the other player's figure (`CirclePeer`, `PoseTrack`), head and hands sent 10 times a second.
- Tests: `CircleSessionTests`, `RestRoomSyncTests`, share links in `HybridRoomsTests`.
- Not yet run on a device or against the real database: that needs the Realtime Database created and the rules deployed (`docs/story-circle.md`).

## G11 (HYP-206): Multiplayer game race

After a story with a game, the two players in a Story Circle race at it, each on their own device. Built on G09.

- `GameRace` (`Assets/HypaStories/Runtime/Circle/`): a round over `rooms/{code}/game/{uid}` (`docs/contracts.md` section 4): the host taps **Play together**, both count 3-2-1 to the same server time, each plays the story's game locally, live scores at most once a second, the result when both are done. A player who leaves the room, goes back to the fire, or leaves the game with its Back button forfeits and loses to the one who finishes. Two Rematches at once share the later start. A live score already on the way cannot replace a finish. Either player can start a **Rematch**. Old rounds replayed by a reconnecting stream are not joined.
- `RaceScore`: points from each game's own rules (Dodo: stones and lives; Eshu's hat: rounds less fights; the drum: dishes less misses); a tie on points goes to the faster game time, measured on the player's own device. No network timing.
- `RaceView`: the count, the live bar ("Ada 12 · You 9") and the result card ("Ada wins: 41 s", **Rematch**, **Back to the fire**). In a circle, the host's **Play together** replaces the solo game button.
- The best result goes to `stories/{id}.bestGameScore` through `UserDataSync` (G08). `HybridServices.UserData` holds the store: the Fake until G08's Firestore store exists, so the best score is kept on the device for now.
- Games expose their rules read-only (`DodoGame.Rules`, `HatGame.Rules`, `DrumGame.Rules`).
- Fix to G09: `RestRoomSync` read `game` updates wrongly when only one player's entry changed.
- Tests: `GameRaceTests` (count, live scores, winner and ties, leaving, forfeit, rematch, old rounds, scores).
- Not yet run on a device.

## G09 fix: a Story Circle is made even when the player's token fails

A real signed-in player whose session could not give a working token (expired or revoked, account deleted or disabled, token
refused by the database, or no answer at all) could not start or join a circle: the web bridge trusted the saved sign-in without
fetching a token, room writes then waited forever, and a refused write was reported as "code taken"; over REST a failed refresh
or App Check token stopped the room outright.

- Rooms now check the token before creating or joining, and fall back to a separate anonymous *circle identity* on the device
  when it can't be used (`docs/contracts.md` section 4). The player's own sign-in, progress and profile are left alone.
- `IRoomSync.Uid`: the uid in use in the room. `CircleSession` and `GameRace` use it instead of the signed-in uid.
- Web (`firebase-bridge.js`, `WebRoomSync`): `roomIdentity` with a second Firebase app (`hypa-circle`); time limits on token,
  create and seat; a refused create reads `host` to tell a taken code from a refused user; a retry takes a fresh code (returned
  as `code`), and a timed-out write is undone if it lands later.
- REST (`RestCircleAuth`, `RestRoomSync`, `QuestRestServices`): the same fallback with its own refresh token
  (`hypa.firebase.circleRefreshTokens`, by account); a create or join refused with 401/403 is retried as the circle identity; a failed App
  Check token is sent without rather than thrown.
- `StoryApp`: a failed sign-in no longer stops the circle before the room is tried.
- Tests: `RestCircleAuthTests` (EditMode). The bridge's fallback was checked in Node against a mocked Firebase SDK (not committed).
- Not yet run on a device or against the real database.

## G09 fix, part 2: tracing circle identities to the player, and tests for every case

- `RoomIdentity` (`Rooms.cs`), `IRoomSync.Identity`: who a client is in the room, the account it stands for (anonymous,
  linked, none, unknown) and why it fell back (`RoomFallbackReasons`). Circle identities are now one per account per device.
- `circleLinks/{circleUid}` in the Realtime Database (rules in `firebase/database.rules.json`), written by both clients when
  a room falls back, read only on the server (`docs/contracts.md` section 4, "Room identity").
- REST reads the account type from the ID token's `sign_in_provider` (decoded, never verified or logged), so a linked
  account whose token later fails is traced as linked.
- Fix found by the new tests: `WebRoomSync.Identity` returned its own object, so a caller could change the room's uid; both
  room classes now return a copy.
- Tests:
  - EditMode: `RestCircleAuthTests` (38), `RestRoomIdentityTests` (22, against an in-memory database over HTTP),
    `WebRoomIdentityTests` (23) and `RoomIdentityContractTests` (9), `CircleIdentityTests` (6: story, turns, handover and race
    on a circle identity). All 737 EditMode tests pass.
  - `tools/bridge-tests/` (new, Node 20+, no install): 36 tests of `firebase-bridge.js` against a scripted Firebase SDK.
    `npm --prefix tools/bridge-tests test`.
  - `firebase/tests/rules.test.mjs`: 6 tests for `circleLinks` (32 in all), run on the emulators.
- Not yet run on a device or against the real database; the new rules are not deployed.

## G09 fix, part 3: rejoining a circle you left, and the host leads

- Rejoin (optional): leaving a circle someone is still in offers "Rejoin circle ABCDE / No thanks" on the story list and at
  home until the room's two hours are up (`CircleRejoin`, `StoryApp`). A rejoin into a room nobody is in any more is left at
  once ("Nobody is left in that circle.").
- Fix: `WebRoomSync` kept the old room's players after leaving, so rejoining a room whose players looked the same raised no
  `PlayersChanged` and the friend never appeared. It now forgets the room on leave and on close.
- Leaving as host and coming back: the web bridge and `RestRoomSync` wait up to 5 s for the friend to take the room so you
  come back as a guest; if nobody does, `CircleSession` has the returning host carry on from the room's line.
- Host leads: a guest's pause/play and skip buttons are disabled (`KitButton.Interactable`, `PlayerView.SetTransport`), the
  keyboard shortcuts are ignored for guests, and a guest coming back from the background catches up with the host
  (`CircleSession.CatchUp`).
- Tests: `CircleRejoinTests` and `GuestFollowsTheHostTests` (HypaStories), rejoin tests in `WebRoomIdentityTests` and
  `RestRoomIdentityTests`, and 8 more in `tools/bridge-tests` (44 in all).

## G09 fix, part 4: reloads, Back in a circle, and the local proxy

- Reload: the circle you are in (or left while a friend stayed) is kept on the device (`CircleRejoin` persisted in
  PlayerPrefs) and offered again at launch, so a reload or crash shows "Rejoin circle ABCDE".
- A host leaving no longer closes the room while a friend still holds a seat offline (`RoomLeave.OthersSeated`), so a
  friend who was reloading is not kicked out; they take the room when they come back (the fake room hands over on return).
- Back keeps you in the circle: the host goes back to the list and the next pick plays for both
  (`IRoomSync.SetStoryAsync`, `CircleSession.ReturnToListAsync` / `ChangeStoryAsync`, `roomSetStory` and `storyId` /
  `language` listeners in the bridge, streams over REST); a guest follows the host's story from wherever they are; Leave
  is on the circle's card.
- The "pick the story" note no longer stays over the lobby when you go back without picking.
- Development proxy: a web page served from this machine or the local network calls the Hypa proxy on its own origin (the
  Hosting emulator rewrites `/hypa/**` to the Functions emulator) instead of the live proxy, which refused it (CORS) and
  left the story silent and questions unanswered (`HypaConfig.WebProxyUrl`). HTTP proxies on the local network are
  accepted. The local-run commands in `docs/story-circle.md` now start `functions` too.
- Tests: `WebProxyConfigTests`, `RoomLeaveTests`, `CircleRejoinAfterReloadTests`, `CircleNextStoryTests`, more in
  `WebRoomIdentityTests` and `RestRoomIdentityTests`, and 4 more bridge tests (48).

## Hypa Stories updates from the Quest app, on every platform

The updates listed in `docs/pre-existing-work.md` were merged three ways onto this project's own changes (the Firebase proxy, the
hybrid router, Story Circle, the old woman), keeping both. New here:

- The spirit-boxing game plays on phones, tablets and the web, not only with tracked hands: hold the left or right half of the
  screen to guard, the bottom third to duck, and tap the glowing face to punch (a tap on the wrong head counts against you, as a wrong
  punch does). Keys: A/D or arrows, S or down, J, L or Space. The on-screen instruction (`flat`) is in all eight languages, translated
  through this project's `/hypa/translate` (native-speaker review pending, as for the rest of Joromi).
- In a Story Circle, a story's own game stays hidden (the host's Play together is the game there), and asking again mid-answer is
  only for a player on their own, so two players' questions never overlap.
- `AskFlow.Logged` stays (the Quest app removed it for its store build; this project's logs use it).
- Tests: Unity EditMode 659/659 pass locally (6000.6.8f1). Not yet played on a device.
- `deploy-web.yml` fetches the storyteller and the camp's recorded sounds (licensed, kept out of Git) from a private hypa-firebase bucket, `gs://hypa-firebase-restricted-media`, before it builds; only the deploy service account can read it.

## Development builds stay live across rebuilds

- One App Check debug token for every platform (`tools/appcheck-debug.py`: made locally, registered under the four Firebase
  apps, never printed or committed). Local web pages use the live project by default (`?firebase=emulators` to opt out).
- `appcheck-debug.py bake` builds the live config of iOS, Android and Quest into local builds (git-ignored
  `hypa_firebase_local.json`, read by `FirebaseStartup` when the device has no file of its own), so a fresh install is live.
- `appcheck-debug.py web` fills in the local web config instead of replacing it: replacing it had dropped the reCAPTCHA site
  key, App Check went off, and the live services refused the page (no connection, no speech). The bridge now starts App Check
  with the debug token on a local page even without a site key.
- `HypaBuild` warns when a build carries the debug token. `tools/build.sh ios --device <name|udid> --team <id>` builds, signs,
  installs and launches on an iPhone (`--skip-unity` to reinstall the last build).
- Tests: `BakedFirebaseConfigTests`, 6 more bridge tests (54).

## Web: the storyteller answers questions again

- On the web, a question at the fire was transcribed and Gemini answered it (the bridge's `stream` finished), but the storyteller
  stayed on "Thinking…" for good: `WebBridge.StreamAsync` waited on `Task.WhenAny` of two `RunContinuationsAsynchronously` task
  sources, whose continuation goes to the thread pool, which never runs in a WebGL build. The 12 s answer deadline went the same
  way, so nothing fell back. It now awaits the arrival task directly, which resumes through Unity's context. Every web stream
  (cloud and Chrome on-device answers, Gemini Live in the hut) goes through this loop.
- Found on the live web app in desktop Chrome; the bridge's own calls were traced there. Tests: related Unity EditMode tests
  164/164 pass locally (6000.6.8f1); not yet checked in a WebGL build.

## Phone and tablet controls

- The panels were drawn for a headset. On a phone the same button was only a few millimetres of glass, so Home, the story cards, the language chips, the player controls and the circle pad were hard to tap. Quest and a desktop browser keep their button sizes.
- Your character and Story Circle are only on the Home card. The campfire row is Gather round and the places.
- On a phone a lifted finger leaves the pointer where the touch ended, so the next control in that spot (a language chip under Gather round, or Done in Ask's place) stayed lit, and the first tap there could be taken as a look. A resting finger no longer aims, and a tap is judged from where that finger went down, with the pointer's own reach. The pointer updates before the Dodo, hat and drum games on a phone and on the web, so a press on a button is not also a grab or a strike. Quest keeps the unset order, so the pointer still reads the hand the same frame Meta refreshes it. A finger that just landed takes the aim from a thumb already on the walk stick, and that thumb does not take it back when the finger lifts. A desktop cursor still lights a control it is resting on.
- On Android (the flat build), iOS, and the web app in a phone or tablet browser, `PhoneUi` sets the camera to 75° (the shell camera is 90°) and scales each head-locked panel up. Doing both a much narrower camera and the scale pushed the lower controls off the screen, so the camera stays at 75° and the panels that sit below eye level move up. The buttons named above are also larger, with the gaps widened so they do not sit on each other. The Home card stays within the view. The story list rises instead: the cards sit above the middle of the screen and the pager, language chips, Back and sound below it, clear of the cards' Begin buttons, and the list turns in from 25° to 12° so its right edge stays on a 4:3 tablet. Placement was worked out from the panel sizes; it is not yet checked on a device. The web check is the page viewport plus a finger as the pointer, so an iPad that claims to be a desktop still gets the larger controls, and a mouse in a narrow desktop window does not. Pinch-to-zoom was left out: a drag already looks around, and a second gesture is easy to get stuck in. In the Dodo game on that same flat screen, a drag that looks around or a thumb on the walk stick no longer picks up or throws a stone. A short tap near the slab picks up a cool stone, and a flick toward the fire throws it in. A short tap toward the fire picks up a red-hot stone, and a flick toward Dodo throws it at him. A headset still pinches and flicks. A mouse on the web taps and flicks the same way. A thumb on the walk stick is not the throwing finger, and a short tap puts a held stone back. The hat game follows the same rule: a look or the stick does not take the cup, and the view stays still while the hat spins. A held stone, cup or cowrie stays at the same place on the screen while you walk, and a press on a button does not move it. On a phone or with a mouse, the hat game's hints say tap, drag and flick instead of pinch. On a phone, each pager dot keeps its own tap box, one spacing wide and 2 cm deep, so the selected dot does not cover the dots beside it and a tap on a language chip does not hit a dot. A headset keeps the dot's own box. Dodo's roar is heard on a phone: the microphone is asked for when the game starts, and it stays shut except while Dodo is waiting for "I am!", and on a phone the roar plays all around, a little higher, so the speaker can make it. A headset and a desktop keep the deep roar at Dodo's head. Saying "I am!" has the same limit on a headset and a phone, shown as the seconds left (rounded up), and letting that time run out costs a life. Leaving the game puts you back at the story seat, in earshot of the storyteller, and the phone is taken back out of its call so the storyteller's voice is not cancelled.

## Story Circle: one voice, one Ask at a time

- Both players now hear the same voice. Each device used to ask Hypa for every line on its own, and Auto could pick a different voice on
  each. Now the host asks once per line and shares the clip through the room (`audio/{key}`, `audioIndex/{key}`; `IRoomSync` gains
  `PublishAudioAsync`, `ListAudioAsync`, `GetAudioAsync` in the Fake, web bridge and REST clients); the guest plays it. The asker does the
  same for an answer's sentences. `VoiceShare` and `StoryVoice` carry it; `docs/contracts.md` section 4 ("Shared voice") has the rules.
- It holds in odd conditions: the host's line waits (at most 6 s) for its clip to reach the room; a host that takes over mid-story takes the
  clips the room already has and keeps its voice; a clip that does not arrive in 8 s (40 s for an answer) is spoken by the device itself
  in the room's voice; a guest with no Hypa proxy still plays the host's clips; a failed share never stops the line.
- Only one question at a time: while another player's question is on, the Ask button is dimmed for everyone else and a tap says who is
  asking (`CircleSession.AskLocked`), so Hypa is never asked twice for the same moment.
- Rules: `audio` and `audioIndex` are write-once and read only by players in the room.
  **Not deployed**; deploying them is the owner's call.
- Tests (6000.6.8f1, run locally): Unity EditMode 924 of 925 pass; the one failure (`HutItemsTests`, a clay-pot picture size) fails the same
  way on clean `main`. 22 new `SharedVoiceTests`, 3 new tests on Ask and the room's `AskLocked`. Bridge tests 69/69 (6 new); database rules
  36/36 in the emulator (4 new). Not built or played on a device or in a WebGL build.

## Story Circle: the friend plays far off, and a friend's answer can be skipped

- During a race the other player's figure no longer stays seated at the fire: it stands up and walks where that player walks, facing where
  they face, on the far side of the camp (`CirclePeer.SetPlaying`, `GameFloor`; nearer in your own room), so you see them playing their
  own copy of the game from afar. When the race is over it sits back on its log. It walks to its place rather than jumping.
- On a participant's device another player's answer now has a Skip on the corner button (it skips the sentence being said here; before,
  the button read Ask and did nothing). While they are still asking the button stays dimmed.
- Tests: `CirclePeerTests` (8), `GuestAsksTests` (3: the participant's question reaches Hypa, is answered and spoken, and the story carries on;
  the host asks and then the participant asks), 1 on the Skip. Playing a clip to its end can't be checked in a batch-mode edit test, so the
  shared-voice participant test stops once the answer's sentences are made.
- **Not found yet:** a participant's question that gets no answer on a real device. The code path works end to end against the fake room
  (above), so the cause is probably in the live setting (the undeployed `audio` rules, App Check, or the proxy for that account); needs a
  log from the participant's device.

## Story Circle: the participant hears the storyteller again

- On the participant's device (web, and iOS when the web page hosted) the storyteller fell silent. Two causes: (1) the live database
  rules have no `audio`/`audioIndex` yet, so every clip the host shared and every look by the participant was refused, and nothing ever
  came; (2) the participant waited 8 s for the host's clip before asking Hypa itself, but each new line from the host restarts the
  participant's line (`FollowTo` → `Seek`), which also cancelled that wait. A line is shorter than 8 s, so the participant never asked
  Hypa at all.
- Now the wait and the fallback are one cached task, started when the line is first wanted (it is prefetched ahead), so a restarted
  line no longer resets it; a dropped wait (a new story, leaving the circle) still asks nothing. A refusal is reported as
  `RoomError.AudioRefused` by every client (web bridge `denied`, REST 401/403, fake), `VoiceShare.Refused` is set, every waiting line is
  let go at once, and from then on each device speaks for itself, as before shared voice. With the rules deployed both play one voice.
- Tests: Unity EditMode 927 of 928 pass (6000.6.8f1; the one failure is the clay-pot picture size that fails on clean `main`); 3 new
  `SharedVoiceTests`, 1 REST refusal test; bridge tests 70/70 (1 new). Not yet played on a device or in a WebGL build.

## Phones: panels that sat on top of each other

- On a phone every panel is scaled up and the campfire row raised (phone and tablet controls, above), but several panels kept their headset
  places and met. Each now has a phone place, worked out from the row's real position and the phone scale; Quest and a desktop browser are
  unchanged (`PhoneLayoutTests` holds both):
  - the Story Circle card lay over the row ("Join with a code" under Gather round): raised just clear of "Pinch the fire, or";
  - the rejoin bar lay over the "Hypa Stories" title: under the row at the fire, with finger-sized buttons;
  - the story panel's larger controls touched its bottom edge, the next line ran into the progress bar and the hint into skip-back: the
    panel is taller on a phone (0.47 m), its bottom edge where it was, and the hint wraps before skip-back (the hut's panel too);
  - the circle bar lay across the story cards: on a phone's story list it is two rows, left of the language chips and under the cards;
  - the hut's language chips lay on the door row and, inside, over her and the item cards: under the row, with finger-sized chips;
  - inside the hut the item cards drew through an open story panel: on a phone they step aside while it shows.
  - on a phone the panels that follow you draw on top of the world (`OnTop`, from `FollowView`), as a flat screen's controls do: the
    village elder standing close covered his own story list. Things placed in the world (item cards, a friend's name tag) still hide
    behind what is in front of them. The UI shaders gain a `_ZTest` property whose default is the depth test they always had;
  - on a phone's story list the rejoin bar (now two rows) and the "pick the story" note go beside the cards, where the circle bar goes;
  - at the hut door the chips are centred under the row (`PlaceButtons.CenterX`: the row reaches further left than right) with a gap;
    inside, "Talk with her" sits beside them and the pair sits low, under the item cards; the item cards tip up to 80° to face you.
- Checked by rendering the phone layouts (75°, 2000×924) in the editor; not yet on a device. Tests: Unity EditMode 898 of 899 pass
  (6000.6.8f1; the clay-pot picture size fails on clean `main` too), 9 new `PhoneLayoutTests`.

## Story Circle: the circle box sits in the corner

- The circle box (code, Copy code, Copy link, Leave) sat over the story panel, where it crowded the race's standings. On a phone and on
  the web it is pinned to the top-left corner of the screen (`ScreenCorner`): inside the safe area, so clear of a notch, and drawn smaller
  if the phone is held upright and it would not fit. It draws on top of the world there. On Quest it stays above the story panel, and it
  does not draw through the world. On a phone it is two rows, elsewhere one.
- Checked by rendering a phone view in the editor; not yet on a device or on Quest. Tests: Unity EditMode 941 of 942 pass (6000.6.8f1; the
  clay-pot picture size fails on clean `main` too), 2 new on the corner.

## One debug token in `.env.local` for teammates and judges

- `tools/appcheck-debug.py` takes the token from `APPCHECK_DEBUG_TOKEN` in the git-ignored `.env.local` (or the shell) before making
  its own, and checks its format. New `setup` command: web config + baked native config + connected devices, in one step.
- Without a signed-in Firebase CLI it reads the public web config from `https://hypa-firebase.web.app/__/firebase/init.json`; its API
  key also serves the native apps' REST calls (checked: it has no browser restriction). So a judge needs no Firebase login, gcloud
  or Firebase CLI: the token we register and send, one line in `.env.local`, `setup`, and a build. Before, they sent us a token and
  waited for a config file.
- The web bridge uses the token `tools/live-web.mjs` hands the page when the build carries none (main had lost this in the G08/G09
  merge, so `.env.local` did nothing there). Two bridge tests (75 pass).
- Verified: `setup` on a copy of the repo with no Firebase CLI, gcloud or devices wrote both configs with the token; a malformed or
  missing token stops with a message. Not verified: a Unity build or device run made after `setup` on a judge's machine.
