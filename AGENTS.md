Use tlbx supervision when this terminal actually runs inside tlbx.
Use native tlbx MCP as the primary agent interface. The generated Bash/PowerShell
CLI is a deprecated transitional fallback, planned for removal soon. Use it only
when MCP is unavailable, a required operation is missing/broken, or the user
explicitly requests CLI. Report concrete MCP gaps and keep new workflows on MCP.
Preserve existing fallback behavior and its protocol checks during the transition;
both interfaces share the existing C# services.
Keep automated behavioral tests focused on protocols, settings, installation and
updates. Do not add UI, layout or general product-logic test suites without an
explicit request. Removed tests can be recovered from Git history.
All unit, integration and behavioral test runs belong exclusively in the manually
dispatched Tests (on demand) workflow, build-system-verify.yml. Never call it from
push, PR, release or artifact publication workflows. Keep compiler/analyzers,
typecheck, lint, frozen native hashes, package/signature integrity and build provenance automatic.
Dependency vulnerability audits (including native CVE scans) and fresh SBOM generation
belong to Tests (on demand), suite=all or security. Ordinary builds reuse the latest
available platform SPDX snapshot; never describe it as a fresh scan of that build.
After every successfully published dev build, explicitly ask Johannes whether to run
Tests (on demand), suite=all, for that exact tag. Before every main promotion, ask the
same question for the frozen candidate and wait for his run/skip decision. An explicit
skip permits promotion; an explicit run must finish and its result must be reviewed.
Never dispatch automatically or repeat the question after a decision for an unchanged
candidate. Include security/SBOM generation in the question so it cannot be forgotten.
An explicitly requested verification run includes repairing actionable failures in the
task's scope and rerunning the affected checks through Tests (on demand), including on
the repaired successor candidate. Do this without another permission question. Keep
the existing checks enabled, review the complete result, and continue until green or
until a concrete blocker requires user input. This does not authorize unrelated work
or automatic test dispatch from CI/release workflows.
Local build and release scripts also never start test suites. -TestCategories selects build/analysis/integrity checks, not permission to run tests. Use run-release-tests.ps1 separately only when an explicit test run was requested.
Tests must exercise a concrete contract or failure. Do not assert source text,
workflow job layout, documentation wording or arbitrary catalog counts. Reuse
existing fixtures; keep build/setup costs separate from actual test duration.
For recovery from a broken tlbx instance in an external terminal, use direct
Windows diagnostics, Git and repository scripts. Do not retry session-context
binding or require tlbx CLI operations that this terminal cannot perform.

If `.tlbx/AGENTS.md` exists, follow it for browser control and tmux workflows.
If it does not exist, do not assume extra MidTerm-specific workflow permissions.

## Release Authority

Build scripts separate lifetimes: reusable downloads, toolchains, binary caches and the current valid scanner database belong in Git-ignored `.cache/`; current incremental/runtime state belongs in `.dev/` or standard tool working directories; disposable packages and diagnostics belong in `.artifacts/`. Reuse caches and clean owned obsolete output on use. Keep current deliverables until consumed and bounded failure diagnostics; validate paths, reject links and preserve active/locked runs and other checkouts. Use `scripts/build-storage.ps1` for the existing storage boundaries. Explicit native source rebuilds use `scripts/build-connect-native.ps1`, which manages cache storage around the unchanged frozen native recipe; ordinary builds never invoke a native source rebuild.

For feature availability, verify the exact requested runtime by URL/service identity,
live version and the feature's actual protocol call. A prepared candidate, a higher
version number or a different running instance is not completion evidence.
Report source verification, published packages and installed runtime verification
separately; updating an installed instance requires explicit authorization.

Every release invocation must explicitly pass `-TestCategories`: one or more of
`assets`, `frontend`, `server`, `runtime`, `installers`, `dependencies`, `build`,
or `all` alone. Review the complete changes since the previous release before
choosing; never reflexively append `all` or a narrow category. Shared code,
protocol, dependency and build changes need the corresponding broader coverage.
Stable releases/promotions require `all`. See `docs/BUILD-RELEASE.md` for cluster
contents. The choice is independent of `-mthostUpdate`: changed host runtimes
still need `yes`, even when the build can fall back from reuse to compilation.

