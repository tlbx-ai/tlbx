# Build and release verification

Build storage has explicit lifetimes. `.cache/` holds reusable native downloads,
toolchains, binary packages and the current scanner database; `.dev/` holds current
working/runtime state; `.artifacts/` holds disposable outputs and diagnostics.
Normal native preparation, dev startup and release checks migrate the known old
mixed native caches without copying them. Cache conflicts fail rather than
overwrite data. Native rebuilds use `scripts/build-connect-native.ps1`: it restores
the frozen recipe's exact working paths only while the rebuild owns the storage
lock, parks reusable data afterward even on failure, and removes successful scratch
builds. The pinned recipe, prebuilt hashes and normal offline preparation remain
unchanged. Audit/rebuild runs keep the latest successful output and two failures
on subsequent use. Local dev startup/rebuild/shutdown prunes old generations while
keeping the newest two, recent builds and generations referenced by live processes.
Cleanup never kills processes, follows directory links or cleans another checkout.

Unit, integration, installer, protocol and build-system behavioral tests run only
through **Tests (on demand)** (`build-system-verify.yml`, `workflow_dispatch`).
They are never triggered by pushes, pull requests, builds, tags or publication.
Select a branch/tag in GitHub, or run:

```powershell
gh workflow run build-system-verify.yml --repo tlbx-ai/tlbx --ref <candidate-ref> -f suite=all
```

After every successful dev publication, ask Johannes whether to run this workflow
for the exact tag, including security audits and fresh SBOM snapshots. Ask again
before every main promotion for its frozen candidate and wait for a run/skip
decision. An explicit skip permits promotion; a requested run must finish and be
reviewed. Do not repeat the question for an unchanged candidate after a decision.
Release scripts print the question; they never dispatch automatically. Local build and release entry points also never run
test suites: `-TestCategories` selects validation scope only. Run
`scripts/run-release-tests.ps1 -TestCategories ...` separately when a test run is
explicitly requested, or dispatch Tests (on demand).
Automatic PR/release checks retain compiler/analyzers, typecheck, lint, locked
restore, frozen native hashes, signing and package/build-provenance integrity.
Dependency vulnerability scans, registry audits and fresh SBOM generation run
only in Tests (on demand), suite=all or security. CodeQL remains a PR check.
The Windows package job installs pinned SDK11 and restores locked dependencies
directly, without transferring the large all-RID NuGet cache; SDK10+11 baseline compatibility
is retained in security auditing and the six-platform on-demand suite.

For build timing, manually dispatch `release.yml` against the task branch with
`platform=win-x64` (the default). It builds frontend and the complete Windows-x64 Native AOT runtime set, retains the
archive/SBOM as workflow artifacts and never creates a tag, release or catalog
entry. Compare the complete Windows job duration (excluding queue time), with
rebuild forced; attestation and packaging remain included. Windows ZIPs use fast
Deflate instead of maximum compression; executable contents are unchanged.

Automatic dev and stable releases build Windows x64/x86, Linux x64/ARM64 and
macOS ARM64. macOS Intel is built only on demand using the same signed,
notarized Native AOT packaging path:

```powershell
gh workflow run release.yml --repo tlbx-ai/tlbx --ref <candidate-ref> -f platform=osx-x64
gh run download <run-id> --repo tlbx-ai/tlbx --name macos-package-osx-x64 --dir .artifacts/macos-intel
```

This builds only macOS Intel plus shared checks/frontend, retaining its tar.gz
and matching SPDX SBOM as a workflow artifact for three days. It never creates
or changes a tag, GitHub release or public catalog. On-demand test suites remain
separate and may still include all six platforms.

The five measured full-rebuild Windows x64 jobs took 9:43, 7:46, 6:02, 8:19
and 6:00 (baseline 7:21). The five-attempt limit is exhausted; the 6:00 profile
is retained. The under-five-minute target was not reached. This profile uses
Windows 2022, SDK11 without a NuGet cache transfer, one locked production SLNX
restore and single-threaded host code generation; application optimization flags
remain unchanged.

