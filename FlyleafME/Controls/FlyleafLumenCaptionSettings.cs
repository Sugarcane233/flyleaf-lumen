using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FlyleafLib.MediaPlayer;
using FlyleafLib.Plugins;
using static Flyleaf.Controls.WPF.FlyleafPanelUI;

namespace Flyleaf.Controls.WPF;

/// <summary>
/// Lumen controls where people actually look for subtitles: the CC panel and
/// Settings → Subtitles. Values are the same plugin options used by the worker.
/// </summary>
public sealed class FlyleafLumenCaptionSettings : FlyleafSettingsEditor
{
    readonly TextBlock installation = Text("", true);
    readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(0, 8, 0, 8), Visibility = Visibility.Collapsed };
    Button? installButton;
    TextBlock? installNote;
    CancellationTokenSource? installationCancellation;
    bool polling;

    static readonly (string Value, string Label)[] SourceChoices =
    [
        ("Japanese", "日语"), ("English", "英语"), ("Korean", "韩语"), ("Russian", "俄语"), ("Chinese", "中文（普通话）"), ("Cantonese", "粤语"), ("Auto", "自动检测"),
    ];
    static readonly (string Value, string Label)[] TargetChoices =
    [
        ("Chinese", "简体中文"), ("English", "English"), ("Japanese", "日本語"), ("Korean", "한국어"),
        ("Russian", "Русский"), ("French", "Français"), ("German", "Deutsch"), ("Spanish", "Español"),
        ("Portuguese", "Português"), ("Italian", "Italiano"), ("Arabic", "العربية"), ("Thai", "ไทย"),
        ("Vietnamese", "Tiếng Việt"), ("Turkish", "Türkçe"), ("Indonesian", "Bahasa Indonesia"),
        ("Hindi", "हिन्दी"), ("Dutch", "Nederlands"), ("Polish", "Polski"),
    ];
    static readonly (string Value, string Label)[] ModeChoices =
    [
        ("Translation", "仅显示译文"), ("Dual", "原文 + 译文（双语）"), ("Source", "仅显示原文（不翻译）"),
    ];

    public FlyleafLumenCaptionSettings()
    {
        Unloaded += (_, _) => { installationCancellation?.Cancel(); };
        Dispatcher.ShutdownStarted += (_, _) => { installationCancellation?.Cancel(); };
    }

    protected override NotifyPropertyChanged SelectConfig(FlyleafLib.MediaPlayer.Player target) => target.Config;

    ISubtitleTranscriberSettings? Transcriber()
    {
        if (player == null) return null;
        foreach (var type in Engine.Plugins.Types.Values)
        {
            if (!type.Name.Contains("Lumen", StringComparison.OrdinalIgnoreCase)) continue;
            if (player.decoder.Plugins.TryGetValue(type.Name, out var instance) && instance is ISubtitleTranscriberSettings settings)
                return settings;
        }
        return null;
    }

    static Utils.ObservableDictionary<string, string>? Options(Player p)
    {
        if (p == null) return null;
        foreach (var pair in p.Config.Plugins)
            if (pair.Key.Contains("Lumen", StringComparison.OrdinalIgnoreCase) && pair.Value.Count > 0) return pair.Value;
        return null;
    }

    protected override void Build()
    {
        BeginPage("本地 AI 字幕");
        if (player == null) return;
        var values = Options(player);
        var transcriber = Transcriber();
        if (values == null || transcriber == null)
        {
            Children.Add(Text("Lumen 字幕插件尚未加载。首次启动时请先完成模型安装，然后重新打开播放器。", true));
            AddInstall(transcriber);
            return;
        }
        Children.Add(Text("在这里直接选择识别语言和翻译语言。字幕模式可以只看译文、看双语，或只看原文不翻译。更改对后续字幕窗口生效。", true));
        string Read(string key, string fallback) => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;
        var language = Group("语音识别与翻译", null);
        Toggle(language, "启用本地 AI 字幕（默认关闭）", "关闭时打开普通视频不会加载任何 AI 模型。勾选后立即为当前视频启动实时识别与翻译；之后打开新视频也会自动启用。", () => string.Equals(Read("AiEnabled", "false"), "true", StringComparison.OrdinalIgnoreCase), enabled =>
        {
            values["AiEnabled"] = enabled ? "true" : "false";
            if (enabled) player.GeneratedSubtitles.Start(); else player.GeneratedSubtitles.Stop();
        });
        Choice(language, "语音识别语言（说话的语言）", () => Read("SourceLanguage", "Auto"), v => { values["SourceLanguage"] = v; }, SourceChoices);
        Choice(language, "翻译目标语言", () => Read("TargetLanguage", "Chinese"), v => { values["TargetLanguage"] = v; }, TargetChoices);
        Choice(language, "字幕显示模式", () => Read("SubtitleMode", "Translation"), v => { values["SubtitleMode"] = v; }, ModeChoices);
        AddInstall(transcriber);
        Refresh();
    }

    void AddInstall(ISubtitleTranscriberSettings? transcriber)
    {
        var section = Group("本地模型与运行环境", null);
        installNote = Text("模型完全在本机运行，不会上传视频。识别与对齐使用 CPU，翻译优先使用 Vulkan（AMD Radeon / NVIDIA 均可），无可用显卡时自动回退 CPU。模型总计约 7.4 GB，支持断点续传。", true);
        section.Children.Add(installNote);
        installation.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(installation);
        section.Children.Add(progress);
        installButton = Button("立即下载并配置模型");
        installButton.HorizontalAlignment = HorizontalAlignment.Left;
        installButton.Margin = new Thickness(0, 6, 0, 0);
        section.Children.Add(installButton);
        installButton.Click += async (_, _) =>
        {
            if (installationCancellation != null)
            {
                installationCancellation.Cancel();
                return;
            }
            if (transcriber == null) return;
            var cts = new CancellationTokenSource();
            installationCancellation = cts;
            try
            {
                installation.Text = "正在准备一键安装…";
                progress.Visibility = Visibility.Visible;
                installButton.Content = "取消下载";
                polling = true;
                _ = PollInstallAsync(transcriber, cts.Token);
                await transcriber.DownloadModelAsync(cts.Token);
                installation.Text = "安装完成，模型和运行配置已就绪。现在可以直接播放视频生成字幕。";
                progress.Value = 100;
            }
            catch (OperationCanceledException)
            {
                installation.Text = "已取消。已下载的部分会保留，下次点击可继续。";
                progress.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                installation.Text = "安装未完成：" + ex.Message;
                progress.Visibility = Visibility.Collapsed;
            }
            finally
            {
                polling = false;
                cts.Dispose();
                if (ReferenceEquals(installationCancellation, cts)) installationCancellation = null;
                RefreshInstall(transcriber);
            }
        };
        RefreshWith(() => RefreshInstall(transcriber));
    }

    async Task PollInstallAsync(ISubtitleTranscriberSettings transcriber, CancellationToken token)
    {
        try
        {
            while (polling && !token.IsCancellationRequested)
            {
                var status = transcriber.GetDownloads().FirstOrDefault()?.Status ?? "";
                installation.Text = string.IsNullOrWhiteSpace(status) ? "正在安装…" : status;
                var match = System.Text.RegularExpressions.Regex.Match(status, @"(\d+(?:\.\d+)?)%");
                if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p))
                    progress.Value = p;
                await Task.Delay(350, token);
            }
        }
        catch (OperationCanceledException) { }
    }

    void RefreshInstall(ISubtitleTranscriberSettings? transcriber)
    {
        if (installButton == null) return;
        bool running = installationCancellation != null;
        bool ready = transcriber?.IsModelAvailable == true;
        installButton.IsEnabled = transcriber != null;
        installButton.Content = running ? "取消下载" : ready ? "校验并修复模型配置" : "立即下载并配置模型";
        if (!running)
        {
            installation.Text = ready
                ? "✓ 模型与运行环境已安装，可以正常生成字幕。若字幕异常，可点击下方按钮检查并修复配置。"
                : "尚未安装模型。点击下方按钮会自动下载、校验并完成配置。";
            progress.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            if (ready) progress.Value = 100;
        }
    }
}