Release requests authorize the complete matching script workflow in the current turn. Do not run unrelated release, tag, publish, promote, or merge-to-main workflows outside the requested path.

On-demand dependency audits compare current advisory data against the last published release in the same channel. Unchanged findings remain visible; new vulnerabilities or increased severity/exposure fail the manual audit. Draft releases are never baselines. Vulnerability scans and SBOM generation are not automatic release gates. Lockfile, package signature/hash and build-provenance checks remain mandatory. See `scripts/audit-supply-chain.ps1` and `docs/BUILD-RELEASE.md`.

A release is valid with at least one complete verified platform archive and its latest available platform SBOM snapshot after shared checks pass. Missing platforms must be listed explicitly; their build/signing/notarization failures must not block other platforms. Never skip integrity checks for included packages or publish an incomplete archive/SBOM pair. See `docs/BUILD-RELEASE.md`.

## Repository branch workflow

These rules apply only to tlbx-ai/tlbx. The tlbx terminal product remains workflow agnostic.
- Before editing, select a clean unoccupied checkout, fetch origin, and create a task branch from updated `origin/dev`.
- Branch names: `feat/<short-kebab-description>`, `fix/<short-kebab-description>`, or `chore/<short-kebab-description>`; lowercase ASCII words separated by hyphens. One coherent task per branch.
- Routine task branches in an already selected checkout are authorized without another confirmation. New worktrees/additional checkouts still require explicit authorization.
- `dev` and `main` are protected integration branches. Never push directly, force-push them, bypass PR checks, or weaken protection to finish a release.
- Push useful work and open a draft PR early. Keep its next step clear; explicitly mark parked or abandoned work instead of leaving unexplained WIP branches.
- On completion, verify release CI/assets, then run `scripts/finish-task.ps1` in the exclusively owned checkout. It only retires a clean branch whose exact tip is merged into dev. GitHub deletes merged remote task branches automatically. If cleanup cannot run safely, report the branch and what prevents retirement. Never discard unmerged work or another session's edits.
- Keep the permanent numbered checkout; return it to updated `dev`. No stable promotion is implied by a dev release.

- Midterm is programmed in c# and typescript -> all major data processing/protocol logic/business logic shall be handled in c#, the typescript frontend shall be held as lean as possible.
- The main mt process is the control plane and must not load the native WebRTC stack. Run each Link peer in a dedicated child mode of the same signed mt executable, with inherited private IPC, bounded messages, bounded shutdown and parent-death cleanup. A native transport crash must close only that peer; authentication and HTTP authorization stay in the main process. Do not extract or trust a separate network executable. Preserve signature, native dependency and ABI verification.
- Normal builds, PR checks and releases use only Git-tracked Connect native bundles from `src/Ai.Tlbx.MidTerm.ConnectNative/prebuilt/<rid>`, verify the pinned recipe and artifact hashes, and fail when bytes are missing, stale or tampered. Never fall back to `build.ps1`, vcpkg or another native source rebuild. Rebuild native dependencies explicitly only when their recipe changes, then check in the corresponding frozen binaries and verification evidence together.
- Use best practices for maintainable memory efficient code that uses the newest available .net features >= .net 10
- We do not have a big team continuously revisiting code quality, and we cannot afford to come back later to clean up avoidable leftovers. If a feature change or refactor supersedes logic, helpers, types, config, branches, or APIs, remove that dead code in the same change. Do not leave cleanup debt behind on the assumption that someone will revisit it later.
- always search if somthing exist first before implementing new features/api surfaces
- Midterm is in production, it is used by large teams and needs to be stable and performant
- For keyed UI lists/trees, use `src/Ai.Tlbx.MidTerm/src/ts/utils/domReconcile.ts`; content-only hot updates must preserve DOM node identity and full rebuilds are only for structural add/remove/move/filter changes.

Rules:

