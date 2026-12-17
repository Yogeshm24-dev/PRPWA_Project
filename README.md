# Smart Waste Segregation AI, RL Host & ESP32-S3 Gateway

Automated smart waste segregation system sorting **DRY / WET / METAL** waste using a native **Edge Impulse v1.0.2 CNN** (`ei_garbage_model.dll`), **Self-Learning Contextual Actor-Critic Reinforcement Learning**, USB-connected **ESP32-S3-N16R8 + RHYX camera**, inductive metal proximity, LM393 IR, and copper raindrop sensors, plus an open public dashboard AP (**`PRPWA_P`**).

## Repository Contents
- **`windows-app/`** — `.NET 10` WPF + ASP.NET Core Kestrel host (`LiveCamHost.exe`, port `1988`)
- **`native-model/`** — Edge Impulse float32 CNN native bridge (`ei_bridge.cpp`, `ei_garbage_model.dll`, `libwinpthread-1.dll`)
- **`shared-rl/`** — Pre-trained seed RL brain (`seed-policy.json`) and episode shards (`episodes/*.jsonl`) for conflict-free Git syncing
- **`esp32-s3-firmware/esp32_cam_gateway/`** — Unified ESP32-S3 firmware (`PRPWA_P` Open AP, CSFP 921600-baud USB bridge, stepper/servo/sensor controller)
- **`drivers/ch343/`** — Signed WCH CH343 USB-to-Serial drivers (`CH343SER.INF`)
- **`installer/`** — Self-contained `SmartWasteSetup.exe` Inno Setup script & build script
- **`tests/`** — Automated unit & Git-sync integration tests (`dotnet test -c Release`)

## Conflict-Free Multi-PC Git RL Training Sync
Every PC appends/updates only its own shard file in `shared-rl/episodes/<nodeId>.jsonl` while keeping local camera geometry (`baseline.jpg`) and ESP32 stepper NVS positions private:
1. Click **Sync Git RL** in the RL panel (or enable **Auto-sync on startup**).
2. The app pulls all contributor `.jsonl` shards cleanly, deduplicates by `(episodeId, feedbackRevision)` without double-training, and updates local `%LocalAppData%\PRPWA\rl-model\policy.json`.
3. If `git` and contributor push credentials are signed in on the PC, the PC commits and pushes only its own `<nodeId>.jsonl` shard. On public GitHub repos without `git.exe`, HTTPS fallback still pulls shared episodes automatically.

## Build, Test & Package Installer
```powershell
dotnet test LiveCamHost.slnx -c Release
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```
Output installer: `dist\SmartWasteSetup.exe`
