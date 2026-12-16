using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Dark chrome for every window: a dark title bar, and (unless the window sets its own) the theme's background,
/// text colour and font. <see cref="Register"/> hooks it into all windows, including the ones built in code.
/// </summary>
public static class WindowTheme
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Marks windows already themed, so resizes don't redo it.</summary>
    private static readonly DependencyProperty AppliedProperty =
        DependencyProperty.RegisterAttached("Applied", typeof(bool), typeof(WindowTheme), new PropertyMetadata(false));

    /// <summary>Themes every window of the app as soon as it has a handle. Call once at startup.</summary>
    public static void Register()
    {
        // Window has no routed "source initialized" event: SizeChanged comes with the first layout (before the window
        // is first painted, as a rule) and Loaded right after, so between them every window is caught early.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, _) => Apply(s)));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Apply(s)));
    }

    private static void Apply(object sender)
    {
        if (sender is not Window window || (bool)window.GetValue(AppliedProperty)) return;
        if (new WindowInteropHelper(window).Handle == IntPtr.Zero) return;
        window.SetValue(AppliedProperty, true);
        UseDarkTitleBar(window);
        UseThemeDefaults(window);
    }

    /// <summary>A dark title bar the colour of the page (Windows 11; dark mode only on Windows 10).</summary>
    public static void UseDarkTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int)); // its number before Windows 10 20H1
        int caption = 0x00161616; // COLORREF of #161616
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
        int text = 0x009A9A9A;
        DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int)); // DWMWA_TEXT_COLOR
    }

    /// <summary>
    /// Gives the window the theme's background, text colour and font where the window itself (its XAML, code or
    /// style) set none. The stock values come from the system colours, so "not set" is told by the value source.
    /// </summary>
    public static void UseThemeDefaults(Window window)
    {
        if (NotSet(window, Control.BackgroundProperty)) window.SetResourceReference(Control.BackgroundProperty, "WindowBrush");
        if (NotSet(window, Control.ForegroundProperty)) window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        if (NotSet(window, Control.FontFamilyProperty)) window.SetResourceReference(Control.FontFamilyProperty, "BodyFont");
        if (NotSet(window, Control.FontSizeProperty)) window.FontSize = 13;
        if (NotSet(window, FrameworkElement.UseLayoutRoundingProperty)) window.UseLayoutRounding = true;
        if (NotSet(window, TextOptions.TextFormattingModeProperty)) TextOptions.SetTextFormattingMode(window, TextFormattingMode.Ideal);
    }

    private static bool NotSet(DependencyObject element, DependencyProperty property) =>
        DependencyPropertyHelper.GetValueSource(element, property).BaseValueSource <= BaseValueSource.DefaultStyleTrigger;

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, int flags);

    /// <summary>
    /// Moves the window fully onto the monitor it's mostly on (or the nearest one), shrinking it if it's
    /// bigger than that monitor's work area. A remembered position can be off screen after the monitors
    /// change, or with only the title bar showing at a screen edge.
    /// </summary>
    public static void KeepOnScreen(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || window.WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var r)) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromRect(ref r, 2 /* MONITOR_DEFAULTTONEAREST */), ref info)) return;
        var area = info.Work;
        var (width, height) = (Math.Min(r.Right - r.Left, area.Right - area.Left), Math.Min(r.Bottom - r.Top, area.Bottom - area.Top));
        int left = Math.Clamp(r.Left, area.Left, area.Right - width);
        int top = Math.Clamp(r.Top, area.Top, area.Bottom - height);
        if (left == r.Left && top == r.Top && width == r.Right - r.Left && height == r.Bottom - r.Top) return;
        const int SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
        SetWindowPos(hwnd, IntPtr.Zero, left, top, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
        Log.Write($"Moved the window '{window.Title}' onto the screen (it was at {r.Left},{r.Top}).");
    }

    // Helpers for the dialogs built in code.

    /// <summary>Gives the element a style from the theme, e.g. "PrimaryButton" or "CaptionText".</summary>
    internal static T Styled<T>(this T element, string styleKey) where T : FrameworkElement
    {
        element.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return element;
    }

    /// <summary>A row of buttons 8 px apart (right-aligned unless said otherwise).</summary>
    internal static StackPanel ButtonRow(HorizontalAlignment alignment, params FrameworkElement[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = alignment };
        for (int i = 0; i < buttons.Length; i++)
        {
            if (i > 0) buttons[i].Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(buttons[i]);
        }
        return row;
    }

    internal static StackPanel ButtonRow(params FrameworkElement[] buttons) => ButtonRow(HorizontalAlignment.Right, buttons);

    /// <summary>The padding around a dialog's content.</summary>
    internal static readonly Thickness DialogPadding = new(20, 16, 20, 18);
}
