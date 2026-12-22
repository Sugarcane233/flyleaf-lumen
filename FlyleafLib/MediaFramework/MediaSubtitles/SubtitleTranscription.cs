using System.Globalization;
using System.Linq;
using System.Threading.Channels;

using FlyleafLib.Plugins;

namespace FlyleafLib.MediaFramework.MediaSubtitles;

internal sealed class SubtitleTranscription(TranscriptionFileAudio.Source file, ISubtitleTranscriber provider, SubtitleTranscriberProfile profile,
    Action<SubtitleTranscription> changed, Action<SubtitleTranscription, Exception> failed, bool bufferLive)
{
    const long Block = 6 * TimeSpan.TicksPerSecond;
    const long Padding = 800 * TimeSpan.TicksPerMillisecond;
    // Keep filling forward while playback is selected. Filling old gaps left
    // behind by a seek used to occupy the only inference worker just when the
    // next live window was due, causing a pause after almost every block.
    const int LookAhead = 12;
    const long LiveLateLimit = 3 * TimeSpan.TicksPerSecond;

    readonly ConcurrentDictionary<long, TranscriptionCue[]> cache = new();
    readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    readonly CancellationTokenSource lifetime = new();
    readonly object exportLock = new();
    readonly object presentationLock = new();
    static readonly string TracePath = Environment.GetEnvironmentVariable("LUMEN_CAPTION_TRACE") ?? "";
    static readonly object TraceLock = new();
    internal static void Trace(string message)
    {
        if (TracePath.Length == 0)
            return;
        try
        {
            lock (TraceLock)
                File.AppendAllText(TracePath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* diagnostics must never affect playback */ }
    }
    readonly LiveTranscriptionAudio live = file == null ? new(bufferLive) : null;
    LiveCues liveCues = new(0, 0, NoTs, []);
    long position = file == null ? NoTs : 0;
    long playBlock = -1;
    string text = "";
    SubtitleTranscriberInfo info;
    ExportJob export;
    bool stopped;

    sealed record LiveCues(int Version, int Continuity, long ProcessedThrough, TranscriptionCue[] Cues);

    internal string Text => Volatile.Read(ref text);
    internal SubtitleTranscriberInfo Info => Volatile.Read(ref info);
    internal bool UsesProfile(ISubtitleTranscriber candidate, SubtitleTranscriberProfile settings)
        => ReferenceEquals(provider, candidate) && Equals(profile.Key, settings.Key);
    internal volatile bool Selected;
    internal LiveTranscriptionAudio Live => live;
    internal bool HasProcessedLiveAudio => Volatile.Read(ref liveCues).ProcessedThrough != NoTs;

    internal bool HasLiveLead(long timestamp, long lead)
    {
        var snapshot = Volatile.Read(ref liveCues);
        return live.CapturedThrough >= timestamp + lead &&
            snapshot.Version == live.Version && snapshot.Continuity == live.Continuity && snapshot.ProcessedThrough >= timestamp;
    }

    internal bool ResetLive()
    {
        if (live == null)
            return false;

        lock (presentationLock)
        {
            live.Reset();
            Interlocked.Exchange(ref position, NoTs);
            return UpdateText(NoTs);
        }
    }
    internal void Start() => _ = Task.Run(RunAsync);

    internal void Stop()
    {
        lock (exportLock)
        {
            if (stopped)
                return;
            stopped = true;
            lifetime.Cancel();
        }
    }

    internal bool Present(long timestamp)
    {
        lock (presentationLock)
        {
            Interlocked.Exchange(ref position, timestamp);
            return UpdateText(timestamp);
        }
    }

    internal bool Refresh()
    {
        lock (presentationLock)
            return UpdateText(Interlocked.Read(ref position));
    }

    bool UpdateText(long timestamp)
    {
        string current;
        if (live == null)
        {
            long block = Math.Max(0, timestamp) / Block;
            if (Interlocked.Exchange(ref playBlock, block) != block)
                Wake();

            var cue = Find(block, timestamp);
            if (cue.Text == null)
                cue = Find(block - 1, timestamp);
            if (cue.Text == null)
                cue = Find(block + 1, timestamp);
            current = cue.Text;
        }
        else
        {
            var snapshot = Volatile.Read(ref liveCues);
            current = snapshot.Version == live.Version && snapshot.Continuity == live.Continuity
                ? ActiveCue(snapshot.Cues, timestamp).Text : null;
        }

        current ??= "";
        if (text == current)
            return false;
        Volatile.Write(ref text, current);
        return true;
    }

    TranscriptionCue Find(long block, long timestamp)
        => cache.TryGetValue(block, out var cues) ? ActiveCue(cues, timestamp) : default;

    // Caption-aware playback: Flyleaf can prepare the upcoming windows while
    // paused and let the player start only when a contiguous look-ahead range
    // is ready. These queries are read-only snapshots of the generated cache.
    internal bool HasReadyRange(long fromTimestamp, long throughTimestamp)
    {
        if (file == null)
            return true;
        long duration = file.Duration;
        long from = Math.Clamp(fromTimestamp, 0, Math.Max(0, duration));
        long through = Math.Min(duration, Math.Max(from, throughTimestamp));
        if (from >= duration)
            return true;
        long first = from / Block;
        long lastTick = Math.Max(from, through - 1);
        long last = lastTick / Block;
        for (long block = first; block <= last && block * Block < duration; block++)
            if (!cache.ContainsKey(block))
                return false;
        return true;
    }

    internal int ReadyBlockCount => cache.Count;

    static TranscriptionCue ActiveCue(TranscriptionCue[] cues, long timestamp)
    {
        for (int i = cues.Length - 1; i >= 0; i--)
            if (cues[i].Start <= timestamp && timestamp < cues[i].End)
                return cues[i];
        return default;
    }

    internal void Wake() => wake.Writer.TryWrite(true);

    internal Task ExportAsync(string path, IProgress<double> progress, CancellationToken cancellationToken)
    {
        lock (exportLock)
        {
            if (stopped || file == null)
                throw new InvalidOperationException("The selected audio cannot be exported.");
            if (export != null)
                throw new InvalidOperationException("An export is already in progress.");

            export = new(path, progress, lifetime.Token, cancellationToken, Wake);
            Wake();
            return export.Completion.Task;
        }
    }

    internal void CancelExport()
    {
        lock (exportLock)
            export?.Cancel();
    }

    async Task RunAsync()
    {
        var cancellation = lifetime.Token;
        Exception error = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (file != null)
                await RunFileAsync(cancellation).ConfigureAwait(false);
            else
            {
                using var session = OpenTranscriber();
                await RunLiveAsync(session, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { error = ex; }
        finally
        {
            live?.Dispose();
            lock (exportLock)
            {
                stopped = true;
                CompleteExport(export, error);
                lifetime.Dispose();
            }
            if (error != null)
                failed(this, error);
        }
    }

    async Task RunFileAsync(CancellationToken cancellationToken)
    {
        TranscriptionFileAudio reader = null;
        ISubtitleTranscriptionSession session = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExportJob job;
                lock (exportLock)
                    job = export;

                if (job?.Token.IsCancellationRequested == true)
                {
                    CompleteExport(job);
                    job = null;
                }

                long block = NextPlaybackBlock();
                bool forExport = block < 0 && job != null;
                if (forExport)
                {
                    while (job.Block * Block < file.Duration && cache.ContainsKey(job.Block))
                        job.Block++;
                    if (job.Block * Block >= file.Duration)
                    {
                        await WriteExportAsync(job).ConfigureAwait(false);
                        continue;
                    }
                    block = job.Block;
                }

                // Lumen: when enabled, forward playback owns the worker. Once its
                // look-ahead is full, stay idle instead of returning to obsolete
                // windows before a seek; those can delay the next needed window.
                // An unselected track still fills from the beginning for export/reuse.
                if (block < 0 && job == null && !Selected)
                    block = NextUnfilledBlock();

                if (block < 0)
                {
                    Trace($"idle ready={cache.Count} playBlock={Interlocked.Read(ref playBlock)}");
                    if (!Selected)
                    {
                        reader?.Dispose();
                        reader = null;
                        session?.Dispose();
                        session = null;
                    }
                    await wake.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                reader ??= new(file, cancellationToken);
                session ??= OpenTranscriber();
                Trace($"fill-start block={block} playBlock={Interlocked.Read(ref playBlock)} ready={cache.Count} preview={(job == null)}");
                try
                {
                    await FillBlockAsync(reader, session, block, forExport ? job.Token : cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (forExport && job.Token.IsCancellationRequested)
                {
                    CompleteExport(job);
                    continue;
                }
                Trace($"fill-done block={block} playBlock={Interlocked.Read(ref playBlock)} ready={cache.Count}");

                job?.Progress?.Report(Math.Min(1, cache.Count * Block / (double)file.Duration));
            }
        }
        finally
        {
            reader?.Dispose();
            session?.Dispose();
        }
    }

    ISubtitleTranscriptionSession OpenTranscriber()
    {
        var session = profile.Open();
        Volatile.Write(ref info, session.Info);
        changed(this);
        return session;
    }

    long NextUnfilledBlock()
    {
        long count = (file.Duration + Block - 1) / Block;
        for (long candidate = 0; candidate < count; candidate++)
            if (!cache.ContainsKey(candidate))
                return candidate;
        return -1;
    }

    long NextPlaybackBlock()
    {
        if (!Selected)
            return -1;

        long first = Math.Max(0, Interlocked.Read(ref playBlock));
        if (first * Block < file.Duration && !cache.ContainsKey(first))
            return first;
        // A cue whose centre belongs to the preceding window can still be active here.
        if (first > 0 && (first - 1) * Block < file.Duration && !cache.ContainsKey(first - 1))
            return first - 1;
        for (long block = first + 1; block <= first + LookAhead && block * Block < file.Duration; block++)
            if (!cache.ContainsKey(block))
                return block;

        return -1;
    }

    async Task FillBlockAsync(TranscriptionFileAudio reader, ISubtitleTranscriptionSession session, long block,
        CancellationToken cancellationToken)
    {
        long boundary = block * Block;
        long start = Math.Max(0, boundary - Padding);
        long end = Math.Min(file.Duration, boundary + Block + Padding);
        var pcm = reader.Read(start, end, cancellationToken);
        var cues = new List<TranscriptionCue>();

        await foreach (var cue in session.TranscribeAsync(pcm, cancellationToken).ConfigureAwait(false))
        {
            if (TryMap(cue, start, end, out var mapped))
            {
                long midpoint = mapped.Start + (mapped.End - mapped.Start) / 2;
                if (midpoint >= boundary && midpoint < boundary + Block)
                    cues.Add(mapped);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        cache[block] = cues.OrderBy(cue => cue.Start).ToArray();
        if (Selected)
            changed(this);
    }

    async Task RunLiveAsync(ISubtitleTranscriptionSession session, CancellationToken cancellationToken)
    {
        while (true)
        {
            var window = await live.ReadAsync(cancellationToken).ConfigureAwait(false);
            long now = Interlocked.Read(ref position);
            if (window.Version != live.Version || now != NoTs && now - window.End > LiveLateLimit)
                continue;

            List<TranscriptionCue> cues = [];
            await foreach (var cue in session.TranscribeAsync(window.Samples, cancellationToken).ConfigureAwait(false))
            {
                if (!TryMap(cue, window.Start, window.End, out var mapped) ||
                    mapped.End <= window.FirstNewSample || window.Version != live.Version)
                    continue;

                now = Interlocked.Read(ref position);
                if (now != NoTs && (live.Buffered ? now >= mapped.End : now - mapped.End > LiveLateLimit))
                    continue;
                if (!live.Buffered && now >= mapped.End)
                    mapped = mapped with { Start = now, End = now + TimeSpan.TicksPerMillisecond * 1500 };
                if (!live.Buffered && cues.Count > 0 && cues[^1].End > mapped.Start)
                    mapped = mapped with { Start = cues[^1].End, End = Math.Max(mapped.End, cues[^1].End + TimeSpan.TicksPerSecond) };
                cues.Add(mapped);
            }
            if (window.Version != live.Version)
                continue;

            var previous = Volatile.Read(ref liveCues);
            now = Interlocked.Read(ref position);
            long keepAfter = Math.Max(now, window.Start - LiveLateLimit) - LiveLateLimit;
            var retained = previous.Version == window.Version && previous.Continuity == window.Continuity
                ? previous.Cues.Where(cue => cue.End >= keepAfter) : [];
            Volatile.Write(ref liveCues, new(window.Version, window.Continuity, window.End, MergeCues(retained.Concat(cues)).ToArray()));
            if (cues.Count > 0)
                changed(this);
        }
    }

    static bool TryMap(TranscriptionCue cue, long start, long end, out TranscriptionCue result)
    {
        var text = cue.Text?.Trim();
        long max = end - start;
        result = new(start + Math.Clamp(cue.Start, 0, max), start + Math.Clamp(cue.End, 0, max), text);
        return !string.IsNullOrEmpty(text) && result.End > result.Start;
    }

    static IEnumerable<TranscriptionCue> MergeCues(IEnumerable<TranscriptionCue> cues)
    {
        TranscriptionCue? previous = null;
        foreach (var cue in cues.OrderBy(cue => cue.Start))
        {
            if (previous is { } prior)
            {
                if (prior.End >= cue.Start && string.Equals(prior.Text, cue.Text, StringComparison.OrdinalIgnoreCase))
                {
                    previous = prior with { End = Math.Max(prior.End, cue.End) };
                    continue;
                }

                if (cue.Start > prior.Start)
                    yield return prior with { End = Math.Min(prior.End, cue.Start) };
            }
            previous = cue;
        }
        if (previous.HasValue)
            yield return previous.Value;
    }

    async Task WriteExportAsync(ExportJob job)
    {
        string temporary = null;
        Exception error = null;
        bool committed = false;
        try
        {
            job.Token.ThrowIfCancellationRequested();
            var cues = MergeCues(cache.Values.SelectMany(cues => cues)).ToArray();
            if (cues.Length == 0)
                throw new IOException("No speech was transcribed.");

            temporary = job.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
            {
                int index = 0;
                foreach (var cue in cues)
                {
                    job.Token.ThrowIfCancellationRequested();
                    var text = cue.Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    await writer.WriteAsync($"{++index}\r\n{SrtTime(cue.Start)} --> {SrtTime(cue.End)}\r\n{string.Join("\r\n", text)}\r\n\r\n")
                        .ConfigureAwait(false);
                }
            }

            job.Token.ThrowIfCancellationRequested();
            File.Move(temporary, job.Path, true);
            committed = true;
            temporary = null;
        }
        catch (OperationCanceledException) when (job.Token.IsCancellationRequested) { }
        catch (Exception ex) { error = ex; }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            CompleteExport(job, error, committed);
        }
    }

    static string SrtTime(long ticks)
    {
        var time = TimeSpan.FromTicks(ticks);
        return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");
    }

    void CompleteExport(ExportJob job, Exception error = null, bool committed = false)
    {
        if (job == null)
            return;
        lock (exportLock)
        {
            if (!ReferenceEquals(export, job))
                return;
            export = null;
            if (error != null)
                job.Completion.TrySetException(error);
            else if (!committed && job.Token.IsCancellationRequested)
                job.Completion.TrySetCanceled(job.Token);
            else
                job.Completion.TrySetResult();
            job.Dispose();
        }
    }

    sealed class ExportJob : IDisposable
    {
        readonly CancellationTokenSource cancellation;
        readonly CancellationTokenRegistration registration;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly string Path;
        internal readonly IProgress<double> Progress;
        internal long Block;
        internal CancellationToken Token => cancellation.Token;

        internal ExportJob(string path, IProgress<double> progress, CancellationToken lifetime, CancellationToken token, Action wake)
        {
            Path = path;
            Progress = progress;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
            registration = cancellation.Token.Register(wake);
        }

        internal void Cancel() => cancellation.Cancel();
        public void Dispose()
        {
            registration.Dispose();
            cancellation.Dispose();
        }
    }
}
