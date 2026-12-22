using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FlyleafLib.Plugins.Lumen;

/// <summary>Local, private speech backend for Flyleaf's native generated-captions UI.</summary>
public sealed class LumenTranscriber : PluginBase, ISubtitleTranscriber, ISubtitleTranscriberSettings
{
    public bool IsModelAvailable => LumenInstaller.IsReady;
    public bool AutoStartByDefault => string.Equals(Option("AiEnabled", "false"), "true", StringComparison.OrdinalIgnoreCase);
    public Task DownloadModelAsync(CancellationToken cancellationToken) => LumenInstaller.InstallAsync(cancellationToken);
    public ISubtitleTranscriptionSession Open() => new Session(this);
    public string SelectedModel => "lumen-local";
    public IReadOnlyList<SubtitleTranscriberChoice> Models => [new("lumen-local", "Lumen 本地语音模型")];
    public IReadOnlyList<SubtitleTranscriberChoice> Languages => Enum.GetNames<LumenSourceLanguage>().Select(n => new SubtitleTranscriberChoice(n, n)).ToArray();
    public string GetLanguageCode(string language) => language;
    public IReadOnlyList<SubtitleTranscriberDownload> GetDownloads() =>
        [new("Lumen 本地模型", LumenInstaller.StatusText, LumenInstaller.InstallAsync)];

    public override Dictionary<string, string> GetDefaultOptions() => new()
    {
        // Public enum-typed properties become real dropdown choices in Flyleaf's
        // native Plugins settings. Captions are translated to Chinese only.
        ["SourceLanguage"] = nameof(LumenSourceLanguage.Auto),
        ["TargetLanguage"] = nameof(LumenTargetLanguage.Chinese),
        ["SubtitleMode"] = nameof(LumenSubtitleMode.Translation),
        ["AiEnabled"] = "false",
    };

    internal string Option(string key, string fallback)
        => Options != null && Options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    // Flyleaf reflects only nested public types whose names end in "Options".
    // This must stay nested: a top-level class renders as raw text options.
    public sealed class LumenOptions
    {
        public LumenSourceLanguage SourceLanguage { get; set; } = LumenSourceLanguage.Auto;
        public LumenTargetLanguage TargetLanguage { get; set; } = LumenTargetLanguage.Chinese;
        public LumenSubtitleMode SubtitleMode { get; set; } = LumenSubtitleMode.Translation;
        public bool AiEnabled { get; set; } = false;
    }

    public override void Dispose() => LumenWorker.Shutdown();
}

public enum LumenSourceLanguage { English, Japanese, Korean, Russian, Chinese, Cantonese, Auto }
public enum LumenTargetLanguage { Chinese, English, Japanese, Korean, French, German, Spanish, Russian, Portuguese, Italian, Arabic, Thai, Vietnamese, Turkish, Indonesian, Hindi, Dutch, Polish }
public enum LumenSubtitleMode { Translation, Source, Dual }

internal sealed class Session : ISubtitleTranscriptionSession
{
    readonly LumenTranscriber owner;
    internal Session(LumenTranscriber owner) => this.owner = owner;

    public async IAsyncEnumerable<TranscriptionCue> TranscribeAsync(ReadOnlyMemory<float> samples,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await LumenWorker.RequestAsync(owner, samples, cancellationToken).ConfigureAwait(false);
        foreach (var cue in response.Cues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(cue.Text) && cue.End > cue.Start)
                yield return new TranscriptionCue(cue.Start, cue.End, cue.Text);
        }
    }

    public void Dispose() { }
}

internal sealed record WindowCue(long Start, long End, string Text);
internal sealed record WindowResponse(IReadOnlyList<WindowCue> Cues);

