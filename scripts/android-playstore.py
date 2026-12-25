#!/usr/bin/env python3
"""Build a signed tlbx APK and AAB. Upload delivers to a Google Play track (default: closed testing / alpha)."""

import hashlib
from http.client import HTTPSConnection, HTTPException
import json
import os
from pathlib import Path
import shutil
import sys
from urllib.parse import quote
import zipfile

from mobile_store import BUNDLE, CONNECTORS, checked, file, run_build, run_store

ANDROID = CONNECTORS / "android"
EDITS = f"/androidpublisher/v3/applications/{BUNDLE}/edits"
IMAGE_TYPES = ("icon", "featureGraphic", "phoneScreenshots", "sevenInchScreenshots", "tenInchScreenshots")


def play_request(token, method, path, data=None, content_type=None):
    headers = {"Authorization": f"Bearer {token}"}
    if isinstance(data, bytes):
        headers["Content-Type"] = content_type or "application/octet-stream"
    elif data is not None:
        headers["Content-Type"] = content_type or "application/json"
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


def sync_store_assets(token, edit_path, assets_dir):
    assets = Path(assets_dir)
    if not assets.is_dir():
        raise SystemExit(f"Store assets directory not found: {assets}")

    details_file = assets / "details.json"
    if details_file.is_file():
        details = json.loads(details_file.read_text(encoding="utf-8"))
        play_request(token, "PUT", f"{edit_path}/details", details)
        print("Updated Google Play app details.", flush=True)

    listings_file = assets / "listings.json"
    if listings_file.is_file():
        listings = json.loads(listings_file.read_text(encoding="utf-8"))
        for lang, listing in listings.items():
            play_request(token, "PUT", f"{edit_path}/listings/{quote(lang, safe='')}", listing)
            print(f"Updated Google Play store listing for {lang}.", flush=True)

    graphics_root = assets / "graphics"
    if graphics_root.is_dir():
        for lang_dir in sorted(p for p in graphics_root.iterdir() if p.is_dir()):
            lang = lang_dir.name
            for image_type in IMAGE_TYPES:
                type_dir = lang_dir / image_type
                if not type_dir.is_dir():
                    continue
                images = sorted(p for p in type_dir.iterdir() if p.is_file() and p.suffix.lower() in (".png", ".jpg", ".jpeg"))
                if not images:
                    continue
                play_request(token, "DELETE", f"{edit_path}/listings/{quote(lang, safe='')}/{image_type}")
                for img in images:
                    ctype = "image/jpeg" if img.suffix.lower() in (".jpg", ".jpeg") else "image/png"
                    play_request(
                        token,
                        "POST",
                        f"/upload{edit_path}/listings/{quote(lang, safe='')}/{image_type}?uploadType=media",
                        img.read_bytes(),
                        content_type=ctype,
                    )
                print(f"Uploaded {len(images)} {image_type} asset(s) for {lang}.", flush=True)


def upload_release(token, bundle, args):
    edit = play_request(token, "POST", EDITS, {})["id"]
    path = f"{EDITS}/{quote(edit, safe='')}"
    try:
        tracks = play_request(token, "GET", f"{path}/tracks").get("tracks", [])
        target_track = args.track
        existing = next((t for t in tracks if t["track"] == target_track), None)
        if existing is not None and not args.replace_draft:
            if any(r.get("status") not in ("completed", "halted") for r in existing.get("releases", [])):
                raise SystemExit(
                    f"Finish or discard the existing release on track '{target_track}' in Play Console first "
                    f"(or pass --replace-draft)."
                )
        data = bundle.read_bytes()
        result = play_request(token, "POST", f"/upload{path}/bundles?uploadType=media", data)
        if (result["versionCode"] != int(args.build)
                or result["sha256"].lower() != hashlib.sha256(data).hexdigest()):
            raise SystemExit("Google Play returned an unexpected bundle version or SHA-256.")
        release = {
            "name": f"{args.version} ({args.build})",
            "versionCodes": [args.build],
            "status": args.status,
        }
        notes = []
        if args.release_notes_en:
            notes.append({"language": "en-US", "text": args.release_notes_en})
        if args.release_notes_de:
            notes.append({"language": "de-DE", "text": args.release_notes_de})
        if notes:
            release["releaseNotes"] = notes
        updated = play_request(token, "PUT", f"{path}/tracks/{quote(target_track, safe='')}", {"releases": [release]})
        if updated.get("track") != target_track or not any(
            r.get("status") == args.status and r.get("versionCodes") == [args.build] for r in updated.get("releases", [])
        ):
            raise SystemExit(f"Google Play did not confirm the requested '{target_track}' ({args.status}) release.")

        if args.sync_assets:
            sync_store_assets(token, path, args.sync_assets)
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
    print(f"Committed Google Play track '{target_track}' release {args.version} ({args.build}) with status '{args.status}'.")


