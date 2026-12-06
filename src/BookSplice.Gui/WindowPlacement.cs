using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace BookSplice.Gui;

internal readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
  public int Right => Left + Width;
  public int Bottom => Top + Height;
}

internal static class WindowPlacement
{
  private static bool _registered;

  // Keeps the window inside the work area, but never smaller than its minimum. When the minimum is larger than the work area, the top left stays reachable.
  public static PixelRect Fit(PixelRect window, PixelRect workArea, int minWidth, int minHeight)
  {
    var width = Math.Min(window.Width, Math.Max(workArea.Width, minWidth));
    var height = Math.Min(window.Height, Math.Max(workArea.Height, minHeight));
    return new PixelRect(Pin(window.Left, width, workArea.Left, workArea.Width), Pin(window.Top, height, workArea.Top, workArea.Height), width, height);
  }

  private static int Pin(int start, int length, int areaStart, int areaLength) =>
    length > areaLength ? areaStart : Math.Clamp(start, areaStart, areaStart + areaLength - length);

  // Windows are placed before Loaded, so the position seen here is the final one, including CenterOwner and CenterScreen.
  public static void RegisterForAllWindows()
  {
    if (_registered) return;
    _registered = true;
    EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, e) =>
    {
      if (ReferenceEquals(sender, e.OriginalSource)) Apply((Window)sender);
    }));
  }

  internal static void Apply(Window window)
  {
    if (window.WindowState != WindowState.Normal) return;
    var handle = new WindowInteropHelper(window).Handle;
    if (handle == 0) return;
    var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
    var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
    if (monitor == 0 || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var bounds)) return;
    var dpi = VisualTreeHelper.GetDpi(window);
    var current = new PixelRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
    var work = new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
    var fitted = Fit(current, work, (int)Math.Ceiling(window.MinWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.MinHeight * dpi.DpiScaleY));
    if (fitted == current) return;
    SetWindowPos(handle, 0, fitted.Left, fitted.Top, fitted.Width, fitted.Height, SwpNoZOrder | SwpNoActivate);
  }

  private const uint MonitorDefaultToNearest = 2;
  private const uint SwpNoZOrder = 0x0004;
  private const uint SwpNoActivate = 0x0010;

  [StructLayout(LayoutKind.Sequential)]
  private struct NativeRect { public int Left, Top, Right, Bottom; }

  [StructLayout(LayoutKind.Sequential)]
  private struct MonitorInfo
  {
    public int Size;
    public NativeRect Monitor;
    public NativeRect Work;
    public uint Flags;
  }

  [DllImport("user32.dll")]
  private static extern nint MonitorFromWindow(nint window, uint flags);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetWindowRect(nint window, out NativeRect rect);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