CI retains SDK 10.0.402 and 11.0.100 side by side for baseline verification,
including the self-hosted signing runner. The repository and all .NET components target .NET 11,
with SDK 11.0.100 pinned in `global.json`. The on-demand platform suite compiles
and runs a minimal net10.0/net11.0 application on all six package platforms
(Windows x64/x86, Linux x64/ARM64, macOS x64/ARM64) and checks SDK selection,
runtime major version and process architecture with `scripts/verify-dotnet-sdks.ps1`.


Every release entry point (`release-dev.ps1`, `release-local.ps1`, `release.ps1`,
`promote.ps1`) requires `-TestCategories`. There is no default or skip-all choice.
Choose after reviewing **all changes since the previous release**, including shared
code, dependencies and build configuration; the dev release prints that diff.

Fresh patch releases skip versions already tagged or reserved in fetched task
history. Resuming or re-preparing a candidate keeps its exact version and still
rejects reuse of a published version.

```powershell
./scripts/release-dev.ps1 -Bump patch -ReleaseTitle 'Fix terminal layout' `
    -ReleaseNotes @('Keep the terminal input visible after resizing.') `
    -mthostUpdate no -TestCategories assets

./scripts/release-dev.ps1 -Bump patch -ReleaseTitle 'Fix session recovery' `
    -ReleaseNotes @('Restore the session after a connection interruption.') `
    -mthostUpdate no -TestCategories frontend,server

./scripts/promote.ps1 -TestCategories all
```

| Category | Checks | Choose for |
|---|---|---|
| `assets` | TypeScript typecheck and TS/CSS lint | CSS, HTML, text, static assets; also inspect the affected UI |
| `frontend` | Typecheck and TS/CSS lint | TypeScript behavior and browser contracts |
| `server` | Server compiler and analyzers, warnings as errors | Server C# and REST APIs |
| `runtime` | Compiler/analyzers for server, TtyHost and AgentHost | PTY, AgentHost, shared code, IPC and protocol changes; add frontend for browser protocol changes |
| `installers` | Published package signature/hash integrity; installer behavior runs on demand | Install/uninstall, startup, certificates and updater changes |
| `dependencies` | Locked dependency inputs in builds; vulnerability audits run on demand | Server dependencies and lockfiles |
| `build` | Runtime compiler/analyzers; Native AOT publication and package integrity remain mandatory in CI | Build/release scripts, packaging, SDK and native dependency changes |
| `all` | All validation above, without test-suite dispatch | Broad changes, uncertain impact; required for stable releases |

Use `all` by itself. Otherwise pass one category or a PowerShell array such as
`-TestCategories frontend,server`. Frontend packaging always runs; its one fresh
install is reused by the selected checks. Package signing, immutable native inputs,
archive and copied-SBOM provenance, and platform builds remain release gates.

The frontend and marketing typechecks use TypeScript 7 through the
`typescript-compiler` npm alias. Their `typescript` dependency supplies the
JavaScript compiler API required by the current ESLint parser and OpenAPI
generator; it is not the compiler used by `typecheck`. The ASP.NET Core 11
generator uses OpenAPI.NET 3.x and explicitly keeps OpenAPI 3.1 output for the
existing TypeScript contract. Native AOT publishing remains enabled for `mt`,
`mthost` and `mtagenthost`.

