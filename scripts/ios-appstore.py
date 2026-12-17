#!/usr/bin/env python3
"""Archive and sign tlbx using Xcode. Upload sends a build to App Store Connect without review."""

import json
import os
import plistlib
import re
import zipfile

from mobile_store import BUNDLE, CONNECTORS, ROOT, checked, directory, file, run_build, run_store

IOS = CONNECTORS / "ios"
PROJECT = IOS / "MidTermConnector.xcodeproj"
TEAM = "FK7G5C74WH"


def project_version():
    settings = (PROJECT / "project.pbxproj").read_text(encoding="utf-8")
    versions = set(re.findall(r"MARKETING_VERSION = ([0-9.]+);", settings))
    return versions.pop() if len(versions) == 1 else None


def verify_identity(info, args):
    if (info["CFBundleIdentifier"] != BUNDLE or info["CFBundleVersion"] != args.build
            or info["CFBundleShortVersionString"] != args.version):
        raise SystemExit("Unexpected bundle identifier, version or build number.")


def verify_app(archive, args):
    app = archive / "Products/Applications/tlbx.app"
    verify_identity(plistlib.loads((app / "Info.plist").read_bytes()), args)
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
    print("Verified archive identity, privacy manifest and localized permission prompts.", flush=True)


def authentication():
    path = os.environ.get("APPSTORE_CONNECT_API_KEY_PATH")
    key = os.environ.get("APPSTORE_CONNECT_API_KEY_ID")
    issuer = os.environ.get("APPSTORE_CONNECT_API_ISSUER_ID")
    if not any((path, key, issuer)) and not os.environ.get("GITHUB_ACTIONS"):
        return []  # Use the signed-in Xcode account on the developer's Mac.
    if not (path and key and issuer and os.path.isfile(path)):
        raise SystemExit("Provide the App Store Connect key path, key ID and issuer ID together.")
    return ["-authenticationKeyPath", path, "-authenticationKeyID", key, "-authenticationKeyIssuerID", issuer]


def deploy(args, output, work, log):
    auth = authentication()
    archive = work / "tlbx.xcarchive"
    derived = checked(directory(ROOT / ".dev/ios-appstore") / "DerivedData")

    # Sign only for distribution. A generic development archive would require
    # a registered physical device even though it never runs on that device.
    print("Archiving for iOS...", flush=True)
    run_build(log, "xcodebuild", "archive", "-project", PROJECT, "-scheme", "MidTermConnector",
              "-configuration", "Release", "-destination", "generic/platform=iOS", "-derivedDataPath", derived,
              "-archivePath", archive, "CODE_SIGNING_ALLOWED=NO", f"MARKETING_VERSION={args.version}",
              f"CURRENT_PROJECT_VERSION={args.build}", timeout=3600)
    verify_app(archive, args)
    export_options = work / "ExportOptions.plist"
    export_options.write_bytes(plistlib.dumps({
        "method": "app-store-connect", "teamID": TEAM, "signingStyle": "automatic",
        "destination": args.action, "manageAppVersionAndBuildNumber": False,
        "uploadSymbols": True,
    }))
    print(f"Signing with team {TEAM} for {args.action}...", flush=True)
    run_build(log, "xcodebuild", "-exportArchive", "-archivePath", archive, "-exportPath", work / "export",
              "-exportOptionsPlist", export_options, "-allowProvisioningUpdates", *auth, timeout=3600)
    if args.action == "upload":
        print("Check processing in App Store Connect. No review was requested.")
        return

    summary = plistlib.loads((work / "export/DistributionSummary.plist").read_bytes())
    signed = summary["tlbx.ipa"][0]
    entitlements = signed["entitlements"]
    if (entitlements.get("application-identifier") != f"{TEAM}.{BUNDLE}"
            or entitlements.get("get-task-allow") is not False
            or signed["buildNumber"] != args.build):
        raise SystemExit("Unexpected identity, entitlements or build in signed package.")
    package = work / "export/tlbx.ipa"
    with zipfile.ZipFile(package) as ipa:
        verify_identity(plistlib.loads(ipa.read("Payload/tlbx.app/Info.plist")), args)
    target = file(output / "tlbx.ipa")
    package.replace(target)
    print(f"Signed IPA: {target}")


if __name__ == "__main__":
    run_store("ios-appstore", __doc__, deploy, default_version=project_version())
