# Fish Speech v3, "Run on CPU", browser tests and Linux validation: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Move OAO to the Fish Speech v3.0.0-beta images, let a model run without a graphics card, and prove the app works on Linux.

**Architecture:** One new flag on `ModelProfile` decides whether a container asks for the GPU. Small services hold the new behavior (`SharedFolders`, one new method on `SetupDownloadService`), and the pages only call them. Browser tests run the real app inside the test process with stand-ins for Docker and Fish Speech.

**Tech Stack:** .NET 10, Blazor Server, EF Core with SQLite, Docker.DotNet, xUnit, bUnit, Moq, Microsoft.Playwright.

**Spec:** `docs/superpowers/specs/2026-12-28-fish-v3-cpu-linux-validation-design.md`

## Global Constraints

- GPU image: `fishaudio/fish-speech:server-cuda-v3.0.0-beta`. CPU image: `fishaudio/fish-speech:server-cpu-v3.0.0-beta`.
- The model stays S2-Pro. Opus stays offered.
- "Run on CPU" is off by default. Existing models and existing installs keep working unchanged.
- Shared-folder modes and groups are Linux only. Windows behavior does not change.
- American spelling everywhere. No skipped tests. A test asserts behavior, never elapsed time.
- Package versions are declared once, in `Directory.Packages.props`.
- Every task adds its own line under `## [Unreleased]` in `CHANGELOG.md`, in the same commit.
- Run one test class with `dotnet test /data/repos/oao/tests/oao.Tests/oao.Tests.csproj --filter "FullyQualifiedName~<Class>"`.

## Review Focus

1. An image tag the user typed by hand, then "Run on CPU" is switched: the typed tag must survive. (Task 3)
2. The image download fails or Docker is not running: Deploy shows the error, creates no model, and the button works again. (Task 4)
3. Another image is already being downloaded when Deploy needs one: Deploy waits for it, then downloads its own. (Task 4)
4. A data folder owned by another account, so its mode cannot be changed: a warning in the log, no crash. (Task 5)
5. A container that exits while it is loading: still marked Error, although the loading allowance has not run out. (Task 6)

---

### Task 1: Default images

**Files:**
- Modify: `src/oao.Web/PlatformDefaults.cs`, `src/oao.Web/appsettings.json`, `docker-images.json`, `src/oao.Web/Components/Pages/Setup.razor` (step 3 text)
- Test: `tests/oao.Tests/PlatformDefaultsTests.cs`

**Interfaces:**
- Produces: `public const string PlatformDefaults.DefaultImageTag` (new value), `public const string PlatformDefaults.DefaultCpuImageTag`; settings key `oao:DefaultCpuImageTag`.

- [ ] **Step 1: Write the failing test** `DefaultImages_AreTheV3Beta`: asserts both constants equal the two tags in Global Constraints, and that `appsettings.json` holds the same two values under `oao:DefaultImageTag` and `oao:DefaultCpuImageTag`.
- [ ] **Step 2: Run it.** Expected: does not compile, `DefaultCpuImageTag` missing.
- [ ] **Step 3: Change the constants and settings.** Each constant keeps its trailing `// docker-keep: <tag>` comment. Drop the comment about issue 1118. In `docker-images.json` replace the entry and add one for the CPU image, both `"kind": "pin"`, purposes `Default Fish Speech runtime image pulled by setup` and `Fish Speech runtime image for models that run on the CPU`.
- [ ] **Step 4: Correct the size in setup step 3:** the text and the button say `~6 GB` download and `about 19 GB` on disk.
- [ ] **Step 5: Run the class.** Expected: PASS. Then commit `feat: use the Fish Speech v3.0.0-beta images`.

### Task 2: A model can run on the CPU

