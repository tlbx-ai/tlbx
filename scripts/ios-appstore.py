#!/usr/bin/env python3
"""Archive tlbx for App Store distribution with the Apple account in Xcode."""

import argparse
import fcntl
import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
IOS = ROOT / "src/connectors/ios"
COUNTER = IOS.parent / "build-number"
BUNDLE = "ai.tlbx.app"
TEAM = "FK7G5C74WH"


def workspace(parent):
    path = ROOT / parent / "ios-appstore"
    if path.resolve() != path:
        raise SystemExit(f"Refusing a linked build directory: {path}")
    path.mkdir(parents=True, exist_ok=True, mode=0o700)
    return path


def ensure_file(path):
    if path.is_symlink() or (path.exists() and not path.is_file()):
        raise SystemExit(f"Refusing an unsafe build path: {path}")
    return path


def verify_app(archive, build):
    app = archive / "Products/Applications/tlbx.app"
    info = plistlib.loads((app / "Info.plist").read_bytes())
    version = info["CFBundleShortVersionString"]
    if info["CFBundleIdentifier"] != BUNDLE or info["CFBundleVersion"] != build:
        raise SystemExit("Unexpected bundle identifier or build number in the archive.")
    plistlib.loads((app / "PrivacyInfo.xcprivacy").read_bytes())
    strings = IOS / "MidTermConnector"
    catalog = json.loads((strings / "InfoPlist.xcstrings").read_text(encoding="utf-8"))
    ui = json.loads((strings / "Localizable.xcstrings").read_text(encoding="utf-8"))
    locales = {loc for entry in ui["strings"].values() for loc in entry.get("localizations", {})}
    for locale in locales:
        localized = app / f"{locale}.lproj/InfoPlist.strings"
        prompts = plistlib.loads(localized.read_bytes())
        for key, entry in catalog["strings"].items():
            expected = entry["localizations"][locale]["stringUnit"]["value"]
            if not expected.strip() or prompts.get(key) != expected:
                raise SystemExit(f"Missing or unexpected {key} in {localized}")
    print(f"Verified {BUNDLE} {version} ({build}) and localized permission prompts.", flush=True)


def deploy(args, state, output, work):
    archive = work / "tlbx.xcarchive"
    log = work / "xcodebuild.log"
    derived = state / "DerivedData"
    if derived.is_symlink():
        raise SystemExit(f"Refusing a linked DerivedData directory: {derived}")

    def xcode(*command):
        with log.open("ab") as stream:
            result = subprocess.run(["xcodebuild", *command], cwd=ROOT, stdin=subprocess.DEVNULL,
                                    stdout=stream, stderr=subprocess.STDOUT, timeout=3600)
        if result.returncode:
            raise SystemExit("Xcode failed. See the saved build log.")

    try:
        # Sign only for distribution. A generic development archive would require
        # a registered physical device even though it never runs on that device.
        print("Archiving for iOS...", flush=True)
        xcode("archive", "-project", IOS / "MidTermConnector.xcodeproj",
              "-scheme", "MidTermConnector", "-configuration", "Release",
              "-destination", "generic/platform=iOS", "-derivedDataPath", derived,
              "-archivePath", archive, "CODE_SIGNING_ALLOWED=NO",
              f"CURRENT_PROJECT_VERSION={args.build}")
        verify_app(archive, args.build)
        export_options = work / "ExportOptions.plist"
        export_options.write_bytes(plistlib.dumps({
            "method": "app-store-connect", "teamID": TEAM, "signingStyle": "automatic",
            "destination": args.action, "manageAppVersionAndBuildNumber": False,
            "uploadSymbols": True,
        }))
        print(f"Signing with team {TEAM} for {args.action}...", flush=True)
        xcode("-exportArchive", "-archivePath", archive, "-exportPath", work / "export",
              "-exportOptionsPlist", export_options, "-allowProvisioningUpdates")
        if args.action == "export":
            summary = plistlib.loads((work / "export/DistributionSummary.plist").read_bytes())
            signed = summary["tlbx.ipa"][0]
            entitlements = signed["entitlements"]
            if (entitlements.get("application-identifier") != f"{TEAM}.{BUNDLE}"
                    or entitlements.get("get-task-allow") is not False
                    or signed["buildNumber"] != args.build):
                raise SystemExit("Unexpected identity, entitlements or build in signed package.")
            ipa = ensure_file(output / "tlbx.ipa")
            (work / "export/tlbx.ipa").replace(ipa)
            print(f"Signed IPA: {ipa}")
        else:
            print("Upload complete. Check processing in App Store Connect. No review was requested.")
    except BaseException:
        if log.exists():
            failed = ensure_file(output / "last-failure.log")
            log.replace(failed)
            print(f"Diagnostics: {failed}", file=sys.stderr)
        raise
    log.replace(ensure_file(output / f"{args.action}.log"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["export", "upload"])
    parser.add_argument("--build", help="Override the next shared mobile build number")
    args = parser.parse_args()
    if args.build is not None and not re.fullmatch(r"[1-9][0-9]{0,3}", args.build):
        parser.error("Use a positive integer of at most four digits.")
    os.umask(0o077)
    state = workspace(".dev")
    output = workspace(".artifacts")
    with ensure_file(state / "build.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise SystemExit("An iOS release is already running in this checkout.")
        if COUNTER.resolve() != COUNTER:
            raise SystemExit("Refusing to use a linked mobile build counter.")
        current = int(COUNTER.read_text(encoding="ascii").strip())
        args.build = args.build or str(current + 1)
        if int(args.build) > 9999 or (args.action == "upload" and int(args.build) <= current):
            parser.error(f"Choose an unused build number above {current} and at most 9999.")
        # A forced termination can leave an interrupted archive behind.
        for old in output.glob("run-*"):
            if (old.is_dir() and not old.is_symlink() and old.resolve().parent == output
                    and (old / ".tlbx-ios-build").is_file() and shutil.rmtree.avoids_symlink_attacks):
                shutil.rmtree(old)
        with tempfile.TemporaryDirectory(dir=output, prefix="run-") as work:
            (Path(work) / ".tlbx-ios-build").touch()
            deploy(args, state, output, Path(work))
        if args.action == "upload":
            if COUNTER.resolve() != COUNTER or int(COUNTER.read_text(encoding="ascii")) != current:
                raise SystemExit(f"Uploaded build {args.build}. Counter changed during upload. "
                                 "Reconcile it before the next release. Do not retry this upload.")
            COUNTER.write_text(args.build + "\n", encoding="ascii")
            print(f"Recorded build {args.build}. Include {COUNTER.relative_to(ROOT)} in the release commit.")


if __name__ == "__main__":
    main()