Shared .NET builds enable .NET 11 Runtime Async (`runtime-async=on`), including
Native AOT. The framework libraries already use this lowering; tlbx validates
its own transport, cancellation and provider contracts with it as well.
For controlled comparison builds, pass `-p:UseRuntimeAsync=false` and clean the
comparison outputs first: changing only a feature property can reuse compiler
outputs. This opt-in does not require preview language syntax or
`EnablePreviewFeatures`. See [Runtime Async](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime#runtime-async).

Native AOT on macOS Intel uses `-Wl,-no_fixup_chains`: the .NET 11 GSS native
archive contains two-byte-aligned pointer relocations that Xcode's chained fixup
encoding rejects. This leaves AOT, signing, notarization and package checks enabled.

Tests use xUnit v3 and Microsoft.Testing.Platform, selected in `global.json`.
Automated behavioral tests cover protocols, settings, installation and updates.
Keep UI presentation, layout, Files, Git, Boards and other product logic out of
the automated suites. Typechecks, lint and package integrity remain automatic; installer behavioral
checks are part of Tests (on demand). Removed tests remain in Git history.
Use `dotnet test --project <path>`; targeted runs use `--filter-class` and
`--report-trx`, rather than VSTest filters or loggers.

The manual audit fails on **security regressions**, compared with the last
published release in the same channel. An exact tagged candidate uses an older
release as baseline, never itself or a newer release. `audit-supply-chain.ps1` queries current
advisory data for the candidate and baseline locked graphs. Existing findings,
including newly reported advisories affecting unchanged dependencies, are reported
without blocking. Newly introduced vulnerable packages/advisories, greater severity,
additional vulnerable installations or development-to-runtime exposure block.
Changing between versions affected by the same advisory does not itself constitute
a regression. Drafts are excluded from baseline selection; manifest-only baseline
inputs are retained in `.git/tlbx-advisory-baselines/`. Locked restores, registry
signatures, package integrity/provenance and complete audit responses remain enforced.
Offline behavioral tests run through `test-release-build-system.ps1` on Windows
and Linux, including unchanged findings, regressions and failed audit responses.

Connect native dependencies are built explicitly once per recipe and committed as
`src/Ai.Tlbx.Ade.ConnectNative/prebuilt/<RID>` artifacts. Normal builds, PRs and
releases run offline `prepare.ps1 -RuntimeIdentifier <RID>` through
`ConnectNative.targets`: verify the recipe/index hashes, then stage the unchanged
bundle, manifest, SPDX source graph and backport VEX into `bin/<RID>`. Missing,
stale or tampered artifacts fail; no compiler or vcpkg fallback is permitted.
The per-RID `audit.ps1` CVE scans run only in the manual security workflow.
Ordinary embedding verifies frozen hashes without downloading a scanner database.
Dependency recipe changes require an explicit `build.ps1` refresh and check-in of
the matching frozen artifacts and index. macOS inner libraries are signed before
freezing. Normal releases still compile the .NET NativeAOT executables and sign/
notarize their macOS packages; those platform compiler/linker tools remain needed.
Native compiler-identity probes and vcpkg binary caches are not release inputs.
The on-demand native suite compiles the existing tiny `load.c` probe
and checks the frozen library against every exact C API export in `ConnectNativeApi.cs`.
It creates no peer/socket and does not rebuild any Connect dependency.
For an explicit refresh on the RID's native toolchain host, after changing the recipe
(repeat build/copy/seal for all affected RIDs before the final --validate-all):

```powershell
$rid = 'win-x64'
$native = 'src/Ai.Tlbx.Ade.ConnectNative'
& ./scripts/build-connect-native.ps1 -RuntimeIdentifier $rid
New-Item -ItemType Directory -Force "$native/prebuilt/$rid" | Out-Null
'bundle.zip','manifest.json','native-dependencies.spdx.json','native-backports.vex.json' |
    ForEach-Object { Copy-Item "$native/bin/$rid/$_" "$native/prebuilt/$rid/$_" -Force }
python "$native/prebuilt.py" --seal $rid
python "$native/prebuilt.py" --validate-all
```

`--seal` accepts optional `--source <provenance.json>` for one build-source record.
Commit the changed recipe, `prebuilt/index.json` and matching RID artifacts together.

Focused JIT-only C# checks may use `-p:SkipConnectNativeBuild=true`; publishing rejects
that property. Release SBOM completion verifies bundle hashes before merging its
native source/dependency graph. Grype is pinned by release-archive hashes, updates
and validates its database, and blocks High/Critical findings. Known vulnerable
OpenSSL and explicitly identified GLib versions must trigger positive controls.
CPE identities are sourced in `native-stack.json`; dependencies without a matching
identity require a separate upstream advisory review on every pin change:
libdatachannel, libnice, libiconv, dirent and plog have no matching CPE catalog
identity. Zero Grype findings are not a security guarantee. Vendor advisories must
also be checked before publishing; PCRE2 10.49 fixes the not-yet-CPE-enriched
[GHSA-r9hj-j2rw-4q3m](https://github.com/PCRE2Project/pcre2/security/advisories/GHSA-r9hj-j2rw-4q3m).
Catalog identities come from the [NVD CPE API](https://nvd.nist.gov/developers/products).
The committed SPDX graph retains the pinned vcpkg source evidence. No native executable
or child process is bundled.

The libdatachannel 0.24.6#3 overlay detaches receive callbacks, removes the stream
and cancels its timer on the GLib dispatch context before releasing the owner.
libnice 0.1.24's legacy `attach_recv(NULL)` installs a NULL-target compatibility
wrapper; the overlay uses the real `attach_recv_ex` detach and pins the patched
source hash. Verify repeated reconnects with requests in flight when changing
these pins; load-only checks cannot detect this teardown crash.
The URL patch also keeps the POSIX ERE closing bracket literal for libc++.
The small macOS PR probe checks the actual patch pattern without the SDK or a
signing identity. PCRE2's public submodule metadata is kept byte-for-byte with
the existing vcpkg SHA512 pin so SDK builds do not depend on GitHub API quotas.

The temporary zlib 1.3.2#3 overlay applies the exact upstream CVE-2026-85091 fix.
Its patch, compiled source and static archive hashes are checked before the native
link/install output is frozen. Packaging verifies that output without re-signing;
macOS signing happens before the frozen binding with an ABI-tracked identity.
ELF/Mach-O RPATH finalization also happens before signing and binding; the pinned
vcpkg post-port RPATH pass is then disabled so it cannot mutate the frozen bytes.
Raw scanner findings remain available. An artifact-scoped OpenVEX `fixed` statement
is accepted only after that hash chain verifies, and receives a release-archive
attestation. Wrong-artifact VEX remains a failing control. Remove this temporary
backport and statement when upgrading to a vendor release containing the fix.

## PR workflow (tlbx code repository only)

`dev` and `main` require PRs and passing checks, including for administrators.
Never disable protection, use `--admin`, or push directly to these branches.
The terminal product does not impose this workflow on repositories it opens.

Start each task in an exclusively owned, clean numbered checkout:

```powershell
git fetch origin
git switch dev
git merge --ff-only origin/dev
git switch -c fix/short-kebab-description
```

Use `feat/`, `fix/`, or `chore/` followed by lowercase ASCII words separated by
hyphens. One task per branch. Open a draft PR once useful work is pushed; mark
it ready before releasing. Commit intended changes before invoking a release.

`release-dev.ps1` keeps the existing required release arguments. It prepares the
version bump and generated assets on the task branch, verifies locally, then
pushes and creates/reuses the PR into dev. It waits for required GitHub checks,
merges with the exact prepared head SHA, and tags that merge commit. Tags cannot
publish unless Release CI finds the matching merged PR and version. This is a
submission until the Release publication gate succeeds and its available platform
assets are verified.

Add `-PrepareOnly` to file the PR without merging/tagging. Re-run the same command
without that switch to finish. Retry state is stored inside this checkout's Git
directory, keyed by task branch: retries reuse the version, PR and tag. Keep the
checkout until the release succeeds. Changed arguments do not replace a pending
release; it resumes the saved request. This is printed in the release summary.

If the target branch advances, preparation stops. Merge the target into the task
branch and resolve conflicts, commit the result, then use `-Reprepare` with the
release arguments to rerun verification and update the same open PR. Explicit
re-preparation retains the saved dev candidate version while it is unmerged and
untagged. Failed preparation retains its state so another correction cannot
silently allocate a second version. Both paths reuse the same PR.
Do not re-prepare a merged/closed PR or reuse a retired task branch name.

Live milestones and the PR URL are flushed to stderr and appended to
`.git/tlbx-release-progress.log`, independent of buffered build output. Dev and
stable releases remain draft until shared frontend lint/build
checks succeed and at least one complete platform archive with its matching SPDX SBOM
passes the publication gate. Each platform build may fail independently, including
signing or Apple notarization, without blocking other complete packages. Every
included package still passes signing, checksums and attestations before upload.
Empty, unknown, duplicate or incomplete archive/SBOM pairs block publication;
zero usable platforms also blocks it. Missing platforms are listed in the release
notes and workflow summary. Builds copy the latest available platform SPDX
snapshot without regenerating it. A missing/invalid snapshot excludes that platform. Installers, the npm launcher and the built-in updater
select a published release containing their platform's archive.

Release uploads retry the same signed archive/SBOM pair at most three times,
inside a three-minute step limit. A failed upload keeps the job failed and saves
only that pair as `release-upload-<rid>-<attempt>` for one day, with a two-minute
artifact-upload limit and no recompression. Successful uploads save no extra
artifact. No workflow or build is automatically rerun.
For manual recovery, use `gh run download <run-id> --name release-upload-<rid>-<attempt> --dir .artifacts/recovery`.
Verify its existing signatures, packaged hashes and GitHub attestations against
the release tag, then run
`scripts/upload-release-assets.ps1 -Tag <tag> -ArchivePath <archive> -SbomPath <sbom>`.
This retries publication without recompiling or signing again.

For stable releases, invoke `promote.ps1 -TestCategories all` from clean updated
dev. To select a minor release number explicitly, use
`promote.ps1 -Version 10.26.0 -TestCategories all`. The target cannot be lower
than the accepted dev version or reuse an existing tag. It freezes the accepted candidate on `chore/promote-X-Y-Z`, includes stable
version/generated changes in its PR into main, and tags only the merged result.
It then creates `chore/sync-main-X-Y-Z` from current dev, merges main into it,
and opens/merges its synchronization PR into dev. This preserves newer dev work
without having to update protected main to satisfy an up-to-date check. Both use merge commits;
never squash or rebase integrations between long-lived branches. Different tip
IDs are expected: dev must contain main's ancestry, including stable metadata.
If synchronization conflicts with newer dev work, resolve and commit on its retained synchronization branch, return to the
promotion branch, and rerun the promotion command. No bypass or force push.
`release.ps1` is an alias for promotion; the old direct-main bump path is removed.
`release-local.ps1` also requires a task branch and files a PR into dev; it
produces local artifacts without automatically merging or publishing a tag.

GitHub automatically deletes merged remote task branches; main/dev remain
protected. After successful release CI and assets, run `scripts/finish-task.ps1`
in the exclusively owned task checkout. It verifies the exact tip was merged,
requires a clean tree and dev ancestry, returns to updated dev and deletes the
local branch without force. If another session uses the checkout, defer cleanup
and report the branch and next step. Keep parked/unmerged work until deliberately
resumed or abandoned; never delete it merely because it is old.

Required checks on both branches: `PR frontend`, `PR server`,
`Release workflow (ubuntu-24.04)`, `Release workflow (windows-2025)`, and both
CodeQL `analyze` languages. PR checks run without path filters, so documentation
and synchronization PRs cannot wait forever for an untriggered required job.
The broad .NET server/host suite runs locally on demand via
`./scripts/run-dotnet-test-suite.ps1 -Configuration Release -WarnAsError`; it is not
a PR or release CI job. Compilation, lint and package integrity checks remain
automatic; vulnerability audits and SBOM generation are on demand.
No mandatory second-person approval is configured. GitHub still enforces
required checks, an up-to-date branch and resolved review conversations.


## SBOM snapshots

Tests (on demand), `suite=all` or `security`, audits the selected source ref and
the five standard-platform native dependency graphs. It separately downloads each RID's newest
public package, verifies its archive signature, hashes and provenance, and
rescans it with Syft. Native SBOM inputs come from that package's exact tag.
Snapshots identify the scanned tag/commit/archive digest and retain their real
creation date. Thus a pre-promotion audit checks the candidate dependencies,
while its package snapshot describes the last published binary.

Per-RID `sbom-snapshot-<rid>` artifacts are retained for 90 days. Standard releases
reuse the newest snapshot from a successful manual Tests run; published SPDX
assets seed reuse and preserve snapshots after artifact expiry. A reused snapshot
may predate changed code or dependencies. It is not a fresh inventory or security
scan of the new archive. The release summary exposes its source and creation date.
The ordinary workflow verifies both expected files exist, then attests archive and copied-SPDX file digests together as build outputs,
without issuing a false fresh archive/SBOM inventory predicate. Older releases'
exact archive/SBOM attestations remain verifiable for historical downloads. The mirror
checks a copied SPDX digest in the unique archive proof, avoiding the CLI limit on
attestations returned for a shared snapshot digest.

## Mobile and tooling

Android/iOS already load the UI from the configured tlbx server. A server release
does not build or publish their apps. Mobile verification selects each platform
independently on source changes, with both checked on a manual or weekly run.
The [mobile store scripts](../src/connectors/STORE_SETUP.md) and manual iOS and
Android Release workflows separate signed exports from uploads. Play uploads
are disabled by default. Review and rollout stay in the store consoles.
Server, Android and tooling dependency auditing belongs to Tests (on demand).
The tooling test selection retains npm-launcher contracts; ordinary mobile builds
and lint remain independent.
`all` means all **server release** clusters, not an Xcode requirement on Windows.

## Reusing host binaries

Dev web-only releases may reuse `mthost`, `mtagenthost` and Windows `mttmux` plus
ConPTY from `v<pty>` in tlbx-ai/tlbx. The complete archive must pass GitHub provenance
verification for `release.yml`. Its runtime-input metadata must match RID, runtime
version, configuration, exact SDK and canonical source/dependency/build inputs;
binary checksums are checked before copying. New archives are signed and attested
again with the latest available SBOM snapshots. Reused macOS host signatures are preserved.

Full runtime and stable releases build hosts afresh. Missing baseline assets or
old/mismatched metadata fall back to a regular build; failed provenance or checksum
verification aborts. `mtagenthost` now shares `pty` versioning with `mthost`.
An initial full runtime release seeds the reuse metadata. `mt` still builds for all
six supported targets because it embeds the current web frontend.

Do not use `-mthostUpdate no` to hide runtime source changes: it controls installed
host replacement, independently of test selection or the cold-build fallback.
## HTTPS build distribution

Native clients and installers discover published packages through
`https://builds.tlbx.ai/v1/channels/dev/releases.json` or `main/releases.json`
(`main` is the stable channel). They do not call the GitHub release API.
Archives and their matching SPDX documents keep their original bytes under
`/{channel}/{version}/{platform}/{filename}`; original signed manifests are
available at `/v1/releases/{tag}/{platform}/version.json`.

After GitHub publication, `release.yml` runs `scripts/publish-builds.ps1`.
It checks the GitHub archive digests, provenance, SPDX attestation and vendor
manifest before uploading over HTTPS. Each request uses a fresh GitHub OIDC
token scoped to this repository and workflow; no upload secret lives on clients.
The service stages uploads privately, verifies them again, then publishes an
immutable complete set of platform archive/SPDX pairs. Only the latest three
versions per channel remain. Incomplete transfers do not enter the catalog.

`mirror-builds.yml` seeds or repairs the catalog after relevant protected-dev
changes. Rerun that existing workflow run to retry an interrupted backfill.
Manual dispatch becomes available after the workflow reaches the default branch.
The publisher tests and build-server HTTP/storage/authentication tests belong to
the local `build` test cluster and the focused distribution CI workflow.
Hosting configuration lives in `linode-deploy`; only the existing HTTPS ingress
is public, and all package data/staging live on the mounted storage volume.