**Files:**
- Modify: `src/oao.Web/Data/Entities/ModelProfile.cs`, `src/oao.Web/Services/ContainerConfigService.cs`
- Create: migration `AddModelUseCpu` in `src/oao.Web/Data/Migrations/` (`dotnet ef migrations add AddModelUseCpu --project /data/repos/oao/src/oao.Web`)
- Test: `tests/oao.Tests/Services/ContainerConfigServiceTests.cs`, `tests/oao.Tests/Data/AppDbContextTests.cs`

**Interfaces:**
- Produces: `public bool ModelProfile.UseCpu { get; set; }`, default `false`, column not null with default `false`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void BuildCreateParams_OnCpu_AsksForNoGpuAndPassesNoGpuSettings()
// profile: UseCpu = true, EnableHalf = true, CudaAllocConf = "max_split_size_mb:512"
Assert.True(result.HostConfig.DeviceRequests is null or { Count: 0 });
Assert.DoesNotContain("--half", result.Cmd);
Assert.DoesNotContain(result.Env, e => e.StartsWith("PYTORCH_CUDA_ALLOC_CONF"));

[Fact] public async Task Migration_KeepsExistingModelsOnTheGpu()
// real SQLite file: migrate to AddThemePreference, insert a ModelProfiles row with SQL, migrate to the latest
Assert.False((await context.ModelProfiles.SingleAsync()).UseCpu);
```

- [ ] **Step 2: Run both classes.** Expected: do not compile, `UseCpu` missing.
- [ ] **Step 3: Add the property, the migration, and the condition in `BuildCreateParams`.**
- [ ] **Step 4: Run both classes.** Expected: PASS, the existing GPU tests included. Then commit `feat: let a model run without a graphics card`.

### Task 3: "Run on CPU" on the Deploy page, in setup, and on the dashboard

**Files:**
- Modify: `src/oao.Web/Components/Pages/Deploy.razor`, `Setup.razor` (step 3), `Dashboard.razor` (model row)
- Test: `tests/oao.Tests/Components/SetupAndDeployTests.cs`, `DashboardTests.cs`

**Interfaces:**
- Consumes: `ModelProfile.UseCpu`, `PlatformDefaults.DefaultCpuImageTag`.
- Produces: element ids `deploy-use-cpu` and `setup-use-cpu`.

Exact copy. Checkbox label: `Run on CPU (no graphics card)`. Hint below it: `Much slower than a graphics card. Uses the CPU image.` Dashboard, in place of the FP16 text on a CPU model: `CPU`.

- [ ] **Step 1: Write the failing tests**
  - `Deploy_RunOnCpu_SwitchesTheImageAndHidesTheGpuFields`: the box starts unchecked. After checking it the tag is the CPU default, and `deploy-enable-half` and `deploy-cuda-alloc-conf` are gone. After unchecking it the GPU tag and both fields are back.
  - `Deploy_RunOnCpu_KeepsATagTheUserTyped`: type `example/own:1`, check the box, and the tag is still `example/own:1`.
  - `Deploy_RunOnCpu_IsSavedWithTheModel`: submit with the box checked, and the saved `ModelProfile.UseCpu` is true.
  - `Dashboard_ACpuModel_SaysCpuInsteadOfFp16`.
  - `Setup_RunOnCpu_DownloadsTheCpuImage`: in step 3 with the box checked, the image that is looked up and pulled is the CPU default.
- [ ] **Step 2: Run both classes.** Expected: FAIL, element `deploy-use-cpu` not found.
- [ ] **Step 3: Implement.** The tag changes only while it still equals the default of the other mode. Setup looks the image up again when the box changes, and the box is disabled during a download.
- [ ] **Step 4: Run both classes.** Expected: PASS. Then commit `feat: offer "Run on CPU" in setup and on the Deploy page`.

### Task 4: Deploy downloads a missing image

**Files:**
- Modify: `src/oao.Web/Services/SetupDownloadService.cs`, `src/oao.Web/Components/Pages/Deploy.razor`
- Test: create `tests/oao.Tests/Services/SetupDownloadServiceTests.cs`; modify `SetupAndDeployTests.cs`

**Interfaces:**
- Produces: `public virtual Task<string?> EnsureDockerImageAsync(string imageTag, Action? onOutput, CancellationToken ct)`, which returns `null` when the image is present or was downloaded, otherwise the error to show. These existing members become `virtual`: `CheckDockerAsync`, `IsDockerImagePresentAsync`, `StartDockerPull`, `IsDockerPulling`, `DockerPullCompleted`, `DockerPullError`, `ValidateModelAsync`, `IsModelPresent`.

- [ ] **Step 1: Write the failing service tests** with a subclass that overrides the virtual members:
  - `EnsureDockerImage_PresentImage_IsNotDownloaded`
  - `EnsureDockerImage_MissingImage_IsDownloadedOnce`
  - `EnsureDockerImage_WaitsForAnotherDownload_ThenDownloadsItsOwn`: the pulled tags are `[other, wanted]`, in that order.
  - `EnsureDockerImage_ReturnsTheDownloadError`
  - `EnsureDockerImage_DockerNotRunning_ReturnsTheHint`: equals `PlatformDefaults.DockerNotRespondingHint`, and nothing is pulled.
- [ ] **Step 2: Write the failing page tests**
  - `Deploy_MissingImage_ShowsTheDownload_ThenDeploys`: the download output is on the page, and `SwapModelAsync` is called once, after the download.
  - `Deploy_FailedDownload_ShowsTheErrorAndCreatesNoModel`: `ModelProfiles` is empty and the button is enabled again.
- [ ] **Step 3: Run both classes.** Expected: does not compile, `EnsureDockerImageAsync` missing.
- [ ] **Step 4: Implement.** Order in the method: `CheckDockerAsync`, wait while `IsDockerPulling`, `IsDockerImagePresentAsync`, `StartDockerPull`, wait. It polls every 500 ms and has no overall time limit. The page calls it before it adds the `ModelProfile`, and shows the output in the same box style as the model download, headed `Downloading the Docker image. Keep this page open.`
- [ ] **Step 5: Run both classes.** Expected: PASS. Then commit `feat: download a missing image when deploying`.

### Task 5: Folders shared between OAO and the container

**Files:**
- Create: `src/oao.Web/Services/SharedFolders.cs`
- Modify: `IContainerConfigService.cs`, `ContainerConfigService.cs`, `DockerOrchestratorService.cs`, `Setup.razor` (step 1)
- Test: create `tests/oao.Tests/Services/SharedFoldersTests.cs`; modify `ContainerConfigServiceTests.cs`, `DockerOrchestratorServiceTests.cs`

**Interfaces:**
- Produces:
  - `public static void SharedFolders.Prepare(string path, ILogger logger)`: creates the folder. On Linux it adds group read, write and execute plus setgid to the mode the folder has.
  - `public static string? SharedFolders.GroupId(string path)`: the folder's numeric group on Linux from `stat -c %g <path>`, which Alpine also has. `null` on Windows or on failure.
  - `void IContainerConfigService.PrepareSharedFolders()`: prepares `Checkpoints`, `References` and `Output` under the data root.

- [ ] **Step 1: Write the failing tests.** The first two and the last assert the Linux behavior on Linux and the unchanged behavior on Windows; none returns early.
  - `Prepare_CreatesTheFolder_AndOpensItToItsGroupOnLinux`: Linux mode contains `GroupRead | GroupWrite | GroupExecute | SetGroup`. Windows: the folder exists.
  - `GroupId_IsTheFoldersGroupOnLinux_AndNullOnWindows`: Linux: equal to the output of `id -g`.
  - `Prepare_AFolderItMayNotChange_LogsAWarningAndDoesNotThrow`: Linux path `/proc/self`; Windows path containing a `|`.
  - `BuildCreateParams_AddsTheFoldersGroup`: Linux: `HostConfig.GroupAdd` holds the distinct groups of the three folders. Windows: null or empty.
  - `CreateAndStart_PreparesTheFoldersBeforeTheContainerIsCreated`: Moq sequence.
- [ ] **Step 2: Run the three classes.** Expected: does not compile, `SharedFolders` missing.
- [ ] **Step 3: Implement.** Setup step 1 calls `Prepare` in place of `Directory.CreateDirectory` for the three folders and keeps its own error message when a folder cannot be created.
- [ ] **Step 4: Run the three classes.** Expected: PASS. Then commit `fix: share the data folders with the container's account on Linux`.