- "Cut a dev/prerelease" authorizes the full `scripts/release-dev.ps1` cycle: version bump and verification on the task branch, push/create or reuse its PR into `dev`, wait for required checks, merge without bypass, tag the exact merged commit, and verify CI/artifacts.
- If the user says "patch release", "minor release", or "major release" without specifying stable/main/promote, default to the full dev/prerelease path with `scripts/release-dev.ps1`.
- "Stable release", "main release", and "promote" all mean the stable promotion path from `dev` to `main`. Use `scripts/promote.ps1`; `scripts/release.ps1` is an alias for the same protected promotion path.
- "Promote current dev to stable" authorizes the complete `scripts/promote.ps1` workflow: create `chore/promote-X-Y-Z` from the accepted dev candidate, include stable version/generated changes, verify all clusters, create/find and merge its PR into `main`, tag the exact merged commit, and merge a `main` to `dev` synchronization PR. Always preserve ancestry with merge commits between integration branches.
- Dev/prerelease path: use `scripts/release-dev.ps1`.
- Stable promotion path: use `scripts/promote.ps1`.
- Never promote to stable, merge to `main`, or run `scripts/promote.ps1` unless the user explicitly asks for stable/main/promote. A dev/prerelease request never implies stable promotion.
- Release scripts may push task branches and annotated tags as part of the authorized cycle. Re-run the same command to resume an interrupted PR/merge/tag; use `-PrepareOnly` when only preparing a review. Never label a submitted tag as a successful release before CI/assets succeed.
- For MidTerm fixes, implement and verify the change, then cut a dev patch release with `scripts/release-dev.ps1` unless no good solution was found, verification is uncertain, or Johannes explicitly says not to release yet.
- Before running a release script, inspect `git status`. Fix normal worktree issues yourself, including committing intended changes or removing accidental generated leftovers. If the tree contains outlandish or unrelated changes whose ownership or intent is unclear, stop and ask before releasing.
- Choose `-mthostUpdate yes` when the protocol between `mt`, `mthost`, or `mtagenthost` changes, or when `mthost`/`mtagenthost` internals changed in a way that must ship to running installs. Choose `-mthostUpdate no` for web/frontend-only changes. If uncertain, ask before releasing.
- For release tasks, the final stop message must end by showing the release contents. Prefer dumping the same changelog entries that were passed to the release script.

## Terminal Design Constraints

- Keyboard paste must preserve the browser's trusted paste event and consume its clipboardData text/image files. Do not cancel Ctrl/Cmd+V merely because async clipboard APIs exist: permission may be denied in a secure Link iframe. Verify real text and image paste with clipboard-read denied, plus granted permission and duplicate-delivery checks; use an isolated browser clipboard, never the user's or server's OS clipboard.

- **Windows Service (`LocalSystem`) user-context boundary (mandatory):** `mt.exe` runs as `LocalSystem` (`C:\Windows\System32\config\systemprofile`) while terminals and agents run as `settings.RunAsUser`. Never call `Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)` or `Process.Start(...)` directly in feature/session services. Resolve provider/user home paths exclusively via `ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, provider)` (and `ResolveConfiguredCodexHome(settings)` for Codex) or `AppServerControlHostEnvironmentResolver.ResolvePreferredWindowsProfileDirectory(...)`; spawn user-context child processes via `TtyHostSpawner.TryStartRedirectedProcess(...)`. Enforced by `WindowsServiceBoundaryTests` — and any new path/process code must be verified with a simulated `LocalSystem` `USERPROFILE` + `runAsUser` before release.
- Windows Codex CLI acceptance must cover the installed service identity (normally LocalSystem) accessing a user-private daemon socket. An interactive-user source server does not cover that boundary. Use only the exact tool caller's token for private Codex state; never widen existing ACLs. Distinguish a model-issued `exec_command` from a manually submitted `thread/shellCommand`; report an unavailable path as unverified. A timeout fallback must preserve its unobserved printed challenge for the documented retry.
- CLI context verification must include metadata from a preserved installed mthost after a web-only update, with an unchanged Codex foreground PID, and the first scoped command resolving without manual repair for private TUI ancestry. Shared app-server ancestry must still require fresh terminal evidence, established automatically during the first command through the local daemon. Verify the unchanged FIRST scoped command with two real shared-daemon TUI clients, including while another tool is running; manual proof/retry success is not first-call acceptance. Also verify sibling startup, context repair, scoped mutation/readback, and rejection of duplicated proof. Cover nonce-only TUI redraws, missing host-side process classification, and Unicode terminal output; record the exact context error.
- Explicit terminal launch commands and bookmarks are user-controlled. Never silently inject provider-specific CLI flags. Keep supplied arguments and quoting; use provider defaults only when no command was supplied.
- Do not suggest hiding, virtualizing, or lazily deactivating visible terminal sessions as a latency optimization.
- In MidTerm, sessions that are shown are intentionally kept as genuinely active terminals; latency work must preserve that UX model.

