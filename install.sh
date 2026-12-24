#!/bin/sh
# curl -fsSL https://get.tlbx.ai/install.sh | sh
# curl -fsSL https://get.tlbx.ai/install.sh | sh -s -- --dev --user
# Unattended first install: supply one UTF-8 line to sh install.sh --password-stdin.
set +x
set -eu
umask 077
unset TAR_OPTIONS
origin=https://builds.tlbx.ai
channel=main
port=2000
scope=
browser=yes
uninstall=no
password_stdin=no
corporate=no
corporate_profile=workstation-ai
org_name=
link_server_url=
oidc_issuer_url=
oidc_client_id=
work=
log=
tty_state=
child=
stage='initialization'

say() {
    line="[$(date +%H:%M:%S)] $*"
    printf '%s\n' "$line" >&2
    if [ -n "$log" ]; then printf '%s\n' "$line" >>"$log" || :; fi
}

step() { stage="[$1/7] $2"; say "$stage"; }
fail() { say "ERROR during $stage: $*"; exit 1; }
have() { command -v "$1" >/dev/null 2>&1; }

cleanup() {
    code=$?
    trap - EXIT INT TERM HUP
    set +e
    if [ -n "$tty_state" ]; then stty "$tty_state" </dev/tty; printf '\n' >&2; fi
    if [ -n "$child" ]; then kill "$child" 2>/dev/null; fi
    if [ "$code" -ne 0 ]; then
        say "Stopped during $stage (exit $code)."
        if [ -n "$log" ]; then printf 'Failure log: %s\n' "$log" >&2; fi
    elif [ -n "$log" ]; then rm -f "$log"; fi
    if [ -n "$work" ]; then rm -rf "$work"; fi
    exit "$code"
}

# Poll the direct child. A detached supervisor can inherit output descriptors,
# so waiting for EOF on a tee pipeline could hang forever.
run() {
    limit=$1
    shift
    : >"$work/output" || fail 'Cannot write process output. Check free disk space.'
    "$@" </dev/null >>"$work/output" 2>&1 &
    child=$!
    elapsed=0
    shown=0
    while kill -0 "$child" 2>/dev/null; do
        drain
        if [ "$elapsed" -ge "$limit" ]; then
            kill "$child" 2>/dev/null || :
            sleep 1
            kill -KILL "$child" 2>/dev/null || :
            wait "$child" 2>/dev/null || :
            child=
            say "Timed out after $limit seconds."
            return 1
        fi
        if [ "$elapsed" -gt 0 ] && [ $((elapsed % 8)) -eq 0 ]; then
            progress=
            if [ -f "$work/download" ]; then progress=" ($(wc -c <"$work/download") bytes)"; fi
            say "$stage - still running after ${elapsed}s$progress"
        fi
        sleep 1
        elapsed=$((elapsed + 1))
    done
    result=0
    wait "$child" || result=$?
    child=
    drain
    if [ "$result" -ne 0 ]; then say "${1##*/} exited with code $result."; fi
    return "$result"
}

drain() {
    count=$(wc -l <"$work/output")
    count=$((count + 0))
    if [ "$count" -gt "$shown" ]; then
        sed -n "$((shown + 1)),${count}p" "$work/output" | while IFS= read -r message; do say "  | $message"; done
        shown=$((count + 0))
    fi
}

download() {
    url=$1
    dest=$2
    max=$3
    attempt=1
    while [ "$attempt" -le 3 ]; do
        rm -f "$work/download"
        if have curl; then
            set -- curl -q --proto '=https' -fsS --connect-timeout 20 --max-time 600 \
                --speed-limit 256 --speed-time 45 --max-filesize "$max" -L --max-redirs 0 -o "$work/download"
        else
            set -- wget --no-config --tries=1 --timeout=45 --max-redirect=0 -nv -O "$work/download"
        fi
        if [ "$attempt" -eq 3 ]; then set -- "$@" -4; fi
        if run 610 "$@" "$url" && [ -s "$work/download" ]; then
            bytes=$(wc -c <"$work/download")
            if [ "$bytes" -le "$max" ] && { [ "$dest" = "$catalog" ] || [ "$bytes" -eq "$max" ]; }; then
                mv "$work/download" "$dest"
                return
            fi
            say "Unexpected length $bytes (limit $max)."
        fi
        say "Download attempt $attempt/3 failed for $url."
        attempt=$((attempt + 1))
        if [ "$attempt" -le 3 ]; then sleep 2; fi
    done
    fail "Check DNS, HTTPS proxy, CA trust, captive portal and access to builds.tlbx.ai."
}