### Task 6: Loading time, and a PC without a graphics card

**Files:**
- Modify: `src/oao.Web/Services/HealthMonitorService.cs`, `GpuMetricsState.cs`, `Components/Layout/NavMenu.razor`, `Components/Pages/Dashboard.razor`
- Test: `tests/oao.Tests/Services/HealthMonitorServiceTests.cs`, `Components/DashboardTests.cs`

**Interfaces:**
- Produces: `internal static readonly TimeSpan HealthMonitorService.LoadingAllowance = TimeSpan.FromMinutes(10)`; `public bool GpuMetricsState.NotFound { get; }`; `public void GpuMetricsState.MarkNotFound()`.

- [ ] **Step 1: Write the failing tests**
  - `CheckHealth_WhileLoading_DoesNotCountFailures`: started 1 minute ago, container running, 6 failed checks, status stays `Running`.
  - `CheckHealth_AfterTheAllowance_CountsFailures`: started 11 minutes ago, container running, 5 failed checks, status `Error`.
  - `CheckHealth_ContainerExitedWhileLoading_IsAnError`: started 1 minute ago, container not running, 5 failed checks, status `Error`.
  - `GpuState_NotFound_ClearsWhenMetricsArrive_AndIsIgnoredAfterThem`.
  - `Dashboard_WithoutAGpu_SaysSo`: the text is `No NVIDIA graphics card found`, and `loading...` is gone.
