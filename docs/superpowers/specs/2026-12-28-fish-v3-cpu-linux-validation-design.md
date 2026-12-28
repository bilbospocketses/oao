# Fish Speech v3, "Run on CPU" and Linux validation (todo #1, D1)

Status: approved by the user on 2026-12-28; building authorized the same day (decisions list).
Read against `personal/master` 39f43f7b and fish-speech tag v3.0.0-beta. Nothing here has been run yet.

## Why

Keep OAO up to date and prove it works on Linux now. The user plans to buy a 24 GB or 32 GB card later for
long narration, so the GPU path stays the main path. Until then this PC's 12 GB card should not hold S2-Pro
(about 15.7 GiB reserved at startup, from source), and OAO cannot start a model without an NVIDIA card.

## Approaches considered

- A. A "Run on CPU" option per model (picked by the user, 2026-12-28). Real speech end to end, everything but the GPU.
- B. Validate all but speech until the new card arrives. Least work; speech stays unproven.
- C. A stand-in speech server for tests. Proves OAO's requests, not that Fish Speech accepts them.

## Decided by the user, or together

- Default image: `fishaudio/fish-speech:server-cuda-v3.0.0-beta`; model stays S2-Pro; Opus stays offered.
- "Run on CPU" option (approach A).
- Shared folders group-writable, their group added to the container.
- OAO's data on this PC is `/mnt/media/oao`, and OAO runs there as the user's own account.

## What changes

1. Image. New default tag in `appsettings.json`, `PlatformDefaults.cs`, `docker-images.json`, README, CHANGELOG.
   The CPU tag `server-cpu-v3.0.0-beta` becomes a second constant and a second `docker-images.json` entry.
   Existing installs keep the tag in their own settings file; the release notes say how to change it.
2. Deploy page. A "Run on CPU" checkbox, off by default. On: the image tag switches to the CPU image (still
   editable) and FP16 and VRAM Config are hidden. Off: today's page.
   Setup step 3 gets the same checkbox, because it offers no way past the GPU image today (added while planning).
3. Model record. New `UseCpu` column, default false, with a migration. Existing models are unchanged.
4. Container. With `UseCpu`: no GPU request, no `--half`, no `PYTORCH_CUDA_ALLOC_CONF`. The CPU image selects
   the CPU by itself (`BACKEND=cpu`).
5. Missing image. Deploy does not download images today; only the setup wizard does, and only the default one.
   Deploy now downloads a missing image first and shows the progress, reusing `StartDockerPull`.
6. Slow loading. A model is marked Error after 5 failed checks, 30 s apart. For the first 10 minutes after a
   start, while its container is running, failed checks do not count. 10 minutes is the v3 image's own allowance.
   A container that exits is still marked Error.
7. No GPU present. The dashboard and the menu say that no GPU was found instead of "loading...". A CPU model's
   card says "CPU" where it now shows FP16.
8. Shared folders (Linux only). Setup makes `Checkpoints`, `References` and `Output` mode 2775, and the
   container gets their group id through `HostConfig.GroupAdd`. Only the top folders need it: OAO creates the
   voice folders itself, and the container needs write access to `References` only for its startup check.
   Windows is unchanged.
9. Docs. README: the "spills to system RAM" note is corrected for Linux, and CPU mode and the memory figures are
   added. LINUX-SETUP: CPU-only installs, data on a separate drive (`RequiresMountsFor=`), running as your own
   account, and an NVIDIA driver step that does not name an old version.

## Tests

- Unit: container settings for CPU and GPU, group id, Deploy form, image download when missing, health allowance,
  migration of an existing database.
- On real systems, each following LINUX-SETUP as written:
  1. This PC: setup, service, deploy on CPU, add a voice, speech in every offered format,
     cancel a job, GPU figures on the dashboard, and that a container gets the GPU (`nvidia-smi` inside one).
     Test data goes in its own folder, not in `/mnt/media/oao`.
  2. The guide's separate-account setup (`oao` user), in an Ubuntu virtual machine, so nothing is installed
     system-wide on this PC. The reboot check runs here and in Fedora, so this PC is not rebooted (added while planning).
  3. Fedora virtual machine, CPU mode, with SELinux on.
  4. Alpine: OAO builds, starts and shows the setup page.
- Heavy runs and virtual machines wait for the coordinator's GO.
- Left for the new card: S2-Pro speech on the GPU, one short run.

## Not included

Drama 3 (needs 48 GB of GPU memory), the compressed model (s2.cpp), changes to the 5-hour job limit.

## Open until the speed test

The memory the CPU image needs and its speed. They go into the README and the Deploy page's hint.