sha256() {
    if have sha256sum; then sha256sum; else shasum -a 256; fi
}

release() {
    if have jq; then
        jq -er --arg name "$asset" '
          first(.[] | . as $r | [.assets[] | select(.name == $name)] | select(length == 1) |
            [$r.tag_name, .[0].browser_download_url, .[0].digest, .[0].size] | @tsv)
        ' "$catalog"
    else
        python3 - "$catalog" "$asset" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8-sig") as stream:
    releases = json.load(stream)
for release in releases:
    matches = [a for a in release["assets"] if a["name"] == sys.argv[2]]
    if len(matches) == 1:
        a = matches[0]
        print(release["tag_name"], a["browser_download_url"], a["digest"], a["size"], sep="\t")
        break
else:
    sys.exit(1)
PY
    fi
}

json_field() {
    if have jq; then
        jq -er --arg key "$2" 'getpath($key | split("/"))' "$1"
    else
        python3 -c 'import json,sys
with open(sys.argv[1], encoding="utf-8-sig") as f:
    value = json.load(f)
for key in sys.argv[2].split("/"):
    value = value[key]
print(value)' "$1" "$2"
    fi
}

verify_release() {
    # Verify the same manifest-v2 signature as scripts/publish-builds.ps1.
    cat >"$work/key.pem" <<'PEM'
-----BEGIN PUBLIC KEY-----
MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAE9txOtWhrtgO7q8Hlpe7tzv8ARMHaLYpO
1JFm9psIc6LyBMLgwgz0GXfL+kU7iDVK0GyE6q2nsz7AEhKfwfbQY7d+k/WKPDEv
V6OzYIYStxW4v2mAKNY1XHyuOntapcb/
-----END PUBLIC KEY-----
PEM
    for field in signedPayload metadataSignature; do
        data=$(json_field "$payload/version.json" "$field") || fail "Missing $field in release manifest."
        printf '%s' "$data" | openssl base64 -d -A >"$work/$field" || fail 'Invalid release manifest.'
    done
    signed="$work/signedPayload"
    openssl dgst -sha256 -verify "$work/key.pem" -signature "$work/metadataSignature" "$signed" >/dev/null ||
        fail 'Release signature verification failed. Check proxy and download integrity.'
    track=stable
    if [ "$channel" = dev ]; then track=dev; fi
    if [ "$(json_field "$signed" signatureVersion)" != 2 ] || [ "$(json_field "$signed" web)" != "$version" ] ||
       [ "$(json_field "$signed" channel)" != "$track" ] || [ "$(json_field "$signed" platform)" != "$rid" ]; then
        fail 'Signed version, platform or channel does not match the catalog.'
    fi
    for binary in tlbx tlbx-server tlbx-pty tlbx-agent mt mthost mtagenthost mttmux; do
        [ -f "$payload/$binary" ] || continue
        checksum=$(sha256 <"$payload/$binary") || fail "Cannot hash $binary."
        if [ "${checksum%% *}" != "$(json_field "$signed" "checksums/$binary")" ]; then
            fail "Signed checksum mismatch for $binary."
        fi
    done
    say 'Release signature and executable checksums verified.'
}