- [ ] **Step 2: Run both classes.** Expected: do not compile, `MarkNotFound` missing.
- [ ] **Step 3: Implement.** The container is inspected only when a check failed inside the allowance. The allowance counts from `LastStartedAt`; a model without one has none. The menu shows `GPU: none found`. `MarkNotFound` raises `OnChange` once.
- [ ] **Step 4: Run both classes.** Expected: PASS. Then commit `fix: allow time to load and say when there is no graphics card`.

### Task 7: Browser tests, and CI on Linux

**Files:**
- Create: `tests/oao.E2E.Tests/oao.E2E.Tests.csproj`, `AppHost.cs`, `FakeDocker.cs`, `FakeDownloads.cs`, `SetupTests.cs`, `MainPagesTests.cs`, `ReconnectTests.cs`
- Modify: `oao.sln`, `Directory.Packages.props` (`Microsoft.Playwright` 1.66.1), `.github/workflows/ci.yml`, `src/oao.Web/oao.Web.csproj` (`InternalsVisibleTo`)

**Interfaces:**
- Consumes: the virtual members from Task 4 and the element ids from Task 3.
- Produces: `AppHost`, a `WebApplicationFactory<Program>` started on a free local port with `UseKestrel(0)`. It takes a data folder, so a second host can be started on the same folder as the restart after setup. Its content root is a temporary folder with its own `appsettings.json`, because setup writes there.

`FakeDocker` implements the Docker.DotNet calls the app makes and keeps containers in memory. Its exec writes a short valid WAV to the job's output file. A tiny local HTTP server answers `/v1/health` and `/v1/references/add`. The hosted services stay on.

