using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Flow.Desktop;

public sealed class DesktopIcon : IValueConverter
{
    const int Capacity = 384;
    static readonly Dictionary<string, ImageSource> cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Queue<string> order = new();
    static readonly object cacheGate = new();
    static readonly ConcurrentDictionary<string, Lazy<Task<ImageSource>>> loading = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim slots = new(3, 3);
    static readonly ImageSource fallback = CreateFallback();

    public static readonly DependencyProperty ExecutableProperty = DependencyProperty.RegisterAttached(
        "Executable", typeof(string), typeof(DesktopIcon), new PropertyMetadata(null, OnExecutableChanged));

    public static string? GetExecutable(DependencyObject target) => (string?)target.GetValue(ExecutableProperty);
    public static void SetExecutable(DependencyObject target, string? value) => target.SetValue(ExecutableProperty, value);

    // An Image in a virtualized list should use the attached property so disk
    // reads never block the UI and a recycled row never gets its old icon back.
    static async void OnExecutableChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Image image) return;
        string? supplied = args.NewValue as string;
        string? path = Normalize(supplied);
        ImageSource? ready = path == null ? fallback : Cached(path);
        image.SetCurrentValue(Image.SourceProperty, ready ?? fallback);
        if (path == null || ready != null) return;
        var pending = loading.GetOrAdd(path, key => new Lazy<Task<ImageSource>>(() => LoadAsync(key)));
        var icon = await pending.Value.ConfigureAwait(false);
        if (image.Dispatcher.HasShutdownStarted) return;
        _ = image.Dispatcher.InvokeAsync(() =>
        {
            if (string.Equals(GetExecutable(image), supplied, StringComparison.OrdinalIgnoreCase))
                image.SetCurrentValue(Image.SourceProperty, icon);
        });
    }

    static async Task<ImageSource> LoadAsync(string path)
    {
        await slots.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => Resolve(path)).ConfigureAwait(false); }
        finally { slots.Release(); loading.TryRemove(path, out _); }
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string input && Normalize(input) is string path ? Resolve(path) : fallback;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;

    static string? Normalize(string? path)
    {
        // Never resolve a remote executable merely to paint a process row.
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    static ImageSource? Cached(string path)
    {
        lock (cacheGate) return cache.GetValueOrDefault(path);
    }

    static ImageSource Resolve(string path)
    {
        if (Cached(path) is { } remembered) return remembered;
        ImageSource icon = fallback;
        nint handle = 0;
        try
        {
            string? root = Path.GetPathRoot(path);
            if (root != null && GetDriveTypeW(root) is 3 or 6 && ExtractIconExW(path, 0, out handle, 0, 1) == 1 && handle != 0)
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                icon = bitmap;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException
            or ExternalException or NotSupportedException or UnauthorizedAccessException) { }
        finally { if (handle != 0) DestroyIcon(handle); }
        lock (cacheGate)
        {
            if (cache.TryAdd(path, icon))
            {
                order.Enqueue(path);
                if (order.Count > Capacity) cache.Remove(order.Dequeue());
            }
            return cache[path];
        }
    }

    static ImageSource CreateFallback()
    {
        var surface = new SolidColorBrush(Color.FromRgb(0x32, 0x36, 0x3e));
        var line = new SolidColorBrush(Color.FromRgb(0xae, 0xbb, 0xca));
        var accent = new SolidColorBrush(Color.FromRgb(0x93, 0xba, 0xee));
        var drawing = new DrawingGroup();
        using (var g = drawing.Open())
        {
            g.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
            g.DrawRoundedRectangle(surface, new Pen(line, 1.4), new Rect(3, 5, 26, 22), 4, 4);
            g.DrawLine(new Pen(line, 1.2), new Point(3.8, 12), new Point(28.2, 12));
            g.DrawEllipse(accent, null, new Point(8, 8.6), 1.2, 1.2);
            g.DrawRoundedRectangle(accent, null, new Rect(7, 16, 5, 6), 1, 1);
            g.DrawLine(new Pen(line, 1.4), new Point(15, 17.5), new Point(24, 17.5));
            g.DrawLine(new Pen(line, 1.4), new Point(15, 21), new Point(21, 21));
        }
        var result = new DrawingImage(drawing);
        result.Freeze();
        return result;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint ExtractIconExW(string file, int index, out nint largeIcon, nint smallIcon, uint count);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool DestroyIcon(nint icon);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint GetDriveTypeW(string driveRoot);
}
