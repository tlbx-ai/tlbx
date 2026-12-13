#!/usr/bin/env python3
"""Build a signed tlbx APK and AAB. Upload creates only an internal Google Play draft."""

import hashlib
from http.client import HTTPSConnection, HTTPException
import json
import os
from pathlib import Path
import shutil
import sys
from urllib.parse import quote

from mobile_store import BUNDLE, CONNECTORS, checked, file, run_build, run_store

ANDROID = CONNECTORS / "android"
EDITS = f"/androidpublisher/v3/applications/{BUNDLE}/edits"


def play_request(token, method, path, data=None):
    headers = {"Authorization": f"Bearer {token}"}
    if isinstance(data, bytes):
        headers["Content-Type"] = "application/octet-stream"
    elif data is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(data).encode()
    client = HTTPSConnection("androidpublisher.googleapis.com", timeout=180)
    try:
        client.request(method, path, body=data, headers=headers)
        response = client.getresponse()
        payload = response.read()
        if not 200 <= response.status < 300:
            detail = response.reason
            if response.headers.get_content_type() == "application/json":
                message = json.loads(payload).get("error", {}).get("message", "")
                detail = " ".join(message.replace(token, "[redacted]").split())[:500] or detail
            raise SystemExit(f"Google Play rejected {method} {path} (HTTP {response.status}): {detail}")
        return json.loads(payload) if payload else {}
    except (HTTPException, OSError, ValueError) as exc:
        raise SystemExit(f"Google Play {method} {path} failed ({type(exc).__name__}).")
    finally:
        client.close()


def upload_draft(token, bundle, args):
    edit = play_request(token, "POST", EDITS, {})["id"]
    path = f"{EDITS}/{quote(edit, safe='')}"
    try:
        tracks = play_request(token, "GET", f"{path}/tracks")["tracks"]
        internal = next((t for t in tracks if t["track"] == "internal"), None)
        if internal is None:
            internal = next((t for t in tracks if t["track"] == "qa"), None)
        if internal is None:
            raise SystemExit("Set up the internal test track in Play Console first.")
        if any(r["status"] != "completed" for r in internal.get("releases", [])):
            raise SystemExit("Finish or discard the existing internal release in Play Console first.")
        data = bundle.read_bytes()
        result = play_request(token, "POST", f"/upload{path}/bundles?uploadType=media", data)
        if (result["versionCode"] != int(args.build)
                or result["sha256"].lower() != hashlib.sha256(data).hexdigest()):
            raise SystemExit("Google Play returned an unexpected bundle version or SHA-256.")
        track = internal["track"]
        release = {"name": f"{args.version} ({args.build})", "versionCodes": [args.build], "status": "draft"}
        updated = play_request(token, "PUT", f"{path}/tracks/{track}", {"releases": [release]})
        if updated["track"] != track or not any(
            r["status"] == "draft" and r["versionCodes"] == [args.build] for r in updated["releases"]
        ):
            raise SystemExit("Google Play did not confirm the requested internal draft.")
    except BaseException:
        try:
            play_request(token, "DELETE", path)
        except SystemExit as exc:
            print(f"Could not discard the unfinished edit: {exc}", file=sys.stderr)
        raise

    # Never cancel another review, and never retry a commit with an uncertain result.
    try:
        result = play_request(token, "POST", f"{path}:commit?changesInReviewBehavior=ERROR_IF_IN_REVIEW")
        if result.get("id") != edit:
            raise SystemExit("Google Play returned a different edit ID.")
    except SystemExit as exc:
        raise SystemExit(f"{exc} Check Play Console before retrying build {args.build}.")
    print("Saved an internal Google Play draft. No rollout was requested.")


def deploy(args, output, work, log):
    # Keep publishing credentials out of Gradle and the signing tools.
    token = os.environ.pop("GOOGLE_PLAY_ACCESS_TOKEN", "")
    if args.action == "upload" and not token:
        raise SystemExit("Supply GOOGLE_PLAY_ACCESS_TOKEN with the Android Publisher scope.")
    required = ("KEYSTORE_PATH", "KEYSTORE_PASSWORD", "KEY_ALIAS", "KEY_PASSWORD")
    missing = [key for key in required if not os.environ.get(key)]
    if missing:
        raise SystemExit(f"Missing Android signing settings: {', '.join(missing)}")
    keystore = Path(os.environ["KEYSTORE_PATH"])
    alias = os.environ["KEY_ALIAS"]
    if not keystore.is_absolute() or not keystore.is_file():
        raise SystemExit("KEYSTORE_PATH must be an absolute path to the upload keystore.")
    if alias.startswith("-") or alias.lower() == "androiddebugkey" or keystore.name.lower() == "debug.keystore":
        raise SystemExit("Use the release upload key instead of the Android debug key.")

    outputs = checked(ANDROID / "app/build/outputs")
    wrapper = [ANDROID / "gradlew.bat"] if os.name == "nt" else ["sh", "gradlew"]
    print("Building the signed Android release...", flush=True)
    run_build(log, *wrapper, "--no-daemon", "--console=plain", f"-PtlbxStoreVersion={args.version}",
              f"-PtlbxStoreBuild={args.build}", ":app:assembleRelease", ":app:bundleRelease", cwd=ANDROID)
    apk_dir = outputs / "apk/release"
    metadata = json.loads(file(apk_dir / "output-metadata.json").read_text(encoding="utf-8"))
    if metadata["applicationId"] != BUNDLE or len(metadata["elements"]) != 1:
        raise SystemExit("Expected one APK for the tlbx application ID.")
    item = metadata["elements"][0]
    if (item["versionCode"] != int(args.build)
            or item["versionName"] != args.version or item["outputFile"] != "app-release.apk"):
        raise SystemExit("Unexpected Android release identity, version or build number.")
    apk = file(output / "tlbx.apk")
    bundle = file(output / "tlbx.aab")
    shutil.copyfile(file(apk_dir / "app-release.apk"), work / apk.name)
    shutil.copyfile(file(outputs / "bundle/release/app-release.aab"), work / bundle.name)
    java = os.environ.get("JAVA_HOME")
    signer = Path(java) / "bin/jarsigner" if java else "jarsigner"
    run_build(log, signer, "-verify", "-strict", "-keystore", keystore, "-storepass:env",
              "KEYSTORE_PASSWORD", work / bundle.name, alias)
    (work / apk.name).replace(apk)
    (work / bundle.name).replace(bundle)
    print(f"Signed APK: {apk}\nVerified upload bundle: {bundle}", flush=True)
    if args.action == "upload":
        upload_draft(token, bundle, args)


if __name__ == "__main__":
    run_store("android-playstore", __doc__, deploy, upload_gate="GOOGLE_PLAY_UPLOAD_ENABLED")
