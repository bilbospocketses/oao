# Changelog

All notable changes and post-plan decisions for Open Audio Orchestrator (formerly Fish Audio Orchestrator).

Design specs and implementation plans in `docs/superpowers/specs/` and `docs/superpowers/plans/` reflect decisions made at the time they were written. This changelog captures adjustments made after those documents were finalized.

---

## [Unreleased]

## [0.8.0] - 2026-12-29

### Added
- A model can run without a graphics card: its container then asks for no GPU and gets no GPU settings. Existing models stay on the GPU.
- "Run on CPU (no graphics card)" on the Deploy page and in setup step 3, off by default. It switches to the CPU image, unless you typed a tag of your own, and hides the FP16 and VRAM settings. The dashboard shows `CPU` for such a model.
- Deploy downloads the Docker image first when it is missing and shows the progress. If the download fails or Docker is not running, the page shows the error and creates no model. An image can be named by its tag, digest or ID; a name without a tag means `latest`, as in Docker.
- Browser tests run setup, sign-in, deploy, voices, speech, settings, the theme and a dropped connection in headless Chromium, with stand-ins for Docker and Fish Speech.

### Changed
- CI builds and tests on Linux as well as on Windows. `build-and-test` is now the closing job, and passes only when both succeeded.
- Declare the default Fish Speech Docker image and check its declaration in CI so it stays visible to the Docker image keep tools.
- Use the Fish Speech v3.0.0-beta images by default: `server-cuda-v3.0.0-beta`, and `server-cpu-v3.0.0-beta` for the CPU (new setting `oao:DefaultCpuImageTag`). An existing install keeps the image named in its own `appsettings.json`; `docs/LINUX-SETUP.md` shows how to change it.
- The setup guides cover installs without a graphics card. The Linux guide also covers running the service as your own account, data on a separate drive, the shared folders, opening the port in Fedora's firewall, and the packages Alpine needs for the guide's commands.
- The browser icon now comes in ten sizes, up to 256x256.

### Fixed
- On Linux, the model container can use the data folders although it runs under an account of its own: `Checkpoints`, `References` and `Output` are opened to their group, and a new container gets that group. A folder whose mode may not be changed gives a warning in the log.
- A model has 10 minutes to load before failed health checks count, so a slow start is no longer shown as an error. A container that exits is still marked `Error`.
- A model in `Error` no longer takes the health checks and speech jobs of the model that is running, and starting another model now stops it, so it does not keep the graphics card's memory.
- Stop and Remove no longer fail when the model's container was already deleted outside the app. The model then counts as stopped or removed.
- Without an NVIDIA graphics card, the dashboard and the menu say that none was found instead of `loading...`.
- A finished speech job is saved before the pages hear of it. The history could miss the new entry until a reload, and the dashboard could keep its buttons disabled.
- A speech job can be canceled while it runs; the TTS page offered Cancel only for jobs that were still waiting. The job then stays listed as `Canceled by user`, also when it was about to end, and a job that finished first keeps its audio and its history entry.
- A double click on Deploy no longer deploys the model twice. When a model in `Error` cannot be stopped, starting another one no longer stops the running model first.
- Start, Stop and Remove use the model's current state, also when another browser session or a health check changed it. Before, a model could be shown as `Error` while it loaded again, or as `Running` after it was stopped.
- Starting a model that was removed in another browser session no longer stops the running model. The dashboard says that the model was removed, and takes it off the list.
- When Docker creates a model's container but cannot start it, the app remembers the container. Start tries the same one again, and Remove deletes it. Before, the model's name stayed blocked in Docker. If something else is missing, such as Docker's network, the page shows that error.
- An open dashboard lists the models that another tab deploys or removes, and shows the log of a model's new container. Before, it did so only after a reload.
- Dismissing a speech job that is already gone, for example because another tab dismissed it, no longer breaks the TTS page. Retry takes such a job off the list.
- When a download fails, its last lines are always shown. The reason could be missing from them.

## [0.7.0] - 2026-12-27

### Fixed (2026-12-27)
- **A setup page left open can no longer create a second administrator.** Before creating the administrator account, Setup checks the database again and refuses if a user already exists, showing `"Setup has already been completed. Reload this page to sign in."`
- **Setup copies and encrypts the database with SQLite's online backup interface so committed WAL data is never lost.**
  Moving the database to a new location and making the plain backup before
  encryption now use `SqliteConnection.BackupDatabase` instead of copying files
  after `PRAGMA wal_checkpoint(TRUNCATE)`. Even when another reader holds an
  older WAL snapshot open, all committed rows are captured in a self-contained
  file needing no `-wal`/`-shm` sidecars, and the plain backup keeps mode `0600`
  from the moment it is created. Setup also keeps non-`/setup` routes blocked
  until Step 6 finishes and holds a SQLite `BEGIN IMMEDIATE` write lock across
  the backup and replacement so nothing can write unnoticed in between.
- **Setup refuses to overwrite an existing database at a different destination.**
  Choosing a destination that already holds a file (or a leftover `-wal`/`-shm`
  sidecar) other than the database in use is now refused in Step 1 and again
  right before copying, with a clear message naming the existing file and asking
  you to choose another database filename or root folder. The copy itself never
  overwrites an unrelated file; retrying Complete Setup after a failed save in
  the same setup session still succeeds because the page remembers its own copy,
  while a fresh session after a restart refuses the occupied path.
- **In-place fallback writes now honor an asked-for Unix file mode.**
  When `AtomicFileWriter` falls back to writing in place on an unwritable folder
  or single-file mount, an asked-for mode (such as `0600` for ACME account and
  certificate files) is applied before the new content is written. If the mount
  refuses mode changes, the file is written anyway with a warning naming the
  file so certificate renewal does not fail. Writes with no asked-for mode keep
  the existing mode unchanged.
- **Database encryption now works with SQLite3 Multiple Ciphers (SQLCipher 4 format).**
  Replaced the old `SQLitePCLRaw.bundle_e_sqlcipher` package and the conflicting
  plain SQLite bundle from `Microsoft.EntityFrameworkCore.Sqlite` with
  `Microsoft.EntityFrameworkCore.Sqlite.Core` and `SQLite3MC.PCLRaw.bundle`
  `2.8.0` (holding SQLite `3.54.1`), leaving exactly one SQLite provider in the
  build. Every connection the app opens (EF Core, migrations, online
  backups, setup copy, and encryption) now shares one SQLCipher 4 format
  configuration (`cipher=sqlcipher&legacy=4`), so existing SQLCipher 4
  databases keep opening, unencrypted databases without a key keep working as
  before, and opening an encrypted database with a missing or wrong key fails
  with a clear error message. Included the SQLite3 Multiple Ciphers MIT license
  in `THIRD-PARTY-LICENSES/SQLite3MultipleCiphers-MIT.txt` (shipped in build
  and publish outputs) and `NOTICE`.
