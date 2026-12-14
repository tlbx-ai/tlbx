"""Shared release inputs, build storage and numbering for the two mobile stores."""

import argparse
from contextlib import contextmanager
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
CONNECTORS = ROOT / "src/connectors"
COUNTER = CONNECTORS / "build-number"
BUNDLE = "ai.tlbx.app"


def checked(path):
    if path.resolve() != path or path.is_symlink() or (
        path.exists() and getattr(path.stat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    ):
        raise SystemExit(f"Refusing a linked release path: {path}")
    return path


def file(path):
    if checked(path).exists() and (not path.is_file() or path.stat().st_nlink != 1):
        raise SystemExit(f"Refusing an unsafe release file: {path}")
    return path


def directory(path):
    checked(path).mkdir(parents=True, exist_ok=True, mode=0o700)
    return path


def run_build(log, *command, cwd=ROOT, timeout=1800):
    with log.open("ab") as stream:
        try:
            result = subprocess.run(command, cwd=cwd, stdin=subprocess.DEVNULL,
                                    stdout=stream, stderr=subprocess.STDOUT, timeout=timeout)
        except OSError as exc:
            raise SystemExit(f"Could not run {command[0]}: {exc}")
        except subprocess.TimeoutExpired:
            raise SystemExit(f"{command[0]} timed out. Check the store before retrying an upload.")
    if result.returncode:
        raise SystemExit(f"{command[0]} failed. See the saved build log.")


@contextmanager
def mobile_lock():
    # One shared counter, even when iOS and Android run in different terminals.
    path = directory(ROOT / ".dev/mobile-store") / "build.lock"
    with file(path).open("a+b") as lock:
        try:
            if os.name == "nt":
                import msvcrt
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            raise SystemExit("Another mobile release is running in this checkout.")
        yield


def current_build():
    value = file(COUNTER).read_text(encoding="ascii").strip()
    if not re.fullmatch(r"[1-9][0-9]{0,3}", value):
        raise SystemExit(f"Invalid mobile build counter: {COUNTER}")
    return int(value)


def record_upload(build, previous):
    # A store upload cannot be rolled back if the checkout changed in the meantime.
    try:
        if current_build() != previous:
            raise ValueError("the counter changed during upload")
        with tempfile.NamedTemporaryFile(dir=COUNTER.parent, delete=False) as tmp:
            tmp.write(f"{build}\n".encode("ascii"))
        try:
            Path(tmp.name).replace(COUNTER)
        finally:
            Path(tmp.name).unlink(missing_ok=True)
    except (OSError, ValueError, SystemExit) as exc:
        raise SystemExit(f"Uploaded build {build} but could not record it ({exc}). "
                         "Reconcile the counter before continuing. Do not retry the upload.")
    print(f"Uploaded build {build}. Commit {COUNTER.relative_to(ROOT)} = {build} before the next release.")


def run_store(name, description, deploy, *, default_version=None, upload_gate=None, add_arguments=None):
    parser = argparse.ArgumentParser(description=description, allow_abbrev=False)
    parser.add_argument("action", choices=["plan", "export", "upload"],
                        help="Show the plan offline, build a signed package, or build and upload")
    parser.add_argument("--version", default=default_version, required=default_version is None,
                        help="Store version, e.g. 1.0.0")
    parser.add_argument("--build", help="Override the next shared mobile build number")
    if add_arguments is not None:
        add_arguments(parser)
    args = parser.parse_args()
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,3})(?:\.(?:0|[1-9][0-9]{0,3})){2}", args.version):
        parser.error("Use a three-part numeric store version, e.g. 1.0.0.")
    if args.build is not None and not re.fullmatch(r"[1-9][0-9]{0,3}", args.build):
        parser.error("Use a positive build number of at most four digits.")
    disabled = upload_gate and os.environ.get(upload_gate) != "true"
    if disabled and args.action == "upload":
        parser.error(f"Upload disabled. Set {upload_gate}=true only when ready to upload.")

    def resolve_build():
        previous = current_build()
        args.build = args.build or str(previous + 1)
        if int(args.build) > 9999 or (args.action != "export" and int(args.build) <= previous):
            parser.error(f"Choose an unused build number above {previous} and at most 9999.")
        print(f"{name} {args.action}: {BUNDLE} {args.version} ({args.build})", flush=True)
        return previous

    if args.action == "plan":
        resolve_build()
        if disabled:
            print(f"Upload disabled ({upload_gate}).")
        return

    os.umask(0o077)
    with mobile_lock():
        previous = resolve_build()
        output = directory(ROOT / ".artifacts" / name)
        # Reclaim only interrupted runs owned by this script under the checkout lock.
        marker = ".tlbx-ios-build" if name == "ios-appstore" else ".tlbx-android-build"
        for old in output.glob("run-*"):
            if (old.is_dir() and not old.is_symlink() and old.resolve() == old
                    and (old / marker).is_file() and not (old / marker).is_symlink()
                    and shutil.rmtree.avoids_symlink_attacks):
                shutil.rmtree(old)
        success = file(output / f"{args.action}.log")
        failed = file(output / "last-failure.log")
        with tempfile.TemporaryDirectory(dir=output, prefix="run-") as workdir:
            work = Path(workdir)
            (work / marker).touch()
            log = work / "build.log"
            try:
                deploy(args, output, work, log)
                if args.action == "upload":
                    record_upload(args.build, previous)
            except BaseException:
                if log.exists():
                    log.replace(failed)
                    print(f"Diagnostics: {failed}", file=sys.stderr)
                raise
            if log.exists():
                log.replace(success)
