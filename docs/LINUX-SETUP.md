# Linux Setup Guide

This guide covers installing and running Open Audio Orchestrator on Linux. For Windows, see [`WINDOWS-SETUP.md`](WINDOWS-SETUP.md).

## Prerequisites

You need: Docker, .NET 10 SDK, and Git with Git LFS. To run models on an NVIDIA graphics card, you also need its driver and the NVIDIA Container Toolkit. A card with 24 GB or more is recommended. If a model stops at startup with an out-of-memory error, run it on the CPU.

### Without an NVIDIA graphics card

Models can also run on the CPU, which is much slower. Leave out every step marked `GPU only` below, and skip [Verify GPU Access](#verify-gpu-access). Then check **Run on CPU (no graphics card)** in step 3 of the setup wizard, and again on the Deploy page for each model.

### Debian / Ubuntu

```bash
sudo apt update
sudo apt install -y ca-certificates curl gnupg2

# GPU only: NVIDIA driver (if not already installed), then reboot
# Ubuntu: installs the driver that matches your card
sudo apt install -y ubuntu-drivers-common
sudo ubuntu-drivers install
# Debian: follow NVIDIA's guide instead
# https://docs.nvidia.com/datacenter/tesla/driver-installation-guide/latest/debian.html

# GPU only: NVIDIA Container Toolkit
curl -fsSL https://nvidia.github.io/libnvidia-container/gpgkey | sudo gpg --dearmor -o /usr/share/keyrings/nvidia-container-toolkit-keyring.gpg
curl -s -L https://nvidia.github.io/libnvidia-container/stable/deb/nvidia-container-toolkit.list | \
  sed 's#deb https://#deb [signed-by=/usr/share/keyrings/nvidia-container-toolkit-keyring.gpg] https://#g' | \
  sudo tee /etc/apt/sources.list.d/nvidia-container-toolkit.list
sudo apt update
sudo apt install -y nvidia-container-toolkit

# Docker CE (add official Docker repo first)
# On Debian, write "debian" instead of "ubuntu" in both download.docker.com addresses
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" | \
  sudo tee /etc/apt/sources.list.d/docker.list > /dev/null
sudo apt update
sudo apt install -y docker-ce docker-ce-cli containerd.io
sudo systemctl enable --now docker

# GPU only: let Docker use the graphics card
sudo nvidia-ctk runtime configure --runtime=docker
sudo systemctl restart docker

# .NET 10 SDK
# On Ubuntu 22.04, first run: sudo add-apt-repository ppa:dotnet/backports
# On Debian, first add Microsoft's package repository:
# https://learn.microsoft.com/dotnet/core/install/linux-debian
sudo apt install -y dotnet-sdk-10.0

# Git + Git LFS
sudo apt install -y git git-lfs
git lfs install
```

### RHEL / Fedora

```bash
# GPU only: NVIDIA driver (if not already installed), then reboot
# Fedora: enable RPM Fusion first, https://rpmfusion.org/Configuration
# The second package has nvidia-smi, which the app needs for the GPU figures
sudo dnf install -y akmod-nvidia xorg-x11-drv-nvidia-cuda
# RHEL: follow NVIDIA's guide instead
# https://docs.nvidia.com/datacenter/tesla/driver-installation-guide/latest/red-hat-enterprise-linux.html

# GPU only: NVIDIA Container Toolkit
curl -s -L https://nvidia.github.io/libnvidia-container/stable/rpm/nvidia-container-toolkit.repo | \
  sudo tee /etc/yum.repos.d/nvidia-container-toolkit.repo
# Fedora 44+ moved the CA bundle — create symlink if missing
if [ ! -f /etc/pki/tls/certs/ca-bundle.crt ]; then
  sudo ln -s /etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem /etc/pki/tls/certs/ca-bundle.crt
fi
sudo dnf install -y nvidia-container-toolkit

# Docker CE (add official Docker repo first)
sudo dnf install -y dnf-plugins-core
# On RHEL, the next line is: sudo dnf config-manager --add-repo https://download.docker.com/linux/rhel/docker-ce.repo
sudo dnf config-manager addrepo --from-repofile=https://download.docker.com/linux/fedora/docker-ce.repo
sudo dnf install -y docker-ce docker-ce-cli containerd.io
sudo systemctl enable --now docker

# GPU only: let Docker use the graphics card
sudo nvidia-ctk runtime configure --runtime=docker
sudo systemctl restart docker

# .NET 10 SDK
sudo dnf install -y dotnet-sdk-10.0

# Git + Git LFS
sudo dnf install -y git git-lfs
git lfs install
```

### Alpine

> **Note:** Alpine uses musl libc and OpenRC (not systemd). .NET 10 has official Alpine support. NVIDIA driver installation on Alpine is more involved — refer to [NVIDIA's documentation](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html) for your setup.

A new Alpine system has no `sudo`. As root, install it with `apk add sudo` and allow your account to use it.

```bash
# Docker, and shadow for the usermod and useradd commands in this guide
sudo apk add docker shadow
sudo rc-update add docker default
sudo service docker start

# .NET 10 SDK
sudo apk add dotnet10-sdk

# Git + Git LFS
sudo apk add git git-lfs
git lfs install
```

## Verify GPU Access

After installing prerequisites, verify Docker can access your GPU:

```bash
docker run --rm --gpus all nvidia/cuda:12.4.0-base-ubuntu22.04 nvidia-smi
```

You should see your GPU listed. If this fails, check that the NVIDIA Container Toolkit is installed and Docker has been restarted.

The Fish Speech GPU image asks for CUDA 12.9 or newer. The first lines of the `nvidia-smi` output name the CUDA version your driver supports. If it is older, install a newer driver.

## Build and Run

The app creates its first database in `/var/lib/oao`, so give your account that folder. Your account also has to be in the `docker` group.

```bash
sudo mkdir -p /var/lib/oao
sudo chown "$USER:$(id -gn)" /var/lib/oao
sudo usermod -aG docker "$USER"   # then log out and back in
```

Then get the app and start it:

```bash
git clone https://github.com/bilbospocketses/oao.git
cd oao
dotnet run --project src/oao.Web -c Release
```

Navigate to `http://localhost:5206` and complete the setup wizard. The wizard detects your platform and shows Linux-appropriate defaults.

## Setup Wizard

The 7-step setup wizard guides you through:

1. **Data Storage** — choose the root directory and the database filename; the `Checkpoints`, `References` and `Output` folders are created under the root
2. **Model Download** — download the Fish Audio s2-pro model (~11 GB) from HuggingFace, or skip to download later
3. **Docker Image** — download the Fish Speech Docker image (~6 GB, about 19 GB on disk), or check **Run on CPU (no graphics card)** for the CPU image (about 3 GB on disk)
4. **Server Configuration** — database encryption key, container port range, optional domain + automatic HTTPS via Let's Encrypt
5. **Admin Account** — create your administrator username, display name, and password
6. **TOTP Setup** — scan QR code with your authenticator app
7. **Complete** — review settings and restart instructions

Downloads in steps 2 and 3 run in the background while you continue through the wizard. The final page waits for any active downloads to complete before showing restart instructions.

After completing the wizard, stop the app (Ctrl+C) and restart it. Log in with your admin credentials.

## Running as a systemd Service

For production deployments, run the app as a systemd service.

### 1. Create a service account

```bash
sudo useradd -r -s /usr/sbin/nologin oao
```

**To use your own account instead,** skip this command and put your account name in place of `oao` in these places:

- `oao:oao` in the `chown` commands of steps 2, 4 and 6: write `"$USER:$(id -gn)"`
- the `usermod` command in step 3
- the `User=` line in step 4

### 2. Publish the app

App binaries live in `/opt/oao/app` (Linux convention for self-contained software). The SQLite database, ACME certs, downloaded model files, voices and generated audio live in `/var/lib/oao` (the default `DataRoot`). Two things the app writes stay beside the binaries: `/opt/oao/app/appsettings.json`, which holds the settings from the setup wizard, and `/opt/oao/app/.dp-keys`, which holds the Data Protection keys.

```bash
dotnet publish src/oao.Web -c Release -o publish
sudo mkdir -p /opt/oao/app /var/lib/oao
sudo cp -r publish/. /opt/oao/app/
sudo chown -R oao:oao /opt/oao /var/lib/oao
```

### 3. Add the service user to the docker group

```bash
sudo usermod -aG docker oao
```

### 4. Install the systemd unit

Create `/etc/systemd/system/oao.service`:

```ini
[Unit]
Description=Open Audio Orchestrator
After=network.target docker.service
Requires=docker.service

[Service]
Type=simple
User=oao
WorkingDirectory=/opt/oao/app
ExecStart=/usr/bin/dotnet oao.Web.dll
Restart=on-failure
RestartSec=10
Environment=ASPNETCORE_URLS=http://0.0.0.0:5206
Environment=DOTNET_ENVIRONMENT=Production

[Install]
WantedBy=multi-user.target
```

**To keep the data on a separate drive,** create a folder there for the service account, for example:

```bash
sudo mkdir -p /mnt/data/oao
sudo chown oao:oao /mnt/data/oao
```

Add the folder to the `[Unit]` section, so that the service starts only after the drive is mounted. The drive needs an entry in `/etc/fstab` or a systemd mount unit for this.

```ini
RequiresMountsFor=/mnt/data/oao
```

Then enter the folder as the root directory in step 1 of the setup wizard. Keep `/var/lib/oao` until setup is done, because the first database is created there. Use a Linux file system such as ext4, because the [shared folders](#shared-folders) need Linux permissions.

### 5. Enable and start

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now oao
sudo journalctl -u oao -f   # watch logs
```

On Fedora Server, the firewall blocks port 5206, so other computers cannot open the app. If your system runs `firewalld`, open the port:

```bash
sudo firewall-cmd --permanent --add-port=5206/tcp
sudo firewall-cmd --reload
```

Navigate to `http://your-server:5206` and complete the setup wizard.

### 6. Back up and update

Stop the service, then back up all three:

- `/var/lib/oao`, or the root directory you chose in the wizard
- `/opt/oao/app/appsettings.json`
- `/opt/oao/app/.dp-keys` (keep this copy private)

If the database is encrypted, its key is in `appsettings.json` and can only be read with the keys in `.dp-keys`, so a backup of the data folder alone cannot be opened without the key you saved in the wizard.

To update, run this in your checkout:

```bash
git pull &&
dotnet publish src/oao.Web -c Release -o publish &&
  rm publish/appsettings.json &&   # so that the copy below keeps your settings
  sudo systemctl stop oao &&
  sudo cp -r publish/. /opt/oao/app/ &&
  sudo chown -R oao:oao /opt/oao &&
  sudo systemctl start oao
```

Copy over the old files as shown and do not empty `/opt/oao/app` first: that would delete your settings and `.dp-keys`.

An update keeps the Fish Speech image named in your settings. To use the new default image, change this line in the `oao` section of `/opt/oao/app/appsettings.json`, then restart the service with `sudo systemctl restart oao`:

```json
"DefaultImageTag": "fishaudio/fish-speech:server-cuda-v3.0.0-beta",
```

The Deploy page then offers that image, and downloads it when you deploy. Models you already have keep their old image. To move one to the new image, deploy it again under a new name.

## Shared Folders

The model container runs under an account of its own. The app and the container share the `Checkpoints`, `References` and `Output` folders through the folders' group:

- The setup wizard gives the group read and write access to the three folders, and sets the setgid bit, so that new files get the same group. The app repeats this before it creates a container.
- The app adds the folders' group to every container it creates.

A container created by an older version does not have the group yet. To give it the group, stop the model on the dashboard, delete the container with `docker rm oao-<model name>`, and start the model again. The app then creates a new container. Do not use **Remove** for this: it also deletes the model's generation history.

If the app may not change a folder, it writes a warning to the log. Set the access yourself then:

```bash
sudo chmod g+rwxs /var/lib/oao/Checkpoints /var/lib/oao/References /var/lib/oao/Output
```

## Alpine Notes

- Alpine uses **OpenRC**, not systemd. Adapt the service configuration to use OpenRC init scripts, `s6`, or `supervise`.
- NVIDIA driver installation on Alpine differs from Debian/RHEL. Consult the [NVIDIA Container Toolkit docs](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html).
- .NET 10 is officially supported on Alpine (musl). No compatibility issues expected.

## Troubleshooting

**"Permission denied" connecting to Docker:**
Add your user to the `docker` group: `sudo usermod -aG docker $USER`, then log out and back in.

**nvidia-smi not found:**
Ensure NVIDIA drivers are installed and `nvidia-smi` is in your PATH. The app uses this for GPU metrics on the dashboard. Without it, the dashboard says `No NVIDIA graphics card found`. On a PC without an NVIDIA card, that is normal.

**Setup wizard shows wrong default paths:**
The wizard auto-detects your platform. If it shows Windows paths on Linux, the `PlatformDefaults` detection may have failed — please open an issue.
