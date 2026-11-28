#!/usr/bin/env python3
"""One App Check debug token for every platform (Quest, Android, iOS, web) against the live hypa-firebase project.

  python3 tools/appcheck-debug.py token        make the token (once) in .appcheck-debug-token (git-ignored)
  python3 tools/appcheck-debug.py register     register it under all four Firebase apps (needs `gcloud auth login`)
  python3 tools/appcheck-debug.py ios [device] write hypa.firebase.local.json and copy it into the iOS app (default "Joshua iPhone")
  python3 tools/appcheck-debug.py android      ... and push it to the Android phone app (adb)
  python3 tools/appcheck-debug.py quest        ... and push it to the Quest app (adb)
  python3 tools/appcheck-debug.py web          fill in Assets/HypaFirebase/Resources/hypa_client_config_local.json (git-ignored),
                                               keeping what is already there (the reCAPTCHA key, the proxy, ...)
  python3 tools/appcheck-debug.py bake         write Assets/HypaFirebase/Resources/hypa_firebase_local.json (git-ignored): the live
                                               config of iOS, Android and Quest, carried by every local build, so a fresh
                                               install is live without pushing anything
  python3 tools/appcheck-debug.py all          token + register + web + bake + whichever devices are connected

A debug token lets its holder pass App Check: it is never printed, never committed, and only for development builds. The web
page uses it only when served from this machine or the local network; never deploy a web build made with it.
Revoke it in the Firebase console (App Check > Apps > Manage debug tokens) when you are done.
"""
import json
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROJECT = "hypa-firebase"
TOKEN_FILE = os.path.join(ROOT, ".appcheck-debug-token")
REGISTERED_FILE = os.path.join(ROOT, ".appcheck-debug-token.registered")
CLIENT_CONFIG = os.path.join(ROOT, "Assets/HypaFirebase/Resources/hypa_client_config.json")
LOCAL_CLIENT_CONFIG = os.path.join(ROOT, "Assets/HypaFirebase/Resources/hypa_client_config_local.json")
BAKED_CONFIG = os.path.join(ROOT, "Assets/HypaFirebase/Resources/hypa_firebase_local.json")  # FirebaseStartup.BakedResource
DEVICE_CONFIG = os.path.join(ROOT, "hypa.firebase.local.json")  # git-ignored; the copy pushed to devices
CONFIG_NAME = "hypa.firebase.local.json"  # QuestRestSpike.ConfigFile

# Firebase app ids (public client configuration, as in google-services.json) and package ids (HypaBuild, ProjectSettings).
APPS = {
    "web": {"appId": "1:236141821508:web:01ead3f137ae402cba4611"},
    "ios": {"appId": "1:236141821508:ios:a86bc7ae28fca6f2ba4611", "package": "ai.hypa.stories.hybrid"},
    "android": {"appId": "1:236141821508:android:9c201d795df6cd3eba4611", "package": "ai.hypa.stories.hybrid"},
    "quest": {"appId": "1:236141821508:android:bfc3bd280dfbaa16ba4611", "package": "ai.hypa.stories.hybrid.quest"},
}


def fail(message):
    print("appcheck-debug: " + message, file=sys.stderr)
    sys.exit(1)