- **Setup no longer overwrites an unencrypted backup left by a failed rollback.**
  When encryption succeeds, saving settings fails, and moving the unencrypted
  copy back also fails, pressing Complete Setup again now moves that plain copy
  back first (and stops with the same message if restoring fails again) instead
  of copying the encrypted database over it. Unrelated leftover copies from a
  setup that broke off elsewhere are not moved over a newer database.
- **Settings and ACME files are written safely via atomic replacement.**
  `appsettings.json` (in Setup and Admin Settings), `acme-account.json`, and
  `acme-cert.pfx` are now written to a unique temporary file in the same
  directory, flushed to disk, and atomically moved over the target (resolving
  symlinks first, creating the temporary file as `0600` on Unix and preserving
  the existing file's Unix mode or Windows access list before replacement,
  retrying transient locks with a shared bounded retry, and falling back to an
  in-place write with a log warning only when the folder or mount refuses
  temporary file creation or move). Admin Settings now catches and displays
  save failures instead of failing unhandled.
- **Database encryption runs before the encryption key is saved, with plain-copy rollback.**
  Setup keeps an unencrypted copy beside the database until settings save
  returns; if settings save fails, Setup moves the unencrypted copy back and
  reports that the database is not encrypted and settings were not saved so
  retrying works. After a successful save, Setup removes the unencrypted copy
  and warns both on the page and in the log with its path if removal fails.
  If encryption itself fails, Setup saves the chosen settings without the key,
  advances to step 7, and displays the warning there.
- **Docker model containers cap log growth.** New containers set
  `HostConfig.LogConfig` to `json-file` with `max-size=10m` and `max-file=3`;
  existing containers get it only when made again.
- **Keyboard and screen-reader accessibility across dialogs, forms, and live panels.**
  `ConfirmDialog` now exposes dialog ARIA attributes, traps focus while open
  (including `Shift+Tab` after clicking non-focusable dialog text), closes on
  `Escape` as Cancel, runs the confirm action before restoring focus, and
  focuses the page heading if the triggering control was removed or disabled;
  all visible form controls across components are paired with `<label for>`
  and matching `id`; toast close buttons, GPU progress bar, log output pane,
  and Generation History actions carry screen-reader names without changing
  visible page text.

### Changed (2026-12-26)
- **The dashboard's actions are for admins.** Start, Stop and Remove, and the
  link to the Deploy page, are shown to admins only, and the service behind
  them refuses anyone else. Users keep the read-only dashboard and the logs.
- **The setup wizard shows the `Checkpoints`, `References` and `Output` folder
  names but no longer lets you change them.** The app always looked for these
  names, so a folder with another name was created and never used. The root
  directory and the database filename can still be chosen.
- On Linux, the messages about a missing or silent Docker name Docker Engine
  and its service instead of Docker Desktop.

### Fixed (2026-12-26)
- **An empty `oao:DataRoot`, as shipped, now means the platform's default
  folder everywhere.** Container mounts and the voice library used folders
  relative to the working directory, or failed, and the Let's Encrypt service
  did not start.
- **`docs/LINUX-SETUP.md`: the systemd unit uses `Type=simple`.** The app never
  sends the signal that `Type=notify` waits for, so systemd stopped it as a
  failed start.
- **Both setup guides name the real place of the Data Protection keys,
  `.dp-keys` beside the app, and what a backup has to hold.** The Linux guide
  said they were in `/var/lib/oao`; a backup of that folder alone cannot open an
  encrypted database without the key saved in the wizard. `oao:DpKeysPath` is
  now in the README.
- With no `oao:DefaultImageTag` set, the Deploy page offers the
  `server-cuda-v2.0.0-beta` image, as the setup wizard does, instead of the
  `server-cuda` tag that fails at startup.
- `CONTRIBUTING.md` and `SECURITY.md` list the checks that `master` requires
  today: `build-and-test`, `CodeQL` and `Scorecard analysis`.

### Removed (2026-12-26)
- `Acme:AcceptTermsOfService` and `Acme:DomainNames`, which nothing read. The
  certificate is for `oao:Domain`, and setting that accepts Let's Encrypt's
  terms, as before. A settings file that still has the two keys works.
- The unused `Microsoft.AspNetCore.SignalR.Client` package.

