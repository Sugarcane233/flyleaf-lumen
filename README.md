# Flyleaf × Lumen — 本地 AI 字幕定制版

基于开源 [Flyleaf](https://github.com/SuRGeoNix/Flyleaf) 的 Windows x64 播放器分支。在原生播放、对齐、渲染之上加入中文界面、CC 字幕面板内的本地 AI 语音识别／翻译，以及一键模型安装。模型在本机处理音频，不上传视频。

> **仓库状态**：当前仓库是源码与部署自动化。模型权重、虚拟环境、FFmpeg 与完整播放器二进制属于 Release 便携包，不提交 Git。若 Releases 暂无资产，源码克隆本身不是可直接双击的播放器；部署者必读 [FOR-AI-DEPLOY.MD](FOR-AI-DEPLOY.MD)。

## 现行默认

- **AI 字幕默认关闭**。打开普通视频直接正常播放，不启动 Python worker，不加载 ASR、对齐器或翻译模型。在 **CC → 本地 AI 字幕 → 启用本地 AI 字幕（默认关闭）** 手动开启后，才为当前视频启动推理；随后新打开的视频沿用该选择。
- 识别语言默认 **自动检测**，可选中文（普通话）、粤语、日语、英语、韩语、俄语。翻译目标默认简体中文，共 18 种目标语言；字幕模式支持仅译文、双语、仅原文。
- GPU 翻译默认 **Hy-MT3-1.8B Q4_K_M**（Apache-2.0，1.348 GB），随包 llama.cpp Vulkan 运行，AMD/NVIDIA 共用；RX 6700S 已实测，NVIDIA 真机仍需验证。无 Vulkan 时回退 PyTorch CPU + HY-MT1.5，速度较慢。
- ASR：Qwen3-ASR-0.6B；时间：Qwen3-ForcedAligner-0.6B，CPU float32。对齐器不可用时退回能量估时。真实台词、小模型翻译和专名仍有误差。

## 一键安装

便携包解压后保留整个目录，双击 `Flyleaf.exe`。首次启用本地 AI 字幕时点击 **立即下载并配置模型**；或命令行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\bootstrap\install-lumen.ps1 -AppDir . -CheckOnly
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\bootstrap\install-lumen.ps1 -AppDir . -Backend auto
```

脚本用 `Win32_VideoController` 识别 AMD Radeon / NVIDIA，选 Vulkan 时下载 ASR、对齐器与 Hy-MT3 GGUF；CPU 模式下载 ASR、对齐器与完整 HY-MT1.5。默认 Hugging Face 镜像 `https://hf-mirror.com`，可 `-Mirror` 覆盖。已有正确大小文件跳过，损坏/缺失校验、状态与日志落在 `data/lumen-install*.json/log`。安装脚本需要 UTF-8 BOM（Windows PowerShell 5）。

## 源码地图

- `FlyleafME/Localization/`、`Controls/FlyleafLumenCaptionSettings.cs`、`FlyleafSubtitlesPanel.cs`：中文界面、CC 面板语言与开关、下载进度。
- `FlyleafLib/Plugins/ISubtitleTranscriber.cs`、`MediaPlayer/GeneratedSubtitles.cs`：可选自动启动与字幕门控。
- `Flyleaf/App.xaml.cs`、`SingleInstance.cs`、`ExplorerOpen.cs`、`FileAssociations.cs`：Windows 默认关联与干净重启。
- `plugin/FlyleafLib.Plugins.Lumen/`：C# 转写桥、模型状态、隐藏 PowerShell 安装器。
- `bootstrap/install-lumen.ps1`：AMD/NVIDIA Vulkan 与 CPU 安装、断点续传、校验、配置。

开发和逐项验收见 [FOR-AI-DEPLOY.MD](FOR-AI-DEPLOY.MD)。上游 Flyleaf 遵循 `LICENSE.txt`（LGPL-3.0）；第三方模型、运行时及其许可证归各自发布者。
