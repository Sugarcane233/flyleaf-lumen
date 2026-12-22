using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace Flyleaf.Controls.WPF;

/// <summary>
/// Simplified-Chinese presentation layer for the upstream FlyleafME controls.
/// Translation happens at the WPF boundary: configuration keys, codecs, paths,
/// subtitle text and stored option values are never rewritten.
/// Set LUMEN_UI_LANG=en to keep the original interface.
/// </summary>
public static class FlyleafChinese
{
    static readonly Dictionary<string, string> Map = Load();
    static readonly ConditionalWeakTable<DependencyObject, Watched> Watchers = new();
    static int installed;
    static DispatcherTimer? sweepTimer;
    static readonly Regex Timing = new(@"^(\d+(?:\.\d+)?) ms$", RegexOptions.Compiled);

    sealed class Watched
    {
        public bool Applying;
        public readonly List<Action> Changed = [];
    }

    static Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FlyleafME.Localization.zh-CN.txt");
        if (stream == null) return map;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int split = line.IndexOf('=');
            if (split > 0) map[line[..split]] = line[(split + 1)..];
        }
        return map;
    }

    public static void Install()
    {
        if (Interlocked.Exchange(ref installed, 1) != 0) return;
        if (string.Equals(Environment.GetEnvironmentVariable("LUMEN_UI_LANG"), "en", StringComparison.OrdinalIgnoreCase)) return;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => { if (sender is DependencyObject node) Watch(node); }), true);
        sweepTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(140) };
        sweepTimer.Tick += (_, _) => Sweep();
        sweepTimer.Start();
    }

    public static string T(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (Map.TryGetValue(text, out var translated)) return translated;
        foreach (string suffix in new[] { "  ▾", " ▾" })
            if (text.EndsWith(suffix, StringComparison.Ordinal) && Map.TryGetValue(text[..^suffix.Length], out var baseTranslation))
                return baseTranslation + suffix;
        return Timing.Replace(text, "$1 毫秒");
    }

    static void Watch(DependencyObject node)
    {
        if (node is not FrameworkElement)
        {
            if (node is MenuItem or HeaderedContentControl or HeaderedItemsControl or ContentControl) { /* handled below */ }
            else return;
        }
        var state = Watchers.GetOrCreateValue(node);
        if (state.Changed.Count > 0) { Apply(node, state); return; }
        void Register(DependencyProperty property, Type owner, Func<DependencyObject, string?> read, Action<DependencyObject, string> write)
        {
            if (property == null) return;
            state.Changed.Add(() =>
            {
                if (state.Applying) return;
                var value = read(node);
                if (value == null) return;
                var output = T(value);
                if (ReferenceEquals(output, value) || output == value) return;
                state.Applying = true;
                try { write(node, output); } finally { state.Applying = false; }
            });
            var descriptor = DependencyPropertyDescriptor.FromProperty(property, owner);
            descriptor?.AddValueChanged(node, (_, _) => { if (!state.Applying) state.Changed[^1](); });
        }

        if (node is TextBlock)
        {
            Register(TextBlock.TextProperty, typeof(TextBlock), d => ((TextBlock)d).Text, (d, v) => ((TextBlock)d).Text = v);
        }
        else if (node is MenuItem menu)
        {
            Register(HeaderedItemsControl.HeaderProperty, typeof(MenuItem), d => (d as MenuItem)?.Header as string, (d, v) => ((MenuItem)d).Header = v);
        }
        else if (node is HeaderedContentControl headed)
        {
            Register(HeaderedContentControl.HeaderProperty, typeof(HeaderedContentControl), d => (d as HeaderedContentControl)?.Header as string, (d, v) => ((HeaderedContentControl)d).Header = v);
            Register(ContentControl.ContentProperty, typeof(ContentControl), d => (d as ContentControl)?.Content as string, (d, v) => ((ContentControl)d).Content = v);
        }
        else if (node is HeaderedItemsControl items)
        {
            Register(HeaderedItemsControl.HeaderProperty, typeof(HeaderedItemsControl), d => (d as HeaderedItemsControl)?.Header as string, (d, v) => ((HeaderedItemsControl)d).Header = v);
        }
        else if (node is ContentControl control && node is not Window)
        {
            Register(ContentControl.ContentProperty, typeof(ContentControl), d => (d as ContentControl)?.Content as string, (d, v) => ((ContentControl)d).Content = v);
        }

        var tip = node is FrameworkElement element ? element.ToolTip : null;
        if (tip is string)
        {
            var translated = T((string)tip);
            if (translated != (string)tip) { node.SetValue(FrameworkElement.ToolTipProperty, translated); }
        }
        foreach (var changed in state.Changed) changed();
    }

    static void Apply(DependencyObject node, Watched state) { if (!state.Applying) foreach (var changed in state.Changed) changed(); }

    // This fork targets Simplified Chinese. A lightweight visual-tree pass is
    // deliberately used as well as Loaded: Flyleaf creates several panel and
    // popup templates after construction, and dynamic captions replace Text
    // without a property-change hook reaching dependency descriptors.
    static void Sweep()
    {
        try
        {
            var roots = new HashSet<DependencyObject>();
            foreach (Window window in Application.Current.Windows) roots.Add(window);
            foreach (PresentationSource source in PresentationSource.CurrentSources)
                if (source.RootVisual is DependencyObject root) roots.Add(root);
            foreach (var root in roots) TranslateTree(root);
        }
        catch { /* a window closing during enumeration must not interrupt playback */ }
    }

    static void TranslateTree(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            TranslateOne(node);
            int count = 0;
            try { count = VisualTreeHelper.GetChildrenCount(node); } catch { }
            for (int i = count - 1; i >= 0; i--)
            {
                try { pending.Push(VisualTreeHelper.GetChild(node, i)); } catch { }
            }
        }
    }

    static void TranslateOne(DependencyObject node)
    {
        if (node is TextBlock block)
        {
            string value = block.Text;
            if (!string.IsNullOrEmpty(value))
            {
                string translated = T(value).TrimEnd();
                if (translated != value) block.Text = translated;
            }
        }
        else if (node is MenuItem item)
        {
            if (item.Header is string header && T(header) is var translated && translated != header) item.Header = translated;
        }
        else if (node is HeaderedContentControl headed)
        {
            if (headed.Header is string header && T(header) is var translated && translated != header) headed.Header = translated;
            if (headed.Content is string content && T(content) is var translatedContent && translatedContent != content) headed.Content = translatedContent;
        }
        else if (node is ContentControl control && node is not Window)
        {
            if (control.Content is string content && T(content) is var translated && translated != content) control.Content = translated;
        }
        if (node is FrameworkElement element && element.ToolTip is string tip && T(tip) is var translatedTip && translatedTip != tip)
            element.ToolTip = translatedTip;
    }
}