### Fixed (2026-11-04 — timed tests)
- **Tests no longer fail because the box is slow.** The 11
  `TtsJobProcessorTests` that start the processor used to link its stopping
  token to a 500 ms or 3 s timer, so on a loaded machine recovery or the job
  loop was canceled before it ran and the asserts read untouched state. Each
  test now runs the processor until the bus event that ends its scenario
  (the completion notification, the job's `Failed` or `Processing` status),
  with a 120 s guard that fails as `HUNG: ...` and names the event it waited
  for; stopping the processor is guarded the same way, so a stuck processor
  fails as `HUNG` instead of hanging the run. Proven both ways: a 4 s delay at
  the top of `ExecuteAsync` failed all 11 old tests and passes all 11 new
  ones, and six product mutations each fail the tests that cover them.
- `AuthEndpointTests` seeds its `totp-verified:` tokens with no expiry
  instead of a 60 s TTL (the endpoint removes a token when it is used), so a
  stalled run cannot expire one mid-test. The product's own 60 s TTL is
  unchanged and not under test there.
- `AuthLockoutTests` runs with a 10-year lockout instead of 15 minutes: the
  test checks that lockout happens, not how long it lasts.
- `TotpServiceTests.VerifyCode_ReturnsTrueForValidToken` retries when a stall
  between computing the code and verifying it outran Identity's ±2-step
  window. Identity reads its own clock and offers none to inject.

### Fixed (2026-06-04 — net10 CI follow-up)
- **Data-Protection certificate provisioning is now race-safe.**
  `Program.ConfigurePlatformKeyProtection` writes `dp-key-protection.pfx`
  atomically (unique temp file + `File.Move`) and retries transient
  IO/crypto errors, tolerating a concurrent writer by loading the winner's
  file. Eliminates the intermittent `File.WriteAllBytes` failure that
  surfaced under net10 parallel integration tests — each
  `WebApplicationFactory` writes its own cert, and an AV/Defender scan of a
  freshly written `.pfx` under load could briefly lock it. Production builds
  this once per process and is unaffected. (Caught hanging Dependabot PRs
  #34/#35.)
- **Master branch-protection ruleset corrected to unblock Dependabot.**
  Required status checks swapped the two CodeQL per-language contexts
  (`Analyze (csharp)`, `Analyze (actions)`) — which CodeQL default-setup does
  not emit on Dependabot PRs — for the aggregate `CodeQL` check (GHAS app
  57789). Dependabot PRs were sitting permanently `BLOCKED` despite green
  checks; mirrors the control-menu fix. API-only change to ruleset
  `16570488`; `strict_required_status_checks_policy` and all other rules
  preserved.

### Breaking changes
- Existing installs cannot upgrade in place. Delete any previous local
  DB + clear browser cookies, then re-run Setup. The rename changes the
  default DB path, Data-Protection application name, cookie name, and
  top-level config-section key — all of which invalidate prior local
  state.

### Security (repo + supply-chain hardening, 2026-05-18 → 2026-05-27)

Full lockdown of the GitHub-side surface to control-menu parity. The
in-code security posture (29/30 audit findings, custom ACME v2,
AntiforgeryToken, rate limiting, CSP, path-traversal guards) was already
in place; this pass closes the repository-level + CI + supply-chain +
signing layers that the audit didn't cover.

- **Repo nuke+recreate to evict leaked Data Protection keys** — gitleaks
  full-history sweep found 4 DPAPI-wrapped DP key XML files inadvertently
  committed at `src/OpenAudioOrchestrator.Web/.dp-keys/key-*.xml` in
  commit `6808945` (2026-04-02 FishAudio → OpenAudio rename) and removed
  at HEAD in `9a04bb6` (2026-04-03, `.gitignore` updated). filter-repo
  scrub alone left the dangling objects retrievable by SHA from GitHub's
  cache, so escalated to a full repo `gh repo delete` + `gh repo create`
  + re-push (256 commits + 6 phase tags). Old leak SHA `6808945` now
  returns HTTP 422 "No commit found". Topics + wiki + discussions
  restored post-recreate.
- **GitHub-side security toggles enabled** — Dependabot vulnerability
  alerts, Dependabot automated security updates, secret scanning + push
  protection, CodeQL default setup (`csharp` + `actions`), private
  vulnerability reporting.
- **`SECURITY.md` added** (`8280409`, updated in `62d1821`) — vulnerability
  reporting flow (GitHub PVR), supported versions, response expectations,
  in/out scope, existing-posture summary. First signed commit on the
  recreated repo (SSH key + Windows OpenSSH ssh-agent, `verified: true,
  reason: "valid"` server-side).
- **`CONTRIBUTING.md` added** (`21b941e`) — dev workflow + the
  squash-merge rule callout + repo-ruleset behavior summary.
- **`.github/dependabot.yml`** — `nuget` + `github-actions` ecosystems,
  weekly schedule, 5-PR cap each. `ignore: semver-major` rules on
  `Microsoft.AspNetCore.*` + `Microsoft.EntityFrameworkCore.*` (those
  major versions track the .NET SDK; major bumps require a deliberate
  TargetFramework upgrade, not a Dependabot PR — added after PR #7
  proposed SignalR.Client 9 → 10).
- **`.github/workflows/ci.yml`** — `build-and-test` job on
  `windows-latest`, `dotnet 9.x` via SHA-pinned `actions/setup-dotnet`,
  `dotnet restore/build/test oao.sln -c Release`, uploads
  `test-results.trx` artifact (always). Workflow-level
  `permissions: contents: read`. All actions SHA-pinned:
  `actions/checkout@v6.0.2`, `actions/setup-dotnet@v5.2.0`,
  `actions/upload-artifact@v7.0.1`.
- **Branch protection ruleset `16570488` "Protect master"** — applies to
  `master` (default branch). 6 rules: `deletion`, `non_fast_forward`,
  `required_linear_history`, `required_signatures`,
  `pull_request` (0 required reviewers — solo self-merge OK),
  `required_status_checks: build-and-test` (non-strict). `bypass_actors:
  []`. All changes to `master` must go through a PR; CI must pass; all
  commits must be GitHub-verified.
- **Tag protection ruleset `16572305` "Protect release tags"** — applies
  to `refs/tags/v*`. Rules: `deletion`, `non_fast_forward`. Protects the
  6 historical phase tags (`v0.1.0-phase1` through `v0.6.0-phase6`) from
  accidental deletion or force-update; future release tags inherit
  automatically.
- **Repo-level Actions hardening** —
  `allowed_actions: "selected"` with `github_owned_allowed: true,
  verified_allowed: false, patterns_allowed: []` (third-party action
  patterns will be added when the Velopack release workflow ships).
  `sha_pinning_required: true` — workflow files cannot reference actions
  by tag; SHA-pin is enforced at the platform level.
- **Repo merge methods restricted to squash-only** —
  `allow_merge_commit: false`, `allow_rebase_merge: false`,
  `allow_squash_merge: true`. Removes the foot-guns from the merge UI;
  enforces the global squash-merge rule (`web-flow` signs squash commits,
  preserving the `required_signatures` invariant on master).
- **End-to-end signing wired** — every commit on `master` since
  `8280409` is `verified: true | reason: valid` per `gh api ...
  --jq .commit.verification`. Local commits sign via the global
  SSH-signing config (ed25519 + Windows OpenSSH ssh-agent
  DPAPI-cached). PR squash-merges are signed by GitHub's `web-flow` key.
  Pre-`8280409` back-catalog commits (256 total) remain Unverified —
  accepted rather than re-signed via filter-branch.
- **CodeQL alerts triaged — Phase E (5 cleared)** — the recreated
  repo's first CodeQL scan surfaced 5 alerts that weren't tracked in
  the original Phase A → CM-parity-sweep work; this pass closes them.
  (1+2) `cs/path-injection` in `AudioEndpoints.cs` — both endpoints
  now use an allowlist regex + explicit `..` reject before
  `Path.Combine`: `/audio/output/` validates against
  `^[a-zA-Z0-9 ._\-]+$` (single filename, no path separators);
  `/audio/references/` validates against `^[a-zA-Z0-9 ._\-/]+$`
  (wildcard catch-all supports subdirectories). The existing
  canonicalize + `StartsWith` containment check is preserved as
  belt-and-suspenders. (Initial Phase E attempt used
  `Path.GetFileName()` on the output endpoint; CodeQL doesn't
  recognize it as a sanitizer for `cs/path-injection`, so the
  output endpoint was switched to the same allowlist pattern that
  cleared the references endpoint.) (3+4) `cs/cleartext-storage`
  in `AcmeCertificateService.cs` — the `{Kid}` structured-log
  parameter is dropped from the two `LogInformation` calls (lines
  177 + 211). The ACME account URL ("Kid", RFC 8555 §7.1.2) is a
  public identifier, not a credential; the ECDsa private key is the
  sensitive material and lives only in `accountKey` + the
  permissions-protected `acme-account.json` (a separate
  defense-in-depth concern not flagged by CodeQL, deferred). (5)
  `cs/web/cookie-secure-not-set` in
  `CustomWebApplicationFactory.cs` — dismissed via `gh api PATCH`
  with `dismissed_reason: "used in tests"`; test-only WAF override
  for the HTTP TestServer host. With `oao:Domain` set, the app uses
  `CookieSecurePolicy.Always`; without it, it serves plain HTTP and uses
  `SameAsRequest`.
- **`LICENSE` SPDX auto-detection restored** — removed the 17-line
  custom preamble + `---` separator that prevented GitHub's
  licensee detector from matching the canonical GPL-3.0 text. File
  now starts directly with `GNU GENERAL PUBLIC LICENSE / Version 3,
  29 June 2007`. `gh api repos/.../license` now returns
  `spdx_id: "GPL-3.0"` (was `"NOASSERTION"`). Matches control-menu /
  ws-scrcpy-web / svgedit parity.
- **Phase F ruleset tightening — 3 API-only gates** lifted from a
  cross-repo audit relay (svgedit's just-finished post-parity sweep
  surfaced the same three gaps on oao):
  - **Branch ruleset 16570488 `pull_request` rule** —
    `allowed_merge_methods` now `["squash", "merge"]` (was
    `["merge", "squash", "rebase"]`). Belt-and-suspenders at the
    ruleset layer for the squash-merge-only invariant; repo-level
    `allow_rebase_merge: false` already blocks rebase in the UI,
    this prevents a future repo-setting drift from re-introducing
    the foot-gun.
  - **Branch ruleset 16570488 `required_status_checks` rule** —
    added `Analyze (csharp)` + `Analyze (actions)` alongside the
    existing `build-and-test`. CodeQL checks now gate PR merge.
    Integration ID `15368` (GitHub Actions). Means a future PR
    that introduces a new CodeQL alert can't merge until the alert
    is fixed or dismissed.
  - **Tag ruleset 16572305** — added `required_signatures` to the
    existing `deletion` + `non_fast_forward` rules. Future release
    tags (e.g., `v1.0.0` when Velopack ships) must be SSH-signed
    by the tagger. Historical phase tags (`v0.1.0-phase1` →
    `v0.6.0-phase6`) are pre-rule and remain unsigned.
- **No code changes in Phase F** — three `gh api PATCH` calls only.
  This CHANGELOG entry is the entire diff (plus the
  `todo_oao.md` Phase F record). First PR to exercise the new
  required status checks.
- **Phase G — OpenSSF Scorecard supply-chain scoring** — adds
  `.github/workflows/scorecard.yml`, mirroring control-menu's
  2026-05-19 wave. Cross-repo carryover; no Velopack coupling.
  Workflow scores the repo against the OSSF Scorecard check suite
  (Branch-Protection, Code-Review, Dangerous-Workflow,
  Dependency-Update-Tool, Maintained, Pinned-Dependencies, SAST,
  Security-Policy, Signed-Releases, Token-Permissions, etc.) and
  uploads SARIF to the Security tab alongside CodeQL. Triggers:
  weekly cron (Monday 13:00 UTC), `branch_protection_rule` (catches
  ruleset drift), `push` to master, `pull_request` to master.
  `publish_results` gated to push events only — PR runs would
  publish a branch-HEAD SHA not on master yet and the OpenSSF
  webapp verifier rejects those as "imposter commit". Allowlist
  patched: `ossf/scorecard-action@*` added to `patterns_allowed`
  (the only non-GitHub-owned action used by the workflow;
  `actions/checkout`, `actions/upload-artifact`, and
  `github/codeql-action/upload-sarif` are covered by
  `github_owned_allowed: true`). All SHA pins reuse the
  control-menu-validated commit SHAs (not annotated-tag objects)
  per the `feedback_action_sha_pin_commit_not_tag_object.md` rule.
- **Phase G follow-up — `Scorecard analysis` added to
  `required_status_checks`** — after PR-trigger run (39s) and
  post-merge push-trigger run (56s, `publish_results: true` fired)
  both completed clean, branch ruleset `16570488` was updated to
  include `Scorecard analysis` (integration_id 15368) alongside
  the existing `build-and-test`, `Analyze (csharp)`, and
  `Analyze (actions)`. Four required checks now gate PR merge.
  API-only change, no master commit beyond this CHANGELOG entry.
  GitHub Rules API note: ruleset updates require `PUT
  /repos/{owner}/{repo}/rulesets/{ruleset_id}` with the full
  `rules` array; `PATCH` returns 404. Initial Scorecard SARIF
  baseline on master = 5 open alerts, all expected for a solo
  C# personal project (`CIIBestPracticesID` no badge,
  `MaintainedID` transient — Scorecard's 90-day-young-repo
  warning will lapse around 2026-08-16 from the Phase A
  2026-05-18 repo recreate, `CodeReviewID` solo self-merge
  unscoreable positive, `BranchProtectionID` known Scorecard
  limitation re: Rules API vs classic Branch Protection — same
  finding present on control-menu's Scorecard baseline,
  `FuzzingID` no fuzzing setup). Findings sit in Security →
  Code scanning alerts alongside CodeQL; they do not fail the
  check (which gates workflow completion, not finding count).
- **Phase G follow-up #2 — `strict_required_status_checks_policy`
  flipped to `true`** — branch ruleset `16570488` PUT-patched
  again (was `false` per the original Phase C non-strict-policy
  decision). The only solo-actionable BranchProtectionID
  Scorecard concern out of the 5 BranchProtection knobs; the
  other 4 (stale review dismissal, required approvers, last push
  approval, codeowners review) are either N/A for solo or would
  deadlock self-merge via GitHub's no-self-approval rule. PRs
  now must be on top of master at merge time; if master moves,
  the branch needs a rebase (CI reruns against the new head).
  Dependabot PRs already handled this via `@dependabot rebase`
  in earlier Phase B follow-up triage, so the operational impact
  is bounded.
- **Phase G follow-up #3 — `.github/CODEOWNERS`** — `* @bilbospocketses`
  as universal owner. Provides an explicit ownership signal for
  any future contributor PR scenarios. `require_code_owner_review`
  is **not** enabled on the master ruleset — the only owner can't
  self-approve solo PRs (GitHub blocks self-approval), and enabling
  the requirement would deadlock all merges. CODEOWNERS is
  informational + future-proofing only.
- **Dependabot auto-merge workflow (2026-05-27, PR #30)** — adds
  `.github/workflows/dependabot-auto-merge.yml`. On `pull_request`, if
  the actor is `dependabot[bot]` and the update type is
  `version-update:semver-patch` or `semver-minor`, the job runs
  `gh pr merge --auto --squash` — `--auto` defers the merge until the
  required status checks pass, `--squash` preserves the `web-flow`
  signing invariant. Major bumps are left for manual review (framework
  / breaking-change upgrades). Metadata read via SHA-pinned
  `dependabot/fetch-metadata@25dd0e34 # v3.1.0` (allowlisted in
  `patterns_allowed`); job `permissions: contents: write +
  pull-requests: write`. Completes the auto-merge path Phase B deferred
  until the Phase C ruleset existed (`--auto` requires a protected
  branch with required status checks).

### Dependency bumps (Dependabot)

- `bunit` 2.6.2 → 2.7.2 (PR #3)
- `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 9.0.3 → 9.0.16
  (multi-package family bump, PR #5)
- `Microsoft.AspNetCore.Mvc.Testing` 9.0.3 → 9.0.16 (PR #6)
- `coverlet.collector` 6.0.2 → 10.0.1 (PR #4)
- `actions/upload-artifact` 4.6.2 → 7.0.1 (PR #2; v6+ runs on Node 24)
- `Microsoft.AspNetCore.SignalR.Client` 9.0.3 → 9.0.16 (PR #9)
- `Microsoft.EntityFrameworkCore.InMemory` 9.0.3 → 9.0.16 (PR #11)
- `Microsoft.EntityFrameworkCore.Sqlite` 9.0.3 → 9.0.16 (PR #12)
- `Microsoft.EntityFrameworkCore.Design` 9.0.3 → 9.0.16 (PR #10)
- `Microsoft.NET.Test.Sdk` 17.12.0 → 18.5.1 (PR #13)
- **Held:** `Microsoft.AspNetCore.SignalR.Client` 9 → 10 (PR #7 closed
  — requires .NET 10 TargetFramework upgrade, deferred). Followup
  `ignore` rule in `dependabot.yml` prevents this PR from re-opening.

### Changed
- **CI now enforces American spelling.** The `build-and-test` job runs the
  gate from `bilbospocketses/american-spelling` (pinned to v1.0.2 by commit
  SHA), which fails a PR whose added lines or commit messages use a British
  spelling. A verbatim quote is exempted inline with `spelling: allow`.
- **Upgraded target framework `net9.0` → `net10.0`.** Both `oao.Web` and
  `oao.Tests` retargeted; framework-aligned packages (`Microsoft.AspNetCore.*`,
  `Microsoft.EntityFrameworkCore.*`, `Microsoft.AspNetCore.SignalR.Client`)
  bumped `9.0.16` → `10.0.8`. Independent test packages (bunit, xUnit,
  coverlet, Moq, Test.Sdk) unchanged. Clean build (0 warnings) and full test
  suite green (210/210) on net10. The .NET 10 SDK is now required to build;
  README/CONTRIBUTING prerequisites, the Windows/Linux setup guides, and CI
  (`setup-dotnet` → `dotnet-version: 10.x`) updated to match. Brings oao to
  parity with control-menu's net10 baseline.
- Documentation accuracy pass: README + SECURITY now document account
  lockout (15-minute lockout after 5 failed attempts); README's rate-limit
  note covers login + TOTP completion; the setup wizard's Admin Account step
  (both setup guides) lists the Display Name field; the README To Do roadmap
  expanded (Docker Hub image, Velopack installer, Let's Encrypt cert-status
  indicator, CSP nonce/hash hardening); Quick Start aligned to `-c Release`.
- Project renamed to `oao` everywhere (folders, csproj, sln, namespaces,
  config section, cookie name, DP app name + cert CN, TOTP issuer,
  default paths, DB filename).
- Default `DataRoot` now follows the host's stateful-service-data
  convention: `C:\ProgramData\oao` on Windows, `/var/lib/oao` on Linux.
  Both paths exist (or are auto-created by the OS / service install
  step) and are writable by service accounts without elevation surprises.
- DB filename is now `oao.db` (was `AudioOrchestrator.db`).
- TOTP issuer is now "Open Audio Orchestrator" (was `OpenAudioOrchestrator`);
  existing authenticator entries continue to authenticate (the shared
  secret is unchanged) but display the old label.
- **`Program.cs:66`** — DP keys path now reads from `oao:DpKeysPath`
  config first, defaulting to existing `ContentRootPath/.dp-keys`
  behavior. Production unchanged; integration tests use the config knob
  to isolate per-`WebApplicationFactory` instance.

### Removed
- Setup wizard's `dotnet run --project src/...` instruction snippet on the
  final-step card. Restart guidance now relies on the user's existing
  terminal context.

### Fixed
- Deploy page's FP16 (`--half`) recommendation now reads "≤20 GB VRAM"
  (was "≤12 GB"), matching the threshold documented in `README.md`.
- Corrected `docs/audit-report.md`: the summary table undercounted Medium
  findings (10 → 14; total 26 → 30, now consistent with the 29/30 cited in
  `SECURITY.md`); every finding is tagged ✅ Resolved / ⏳ Deferred and the
  stale "remaining critical issues" summary was refreshed to current state.
- Auth integration tests are now deterministic — `RateLimiter` is
  neutralized inside `CustomWebApplicationFactory`. The 3 pre-existing
  rate-limit-induced flaky failures are eliminated.
- **Integration-test DP keys parallel-write race** —
  `CustomWebApplicationFactory` now injects a per-instance
  `oao:DpKeysPath` under `_testDataRoot`. Eliminates intermittent
  `IOException: ... dp-key-protection.pfx ... being used by another
  process` that surfaced on CI 2026-05-19 (PR #15). Local verification:
  4 consecutive `dotnet test` runs, 210/210 each (PR #16, `6e26832`).

---

## 2026-04-04 — Replace LettuceEncrypt with Custom ACME Client

### HTTPS / Let's Encrypt
- **LettuceEncrypt + Certes removed** — both libraries are archived/unmaintained; Certes caused `InvalidOperationException` on Fedora 44 when downloading issued certificates
- **Custom ACME v2 client** — implements RFC 8555 using only built-in .NET APIs (`HttpClient`, `ECDsa`, `RSA`, `System.Text.Json`); zero third-party ACME dependencies
- **AcmeCertificateService** — hosted service handling full ACME lifecycle: account creation (ES256), HTTP-01 challenge, order finalization, certificate download, PFX persistence, and automatic renewal (12-hour check, 30-day threshold)
- **AcmeChallengeMiddleware** — serves HTTP-01 challenge responses at `/.well-known/acme-challenge/`
- **Self-signed fallback** — Kestrel starts HTTPS immediately with a temporary self-signed cert while the real certificate is requested in the background
- **Retry on failure** — ACME errors are logged and retried after 1 hour; existing valid certificates are retained
- **Config section renamed** — `LettuceEncrypt` → `Acme` in appsettings.json (same keys: `AcceptTermsOfService`, `DomainNames`, `EmailAddress`)
- **Affected files:** `AcmeCertificateService.cs` (new), `AcmeChallengeMiddleware.cs` (new), `Program.cs`, `appsettings.json`, `SetupSettingsService.cs`, `AdminSettings.razor`, `OpenAudioOrchestrator.Web.csproj`, `README.md`, `LINUX-SETUP.md`, `WINDOWS-SETUP.md`

### Setup Wizard Improvements
- **Model file validation** — setup wizard now validates local s2-pro files against the HuggingFace repository API (checks file names and sizes), catching incomplete downloads and LFS pointer stubs
- **Git LFS re-download** — if the s2-pro directory exists from a partial download, uses `git lfs pull` instead of `git clone` (which fails on non-empty directories)
- **Docker image size corrected** — updated from ~12 GB to ~5 GB in wizard UI and documentation
- **Setup wizard section added to Linux guide** — 7-step wizard overview, post-wizard restart instruction, and tested GPU note now match the Windows guide

---

## 2026-04-01 — Codebase Audit, Theme System & Wizard Improvements

### Theme System
- **Light/dark theme toggle** — per-user preference stored in database via new `ThemePreference` column on `AppUser`
- **CSS custom properties** — entire stylesheet converted from hardcoded colors to `[data-theme]` variable system; dark theme uses neutral greys (all blue removed), light theme is clean white
- **Navbar toggle** — instant theme switch via JS interop with async DB persistence; correct theme rendered on first paint (no flash)
- **GET/POST `/api/auth/theme`** — API endpoints for theme preference

### Audit Fixes (29 findings)

#### Critical
- **`/api/auth/signin` converted from GET to POST** with rate limiting; token moved from query param to form body; LoginTotp uses dedicated JS function instead of `eval()`
- **SignalR hub container ID validation** — shared `ContainerIdValidator` regex applied in hub, log service, and orchestrator service
- **CSP tightened** — added `connect-src`, `frame-ancestors`, `base-uri`, `form-action`; `cdn.jsdelivr.net` added to `style-src` for Bootstrap CDN; documented `unsafe-inline` requirement for Blazor

#### Medium
- **SetupGuardMiddleware** — benign race condition fixed with `Interlocked.Exchange`
- **TtsJobProcessor** — static `SemaphoreSlim` replaced with injectable `TtsJobSignal` singleton for test isolation
- **Dashboard RemoveModel** — fixed detached entity across DbContexts; orchestrator now loads fresh from tracked context
- **ContainerLogService** — TOCTOU race in unsubscribe methods fixed; both subscriber types checked atomically under lock
- **GpuMetricsParser** — cancellation token now applied to `ReadToEndAsync` (was missing)
- **HealthMonitorService** — `OperationCanceledException` from `Task.Delay` now caught for clean shutdown
- **Antiforgery tokens** — added `<AntiforgeryToken />` to login, signout, and TOTP signin forms
- **DatabaseKey fallback** — improved logging with `Console.Error.WriteLine` for plaintext fallback
- **Audio endpoint ordering** — `UseAntiforgery()` moved before `MapAudioEndpoints()`
- **VoiceLibraryService** — path traversal validation added to `AddVoiceAsync` and `DeleteVoiceAsync`
- **SetupDownloadService** — refactored to use `ProcessStartInfo.ArgumentList` (fixed latent bugs in git lfs and docker version commands)
- **Cookie SecurePolicy** — conditional `Always` when HTTPS domain is configured, `SameAsRequest` for localhost
- **DockerOrchestratorService** — container ID format validation added via shared `ContainerIdValidator`

#### Low
- **JsonSerializerOptions** cached as static readonly in `TtsClientService`
- **StringHelpers.Truncate** — null handling added
- **Bootstrap CDN** — SRI integrity hash added
- **NavMenu** — `StateHasChanged` guarded against `ObjectDisposedException`
- **MainLayout toast** — fire-and-forget `Task.Run` replaced with `CancellationTokenSource` disposal guard
- **Deploy.razor timer** — disposal guard added
- **GenerationHistory deletion** — path traversal validation added
- **Setup.razor** — synchronous `Users.Any()` replaced with `AnyAsync()`
- **TtsPlayground CancelJob** — now checks fresh status and delegates to `TtsJobProcessor.CancelJobAsync` for processing jobs
- **HttpClient timeout** — set to 5 hours (was infinite)
- **ContainerConfigService** — Docker container name regex validation on `profile.Name`
- **ProxyConfigProvider** — lock added to prevent CTS double-dispose race
- **TtsClientService.GenerateAsync** — dead code removed (only `GetHealthAsync` retained)

### Setup Wizard Improvements
- **Database file path** — user can now choose where to store the database (previously derived implicitly)
- **WAL checkpoint** — flush before copying DB to user-chosen path (prevents empty-DB-on-restart)
- **Data Protection keys** — stored in app directory (`ContentRootPath/.dp-keys`) instead of `DataRoot` (prevents key loss when DataRoot changes)
- **DPAPI encryption** — DP keys encrypted at rest on Windows
- **Database encryption** — uses copy+`sqlcipher_export` approach to avoid EF Core file lock
- **Cleanup** — leftover default-location DB files deleted on next startup
- **DB directory creation** — ensured before EF Core migrations run
- **`StateHasChanged`** — added after async pre-checks so "already present" status renders

### Other
- **TTS timeout** — increased from 2 hours to 5 hours (curl `--max-time`, `JobTimeout`, HttpClient)
- **Default paths** — renamed from `MyFishAudioProj` to `MyOpenAudioProj`
- **File input styling** — `::file-selector-button` themed for dark/light
- **`btn-outline-light`** — restyled with theme variables for both themes
- **SQLite DateTimeOffset** — `OrderBy`/`Where` on `CreatedAt` replaced with `Id` for EF Core 9 compatibility
- **README** — independence disclaimer added

---

## 2026-04-01 — Security & Code Audit (Prior Pass)

### Critical Fixes
- **Command injection eliminated (TtsJobProcessor):** Replaced all `Process.Start("docker", ...)` shell-outs with Docker.DotNet SDK exec API (`ExecCreateContainerAsync` + `StartAndAttachContainerExecAsync`). Added container ID validation regex (`^[a-f0-9]{12,64}$`) as defense-in-depth.
- **Command injection eliminated (SetupService):** Added input validation for Docker image tags and filesystem paths before passing to `Process.Start` in model download and Docker pull operations.
- **YARP reverse proxy secured:** Added `.RequireAuthorization()` to the YARP proxy mapping — `/api/tts/*` was previously accessible without authentication.

### High-Severity Fixes
- **SignalR hub container ID validated:** `OrchestratorHub.SubscribeLogs` now verifies the container ID belongs to a known `ModelProfile` before subscribing, preventing log access to arbitrary Docker containers on the host.
- **Generation history delete authorization:** Non-admin users can now only delete their own generation entries, not other users' entries.
- **Path traversal hardened:** Audio file endpoints (`/audio/output/`, `/audio/references/`) now use `Path.GetFullPath` canonical prefix checking instead of simple `..` string checks.
- **Cookie policy fixed for HTTP deployments:** Changed `CookieSecurePolicy.Always` to `CookieSecurePolicy.SameAsRequest` so auth cookies work on the default HTTP deployment (port 5206).

### Medium-Severity Fixes
- **TOTP brute-force prevented:** TOTP verification page now limits to 5 attempts per pending token, with a visible countdown timer (2 minutes). Pending token expiry reduced from 5 minutes to 2 minutes.
- **Signout CSRF fixed:** Changed `/api/auth/signout` from GET to POST to prevent cross-site logout attacks.
- **Checkpoint path restricted:** Deploy page now validates that checkpoint paths are within the configured `Checkpoints` directory.
- **Session fixation defense:** Security stamp is regenerated on login (`UpdateSecurityStampAsync`), invalidating all prior sessions.

### Bug Fixes
- **DbContext lifetime mismatch (Dashboard.RemoveModel):** Fixed by fetching entity from the new context instead of using a detached entity from a disposed context.
- **Stale entity reference (TtsPlayground.RetryJob):** Replaced `db.Attach(job)` with a fresh entity fetch from the new context.
- **Race condition (job cancel vs. poll):** Poll loop now also kills curl in the container when detecting cancellation, making cleanup idempotent from both sides.
- **Thread safety (HealthMonitorService):** `_consecutiveFailures` now uses `Interlocked` operations instead of plain increment/assignment.
- **Timer callbacks after disposal (Setup.razor):** Added `CancellationTokenSource` guard to prevent `ObjectDisposedException` when timer callbacks fire after Blazor circuit disconnect.
- **GPU metrics parser timeout:** Added 5-second timeout to `nvidia-smi` process to prevent hang if the process stalls.

### Security Hardening
- **Security headers added:** `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: strict-origin-when-cross-origin`, and `Content-Security-Policy` header.
- **Container ports bound to localhost:** TTS containers now bind to `127.0.0.1` instead of `0.0.0.0`.
- **SQLite database encryption:** Added SQLCipher at-rest encryption via `SQLitePCLRaw.bundle_e_sqlcipher`. Setup wizard collects encryption key with mandatory backup confirmation checkbox. Key protected by ASP.NET Data Protection API before storage in appsettings.json.
- **Database file permissions restricted:** On startup, the database file ACL is restricted to the current user (Windows) or `chmod 600` (Linux).

### Performance & Efficiency
- **N+1 query eliminated (UserManagement):** Replaced per-user `GetRolesAsync` loop with a single join query.
- **Generation history paginated:** Added cursor-based pagination (50 per page) with "Load More" button.
- **TTS job processor idle optimization:** Replaced fixed 2-second polling with `SemaphoreSlim` signaling from the UI, falling back to 30-second poll.
- **PostLoginRedirect middleware cached:** Setup status check now uses `IMemoryCache` with 60-second TTL and explicit eviction on state change, eliminating per-request DB queries for most users.

### Architecture & Refactoring
- **Program.cs extracted:** Auth endpoints → `Endpoints/AuthEndpoints.cs`, audio endpoints → `Endpoints/AudioEndpoints.cs`, startup tasks → `StartupTasks.cs`. Program.cs reduced from 303 to 170 lines.
- **SetupService split:** Separated into `SetupDownloadService` (pre-checks, background downloads), `SetupSettingsService` (settings I/O, DB encryption), and `SetupValidation` (static validation helpers).
- **Event bus weak references:** `OrchestratorEventBus` events now use `WeakEvent<T>` with `WeakReference` to subscriber targets. Dead subscribers are automatically pruned on invocation. `ObjectDisposedException` from disposed subscribers is silently caught; other exceptions are logged.

---

## 2026-04-01

### Security: TOTP Sign-In Endpoint Hardened
- **Before:** `/api/auth/signin?userId=<guid>` signed in any user by ID with no verification
- **After:** Endpoint requires a cryptographic one-time token generated after successful TOTP verification; token expires after 60 seconds and is single-use
- **Also fixed:** `returnUrl` parameter validated as local path to prevent open redirects
- **Affected files:** `Program.cs`, `LoginTotp.razor`

### Security: User ID Removed from TOTP Query String
- **Before:** `/login/totp?uid=<user-guid>` exposed internal user IDs in the URL
- **After:** Login flow uses opaque `totp-pending` tokens stored in `IMemoryCache`; user IDs never appear in URLs
- **Affected files:** `Program.cs`, `LoginTotp.razor`

### Security: Audio Files Now Require Authentication
- **Before:** `UseStaticFiles` served audio output and reference files to anyone who knew the filename
- **After:** Audio files served via `MapGet` endpoints with `.RequireAuthorization()` and path traversal validation
- **Affected files:** `Program.cs`

### Security: Setup Page Blocked After Completion
- **Before:** `SetupGuardMiddleware` always allowed `/setup` through; only a client-side Blazor redirect prevented access after setup
- **After:** Middleware returns server-side redirect to `/` when users already exist, preventing rogue admin creation
- **Affected files:** `SetupGuardMiddleware.cs`

### Security: Rate Limiting on Login Endpoint
- **Added:** Fixed-window rate limiter (10 requests/minute per IP) on `/api/auth/login`
- **Affected files:** `Program.cs`

### Security: Voice ID Path Traversal Prevention
- **Added:** Regex validation (`^[a-zA-Z0-9_-]+$`) on voice IDs before use as directory names
- **Affected files:** `VoiceLibrary.razor`

### Fix: Test Suite Compilation Restored
- **Before:** 12 compilation errors — `OrchestratorEventBus` parameter added to service constructors without updating tests; `HealthMonitorService` constructor changed from `ITtsClientService` to `IDockerClient`
- **After:** All 4 broken test files fixed; `HealthMonitorServiceTests` also corrected to call `CheckHealthAsync` 5 times (matching consecutive-failure threshold). Two pre-existing `ContainerConfigServiceTests` assertions fixed (volume bind mount path, `--half` flag moved from env var to Cmd).
- **Result:** 74/74 tests passing
- **Affected files:** `DockerOrchestratorServiceTests.cs`, `HealthMonitorServiceTests.cs`, `TtsClientServiceTests.cs`, `HealthMonitorHubTests.cs`, `ContainerConfigServiceTests.cs`, `VoiceLibraryServiceTests.cs`

### Fix: Process Handle Leaks in TtsJobProcessor
- **Before:** `Process.Start()` returned objects that were never disposed, leaking OS handles per TTS job
- **After:** All `Process` objects wrapped in `using` statements
- **Affected files:** `TtsJobProcessor.cs`

### Fix: Graceful Shutdown Blocked by Task.Delay
- **Before:** `Task.Delay(PollInterval, CancellationToken.None)` in poll loop ignored shutdown signal
- **After:** Uses `stoppingToken` for cancellation-aware delay
- **Affected files:** `TtsJobProcessor.cs`

### Fix: Stderr Pipe Deadlock Risk
- **Before:** `StandardError.ReadToEndAsync()` called only after process exit; if stderr buffer filled, process would hang indefinitely
- **After:** Stderr read started immediately as a `Task<string>` and passed through to the poll loop
- **Affected files:** `TtsJobProcessor.cs`

### Fix: Blazor Pages Migrated to IDbContextFactory
- **Before:** 5 pages injected scoped `AppDbContext`, which in Blazor Server lives for the entire circuit — causing stale tracked entities, memory growth, and concurrent access risk from event handlers
- **After:** All 5 pages use `IDbContextFactory<AppDbContext>` with short-lived `using var db` per operation
- **Affected files:** `Dashboard.razor`, `TtsPlayground.razor`, `GenerationHistory.razor`, `Logs.razor`, `Deploy.razor`, `Program.cs`

### Fix: Timer Disposal in Setup and Deploy Pages
- **Before:** `Setup.razor` (3 timers) and `Deploy.razor` (1 timer) created `Timer` objects without implementing `IAsyncDisposable`; navigating away left timers firing on a disposed circuit
- **After:** Both components implement `IAsyncDisposable` and dispose all timers
- **Affected files:** `Setup.razor`, `Deploy.razor`

### Fix: Process Disposal in SetupService
- **Before:** Background processes (`_modelDownloadProcess`, `_dockerPullProcess`) stored in singleton but never disposed
- **After:** Process disposed in `Exited` event handler
- **Affected files:** `SetupService.cs`

### Fix: Socket Exhaustion in VoiceLibraryService
- **Before:** `new HttpClient()` created per `SyncVoicesToContainerAsync` call, causing TIME_WAIT socket exhaustion
- **After:** Uses `IHttpClientFactory` for proper connection pooling
- **Affected files:** `VoiceLibraryService.cs`, `Program.cs`

### Fix: CancellationTokenSource Leaks in ProxyConfigProvider
- **Before:** Old CTS cancelled but never disposed on model swaps
- **After:** `oldCts.Dispose()` called after cancel
- **Affected files:** `ProxyConfigProvider.cs`

### Fix: Tags Not Saved When Adding Voice
- **Before:** Tags field collected in UI but never passed to `AddVoiceAsync` (method didn't accept the parameter)
- **After:** `AddVoiceAsync` accepts optional `tags` parameter; VoiceLibrary passes `_addTags` through
- **Affected files:** `VoiceLibrary.razor`, `VoiceLibraryService.cs`, `IVoiceLibraryService.cs`

### Fix: Missing Config Fallback in TtsClientService
- **Before:** `config["FishOrchestrator:DataRoot"]!` with null-forgiving operator crashed DI if config missing
- **After:** Falls back to default path like other services
- **Affected files:** `TtsClientService.cs`

### Improvement: SetupGuardMiddleware Caches DB Query
- **Before:** `db.Users.AnyAsync()` ran on every non-static request
- **After:** Result cached in `volatile bool _setupComplete` — once users exist, never queries again
- **Affected files:** `SetupGuardMiddleware.cs`

### Improvement: PostLoginRedirectMiddleware Reduced DB Queries
- **Added:** Static assets, API routes, SignalR hubs, and audio paths bypass the DB lookup
- **Affected files:** `PostLoginRedirectMiddleware.cs`

### Improvement: GPU Metrics Exception Handling
- **Before:** Unhandled exception in `CollectGpuMetricsAsync` could kill the entire `HealthMonitorService` (both health and GPU loops)
- **After:** Exceptions caught and logged; loop continues
- **Affected files:** `HealthMonitorService.cs`

### Improvement: Duplicated Truncate Helper Extracted
- **Before:** Identical `Truncate` method defined in 3 separate Razor components
- **After:** Shared `StringHelpers.Truncate` via `@using static` in `_Imports.razor`
- **Affected files:** `StringHelpers.cs` (new), `_Imports.razor`, `TtsPlayground.razor`, `GenerationHistory.razor`, `VoiceLibrary.razor`

### Improvement: DateTimeOffset Standardized Across Entities
- **Before:** `AppUser` used `DateTimeOffset`; all other entities (`ModelProfile`, `ReferenceVoice`, `GenerationLog`, `TtsJob`) used `DateTime`
- **After:** All entities, hub events, and service assignments use `DateTimeOffset` consistently
- **Note:** No migration needed — SQLite stores both types as TEXT; existing data is compatible
- **Affected files:** `ModelProfile.cs`, `ReferenceVoice.cs`, `GenerationLog.cs`, `TtsJob.cs`, `HubEvents.cs`, `GpuMetricsState.cs`, `DockerOrchestratorService.cs`, `VoiceLibraryService.cs`, `TtsJobProcessor.cs`, `ContainerLogService.cs`

---

## 2026-03-31

### Default Data Path Changed
- **Before:** `D:\DockerData\FishAudio` (and subdirectories Checkpoints, References, Output)
- **After:** `C:\MyFishAudioProj` (and subdirectories)
- **Reason:** Removed PII-adjacent path from the codebase before open-source release
- **Affected files:** `appsettings.json`, `Program.cs`, `TtsJobProcessor.cs`, `Deploy.razor`, `GenerationHistory.razor`, `Setup.razor`, `README.md`
- **Note:** The setup wizard now allows users to choose their own directories on first run, so the default path is just an initial suggestion

### Default Docker Image Tag Changed
- **Before:** `fishaudio/fish-speech:server-cuda`
- **After:** `fishaudio/fish-speech:server-cuda-v2.0.0-beta`
- **Reason:** The latest `server-cuda` tag ships with torchaudio 2.9 which removed `list_audio_backends()`, causing a startup crash ([fishaudio/fish-speech#1118](https://github.com/fishaudio/fish-speech/issues/1118)). The beta tag uses torchaudio 2.8 which still has the function.
- **Affected files:** `appsettings.json`, `README.md`

### TTS Generation Method Changed
- **Before:** Blazor app makes HTTP POST to container's `/v1/tts` endpoint, receives audio bytes in the response, writes file to disk
- **After:** App runs `docker exec curl` inside the container, which writes the output file directly to the mounted output volume
- **Reason:** The HTTP approach failed when the app restarted during generation (response lost, audio lost, job had to be re-processed). With `docker exec curl`, the curl process survives app restarts because it runs inside the container. On recovery, the app checks if the output file exists.
- **Affected files:** `TtsJobProcessor.cs`

### Health Check Behavior During TTS Generation
- **Before:** Health monitor always hit the container's HTTP `/v1/health` endpoint every 30 seconds
- **After:** When TTS jobs are queued or processing, health monitor checks Docker container running status instead of the HTTP endpoint
- **Reason:** The Fish Speech container doesn't respond to HTTP health checks while actively generating audio, causing false "Error" status on the dashboard
- **Affected files:** `HealthMonitorService.cs`

### GPU Metrics Refresh Rate
- **Before:** GPU metrics collected every 30 seconds (tied to health check interval)
- **After:** GPU metrics collected every 5 seconds on a separate loop
- **Reason:** 30-second updates felt stale in the navbar display
- **Affected files:** `HealthMonitorService.cs`, `NavMenu.razor`

### SignalR Hub Authorization and Event Bus
- **Before:** Blazor components created client-side `HubConnection` to the SignalR hub for real-time updates
- **After:** Components subscribe to an in-process `OrchestratorEventBus` singleton. The SignalR hub retains `[Authorize]` and is reserved for future external clients.
- **Reason:** Blazor Server components can't reliably forward auth cookies to client-side hub connections, causing 401 errors. Since components already run on the server, an in-process event bus is simpler and more reliable.
- **Affected files:** `OrchestratorEventBus.cs`, `OrchestratorHub.cs`, `Dashboard.razor`, `Logs.razor`, `TtsPlayground.razor`, `ContainerLogService.cs`

### Cookie Authentication Moved to API Endpoints
- **Before:** Blazor components called `SignInManager.SignInAsync()` and `SignOutAsync()` directly
- **After:** Authentication operations use `/api/auth/login` (POST), `/api/auth/signin` (GET), and `/api/auth/signout` (GET) endpoints
- **Reason:** Blazor Server can't set cookies after the response has started streaming over the SignalR circuit. API endpoints handle cookies via normal HTTP requests.
- **Affected files:** `Program.cs`, `Login.razor`, `LoginTotp.razor`, `Setup.razor`, `ManageAccount.razor`

### Fish Audio Attribution Added
- **NOTICE file** added to root with Fish Audio attribution as required by the Research License
- **"Built with Fish Audio"** displayed on setup wizard download pages and TTS Playground
- **Non-commercial research disclaimer** added to wizard and README
- **Reason:** Compliance with the Fish Audio Research License (Section II/III prominent display requirement)
- **Affected files:** `NOTICE`, `Setup.razor`, `TtsPlayground.razor`, `README.md`