/// <summary>Owns one loopback Python child for this Flyleaf process. No model runs until captions are requested.</summary>
internal static class LumenWorker
{
    static readonly object Gate = new();
    // Everything the player needs is resolved from the installation folder. Environment
    // overrides remain available for isolated development and troubleshooting.
    static readonly string RuntimeRoot = Path.Combine(AppContext.BaseDirectory, "LumenRuntime");
    static readonly string AiRoot = Environment.GetEnvironmentVariable("LUMEN_WINDOW_AI_ROOT") ??
        Path.Combine(RuntimeRoot, "ai");
    static readonly string Python = Environment.GetEnvironmentVariable("LUMEN_WINDOW_PYTHON") ??
        Path.Combine(RuntimeRoot, "venv-asr", "Scripts", "python.exe");
    static readonly string Models = Path.Combine(RuntimeRoot, "models");
    static readonly int Port = int.TryParse(Environment.GetEnvironmentVariable("LUMEN_WINDOW_PORT"), out var p) ? p : 8768;
    static readonly string LogPath = Environment.GetEnvironmentVariable("LUMEN_WINDOW_LOG") ??
        Path.Combine(AppContext.BaseDirectory, "data", "flyleaf-inplayer.log");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };
    static Process process;
    static readonly StringBuilder Tail = new();
    const int TailLimit = 5000;

    static void LogLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff ") + line + Environment.NewLine);
        lock (Tail)
        {
            if (Tail.Length > TailLimit) Tail.Remove(0, Tail.Length - TailLimit / 2);
            Tail.AppendLine(line);
        }
    }

    static void Start()
    {
        if (!File.Exists(Python)) throw new FileNotFoundException("Lumen Python environment not found", Python);
        if (!Directory.Exists(AiRoot)) throw new DirectoryNotFoundException("Lumen AI source folder not found: " + AiRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
        var info = new ProcessStartInfo
        {
            FileName = Python,
            WorkingDirectory = AiRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("-m"); info.ArgumentList.Add("lumen_ai.window_server");
        info.ArgumentList.Add("--port"); info.ArgumentList.Add(Port.ToString());
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["LUMEN_WINDOW_DEVICE"] = "cpu";
        info.Environment["LUMEN_MODELS_DIR"] = Models;
        try
        {
            string backendFile = Path.Combine(RuntimeRoot, "data", "lumen-backend.txt");
            if (File.Exists(backendFile))
            {
                string backend = File.ReadAllText(backendFile).Trim().ToLowerInvariant();
                if (backend is "vulkan" or "cpu") info.Environment["LUMEN_WINDOW_MT_BACKEND"] = backend == "vulkan" ? "llama" : "cpu";
            }
        }
        catch (IOException) { /* keep automatic backend selection */ }
        LogLine($"[plugin] starting local Lumen worker on 127.0.0.1:{Port}");
        var proc = new Process { StartInfo = info, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => LogLine(e.Data);
        proc.ErrorDataReceived += (_, e) => LogLine(e.Data);
        proc.Exited += (_, _) => { lock (Gate) if (ReferenceEquals(process, proc)) process = null; };
        process = proc;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
    }

    static async Task WaitListeningAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (process == null || process.HasExited) break;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("127.0.0.1", Port, ct).ConfigureAwait(false);
                return;
            }
            catch (SocketException) { await Task.Delay(180, ct).ConfigureAwait(false); }
        }
        string tail;
        lock (Tail) tail = Tail.ToString().Trim();
        throw new InvalidOperationException("Lumen 本地字幕服务未能启动。" + (tail.Length > 0 ? "\n" + tail : ""));
    }

    internal static async Task<WindowResponse> RequestAsync(LumenTranscriber owner, ReadOnlyMemory<float> samples, CancellationToken ct)
    {
        if (samples.Length == 0) return new WindowResponse([]);
        lock (Gate)
            if (process == null || process.HasExited) Start();
        await WaitListeningAsync(ct).ConfigureAwait(false);
        string source = owner.Option("SourceLanguage", nameof(LumenSourceLanguage.Auto));
        string target = owner.Option("TargetLanguage", nameof(LumenTargetLanguage.Chinese));
        string targetCode = target.ToLowerInvariant() switch
        {
            "chinese" => "zh", "english" => "en", "japanese" => "ja", "korean" => "ko",
            "french" => "fr", "german" => "de", "spanish" => "es", "russian" => "ru",
            "portuguese" => "pt", "italian" => "it", "arabic" => "ar", "thai" => "th",
            "vietnamese" => "vi", "turkish" => "tr", "indonesian" => "id", "hindi" => "hi",
            "dutch" => "nl", "polish" => "pl", _ => "zh",
        };
        string mode = owner.Option("SubtitleMode", nameof(LumenSubtitleMode.Translation)).ToLowerInvariant() switch
        {
            "source" => "source", "dual" => "dual", _ => "translation",
        };
        string url = $"http://127.0.0.1:{Port}/v1/window?source_language={Uri.EscapeDataString(source)}&target_language={Uri.EscapeDataString(targetCode)}&mode={Uri.EscapeDataString(mode)}";
        byte[] bytes = MemoryMarshal.AsBytes(samples.Span).ToArray();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var reply = await Http.PostAsync(url, content, ct).ConfigureAwait(false);
        string json = await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!reply.IsSuccessStatusCode)
        {
            string message = doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() : json;
            throw new InvalidOperationException(message ?? "Lumen window request failed");
        }
        var cues = new List<WindowCue>();
        if (doc.RootElement.TryGetProperty("cues", out var arr))
            foreach (var item in arr.EnumerateArray())
            {
                double start = item.GetProperty("start").GetDouble();
                double end = item.GetProperty("end").GetDouble();
                string text = item.GetProperty("text").GetString() ?? "";
                cues.Add(new WindowCue((long)Math.Round(start * TimeSpan.TicksPerSecond),
                    (long)Math.Round(end * TimeSpan.TicksPerSecond), text));
            }
        return new WindowResponse(cues);
    }

    internal static void Shutdown()
    {
        lock (Gate)
        {
            var proc = process;
            process = null;
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
                    // The venv launcher has a child interpreter; kill the whole tree.
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch (Exception ex) { LogLine("[plugin] shutdown: " + ex.Message); }
            finally { proc.Dispose(); }
        }
    }
}