## Terminal Size Ownership

- Link's cookie-free peer transport must preserve one browser-profile UUID plus the exact tab ID across state, terminal and HTTP input channels, reconnects and refreshes. Reconstruct only the non-authentication identity cookie on the host; peer-provided cookies never replace host-owned authentication. Verify sole-browser input does not produce follower banners and a passive second browser cannot regain ownership after handoff, expiry, focus/visibility changes or reconnect.

- Browser execution ownership is sticky per session and named preview, using an exact browser tab identity independently of terminal size. Initialize from a connected size-owner tab or the sole connected UI; otherwise require explicit selection. An established offline preview owner never moves automatically. Commands, UI dispatch and status share that owner. Use `mt_claim_preview --browser <browserId>` (candidates: `/api/browser/ui-clients`) for explicit handoff; global main-browser selection and newest-connection heuristics must not route scoped commands.

- Terminal row/column size ownership is server-authoritative and scoped per terminal session, never global to the whole browser.
- For owned sessions, only the current owner may send authoritative `cols`/`rows`; every resize must carry the server-issued ownership epoch. Headless REST/tmux resize is permitted only while the session is unowned. Followers render the canonical PTY size and CSS-scale locally.
- A user can explicitly take control at any time. The takeover must apply immediately and clearly explain that the terminal will be optimized for this browser.
- Passive views never take another browser profile's ownership, even after expiry. Visibility, focus, reconnect, restored session selection and viewport changes do not claim control. A real user selecting a session through the sidebar, keyboard navigation or a terminal pane immediately takes size ownership for that session, using the observed server epoch. Programmatic selection and agent browser commands remain passive; never queue or replay a takeover gesture across a disconnected channel. An unowned session or an offline predecessor in the same browser profile may be inherited without input.
- Browser-authored input and deliberate user session selection are current control intent. Terminal protocol replies, headless automation, background tabs and state restoration never become control intent. Preserve server epoch guards so delayed requests cannot steal ownership back.
- A replacement tab in the same browser profile may immediately inherit from its offline predecessor. An online sibling tab never auto-steals, and copied `sessionStorage` tab IDs must be collision-checked before WebSockets connect.
- New sessions belong to the browser tab that created them and use that tab's measured viewport. Persist ownership across server restarts and reject stale or unauthorized resize commands in the backend.
- Ownership status may expose only a short sanitized device/browser label for orientation. Followers do not scale above `1`; use the naturally empty terminal area for the takeover affordance and name the current controlling device there.
- For Hub sessions, ownership remains on the remote MidTerm host that owns the PTY. The Hub may bridge the size-control channel, but must not create a second competing ownership decision or bypass the remote epoch check.

## Session Surface Boundary

- Treat Terminal and Agent Controller Session as separate surfaces with an explicit boundary.
- What happens in Terminal stays in Terminal unless the user explicitly launched an Agent Controller Session through the structured provider flow.
- Do not infer an Agent Controller Session from foreground process metadata alone. Running `codex`, `claude`, or another AI CLI inside a normal terminal must not auto-switch surfaces, surface provider tabs, or reclassify the session as Agent Controller-owned.
- The IDE bar rule is exclusive, not additive:
  - normal terminal session: `Terminal` + `Files`
  - explicit Codex Agent Controller Session: `Codex` + `Files`
  - explicit ACP Agent Controller Session: the discovered agent name + `Files`

## Agent Controller Runtime Principle

