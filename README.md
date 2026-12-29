<p align="center">
  <img src="src/oao.Web/wwwroot/logo.png" alt="Open Audio Orchestrator" width="128" />
</p>

# Open Audio Orchestrator

> **This project is an independent open-source tool and is not affiliated with, sponsored by, or endorsed by the Fish Audio team.**

A local Blazor Server dashboard for managing Fish Speech Docker containers with voice cloning, TTS generation, and real-time monitoring.

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](https://www.gnu.org/licenses/gpl-3.0)

## Overview

Open Audio Orchestrator runs locally on Windows or Linux and manages [Fish Speech](https://github.com/fishaudio/fish-speech) Docker containers via Docker Desktop (Windows) or Docker CE (Linux). It provides a web interface for deploying TTS models, managing a voice reference library, generating speech via a background job queue, and monitoring container health and GPU metrics in real time.

## Features

- **Docker container orchestration** — create, start, stop, swap, and remove Fish Speech containers
- **Voice library** — upload reference audio for voice cloning, tag and organize voices (see [Fish Audio's guide](https://fish.audio/blog/voice-cloning-guide/) for best practices)
- **Background TTS job queue** — submit speech generation requests that process serially in the background; navigate freely while jobs run, with real-time status updates
- **App restart resilience** — TTS generation runs inside the container via `docker exec curl`, surviving app restarts; on recovery, completed files are detected automatically
- **Real-time dashboard** — live container status, GPU memory/core utilization (5-second refresh), and latest model output
- **Container log streaming** — live Docker log viewer with backfill, per-container subscription, newest-first ordering
- **Generation history** — log of all TTS generations with playback, download, and delete; updates dynamically when jobs complete
- **Authentication** — ASP.NET Identity with mandatory TOTP/MFA, cryptographic one-time sign-in tokens, rate-limited auth endpoints (login + TOTP completion, 10 req/min per IP), and account lockout (15-minute lockout after 5 failed attempts)
- **Role-based access control** — Admin (full access) and User (read-only dashboard, container logs, TTS, voice browsing, own history)
- **Authenticated file serving** — audio output and reference files served through authorized endpoints with canonical path traversal protection
- **Database encryption** — optional at-rest encryption via SQLite3 Multiple Ciphers (SQLCipher 4 format) configured during setup; encryption key protected by ASP.NET Data Protection API; database file permissions automatically restricted to the app user
- **Light/dark theme** — per-user theme preference stored in the database; neutral grey dark theme and clean white light theme; instant toggle in the navbar
- **Security headers** — CSP, X-Frame-Options, X-Content-Type-Options, Referrer-Policy
- **First-run setup wizard** — 7-step guided installer covering database location, data directories, model download, Docker image pull, server configuration (including database encryption), admin account creation, and TOTP enrollment
- **HTTPS** — optional automatic certificate provisioning via Let's Encrypt (ports 80/443)
- **API gateway** — YARP reverse proxy for the Fish Speech TTS API
- **Health monitoring** — periodic container health checks; uses Docker container status during active TTS generation to avoid false errors
- **Server-side event bus** — in-process event system for real-time UI updates without client-side SignalR connections

## Prerequisites

- NVIDIA GPU with a driver that supports CUDA 12.9 or newer. Without one, models can run on the CPU, which is much slower
- Docker (Desktop on Windows, CE on Linux)
- .NET 10 SDK
- Git with Git LFS

Platform-specific setup instructions:
- **Windows:** [`docs/WINDOWS-SETUP.md`](docs/WINDOWS-SETUP.md)
- **Linux:** [`docs/LINUX-SETUP.md`](docs/LINUX-SETUP.md) (Debian/Ubuntu, RHEL/Fedora, Alpine)

## Quick Start

```bash
git clone https://github.com/bilbospocketses/oao.git
cd oao
dotnet run --project src/oao.Web -c Release
```

On Linux, first give your account the folder `/var/lib/oao`, as the [Linux guide](docs/LINUX-SETUP.md#build-and-run) shows.

Navigate to `http://localhost:5206` and complete the 7-step setup wizard. After setup, restart the app and log in with your admin credentials. See the platform setup guides above for detailed instructions.

## Model Notes

- The app runs the **s2-pro** model with the Fish Speech v3.0.0-beta Docker images: `server-cuda-v3.0.0-beta` on an NVIDIA GPU (~6 GB download, about 19 GB on disk), and `server-cpu-v3.0.0-beta` on the CPU (about 3 GB on disk)
- To run a model without a graphics card, check **Run on CPU (no graphics card)** on the Deploy page. This is much slower than a graphics card. The FP16 and VRAM settings do not apply to such a model
- On the CPU, one second of speech took about 10 seconds to generate, measured on Linux with an AMD Ryzen 9 7950X (16 cores): 31 seconds for a 3.3-second sentence, 149 seconds for a 14.4-second paragraph. Loading the model took about 2 minutes, and it used about 20 GB of RAM
- After you cancel a running speech job, the model still finishes the canceled text before it starts the next job. In one test on the CPU, this took about 70 seconds
- Deploy downloads the Docker image first when it is missing
- On the GPU, the model uses ~22 GB VRAM. A 24 GB+ GPU is recommended for production use
- On Windows, a smaller card spills to system RAM, resulting in slower generation (~9s/token). On Linux it does not: on an RTX 3060 with 12 GB, the model stopped at startup with an out-of-memory error. Run the model on the CPU there
- FP16 (`--half`) is enabled by default and recommended for cards with 20 GB VRAM or less
- For voice cloning reference audio guidelines, see the [Fish Audio Voice Cloning Guide](https://fish.audio/blog/voice-cloning-guide/)

## Configuration

Most settings are configured automatically by the setup wizard. The app auto-detects your platform and applies appropriate defaults. For advanced use or manual changes, edit `src/oao.Web/appsettings.json`:

| Key | Description |
|-----|-------------|
| `ConnectionStrings:Default` | SQLite database path |
| `oao:DockerEndpoint` | Docker API endpoint |
| `oao:DataRoot` | Root directory for data files (default: `/var/lib/oao` on Linux, `C:\ProgramData\oao` on Windows) |
| `oao:DpKeysPath` | Folder of the Data Protection keys (default: `.dp-keys` beside the app); without these keys `oao:DatabaseKey` cannot be read |
| `oao:PortRange:Start` | Start of container port range (default: `9001`) |
| `oao:PortRange:End` | End of container port range (default: `9099`) |
| `oao:DefaultImageTag` | Docker image the Deploy page offers for a model on the GPU (default: `fishaudio/fish-speech:server-cuda-v3.0.0-beta`). An existing install keeps the image in its own settings file until you change it |
| `oao:DefaultCpuImageTag` | Docker image the Deploy page offers for a model on the CPU (default: `fishaudio/fish-speech:server-cpu-v3.0.0-beta`) |
| `oao:DockerNetworkName` | Docker bridge network name (default: `oao-network`) |
| `oao:HealthCheckIntervalSeconds` | Health check frequency in seconds (default: `30`) |
| `oao:Domain` | FQDN for Let's Encrypt (blank = localhost); setting it accepts Let's Encrypt's terms of service |
| `oao:DatabaseKey` | Database encryption key (SQLite3 Multiple Ciphers, SQLCipher 4 format; Data Protection encrypted) |
| `oao:AdminUser` | Seed admin username (env var override) |
| `oao:AdminPassword` | Seed admin password (env var override) |
| `Acme:EmailAddress` | Email for certificate renewal notices |

For automated deployments, set `oao__AdminUser` and `oao__AdminPassword` as environment variables to seed the admin account on first run (TOTP setup required on first login).

## Architecture

- **Blazor Server** (.NET 10) — interactive server-side UI with light/dark theme toggle (per-user preference)
- **SQLite** (EF Core) — model profiles, voice library, generation logs, TTS job queue, Identity tables; optional at-rest encryption via SQLite3 Multiple Ciphers (SQLCipher 4 format)
- **Docker.DotNet** — container lifecycle management and exec API for TTS generation (no shell-out)
- **docker exec (SDK)** — TTS generation runs inside the container via Docker SDK exec, writing output to mounted volume; survives app restarts
- **OrchestratorEventBus** — singleton in-process event bus with weak-reference subscriptions for real-time UI updates (replaces client-side SignalR hub connections)
- **YARP** — reverse proxy routing to the active Fish Speech container
- **SignalR** — hub retained for future external client support (authorized)
- **ASP.NET Identity** — authentication with mandatory TOTP/MFA; cookie operations via API endpoints for Blazor Server compatibility; rate-limited login; cryptographic TOTP verification tokens
- **Custom ACME client** — automatic Let's Encrypt HTTPS on ports 80/443 using built-in .NET APIs (optional, enabled when Domain is configured)

The design specifications in [`docs/superpowers/specs/`](docs/superpowers/specs/) are history: each describes the app as it was planned on its date.

## Development

```bash
# Build
dotnet build

# Run in development mode
dotnet run --project src/oao.Web

# Add an EF Core migration
cd src/oao.Web
dotnet ef migrations add <MigrationName>
```

## To Do

- [ ] Create a containerized Docker version of the Blazor app (publish prebuilt image to Docker Hub)
- [ ] Windows installer (Velopack) — one-click install with automatic self-update against GitHub Releases, so non-developers can run OAO without cloning and building
- [ ] Let's Encrypt certificate status indicator on Admin Settings — surface issued / pending / failed state and expiry, with actionable guidance when provisioning fails
- [ ] Nonce/hash-based Content-Security-Policy — replace the Blazor Server `script-src 'unsafe-inline'` requirement (audit finding SEC-03) with a stricter nonce- or hash-based CSP

## Attribution

This product includes Fish Audio Materials developed by [Fish Audio](https://fish.audio). Copyright (c) 2026 Fish Audio. All Rights Reserved.

**Built with Fish Audio.** The Fish Audio S2 Pro models are for non-commercial research use only. Commercial use requires a separate license from Fish Audio. See the [Fish Audio Research License](https://huggingface.co/fishaudio/s2-pro/blob/main/LICENSE.md) for details.

## License

This project is licensed under the GNU General Public License v3.0 — see the [LICENSE](LICENSE) file for details.

See [NOTICE](NOTICE) for third-party attribution requirements.
