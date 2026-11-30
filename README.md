# Hypa Stories — Judges' Setup

Hypa Stories is a storyteller by a campfire who tells African folk tales aloud in your language. Ask her a question at any time and she answers without spoiling the ending. Each story ends in a game where you play out what you just heard. Narration, questions and answers work in eight languages: English, Français, Español, Hausa, Igbo, Nigerian Pidgin, Kiswahili and Yorùbá.

**One app, four platforms.** The same Unity project runs on the **web**, **iPhone**, **Android** and **Meta Quest**. Your progress follows you between devices, and two people can share a story in a **Story Circle** even when one is on a phone and the other is in a headset.

**Hybrid AI.** Each answer runs where it works best: on the device when it can (Gemini Nano in Chrome, Gemini Nano on Android, Apple's on-device model on iPhone), in the cloud with Gemini through Firebase AI Logic when it can't, and on Hypa's own models for African languages. With no connection, she still answers from saved replies.

Built for the [Firebase Hybrid AI Hackathon](https://firebasehybridaihackathon.devpost.com/) (#BuildHybridAI 2026). Apache 2.0 licensed. See [LICENSE](./LICENSE).

## Table of contents

- [Try it](#try-it)
- [Ten-minute walkthrough](#ten-minute-walkthrough)
- [How the hybrid AI works](#how-the-hybrid-ai-works)
- [Firebase services used](#firebase-services-used)
- [What was built during the hackathon](#what-was-built-during-the-hackathon)
- [Project components](#project-components)
- [Build from GitHub](#build-from-github)
  - [Prerequisites](#prerequisites)
  - [1. Clone](#1-clone)
  - [2. Run in the Unity editor](#2-run-in-the-unity-editor)
  - [3. Build each platform](#3-build-each-platform)
  - [4. Run the web build locally](#4-run-the-web-build-locally)
  - [5. Run the Hypa proxy locally](#5-run-the-hypa-proxy-locally)
- [Troubleshooting](#troubleshooting)
- [Developer notes](#developer-notes)
- [Security](#security)
- [License and credits](#license-and-credits)

## Try it

| Platform | How to get it | Notes |
| --- | --- | --- |
| **Web** | Open **[hypa-firebase.web.app](https://hypa-firebase.web.app)** | Works in any modern browser, on a computer, phone or tablet. Nothing to install. |
| **Android** | Build from source: [step 3](#3-build-each-platform) | Android 10 or newer. |
| **iPhone** | Build from source: [step 3](#3-build-each-platform) | Needs a Mac with Xcode. On-device answers need an iPhone with Apple Intelligence (iOS 26). Other iPhones use the cloud. |
| **Meta Quest** | Build from source: [step 3](#3-build-each-platform) | Quest 3 or 3S recommended. Hands or controllers. |

No API key or account is needed: the app signs you in anonymously, and every AI call goes through our own server.

**The web app is the best way to try Hypa Stories.** It runs on the live project with everything on (voice, answers, Story Circle), and there is nothing to build, install or set up. Android, iPhone and Quest are built from this repository: see [Build from GitHub](#build-from-github).

**On-device AI in the browser (optional).** Use desktop Chrome 139 or newer. Turn on `chrome://flags/#prompt-api-for-gemini-nano-multimodal-input`, restart Chrome, then select **Get on-device AI** on Home. The model downloads once. Other browsers use Gemini in the cloud.

## Ten-minute walkthrough

On a phone or tablet, tap. On a computer, click. On Quest, pinch (touch your thumb and index finger).

1. **Home:** select **Stories**. **How it works** explains the app.
2. **The campfire:** select **Gather round** to see the story cards. Pick a language, then **Begin story** on a card. Try *Seven Hot Stones* (Hausa) or *The King's Magic Drum* (Efik).
3. **Ask a question:** while she tells the story, select **Ask** (on Quest, raise a hand above your head). Ask out loud, or pick a suggested question. Select **Done** when you finish speaking. She answers in your language, then picks the story back up.
4. **Play the story:** when a story ends, select the game button:
   - *Seven Hot Stones* → **Face Dodo**: heat stones in the fire, shout "I am!" when Dodo asks who will fight, and throw the hot stones into its mouth.
   - *Eshu at the Crossroads* → **Turn the hat**.
   - *The King's Magic Drum* → **Play the drum**.
   - *Joromi and the Spirit Wrestlers* → **Face the spirits**.
5. **Try Hypa Translate:** at the end of a story, select **Try Hypa Translate**. Tap a word to hear it in another language, or select **Speak** and say a sentence.
6. **The hut:** walk to the hut and select **Talk with her**. Talk with the old woman by voice; she shows you her things and teaches you words.
7. **Story Circle:** on the Home card, select **Story Circle**, create a circle and share the code or link. A second player joins from any platform, and you hear the same story at the same time. After a story with a game, select **Play together** to race.
8. **Sync (web):** on Home, select **Sign in to sync (Google)** to keep your character and progress across browsers.

Moving around: drag to look, and use the stick on the left of the screen (or WASD) to walk. On Quest, use the thumbstick or look around.

## How the hybrid AI works

**Our router** (`HybridRouter`) decides, for every storyteller answer and translation, where it runs:

1. **Offline?** Use the saved answers and say so.
2. **An African language** (Yorùbá, Hausa, Igbo, Pidgin, Kiswahili)? Use **Hypa**, whose models are built for these languages.
3. **On-device model ready** and the question short enough? Answer **on the device**: private, fast and free.
4. **Otherwise:** **Gemini in the cloud** through Firebase AI Logic. For "what does this word mean?", Gemini calls Hypa's dictionary and translation tools.

If a route fails, the next one takes over. The language lists and limits come from **Remote Config**, so we can change them without a new release.

| Platform | On device | Cloud | African languages |
| --- | --- | --- | --- |
| Web (Chrome) | Gemini Nano, Firebase AI Logic | Gemini, Firebase AI Logic | Hypa |
| Web (Safari, Firefox, phones) | — | Gemini, Firebase AI Logic | Hypa |
| Android | Gemini Nano (ML Kit) | Gemini, Firebase AI Logic | Hypa |
| iPhone | Apple Foundation Models | Gemini, Firebase AI Logic | Hypa |
| Meta Quest | — | Gemini, Firebase AI Logic | Hypa |

**Hypa's Auto routing.** For the storyteller's voice, speech-to-text and translation, Hypa's API picks the best model for each language and moves to the next one if a model fails or is slow.

More detail: [docs/router.md](docs/router.md).

## Firebase services used

| Service | What it does here |
| --- | --- |
| **Firebase AI Logic** | Gemini in the cloud on every platform, and Gemini Nano in Chrome. Gemini Live for the old woman's voice chat. |
| **Authentication** | Anonymous sign-in for everyone; Google sign-in on the web to keep your progress. |
| **App Check** | Only our apps can call our server (reCAPTCHA Enterprise on the web). |
| **Cloud Functions** | The Hypa proxy: keeps the Hypa key on the server, with per-player daily limits. |
| **Cloud Firestore** | Progress, finished stories, saved words, and anonymous routing stats. |
| **Realtime Database** | Story Circle rooms: who is there, the current line, raised hands and game scores. |
| **Remote Config** | The router's settings and the server's limits. |
| **Hosting** | The web app, and Story Circle share links. |

## What was built during the hackathon

This entry starts from Hypa Stories for Quest, made before the hackathon. The full list of new work, with what has and has not been tested on devices, is in [docs/submission-work.md](docs/submission-work.md). The main pieces:

- **Phone, tablet and web versions** of a Quest app: touch and mouse controls, larger buttons, and a layout for each screen size.
- **The hybrid router** and the on-device models for Chrome, Android and iPhone, with cloud Gemini and Hypa behind them.
- **The Hypa proxy** on Cloud Functions, with Auth, App Check and daily limits.
- **Progress sync** across devices with Firestore.
- **Story Circle**: two players, any two platforms, one story, plus a game race.
- **The old woman talks back**: a voice conversation in the hut.

Imported work (the starting app and third-party assets) is listed in [docs/pre-existing-work.md](docs/pre-existing-work.md).

## Project components

| Component | Location | Purpose |
| --- | --- | --- |
| HypaCore | [`Assets/HypaCore`](./Assets/HypaCore) | Shared code: the API client, the router, input, UI and platform builds |
| Hypa Stories | [`Assets/HypaStories`](./Assets/HypaStories) | The campfire, storyteller, games, hut, village and Story Circle |
| HypaFirebase | [`Assets/HypaFirebase`](./Assets/HypaFirebase) | Firebase on each platform (REST for Quest, Android and iOS; the JS SDK on the web) and the on-device models |
| Hypa Lens | [`Assets/HypaLens`](./Assets/HypaLens) | Quest camera translation (beta); hidden on other platforms |
| Hypa proxy | [`functions/`](./functions) | Cloud Functions: the Hypa proxy and room cleanup |
| Firebase rules | [`firebase/`](./firebase) | Firestore and Realtime Database rules, and Remote Config templates |
| Story scripts | [`Assets/HypaStories/Resources/Stories`](./Assets/HypaStories/Resources/Stories) | One folder per story. Sources in [SOURCES.md](./Assets/HypaStories/Resources/Stories/SOURCES.md) |

## Build from GitHub

### Prerequisites

- **Unity 6000.6.8f1** (Unity 6), installed through Unity Hub, with the modules for the platforms you want: **Web Build Support**, **Android Build Support** (for Android and Quest), **iOS Build Support**
- **Git** and **Git LFS** (`brew install git-lfs` on macOS)
- **Node.js 22** and the **Firebase CLI** (`npm install -g firebase-tools`), for the local server and web hosting
- **Java 21** or newer, for the Firestore emulator
- For iPhone: **Xcode 26** or newer and an Apple Developer team
- For Android and Quest: a device in developer mode and `adb`

### 1. Clone

```bash
git clone https://github.com/hypaai/hypa-firebase.git
cd hypa-firebase
bash tools/setup-git.sh
```

`tools/setup-git.sh` sets up Git LFS, Unity Smart Merge and the secret-scan hooks. If models show up as small text files, run `git lfs pull`.

### 2. Run in the Unity editor

1. In Unity Hub, choose **Add → Add project from disk** and pick the `hypa-firebase` folder. The first import takes several minutes.
2. Open [`Assets/HypaCore/Scenes/HypaShell.unity`](./Assets/HypaCore/Scenes/HypaShell.unity) and press **Play**.

The stories are bundled, so the app runs without any setup. The storyteller's voice and her answers need the Hypa proxy (see [step 5](#5-run-the-hypa-proxy-locally)); without it, lines play silently with subtitles.

| Key | Effect |
| --- | --- |
| Mouse drag | Look around |
| WASD or arrows | Walk |
| Click, Enter | Choose |
| Space, ← → | Pause or resume, previous or next line |
| Q or H | Ask a question (hold Q to talk) |
| T | Try Hypa Translate (after a story) |
| V | Hide or show the story panel |
| M | Home menu |
| Esc | Back |

Tests: **Window → General → Test Runner → EditMode → Run All**.

### 3. Build each platform

Close the project in Unity first (one editor per project), then:

```bash
tools/build.sh web       # Builds/Web
tools/build.sh android   # Builds/Android/HypaStories.apk
tools/build.sh quest     # Builds/Quest/HypaStories.apk
tools/build.sh ios       # Builds/IOS (Xcode project)
```

The same builds are in Unity under **Hypa → Build**. Web, Android and iOS are "flat" builds: they add touch and mouse controls and leave out the Quest-only parts.

| Platform | Install |
| --- | --- |
| Android | Turn on **Developer options → USB debugging**, connect the phone by USB, then `adb install -r Builds/Android/HypaStories.apk`. Open **Hypa Stories** from the app list. |
| Quest | Turn on developer mode in the Meta Horizon phone app, connect the headset by USB and allow USB debugging in the headset, then `adb install -r Builds/Quest/HypaStories.apk`. Open it from **Library → Unknown Sources**. |
| iPhone | Turn on **Settings → Privacy & Security → Developer Mode**. Open `Builds/IOS/Unity-iPhone.xcodeproj` in Xcode, pick your team under **Signing & Capabilities**, choose your iPhone and press **Run**. Or in one step: `tools/build.sh ios --device "<your iPhone>" --team <team id>` |

`adb devices` should list the phone or headset before you install. Replace an older copy with the same `adb install -r` command.

A build you make yourself is signed with your own key, so the live `hypa-firebase` project's App Check doesn't recognise it. The stories, games and controls all work, but the storyteller's voice and her answers stay off (lines play silently with subtitles). For the full app with none of these steps, use [hypa-firebase.web.app](https://hypa-firebase.web.app).

**Want the voice and answers in your own build?** Use the App Check debug token in our submission's testing notes on the hackathon's [Devpost page](https://firebasehybridaihackathon.devpost.com/). It is already registered with our Firebase project. Put it in `.env.local` at the repository root (Git ignores it, like `functions/.secret.local`), run the setup once, then build:

```bash
echo 'APPCHECK_DEBUG_TOKEN=<the token from our submission>' > .env.local
python3 tools/appcheck-debug.py setup     # writes the local configs (git-ignored); no Firebase login needed
tools/build.sh web                        # or android, quest, ios
```

`setup` fills in the web config and builds the token into every local Android, iPhone and Quest build, so a fresh install starts with the voice on. It also copies the config to any phone or headset connected over `adb` or Xcode. Keep the token private, and never ship or deploy a build made with it. Details: [docs/story-circle.md](docs/story-circle.md#0-a-local-web-build-on-the-live-project-the-default).

**If that token doesn't work for you** (the console shows `exchangeDebugToken` … `403`, or the voice stays off), make your own debug token with `python3 tools/appcheck-debug.py token` (it is saved in `.appcheck-debug-token`, which Git ignores) and send it to us through the hackathon's [Devpost page](https://firebasehybridaihackathon.devpost.com/). We'll register it and send back a config file for `Assets/HypaFirebase/Resources/`. Then rebuild. Remove the `APPCHECK_DEBUG_TOKEN` line from `.env.local` first, so the script uses your own token.

### 4. Run the web build locally

On the live project, with the voice (needs the token and `setup` above):

```bash
tools/build.sh web
node tools/live-web.mjs
```

Open `http://localhost:5003`. `tools/live-web.mjs` serves `Builds/Web` and passes the voice and answers (`/hypa/*`) to the live proxy, which only answers its own site. It also hands the page the token from `.env.local`, so a build made before you had the token works too.

With the Firebase emulators instead (no cloud, no login):

```bash
tools/build.sh web
npx firebase-tools emulators:start --project demo-hypa
```

Open `http://localhost:5002/?firebase=emulators`. The Emulator UI is at `http://localhost:4000`. Cloud Gemini has no emulator. Details: [docs/web-bridge.md](docs/web-bridge.md).

### 5. Run the Hypa proxy locally

The proxy keeps the Hypa key on the server. To run it on your machine with a development key:

```bash
cp functions/secret.local.example functions/.secret.local   # put a dev Hypa key in it
cp functions/.env.example functions/.env.local              # HYPA_SKIP_APP_CHECK=true for local runs
npm --prefix functions ci
npm --prefix functions run build
firebase emulators:start --project demo-hypa --only "functions,firestore,auth,database"
```

To use it from the Unity editor, add to `.env` at the project root (git-ignored), then restart Play Mode:

```dotenv
HYPA_BASE_URL=http://127.0.0.1:5001/demo-hypa/us-central1
HYPA_FIREBASE_AUTH_EMULATOR_URL=http://127.0.0.1:9099
```

Tests: `npm --prefix functions test`. Details and deployment: [docs/hypa-proxy.md](docs/hypa-proxy.md).

## Troubleshooting

### The storyteller is silent (subtitles only)

The app can't reach the Hypa proxy. Check the internet connection. In a local build, check that `.env.local` has the token from our submission and that you ran `python3 tools/appcheck-debug.py setup` before building, or that the proxy is running ([step 5](#5-run-the-hypa-proxy-locally)). On a local web page, a console line `exchangeDebugToken` … `403` means the token is not registered for that app: tell us on Devpost.

### The first Yorùbá, Hausa or Igbo line is slow

Some of Hypa's voice models sleep when not used and take a few seconds to wake. The next lines are faster.

### She doesn't hear my question

Allow the microphone when asked. On the web, the page must be on `https` (or `localhost`). You can always pick a suggested question instead.

### "Get on-device AI" does not appear, or stays unavailable

On-device AI in the browser needs desktop Chrome 139 or newer with the flag above, and enough disk space for the model. If it stays unavailable, update Chrome. The app uses the cloud in the meantime.

### Logs

Chrome DevTools console on the web; `adb logcat -s Unity` on Android and Quest; the Xcode console on iPhone.

## Developer notes

- **Structure:** Stories and Lens never reference each other; shared code is in HypaCore, and Firebase code in HypaFirebase.
- **The router, step by step:** [docs/router.md](docs/router.md). **Data shapes and contracts:** [docs/contracts.md](docs/contracts.md).
- **Per platform:** [web bridge](docs/web-bridge.md), [iPhone on-device model](docs/ios-on-device.md), [Quest's Firebase path](docs/quest-path.md), [Story Circle on devices](docs/story-circle.md).
- **Translations:** the Hausa, Igbo, Pidgin, Kiswahili and Yorùbá scripts are machine translations checked by hand; they still need a native speaker's review.
- **Before every push:** `tools/scan-secrets.sh` runs from the Git hooks.

## Security

- No Hypa API key is ever in the app, its resources or its build settings. The key lives only in Secret Manager, behind the proxy, which needs Firebase Auth and App Check.
- Never commit `.env`, `.env.local`, `functions/.secret.local`, `hypa_client_config_local.json`, keystores or signing passwords.
- Never ship a build made with the local config or a baked App Check debug token.
- Rotate a key at once if it is exposed.

## License and credits

Apache 2.0; see [LICENSE](LICENSE). Third-party assets keep their licenses and attribution in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), including the required CC BY 4.0 campfire credit. Restricted Epidemic Sound media and the Ready Player Me avatar are not included. Hackathon rules: [official rules](https://firebasehybridaihackathon.devpost.com/rules).
