# FOR AI AGENTS — Deploy Flyleaf × Lumen on a new Windows PC

You are deploying a working local-AI subtitle fork. Preserve upstream behavior, do not replace it with a scaffold. Reply in the user's language. Never enable AI automatically on startup; **Hy-MT3 is opt-in by design**.

## 1. What this project is

- Upstream: [SuRGeoNix/Flyleaf](https://github.com/SuRGeoNix/Flyleaf); use the git history already in this repository. Upstream license is LGPL-3.0, see `LICENSE.txt`.
- Fork additions: Chinese display localization (`FlyleafME/Localization`), CC-panel language/model controls (`FlyleafME/Controls/FlyleafLumenCaptionSettings.cs`, `FlyleafSubtitlesPanel.cs`), generated-subtitle integration, crash-safe relaunch on opening a second file from Explorer.
- `plugin/FlyleafLib.Plugins.Lumen`: bridge to a loopback-only Python worker. `bootstrap/install-lumen.ps1`: idempotent downloader/validator/configuration.
- Target: Windows 10/11 x64. The deployed player is a self-contained folder, not a single exe. Models are large third-party weights and are **not committed to Git**.
- Current verified reference: `Sugarcane233`, 2026-12-23, AMD Radeon RX 6700S 4 GB, local Vulkan. Reference install `D:\app`; workspace copy is not the running installation.

## 2. Working defaults

1. AI subtitles are OFF by default. `AiEnabled=false` in plugin options; `ISubtitleTranscriber.AutoStartByDefault` + `GeneratedSubtitles.StartLumenForNewMedia()` gate startup. Opening an ordinary video must spawn no `python.exe`/`llama-server.exe`, bind no `8768`, and add no worker log. Verify before changing.
2. Enable only by user action: **CC → 本地 AI 字幕 → 启用本地 AI 字幕（默认关闭）**, or set plugin option `AiEnabled=true`. Starting loads ASR + aligner + MT; warmup takes seconds to tens of seconds. Turning it off stops captions for the current track; the worker stays until exit. Do not add silent background preloads.
3. Source language default `Auto`; explicit `Chinese`, `Cantonese`, English, Japanese, Korean, Russian. Target default `Chinese`. Modes `Translation`, `Dual`, `Source`. Language options live in CC panel and write the same plugin options the worker reads.
4. GPU default: **tencent/Hy-MT3-1.8B-GGUF, Q4_K_M**, file `Hy-MT3-1.8B-Q4_K_M.gguf`, 1,348,432,160 bytes, Apache-2.0. Runtime: bundled `LumenRuntime/mt/runtime/llama-server.exe` with `-ngl 99 -c 2048 -t 8 --no-webui`, loopback ephemeral port. Same Vulkan binary is intended for AMD and NVIDIA; only AMD was physically tested here. NVIDIA validation is mandatory on new hardware.
5. CPU fallback: `LUMEN_WINDOW_MT_BACKEND=cpu` or installer `-Backend cpu` uses Transformers HY-MT1.5-1.8B full weights; slower, compatibility path, not MT3. Do not claim MT3 CPU support.
6. ASR: `Qwen/Qwen3-ASR-0.6B`; timing: `Qwen/Qwen3-ForcedAligner-0.6B`; both CPU float32. If aligner fails/missing, energy timing fallback is deliberate. Target-language same as detected skips MT. Auto can confuse non-speech/vocalizations; expose source override rather than hiding misrecognition.

## 3. Requirements and inventory

- Fresh machine: Windows x64, PowerShell 5+, `curl.exe`, internet to Hugging Face; 64-bit GPU drivers with working Vulkan for AMD/NVIDIA path; ≥8 GB RAM strongly advised (ASR + 4-bit MT use several GB). Disk: portable runtime payload + about **4.4 GB weights** (ASR 1.88 GB + aligner 1.84 GB + MT3 1.35 GB) plus unpacked temporary space. Validate free disk before download.
- Machine learning runtime is bundled in the portable release: standalone Python base, venv with torch/qwen-asr/transformers, FFmpeg/FFmpeg.Libs if referenced by Flyleaf, .NET runtime/exe, plugin DLLs, `LumenRuntime/ai` Python source, `LumenRuntime/mt/runtime` llama.cpp Vulkan files. Never copy build-machine absolute paths into another user's profile; resolve everything relative to `AppContext.BaseDirectory`/`$PSScriptRoot` (environment overrides are for tests only).
- Release payload belongs in GitHub Releases, not Git. Current source repository does **not** contain model weights or a complete binary payload. If the release asset is absent, build/package it first (section 7) or use an existing verified portable directory. Do not present source clone alone as a click-to-install player.

## 4. One-click installation contract

Entry UI: CC → 本地 AI 字幕 → `立即下载并配置模型` → plugin `LumenInstaller.InstallAsync` → hidden PowerShell `bootstrap/install-lumen.ps1`. Progress JSON `data/lumen-install-status.json`, log `data/lumen-install.log`; existing valid files reused; partial downloads resumed.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\bootstrap\install-lumen.ps1 -AppDir . -CheckOnly
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\bootstrap\install-lumen.ps1 -AppDir . -Backend auto
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\bootstrap\install-lumen.ps1 -AppDir . -Backend cpu
```

- Keep script **UTF-8 with BOM** for Windows PowerShell 5; verify parse with `[scriptblock]::Create`/real invocation.
- Vendor detect via `Win32_VideoController` (`NVIDIA`, `AMD|Radeon`). `auto` selects AMD/NVIDIA Vulkan when bundled llama runtime exists; otherwise CPU. `-Backend nvidia` is supported selection but must be tested on real NVIDIA.
- Download manifest (official repos): Qwen ASR; Qwen aligner; `tencent/Hy-MT3-1.8B-GGUF` file above directly into `LumenRuntime/mt`; CPU fallback `tencent/HY-MT1.5-1.8B`. Default mirror `https://hf-mirror.com`, override `-Mirror` or `LUMEN_MODEL_MIRROR`. Validate expected byte sizes. curl resume is not enough for flaky CDNs: range chunks may stall; retry missing ranges / Python TLS resume, then verify exact assembled length before replacing target. Never treat partial file as ready.
- Repairs `LumenRuntime/venv-asr/pyvenv.cfg` home/executable to bundled python-base. Writes `data/lumen-backend.txt` (`vulkan|cpu`), `data/lumen-install.json` manifest, status `ready`, exit 0. Plugin readiness checks interpreter, ASR/aligner ≥1 GB each and MT3 GGUF ≥1.3 GB + llama executable (or CPU full fallback). Check-only against complete reference must return 0 and no downloads; absent model dir returns 1 and lists missing.

## 5. Build and deploy

From repo root, .NET SDK 10 x64 / WindowsDesktop runtime packs must be restorable. On build machine may use offline dotnet folder, set `DOTNET_ROOT`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, `TEMP`, `TMP` consistently:

```powershell
dotnet build plugin/FlyleafLib.Plugins.Lumen/FlyleafLib.Plugins.Lumen.csproj -c Release
dotnet build Flyleaf/Flyleaf.csproj -c Release
```

Copy to installed directory (close Flyleaf first; a hidden ghost process can lock DLLs): `FlyleafLib.dll`, `FlyleafME.dll`, `Plugins/Lumen/FlyleafLib.Plugins.Lumen.dll` (+ PDB optional), Python `LumenRuntime/ai` changes, bootstrap script. Keep a backup of replaced binaries/log evidence. Do not substitute `dotnet publish` without runtime packs. Working tree is dirty upstream + additions; never blindly reset it.

## 6. Verification gates (record actual output)

1. **Cold DEFAULT OFF**: with no saved `AiEnabled=true`, start exe with a short normal video. Confirm visible responsive window, playback works, no Python/llama child, port 8768 not listening, inplayer log mtime unchanged. Self-test screenshot saved `build-tools/proof-ai-off-default.png` in developer workspace, may be absent from Git.
2. **Opt-in ON**: user checks CC toggle on a video; expect worker lines `[plugin] starting local Lumen worker`, ready, `llama-vulkan-hy-mt3-q4_k_m`; `/health` ready true and approp aligner backend. Logs confirm model path ends `Hy-MT3-1.8B-Q4_K_M.gguf`. Run one actual window; result uses MT3. If no UI automation available, verify backend standalone with `LUMEN_WINDOW_MT_BACKEND=llama`, but report UI toggle as compile-only rather than physically clicked.
3. **Second open/relaunch**: opening another file from Explorer must not hide window/kill worker. Current fork restarts clean Flyleaf instance; wait for warmup again. Check real process `MainWindowHandle != 0`, title non-empty, Responding.
4. **Language/API**: POST raw mono float32 16 kHz `/v1/window?source_language=Auto&target_language=zh&mode=translation`; Mandarin sample returns Chinese cues. Explicit Chinese→English uses English prompt. Adult/medical slang remains model limitation; do not silently soften test content.
5. **Installer**: CheckOnly complete exit0, repeat install idempotent. For fresh-download proof use a new empty `-AppDir` seeded with runtime minus weights or isolated copy; do not delete user's working models. Measure download total/elapsed and report failures. NVIDIA on real machine run `nvidia-smi`, app health, real audio window, GPU memory/throughput; unavailable hardware is "not tested", not "supported and verified".
6. **No leftover test servers/orphans**. Use app exit cleanup; if forced tests leave `llama-server.exe` with dead parent, terminate only verified test PIDs. Offline media benchmarks must not play audio: extract audio with FFmpeg `-vn -ac 1 -ar 16000`; mute/hold actual playback as user asks. Do not publish user's private media, subtitles, logs containing sensitive content, credentials, or PAT.

## 7. GitHub release packaging checklist

- Git contains source, localization, plugin, bootstrap, docs, license notices only. `.gitignore` excludes `bin/obj`, models `*.gguf`, `*.safetensors`, venv/python-base, logs, backups, screenshots with private media, user config. Upstream code carries its own license; list model licenses (Qwen components and Hy-MT3 Apache-2.0 per upstream cards).
- Portable payload: take clean installed directory excluding `LumenRuntime/models`, `LumenRuntime/mt/*.gguf`, user config `data/flyleaf-inplayer.log`, benchmark logs/screenshots, test traces. Keep empty models dir/install script and runtime binaries. Compress with 7-Zip; if archive >2 GB GitHub Release asset may be rejected: split volumes or provide small bootstrap downloader for payload parts, publish SHA-256 for every asset. A source-only repo does not satisfy one-click install until payload + release asset exist.
- Publish tag/release and upload assets through authenticated API. Never put PAT in remote URL, files, logs or final reply. Read PAT at runtime from memory only.

## 8. Known limits / next fixes

- Current plugin default-off verified on reference via screenshot + no child processes. Manual checkbox path compiled but should be clicked/verified after each release; worker warmup still pauses subtitles when explicitly enabled.
- MT3 improves conversational/erotic nuance over old HY-MT1.5, but ASR errors and Auto identifying vocalizations as Chinese remain. Glossary/context are not implemented yet.
- Installer updated to MT3 GGUF for Vulkan; complete fresh public-download, NVIDIA, CPU fallback, arbitrary relocation and signed release archives still require real-machine acceptance. Cleanup of orphan worker after abnormal parent death remains an upstream hardening item.
- Return to user with: repo URL, commit hash, files changed, actual passed tests, exact items not uploaded/not tested. Never claim release published if only source pushed.