choose_workdir() {
    for base in "${TMPDIR:-/tmp}" /tmp "${HOME:-}/.cache" "${HOME:-}"; do
        case "$base" in /*) ;; *) continue ;; esac
        [ -d "$base" ] || continue
        work=$(mktemp -d "$base/tlbx.XXXXXXXX") || continue
        if printf '#!/bin/sh\nexit 0\n' >"$work/check" && chmod 700 "$work/check" && "$work/check" 2>/dev/null; then
            log=$(mktemp "$base/tlbx-install.XXXXXXXX") || fail 'Cannot create diagnostic log.'
            return
        fi
        rm -rf "$work"
        work=
    done
    fail 'Set TMPDIR to a writable directory on a filesystem that permits execution.'
}

read_secret() {
    printf '%s' "$1" >&2
    tty_state=$(stty -g </dev/tty) || fail 'Cannot read terminal settings.'
    stty -echo </dev/tty
    IFS= read -r secret </dev/tty || fail 'Password input cancelled.'
    stty "$tty_state" </dev/tty
    tty_state=
    printf '\n' >&2
}

configure_login() {
    # Never replace corrupt stores or copy a legacy password over newer secrets.
    set -- "$settings" "$legacy"
    if [ "$scope" = system ]; then set -- "$@" /var/lib/midterm; fi
    for location do
        file="$location/secrets.json"
        [ -e "$file" ] || continue
        if have jq; then
            status=$(jq -er 'if type != "object" then error("store") elif (."midterm.password_hash" // "") != "" then "set" else "empty" end' "$file" 2>/dev/null) ||
                fail "Cannot read $file. Check permissions or restore your secret store."
        else
            status=$(python3 -c 'import json,sys; print("set" if json.load(open(sys.argv[1], encoding="utf-8-sig")).get("midterm.password_hash") else "empty")' "$file" 2>/dev/null) ||
                fail "Cannot read $file. Check permissions or restore your secret store."
        fi
        if [ "$status" = set ]; then
            say 'Preserving existing login password.'
            return
        fi
        if [ "$location" != "$settings" ]; then
            fail "Legacy store $file has no password. Back it up and repair the legacy installation before migrating."
        fi
        break
    done
    if [ "$os" = Darwin ] && [ "$scope" = user ]; then
        suffix=$(printf '%s' "$settings" | sha256) || fail 'Cannot determine Keychain identity.'
        service="ai.tlbx.$(printf '%.16s' "$suffix")"
        if security find-generic-password -s "$service" -a midterm.password_hash >/dev/null 2>&1; then
            say 'Preserving existing Keychain credentials.'
            return
        elif [ "$?" -ne 44 ]; then fail 'Cannot inspect login Keychain. Unlock it and retry.'; fi
    fi
    unset secret password
    if [ "$password_stdin" = yes ]; then
        IFS= read -r password || fail 'Provide one newline-terminated password on stdin.'
    else
        if ! ( : </dev/tty ) 2>/dev/null || ! have stty; then
            fail 'First install requires a terminal or a saved installer run with --password-stdin.'
        fi
        read_secret 'New login password (10-1024 characters): '
        password=$secret
        read_secret 'Confirm password: '
        [ "$secret" = "$password" ] || fail 'Passwords do not match.'
    fi
    # The server enforces the 10..1024 UTF-16 length rule, including non-BMP characters.
    printf '%s\n' "$password" | "$payload/tlbx-server" --set-password --settings-dir "$settings" "$mode" ||
        fail 'Cannot set password. Use 10-1024 characters and check permissions on the settings directory.'
    unset secret password
}

# Probe only loopback, without proxy or redirects. A generic HTTP 200 is not tlbx.
probe() {
    for scheme in https http; do
        endpoint="$scheme://127.0.0.1:$port/api/version"
        if have curl; then
            curl -q --noproxy '*' -ks --max-time 3 --max-filesize 4096 -D "$work/headers" -o /dev/null "$endpoint" || continue
        else
            wget --no-config --no-proxy --no-check-certificate --max-redirect=0 --timeout=3 --tries=1 -S -O /dev/null "$endpoint" 2>"$work/headers" || :
        fi
        if grep -Eiq '^[[:space:]]*X-MidTerm-Auth-Required: true' "$work/headers"; then
            if grep -Eq 'HTTP/[^ ]+ 401' "$work/headers"; then return 0; fi
            if grep -Eq 'HTTP/[^ ]+ 503' "$work/headers"; then
                fail "Password unavailable. Run tlbx --set-password --settings-dir \"$settings\" $mode and restart tlbx."
            fi
        fi
    done
    return 1
}

main() {
    trap cleanup EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM
    trap 'exit 129' HUP
    while [ "$#" -gt 0 ]; do
        case "$1" in
            --dev) channel=dev ;;
            --port) [ "$#" -gt 1 ] || fail '--port requires a number.'; shift; port=$1 ;;
            --user|--system) [ -z "$scope" ] || fail 'Choose one installation mode.'; scope=${1#--} ;;
            --no-browser) browser=no ;;
            --password-stdin) password_stdin=yes ;;
            --uninstall) uninstall=yes ;;
            --corporate) corporate=yes ;;
            --corporate-profile) [ "$#" -gt 1 ] || fail '--corporate-profile requires a profile name.'; shift; corporate_profile=$1 ;;
            --org) [ "$#" -gt 1 ] || fail '--org requires an organization name.'; shift; org_name=$1 ;;
            --link-server) [ "$#" -gt 1 ] || fail '--link-server requires a URL.'; shift; link_server_url=$1 ;;
            --oidc-issuer) [ "$#" -gt 1 ] || fail '--oidc-issuer requires a URL.'; shift; oidc_issuer_url=$1 ;;
            --oidc-client-id) [ "$#" -gt 1 ] || fail '--oidc-client-id requires a client ID.'; shift; oidc_client_id=$1 ;;
            *) fail 'Unknown option. Use --dev, --port N, --user, --system, --no-browser, --password-stdin, --corporate, --corporate-profile, --org, --link-server, --oidc-issuer, --oidc-client-id or --uninstall.' ;;
        esac
        shift
    done
    case "$port" in ''|*[!0-9]*|??????*) fail 'Expected port 1-65535.' ;; esac
    if [ "$port" -lt 1 ] || [ "$port" -gt 65535 ]; then fail 'Expected port 1-65535.'; fi
    os=$(uname -s)
    uid=$(id -u)
    if [ -z "$scope" ]; then
        if [ "$uid" = 0 ]; then scope=system; else scope=user; fi
    fi
    if [ "$scope" = system ]; then
        [ "$uid" = 0 ] || fail 'System mode requires root. Run the saved script as root or use --user. No sudo prompt is attempted.'
        settings=/usr/local/etc/tlbx
        legacy=/usr/local/etc/midterm
        root=/opt/tlbx
        if [ "$os" = Darwin ]; then root=/usr/local/lib/tlbx; fi
        mode=--service-mode
    else
        case "${HOME:-}" in /*) ;; *) fail 'Set HOME to an absolute user directory.' ;; esac
        if [ ! -d "$HOME" ] || [ ! -w "$HOME" ]; then fail 'HOME must exist and be writable.'; fi
        settings="$HOME/.tlbx"
        legacy="$HOME/.midterm"
        root="$HOME/.local/share/tlbx"
        if [ "$os" = Darwin ]; then root="$HOME/Library/Application Support/tlbx"; fi
        mode=--user-mode
    fi
    if [ "$corporate" = yes ] && [ "$scope" != system ]; then
        fail '--corporate requires --system (root) to write root-owned /etc/tlbx/policy.json.'
    fi
    if [ "$uninstall" = yes ]; then
        if [ "$uid" = 0 ] && [ "$scope" = user ]; then fail 'Run user uninstall as the installing user.'; fi
        [ -x "$root/tlbx" ] || fail "No executable at $root/tlbx. Check installation scope."
        exec "$root/tlbx" uninstall --yes
    fi

    for tool in mktemp chmod mkdir rm mv tar grep sed wc tr sleep cat openssl; do
        have "$tool" || fail "Install the missing tool '$tool' and retry."
    done
    choose_workdir
    step 1 "Checking $os, $scope mode and dependencies"
    arch=$(uname -m)
    case "$os" in
        Linux)
            platform=linux
            if [ -f /etc/alpine-release ] || (ldd --version 2>&1 | grep -qi musl); then
                fail 'This package requires glibc. Use a glibc-based distribution or container.'
            fi
            if [ "$scope" = system ] && { ! have systemctl || [ ! -d /run/systemd/system ]; }; then
                fail 'No systemd detected. Enable it or use --user for a session in WSL or a container.'
            fi ;;
        Darwin)
            platform=osx
            if [ "$(sysctl -n hw.optional.arm64 2>/dev/null || :)" = 1 ]; then arch=arm64; fi ;;
        *) fail "Unsupported OS $os. Use Linux or macOS." ;;
    esac
    case "$arch" in
        arm64|aarch64) rid=$platform-arm64 ;;
        x86_64|amd64) rid=$platform-x64 ;;
        *) fail "Unsupported architecture $arch. Use 64-bit x86 or ARM64." ;;
    esac
    have curl || have wget || fail 'Install curl or GNU wget.'
    have sha256sum || have shasum || fail 'Install sha256sum or shasum.'
    have jq || { have python3 && python3 -c 'import json' >/dev/null 2>&1; } || fail 'Install jq or Python 3.'
    asset="mt-$rid.tar.gz"
    catalog="$work/releases.json"
    step 2 "Checking $channel catalog for $asset"
    download "$origin/v1/channels/$channel/releases.json" "$catalog" 33554432
    record=$(release 2>"$work/parse-error") || fail "No usable $asset release. Check platform availability, proxy and captive portal."
    IFS="$(printf '\t')" read -r tag url digest size <<EOF
$record
EOF
    printf '%s\n' "$tag" | grep -Eq '^v[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.-]+)?$' || fail 'Invalid release tag.'
    version=${tag#v}
    [ "$url" = "$origin/$channel/$version/$rid/$asset" ] || fail 'Unexpected release URL.'
    expected=${digest#sha256:}
    printf '%s\n' "$expected" | grep -Eq '^[a-fA-F0-9]{64}$' || fail 'Invalid SHA-256 metadata.'
    case "$size" in ''|*[!0-9]*|??????????*) fail 'Invalid release size.' ;; esac
    [ "$size" -gt 0 ] || fail 'Empty release.'
    step 3 "Downloading $tag ($size bytes)"
    archive="$work/package.tar.gz"
    download "$url" "$archive" "$size"
    step 4 'Verifying SHA-256 and archive contents'
    checksum=$(sha256 <"$archive") || fail 'SHA-256 tool failed.'
    [ "${checksum%% *}" = "$(printf '%s' "$expected" | tr A-F a-f)" ] || fail 'Digest mismatch. Check proxy, filtering and disk space.'
    tar -tvzf "$archive" >"$work/files" || fail 'Corrupt archive. Check gzip and tar support.'
    if grep -Ev '^[-d]' "$work/files" >/dev/null; then fail 'Archive contains links or special files.'; fi
    tar -tzf "$archive" >"$work/names" || fail 'Cannot list archive.'
    if grep -Ev '^(\./)?(\.?|tlbx(-server|-pty|-agent)?|mt(host|agenthost|tmux)?|version\.json|runtime-inputs\.json|SHA256SUMS\.txt|THIRD-PARTY-LICENSES\.txt)$' "$work/names" >/dev/null; then
        fail 'Unexpected file or invalid archive path.'
    fi
    payload="$work/payload"
    mkdir "$payload"
    tar -xzf "$archive" -C "$payload" || fail 'Extraction failed. Check free space and permissions.'
    for binary in tlbx tlbx-server tlbx-pty tlbx-agent; do
        if [ ! -f "$payload/$binary" ] || ! chmod 755 "$payload/$binary"; then fail "Missing or inaccessible $binary. Check quarantine."; fi
    done
    verify_release
    step 5 'Checking runtime compatibility and credentials'
    if [ "$os" = Darwin ] && have xattr && xattr -p com.apple.quarantine "$payload/tlbx" >/dev/null 2>&1; then
        say 'macOS quarantine detected. Check Privacy & Security if Gatekeeper blocks launch.'
    fi
    run 30 "$payload/tlbx-server" --version || fail 'Check OS version, glibc, CPU architecture, noexec and quarantine.'
    configure_login
    if [ "$scope" = system ]; then umask 022; fi
    if [ "$corporate" = yes ]; then
        say "Applying OS-enforced Corporate Mode policy profile '$corporate_profile'..."
        set -- "$payload/tlbx-server" --write-corporate-policy "$corporate_profile"
        if [ -n "$org_name" ]; then set -- "$@" --org "$org_name"; fi
        if [ -n "$link_server_url" ]; then set -- "$@" --link-server "$link_server_url"; fi
        if [ -n "$oidc_issuer_url" ]; then set -- "$@" --oidc-issuer "$oidc_issuer_url"; fi
        if [ -n "$oidc_client_id" ]; then set -- "$@" --oidc-client-id "$oidc_client_id"; fi
        run 30 "$@" || fail "Failed to write corporate policy for profile '$corporate_profile'."
    fi
    step 6 "Installing tlbx $version on port $port"
    run 300 "$payload/tlbx" setup --from-dir "$payload" --version "$version" --port "$port" "--$scope" --no-browser ||
        fail "Check $settings/setup.log, port $port, service manager, disk and permissions."
    step 7 'Finishing installation'
    probe || fail "No verified tlbx response on port $port. Check $settings/setup.log and the service manager."
    url="$scheme://localhost:$port"
    if [ "$browser" = yes ] && [ -z "${SSH_CONNECTION:-}" ] && [ "$uid" != 0 ]; then
        if [ "$os" = Darwin ]; then
            run 10 open "$url" || say 'Could not open the browser.'
        elif [ -n "${DISPLAY:-}${WAYLAND_DISPLAY:-}" ] && have xdg-open; then
            run 10 xdg-open "$url" || say 'Could not open the browser.'
        fi
    fi
    say "Installation complete. Open $url"
}

main "$@"