- [ ] **Step 1: Write the tests** (Chromium, headless; waits end on page events, never on fixed sleeps):
  - `Setup_FromAnEmptyFolder_ToTheFirstSignIn`: all seven steps, the 6-digit code computed from the shown key, a second host on the same folder, sign-in with password and code, dashboard visible.
  - `SignIn_WithAWrongCode_IsRefused`
  - `Deploy_OnCpu_AppearsOnTheDashboard_AndCanBeStoppedAndStarted`
  - `Voices_CanBeAddedAndDeleted`
  - `Speech_AJobFinishes_AndItsAudioIsServed`
  - `AdminSettings_SavesTheDomain`
  - `Theme_StaysAfterAReload`
  - `Reconnect_AfterADroppedConnection_ThePageAnswersAgain`: the browser context goes offline and online, then a button works.
- [ ] **Step 2: Run them on this PC.** Expected: PASS. Prove they can fail: break the sign-in form's field id, see `Setup_...` fail, restore it.
- [ ] **Step 3: Change CI.** Jobs `windows` (today's steps) and `linux` (`ubuntu-latest`: restore, build, unit tests, install Chromium with its dependencies, browser tests). `windows` installs Chromium and runs the browser tests too. A last job named exactly `build-and-test` has `needs: [windows, linux]` and `if: always()`, and fails unless both results are `success`. The ruleset requires that name, so it needs no change.
- [ ] **Step 4: Fix any unit test that fails on Linux** at its cause. None is skipped.
- [ ] **Step 5: Commit** `test: run the main pages in a browser, on Windows and Linux`.

### Task 8: Guides, README and the app icon

**Files:**
- Modify: `README.md`, `docs/LINUX-SETUP.md`, `docs/WINDOWS-SETUP.md`, `CHANGELOG.md`, `src/oao.Web/wwwroot/favicon.ico` (copy of `/mnt/media/OneDrive/Personal/Utilities/Images and Icons/folder icons/oao.ico`)

- [ ] **Step 1: README.** Model Notes: the v3 images, CPU mode, and the measured figures from `/mnt/media/oao/speed-test/results.json` and `/mnt/media/oao/gpu-test/results.json`, each named as measured on an RTX 3060 PC. Correct the "spills to system RAM" note to what those runs show for Linux. Add `oao:DefaultCpuImageTag` to the settings table. Remove the to-do line about taking YARP out of the Docker version (decided 2026-12-28).
- [ ] **Step 2: LINUX-SETUP.** CPU-only installs without the NVIDIA steps; `ubuntu-drivers` or the distribution's current driver package instead of `nvidia-driver-550`; running as your own account; data on a separate drive with `RequiresMountsFor=<data folder>` in the unit; how the shared folders and their group work; how an existing install changes `oao:DefaultImageTag`.
- [ ] **Step 3: WINDOWS-SETUP.** The new image size and CPU mode.
- [ ] **Step 4: Check** that `git grep -n 'v2.0.0-beta' -- README.md docs/*.md src docker-images.json` finds nothing. Then commit `docs: Fish Speech v3, CPU mode and Linux installs`.

### Task 9: Linux validation (before landing; each run on the coordinator's GO)

Results go in `/data/scratch/claude/live/oao-validation/`, one log per row, from the committed branch head. A fault found here is fixed on the branch with a test and the row is run again.

- [ ] **Row 1, this PC:** the published app in its own folder and data under `/data/scratch/claude/live/oao-validation/`: setup, CPU deploy, a voice, speech in every offered format, a cancelled job, GPU figures on the dashboard, `nvidia-smi` in a container with a GPU request, then the same as a temporary systemd service.
- [ ] **Row 2, Ubuntu virtual machine:** LINUX-SETUP as written with the `oao` account, CPU mode, one sentence, and a reboot after which the service answers.
- [ ] **Row 3, Fedora virtual machine:** the same, with SELinux enforcing.
- [ ] **Row 4, Alpine:** build, start, setup page shown.
- [ ] **Row 5, later:** S2-Pro on the new 24 GB or 32 GB card.