def token():
    """The shared token, made once. A UUID v4, as the Firebase console makes them."""
    if os.path.exists(TOKEN_FILE):
        value = open(TOKEN_FILE).read().strip()
        if value:
            return value
    value = str(uuid.uuid4())
    fd = os.open(TOKEN_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        f.write(value + "\n")
    print("Made a new debug token in .appcheck-debug-token (git-ignored, not shown).")
    return value


def web_config():
    with open(CLIENT_CONFIG) as f:
        return json.load(f)


def sdk_config(platform):
    """The platform's own public Firebase config, fetched from the project (the repo keeps these values out of Git)."""
    kind = {"web": "WEB", "ios": "IOS"}.get(platform, "ANDROID")
    res = subprocess.run(["firebase", "apps:sdkconfig", kind, APPS[platform]["appId"], "-P", PROJECT], capture_output=True, text=True)
    out = res.stdout
    if res.returncode != 0 or not out:
        fail(f"{platform}: could not fetch the Firebase config (firebase login?).\n" + res.stderr[-400:])
    if kind == "IOS":
        p = plistlib.loads(out[out.find("<?xml"):].encode())
        return {"apiKey": p["API_KEY"], "projectId": p["PROJECT_ID"], "databaseURL": p.get("DATABASE_URL", "")}
    if kind == "ANDROID":
        a = json.loads(out[out.find("{"):])
        info = a["project_info"]
        client = next(c for c in a["client"] if c["client_info"]["mobilesdk_app_id"] == APPS[platform]["appId"])
        return {"apiKey": client["api_key"][0]["current_key"], "projectId": info["project_id"], "databaseURL": info.get("firebase_url", "")}
    body = out[out.find("{"):out.rfind("}") + 1]
    fields = dict(re.findall(r'"?(\w+)"?\s*:\s*"([^"]*)"', body))
    if not fields.get("apiKey"):
        fail("web: the fetched config has no apiKey.")
    return fields


def registered():
    try:
        with open(REGISTERED_FILE) as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def register():
    value = token()
    done = registered()
    try:
        access = subprocess.run(["gcloud", "auth", "print-access-token"], check=True, capture_output=True, text=True).stdout.strip()
    except (OSError, subprocess.CalledProcessError):
        fail("gcloud is not signed in. Run: gcloud auth login (or register the token by hand in the console).")
    user = os.environ.get("USER", "dev")
    for platform, app in APPS.items():
        if done.get(platform, {}).get("appId") == app["appId"]:
            print(f"{platform}: already registered ({done[platform]['name'].rsplit('/', 1)[-1]}).")
            continue
        body = json.dumps({"displayName": f"Hypa dev ({user}, all platforms)", "token": value}).encode()
        req = urllib.request.Request(
            f"https://firebaseappcheck.googleapis.com/v1/projects/{PROJECT}/apps/{app['appId']}/debugTokens",
            data=body, method="POST",
            headers={"Authorization": "Bearer " + access, "Content-Type": "application/json", "x-goog-user-project": PROJECT})
        try:
            with urllib.request.urlopen(req, timeout=30) as res:
                name = json.load(res)["name"]
        except urllib.error.HTTPError as e:
            detail = ""
            try:
                detail = json.load(e).get("error", {}).get("message", "")
            except ValueError:
                pass
            fail(f"{platform}: registering failed ({e.code} {detail}). Register it by hand: App Check > Apps > {platform} > Manage debug tokens.")
        done[platform] = {"appId": app["appId"], "name": name}
        with open(REGISTERED_FILE, "w") as f:
            json.dump(done, f, indent=2)
        print(f"{platform}: registered.")


def native_config(platform):
    """hypa.firebase.local.json for one app: its own public config, the database, and the shared token."""
    sdk = sdk_config(platform)
    database = sdk.get("databaseURL") or web_config()["firebaseWeb"].get("databaseURL", "")
    config = {
        "apiKey": sdk["apiKey"], "projectId": sdk["projectId"], "appId": APPS[platform]["appId"],
        "appCheckDebugToken": token(), "databaseUrl": database,
    }
    missing = [k for k, v in config.items() if not v]
    if missing:
        fail(f"{platform}: the config is missing {', '.join(missing)}.")
    return config


def write_secret_json(path, data):
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        json.dump(data, f, indent=2)


def device_config(platform):
    config = native_config(platform)
    fd = os.open(DEVICE_CONFIG, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        json.dump(config, f, indent=2)
    return DEVICE_CONFIG


def push_ios(device):
    path = device_config("ios")
    cmd = ["xcrun", "devicectl", "device", "copy", "to", "--device", device, "--domain-type", "appDataContainer",
           "--domain-identifier", APPS["ios"]["package"], "--source", path, "--destination", "Documents/" + CONFIG_NAME]
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        fail("copying to the iPhone failed. Install and open the app once first.\n" + res.stderr[-600:])
    print(f"ios: {CONFIG_NAME} copied into {APPS['ios']['package']} on {device}. Close and reopen the app.")


def push_android(platform):
    if not shutil.which("adb"):
        fail("adb not found (Android platform-tools).")
    path = device_config(platform)
    target = f"/sdcard/Android/data/{APPS[platform]['package']}/files/{CONFIG_NAME}"
    res = subprocess.run(["adb", "push", path, target], capture_output=True, text=True)
    if res.returncode != 0:
        fail(f"{platform}: adb push failed. Install and open the app once first.\n" + res.stderr[-600:])
    print(f"{platform}: {CONFIG_NAME} pushed to {APPS[platform]['package']}. Close and reopen the app.")


def recaptcha_site_key():
    """The web app's reCAPTCHA Enterprise site key, as App Check has it (public; used by the deployed site too)."""
    try:
        access = subprocess.run(["gcloud", "auth", "print-access-token"], check=True, capture_output=True, text=True).stdout.strip()
        req = urllib.request.Request(
            f"https://firebaseappcheck.googleapis.com/v1/projects/{PROJECT}/apps/{APPS['web']['appId']}/recaptchaEnterpriseConfig",
            headers={"Authorization": "Bearer " + access, "x-goog-user-project": PROJECT})
        with urllib.request.urlopen(req, timeout=30) as res:
            return json.load(res).get("siteKey", "")
    except Exception:
        return ""


def write_web():
    # Fill in, never replace: the local config may hold values this script does not know (the deployed site's own copy is a
    # CI secret), and losing one, such as the reCAPTCHA key, switches App Check off.
    try:
        with open(LOCAL_CLIENT_CONFIG) as f:
            config = json.load(f)
    except (OSError, ValueError):
        config = web_config()
    for key, value in web_config().items():
        config.setdefault(key, value)
    sdk = sdk_config("web")
    web = config.setdefault("firebaseWeb", {})
    for key in ("apiKey", "authDomain", "databaseURL", "projectId", "storageBucket", "messagingSenderId", "appId"):
        if sdk.get(key) and not web.get(key):
            web[key] = sdk[key]
    if not web.get("recaptchaEnterpriseSiteKey"):
        web["recaptchaEnterpriseSiteKey"] = recaptcha_site_key()
        if not web["recaptchaEnterpriseSiteKey"]:
            print("web: no reCAPTCHA site key found; local pages still use the debug token.")
    config["appCheckDebugToken"] = token()
    write_secret_json(LOCAL_CLIENT_CONFIG, config)
    print("web: wrote hypa_client_config_local.json (git-ignored). Build the web player (tools/build.sh web), serve it with\n"
          "     firebase emulators:start --project hypa-firebase --only functions,firestore,hosting\n"
          "     and open http://localhost:5002 (live is the default; ?firebase=emulators for the emulators). Never deploy that build: it carries the debug token.")


def bake():
    """The live config of every native app in one git-ignored resource: local builds carry it, so a fresh install is live."""
    write_secret_json(BAKED_CONFIG, {p: native_config(p) for p in ("ios", "android", "quest")})
    print("bake: wrote hypa_firebase_local.json (git-ignored). Every local iOS, Android and Quest build now starts on the live\n"
          "      project. It carries the debug token: development builds only, never a store build.")


def adb_devices():
    if not shutil.which("adb"):
        return []
    out = subprocess.run(["adb", "devices", "-l"], capture_output=True, text=True).stdout.splitlines()[1:]
    return [line for line in out if " device " in line]


def main():
    args = sys.argv[1:]
    if not args:
        print(__doc__)
        return
    cmd = args[0]
    if cmd == "token":
        token()
        print("Token ready in .appcheck-debug-token (not shown).")
    elif cmd == "register":
        register()
    elif cmd == "ios":
        push_ios(args[1] if len(args) > 1 else "Joshua iPhone")
    elif cmd in ("android", "quest"):
        push_android(cmd)
    elif cmd == "web":
        write_web()
    elif cmd == "bake":
        bake()
    elif cmd == "all":
        register()
        write_web()
        bake()
        for line in adb_devices():
            push_android("quest" if "Quest" in line or "eureka" in line or "hollywood" in line else "android")
        ios = subprocess.run(["xcrun", "devicectl", "list", "devices"], capture_output=True, text=True).stdout
        for line in ios.splitlines():
            if "available (paired)" in line and "physical" in line:
                push_ios(line.split("  ")[0].strip())
    else:
        print(__doc__)
        sys.exit(2)
    if os.path.exists(DEVICE_CONFIG):
        os.remove(DEVICE_CONFIG)  # pushed; no copy of the token lies around in the project root


if __name__ == "__main__":
    main()
