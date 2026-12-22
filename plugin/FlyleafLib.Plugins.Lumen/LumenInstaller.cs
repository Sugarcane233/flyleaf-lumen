using System.Diagnostics;
using System.Text.Json;

namespace FlyleafLib.Plugins.Lumen;

/// <summary>One-click model installer. Downloads are resumable; existing valid files are reused.</summary>
internal static class LumenInstaller
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly string RuntimeRoot = Path.Combine(AppContext.BaseDirectory, "LumenRuntime");
    static readonly string ModelsRoot = Path.Combine(RuntimeRoot, "models");
    static readonly string DataRoot = Path.Combine(AppContext.BaseDirectory, "data");
    static readonly string StatusFile = Path.Combine(DataRoot, "lumen-install-status.json");

    static bool FileOk(string path, long minimum = 1024)
    {
        try { return File.Exists(path) && new FileInfo(path).Length >= minimum; }
        catch { return false; }
    }

    internal static bool IsReady
    {
        get
        {
            string py = Path.Combine(RuntimeRoot, "venv-asr", "Scripts", "python.exe");
            string asr = Path.Combine(ModelsRoot, "Qwen3-ASR-0.6B", "model.safetensors");
            string aligner = Path.Combine(ModelsRoot, "Qwen3-ForcedAligner-0.6B", "model.safetensors");
            string mtFull = Path.Combine(ModelsRoot, "HY-MT1.5-1.8B", "model.safetensors");
            string mtGguf = Path.Combine(RuntimeRoot, "mt", "Hy-MT3-1.8B-Q4_K_M.gguf");
            string mtExe = Path.Combine(RuntimeRoot, "mt", "runtime", "llama-server.exe");
            return FileOk(py) && FileOk(asr, 1_000_000_000) && FileOk(aligner, 1_000_000_000) &&
                (FileOk(mtGguf, 1_300_000_000) && FileOk(mtExe) || FileOk(mtFull, 1_000_000_000));
        }
    }

    internal sealed record InstallProgress(string State, string Message, double Percent);

    internal static InstallProgress ReadStatus()
    {
        try
        {
            if (!File.Exists(StatusFile)) return new("idle", IsReady ? "已安装，可直接使用" : "尚未安装", IsReady ? 100 : 0);
            using var doc = JsonDocument.Parse(File.ReadAllText(StatusFile));
            var root = doc.RootElement;
            string state = root.TryGetProperty("state", out var s) ? s.GetString() ?? "idle" : "idle";
            string message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            double percent = root.TryGetProperty("percent", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
            return new(state, message, percent);
        }
        catch (IOException) { return new("busy", "正在更新安装状态…", 0); }
        catch (JsonException) { return new("busy", "正在更新安装状态…", 0); }
    }

    internal static string StatusText
    {
        get
        {
            if (IsReady) return "已安装，可直接使用";
            var status = ReadStatus();
            return status.State is "running" or "verifying" ? $"{status.Message} ({status.Percent:0}%)" : "尚未安装 — 点击自动下载所需模型";
        }
    }

    internal static async Task InstallAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string script = Environment.GetEnvironmentVariable("LUMEN_BOOTSTRAP_SCRIPT") ??
                Path.Combine(AppContext.BaseDirectory, "bootstrap", "install-lumen.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("缺少模型安装脚本 bootstrap\\install-lumen.ps1", script);
            Directory.CreateDirectory(DataRoot);
            string log = Path.Combine(DataRoot, "lumen-install.log");
            var info = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", script, "-AppDir", AppContext.BaseDirectory, "-StatusPath", StatusFile })
                info.ArgumentList.Add(arg);
            File.WriteAllText(StatusFile, "{\"state\":\"running\",\"message\":\"正在检查运行环境…\",\"percent\":0}");
            using var proc = new Process { StartInfo = info };
            proc.Start();
            var outTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var errTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            try { await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                File.WriteAllText(StatusFile, "{\"state\":\"cancelled\",\"message\":\"已取消下载；下次会断点续传\",\"percent\":0}");
                throw;
            }
            string output = await outTask.ConfigureAwait(false), errors = await errTask.ConfigureAwait(false);
            File.WriteAllText(log, output + Environment.NewLine + errors, System.Text.Encoding.UTF8);
            if (proc.ExitCode != 0)
            {
                var status = ReadStatus();
                throw new InvalidOperationException(status.Message.Length > 0 ? status.Message : "模型安装失败，请查看 " + log);
            }
            if (!IsReady) throw new InvalidOperationException("下载脚本已结束，但模型校验未通过。请查看 " + log);
        }
        finally { Gate.Release(); }
    }
}