def deploy(args, output, work, log):
    # Keep publishing credentials out of Gradle and the signing tools.
    token = os.environ.pop("GOOGLE_PLAY_ACCESS_TOKEN", "")
    if args.action == "upload" and not token:
        raise SystemExit("Supply GOOGLE_PLAY_ACCESS_TOKEN with the Android Publisher scope.")

    if args.aab:
        bundle = Path(args.aab)
        if not bundle.is_file():
            raise SystemExit(f"Prebuilt AAB not found: {bundle}")
        print(f"Using prebuilt signed bundle: {bundle}", flush=True)
        if args.action == "upload":
            upload_release(token, bundle, args)
        return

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
    wear_outputs = checked(ANDROID / "wear/build/outputs")
    watchface_outputs = checked(ANDROID / "watchface/build/outputs")
    wrapper = [ANDROID / "gradlew.bat"] if os.name == "nt" else ["sh", "gradlew"]
    print("Building the signed Android, Wear OS, and Watch Face releases...", flush=True)
    run_build(log, *wrapper, "--no-daemon", "--console=plain", f"-PtlbxStoreVersion={args.version}",
              f"-PtlbxStoreBuild={args.build}", ":app:assembleRelease", ":app:bundleRelease",
              ":wear:assembleRelease", ":watchface:assembleRelease", cwd=ANDROID)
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
    wear_apk = file(output / "tlbx-wear.apk")
    watchface_apk = file(output / "tlbx-watchface.apk")
    shutil.copyfile(file(apk_dir / "app-release.apk"), work / apk.name)
    shutil.copyfile(file(outputs / "bundle/release/app-release.aab"), work / bundle.name)
    shutil.copyfile(file(wear_outputs / "apk/release/wear-release.apk"), work / wear_apk.name)
    shutil.copyfile(file(watchface_outputs / "apk/release/watchface-release.apk"), work / watchface_apk.name)
    with zipfile.ZipFile(work / watchface_apk.name) as zf:
        dex_entries = [name for name in zf.namelist() if name.endswith(".dex")]
        if dex_entries:
            raise SystemExit(f"Watch Face Format APK must contain zero DEX files, found: {dex_entries}")
    java = os.environ.get("JAVA_HOME")
    signer = Path(java) / "bin/jarsigner" if java else "jarsigner"
    run_build(log, signer, "-verify", "-strict", "-keystore", keystore, "-storepass:env",
              "KEYSTORE_PASSWORD", work / bundle.name, alias)
    (work / apk.name).replace(apk)
    (work / bundle.name).replace(bundle)
    (work / wear_apk.name).replace(wear_apk)
    (work / watchface_apk.name).replace(watchface_apk)
    print(f"Signed APK: {apk}\nSigned Wear APK: {wear_apk}\nSigned Watch Face APK: {watchface_apk}\nVerified upload bundle: {bundle}", flush=True)
    if args.action == "upload":
        upload_release(token, bundle, args)


def add_arguments(parser):
    parser.add_argument("--track", default="alpha",
                        help="Google Play track (default: alpha for Closed Testing; e.g. internal, alpha, beta)")
    parser.add_argument("--status", choices=["draft", "completed"], default="draft",
                        help="Release status on the target track (default: draft)")
    parser.add_argument("--replace-draft", action="store_true",
                        help="Allow replacing an existing draft release on the target track")
    parser.add_argument("--aab", help="Upload an already-built and signed AAB instead of running Gradle")
    parser.add_argument("--sync-assets", help="Path to a store-assets directory (details.json, listings.json, graphics/)")
    parser.add_argument("--release-notes-en", default="", help="Optional en-US release notes")
    parser.add_argument("--release-notes-de", default="", help="Optional de-DE release notes")


if __name__ == "__main__":
    run_store("android-playstore", __doc__, deploy, upload_gate="GOOGLE_PLAY_UPLOAD_ENABLED", add_arguments=add_arguments)
