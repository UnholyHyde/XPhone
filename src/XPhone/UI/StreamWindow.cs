using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XPhone.Core;
using XPhone.Scrcpy;
using XPhone.Settings;

namespace XPhone.UI;

internal sealed class StreamWindow : Window
{
    private readonly ScrcpySession _session;
    private readonly Grid _layout = new() { ClipToBounds = true };
    private readonly VideoHost _video;
    private readonly DispatcherTimer _layoutTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private FrameworkElement? _backgroundMedia;

    private bool _keepAspect = true, _lockSize;
    private bool _sizing;
    private const double MaxCrop = 1.08;
    private IntPtr _hwnd;

    internal bool Attached => _video.Attached;
    internal event Action? BackgroundFailed;

    internal StreamWindow(ScrcpySession session, PhoneProfile profile, Win32.RECT bounds)
    {
        _session = session;
        Title = session.Title;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = profile.Borderless ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        Topmost = profile.AlwaysOnTop;
        MinWidth = 160;
        MinHeight = 120;
        Background = new SolidColorBrush(Color.FromRgb(34, 34, 34));
        _video = new VideoHost(session.Window)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 1,
            Height = 1,
        };
        _layout.Children.Add(_video);
        Content = _layout;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _hwnd = hwnd;
            Win32.DarkTitleBar(hwnd);
            Win32.RestoreWindowRect(hwnd, bounds);
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        };
        _layout.SizeChanged += (_, _) => FitVideo();
        _layoutTimer.Tick += (_, _) => { FitVideo(); SnapToVideo(); };
        Loaded += (_, _) =>
        {
            FitVideo();
            _layoutTimer.Start();
        };
        Closed += (_, _) =>
        {
            _layoutTimer.Stop();
            SetBackdrop(null);
            _video.Dispose();
        };
    }

    /// <summary>
    /// keepAspect — окно всегда в пропорциях картинки (без полос фона);
    /// lockSize — растянуть руками нельзя (с пропорциями высота всё равно подгоняется под картинку).
    /// </summary>
    internal void SetWindowMode(bool keepAspect, bool lockSize)
    {
        _keepAspect = keepAspect;
        _lockSize = lockSize;
        ResizeMode = lockSize ? ResizeMode.CanMinimize : ResizeMode.CanResize;
        SnapToVideo();
    }

    /// <summary>Подогнать высоту окна под пропорции картинки (после подключения, поворота, смены кодека).</summary>
    private void SnapToVideo()
    {
        double aspect = _session.VideoAspect;
        // Проверяем постоянно (а не только при смене картинки): после разворота окна, «прилипания»
        // к краю экрана и т. п. пропорции тоже сбиваются. Пока окно тянут мышью — не мешаем.
        if (!_keepAspect || aspect <= 0 || _hwnd == IntPtr.Zero || _sizing) return;
        if (WindowState != WindowState.Normal || Win32.IsMaximized(_hwnd) ||
            !Win32.FrameExtra(_hwnd, out var dx, out var dy) || !Win32.GetWindowRect(_hwnd, out var r)) return;
        int cw = r.Width - dx;
        int ch = (int)Math.Round(cw / aspect);
        if (Win32.WorkArea(_hwnd) is { } work && ch + dy > work.Height)
        {
            ch = work.Height - dy;
            cw = (int)Math.Round(ch * aspect);
        }
        if (Math.Abs(cw + dx - r.Width) <= 1 && Math.Abs(ch + dy - r.Height) <= 1) return;
        Win32.ResizeWindow(_hwnd, cw + dx, ch + dy);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SIZING = 0x0214, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        if (msg == WM_ENTERSIZEMOVE) _sizing = true;
        else if (msg == WM_EXITSIZEMOVE) { _sizing = false; SnapToVideo(); }
        if (msg != WM_SIZING || !_keepAspect || _lockSize) return IntPtr.Zero;
        double aspect = _session.VideoAspect;
        if (aspect <= 0 || !Win32.FrameExtra(hwnd, out var dx, out var dy)) return IntPtr.Zero;
        var r = Marshal.PtrToStructure<Win32.RECT>(lParam);
        int edge = wParam.ToInt32();
        if (edge is 3 or 6) // тянут за верх/низ — ширина следует за высотой
        {
            int cw = (int)Math.Round((r.Height - dy) * aspect);
            r.Right = r.Left + cw + dx;
        }
        else // за бока и углы — высота следует за шириной
        {
            int ch = (int)Math.Round((r.Width - dx) / aspect);
            if (edge is 4 or 5) r.Top = r.Bottom - ch - dy;
            else r.Bottom = r.Top + ch + dy;
        }
        Marshal.StructureToPtr(r, lParam, false);
        handled = true;
        return (IntPtr)1;
    }

    private void FitVideo()
    {
        double width = _layout.ActualWidth;
        double height = _layout.ActualHeight;
        double aspect = _session.VideoAspect;
        if (width <= 0 || height <= 0) return;
        double cover = 0;
        if (aspect > 0)
        {
            double fitW = Math.Min(width, height * aspect), fitH = Math.Min(height, width / aspect);
            double coverW = Math.Max(width, height * aspect), coverH = Math.Max(height, width / aspect);
            // Небольшая разница в пропорциях окна и картинки — заполняем окно целиком, чуть обрезая
            // края (до 8%), вместо серых полос. Сильно другая форма окна — показываем картинку целиком.
            // Обрезку делаем внутри окна-хозяина: окно картинки чуть больше и сдвинуто, края скрыты.
            if (coverW / fitW <= MaxCrop && coverH / fitH <= MaxCrop) cover = aspect;
            else { width = fitW; height = fitH; }
        }
        if (_video.Width != width) _video.Width = width;
        if (_video.Height != height) _video.Height = height;
        _video.Fit(cover);
    }

    internal void SetBackdrop(string? path)
    {
        if (_backgroundMedia is MediaElement oldVideo) oldVideo.Close();
        if (_backgroundMedia is GifBackdrop oldGif) oldGif.Dispose();
        if (_backgroundMedia != null) _layout.Children.Remove(_backgroundMedia);
        _backgroundMedia = null;
        if (path == null) return;
        try
        {
            var uri = new Uri(path, UriKind.Absolute);
            if (!uri.IsFile || uri.IsUnc || !File.Exists(path)) throw new IOException();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".mp4":
                    var video = new MediaElement
                    {
                        LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                        Source = uri, IsMuted = true, Stretch = Stretch.UniformToFill,
                    };
                    video.MediaEnded += (_, _) => { video.Position = TimeSpan.Zero; video.Play(); };
                    video.MediaFailed += (_, _) =>
                    {
                        if (_backgroundMedia != video) return;
                        SetBackdrop(null);
                        BackgroundFailed?.Invoke();
                    };
                    video.Loaded += (_, _) => video.Play();
                    _backgroundMedia = video;
                    break;
                case ".gif":
                    _backgroundMedia = new GifBackdrop(path);
                    break;
                default:
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = uri;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    _backgroundMedia = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
                    break;
            }
            _backgroundMedia.IsHitTestVisible = false;
            _layout.Children.Insert(0, _backgroundMedia);
        }
        catch (Exception)
        {
            SetBackdrop(null);
            BackgroundFailed?.Invoke();
        }
    }

    private sealed class VideoHost(IntPtr video) : HwndHost
    {
        private IntPtr _host;
        internal bool Attached { get; private set; }

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            _host = Win32.CreateVideoHost(parent.Handle);
            if (_host == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            Attached = Win32.AttachVideo(video, _host);
            return new HandleRef(this, _host);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Win32.DestroyWindow(hwnd.Handle);
            _host = IntPtr.Zero;
        }

        /// <param name="coverAspect">0 — картинка во всё окно-хозяин; иначе — заполнить его с обрезкой краёв.</param>
        internal void Fit(double coverAspect = 0)
        {
            if (Attached && _host != IntPtr.Zero) Win32.FitVideoHost(_host, video, coverAspect);
        }
    }
}