- Implement provider-backed Agent Controller Sessions as dedicated runtimes, not as reinterpretations of terminal transcript output.
- For each explicit Agent Controller Session, MidTerm should launch or attach a dedicated supported provider runtime and consume structured runtime events from it. The new-session launcher discovers Codex app-server and locally installed ACP-v1 agents from the trusted server-side ACP catalog; do not infer launcher support from dormant terminal-provider code.
- Agent Controller Session is not a terminal transcript view. It relies on explicit provider APIs and structured protocols for rich UI clients, with `mtagenthost` as the MidTerm host boundary.
- Reserve `transcript` terminology for actual terminal/PTTY capture or legacy wire names only. In Agent Controller code and docs, prefer `history` for the canonical provider-backed item sequence and `timeline` for its rendered visual presentation.
- An explicit Agent Controller Session's provider state and transport belong exclusively to `mtagenthost`, which launches the provider with the parameters and structured protocol needed for a rich web UI integration. Current session-creation plumbing may still provision an unused `mthost` backing session; never treat that PTY as the Agent Controller runtime or as a transcript fallback.
- Do not scrape the terminal buffer, infer assistant turns from PTY text, or depend on foreground process output as the source of truth for Agent Controller Session state.
- Do not treat terminal stdout/stderr as the Agent Controller protocol or as a fallback source of truth for turns, streaming assistant output, tool lifecycle, approvals, plan-mode questions, or diffs.
- Agent Controller Session should model progressive assistant output, tool activity, plan-mode questions, approvals, and diffs from canonical runtime events with stable per-turn and per-item identity.
- Keep provider-specific plumbing deep in the C# runtime/host layer. Supported providers may expose different transports, event schemas, and lifecycle details, but the TypeScript UI should consume a mostly provider-neutral canonical event model rather than branching on provider quirks.
- When expanding Agent Controller capabilities, prefer adapting provider events into MidTerm-owned canonical concepts such as turns, streams, items, requests, diffs, and task/tool progress instead of leaking raw provider event shapes into the frontend.
- Preserve the surface boundary: making any provider work better in Agent Controller Session must never break, hijack, or reclassify ordinary terminal sessions.
- MidTerm is in production. Do not invent, fake, or hand-wave provider behavior when the exact runtime contract is not known.
- Before implementing or extending a provider-specific Agent Controller capability, verify the exact request, event, and response shape from provider documentation, trusted reference implementations, direct observation of provider/runtime logs and message traces, or exploratory experiments and integration tests before assuming capability shape.
- When documentation is incomplete or ambiguous, use trial-and-error, exploratory experiments, exploratory integration tests, and concrete inspection of logs/message logs as required sources of truth before declaring the capability unsupported.
- If the exact provider contract cannot be verified, say so clearly and leave the capability unsupported or stubbed with an honest note. Do not ship guessed protocol bridges, fake success paths, or speculative code.

## Agent Controller Design Documentation

- The visual and interaction design contract lives in [docs/AgentControllerSessionDesign.md](docs/AgentControllerSessionDesign.md).
- Read that document into working context before making Agent Controller history, timeline, composer, item-rendering, layout, spacing, typography, scrolling, hierarchy, virtualization, or history-window changes.
- Do not make Agent Controller feature changes from memory or from nearby code alone; load the design contract first in the same turn so design-contract drift is visible while implementing.
- Treat it as a maintained design contract, not a one-off note.
- Any future Agent Controller UI change that affects fundamentals must update that document in the same work so the current design understanding remains traceable for future sessions.

## Command Bay Naming

- In user-facing MidTerm UI and docs, prefer `Automation Bar` over the old `Middle Manager Bar` name.
- `middle manager bar` may still appear in older code identifiers and APIs, but new visible labels and architectural descriptions should use `Automation Bar`.

## Embedded UI acceptance

For Connect provisioning, follow a real external-page link to `https://localhost:<test-port>/connect.html` in Chrome and Edge as well as entering the URL directly, then verify local sign-in and the fresh installation-password gate. Bind local-only test instances to loopback (`127.0.0.1` or `::1`), never wildcard addresses; these checks require no host firewall permission.
Connect provisioning belongs in the actual Security & Access settings and reuses the native Settings DOM, theme, typography and controls. Do not create a standalone visual system or an outer workspace toolbar. Compare the embedded result with an existing Settings panel at desktop and narrow widths, including opened password/download states.

For a new workspace surface, verify its actual embedded entry point in the full app, not only a detached/demo view. Capture desktop and narrow screenshots with a background image and full UI transparency enabled; check pane bounds, readable opaque surfaces, sidebar navigation and terminal input isolation before declaring it accepted.

For list/text editors, exercise Enter inside an existing row using real keyboard input, caret placement and focus checks, then verify row order/text after reload. Testing only a separate add field or API writes does not cover row editing.

Include dialogs opened by touched controls in embedded visual acceptance: check footer/button bounds on narrow screens, plus keyboard cancellation and explicit confirmation. A closed main view screenshot does not cover its dialogs.
