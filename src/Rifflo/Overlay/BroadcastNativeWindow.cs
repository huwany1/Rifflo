using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rifflo.Overlay;

internal sealed class BroadcastNativeWindow : IDisposable
{
    private const uint Popup = 0x80000000;
    private const uint NoActivateStyle = 0x08000000;
    private const uint TransparentStyle = 0x00000020;
    private const uint Layered = 0x00080000;
    private const uint BaseStyle = NoActivateStyle | TransparentStyle;
    private const int ExtendedStyle = -20;
    private const int Paint = 0x000F;
    private const int Close = 0x0010;
    private const int EraseBackground = 0x0014;
    private const int WindowPositionChanging = 0x0046;
    private const int DpiChanged = 0x02E0;
    private const int PrintClient = 0x0318;
    private const uint KeepSize = 0x0001;
    private const uint KeepPosition = 0x0002;
    private const uint KeepOrder = 0x0004;
    private const uint DoNotActivate = 0x0010;
    private const uint FrameChanged = 0x0020;
    private const uint ShowWindowFlag = 0x0040;
    private const uint UsePerPixelAlpha = 0x00000002;
    private const uint UseConstantAlpha = 0x00000002;
    private const uint InvalidateClient = 0x0001;
    // A nonzero alpha keeps composited window capture usable while changing desktop channels by at most one step.
    internal const byte DesktopOpacity = 1;
    private const int Width = BroadcastWindow.Width;
    private const int Height = BroadcastWindow.Height;
    private const uint SourceCopy = 0x00CC0020;
    private static readonly nint Bottom = 1;
    private static readonly WindowProc Callback = WindowMessage;
    private static readonly ConcurrentDictionary<nint, BroadcastNativeWindow> Windows = new();
    private static readonly nint Module = GetModuleHandle(null);
    private static readonly object WindowClassLock = new();
    private static ushort _windowClass;
    private nint _dc;
    private nint _bitmap;
    private nint _previousBitmap;
    private bool _presentationConfigured;
    private bool _transparent;

    internal BroadcastNativeWindow()
    {
        try
        {
            _dc = CheckHandle(CreateCompatibleDC(0));
            var bitmapInfo = new BitmapInfo
            {
                HeaderSize = 40,
                Width = Width,
                Height = -Height,
                Planes = 1,
                BitsPerPixel = 32
            };
            _bitmap = CheckHandle(CreateDIBSection(0, ref bitmapInfo, 0, out var pixels, 0, 0));
            _previousBitmap = CheckHandle(SelectObject(_dc, _bitmap));
            Pixels = pixels;
            var origin = GetOrigin();
            Handle = CheckHandle(CreateWindowEx(BaseStyle, GetWindowClass(), BroadcastWindow.Title, Popup,
                origin.X, origin.Y, Width, Height, 0, 0, Module, 0));
            Windows.TryAdd(Handle, this);
            AvoidRoundedCorners(Handle);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal nint Handle { get; private set; }
    internal nint Pixels { get; }

    internal void Present(bool transparent)
    {
        if (!_presentationConfigured || _transparent != transparent)
        {
            _transparent = transparent;
            // Windows requires a fresh layered state when changing between constant and per-pixel alpha.
            if (_presentationConfigured && SetWindowLongPtr(Handle, ExtendedStyle, (nint)BaseStyle) == 0)
                throw new Win32Exception();
            if (SetWindowLongPtr(Handle, ExtendedStyle, (nint)(BaseStyle | Layered)) == 0 ||
                !SetWindowPos(Handle, 0, 0, 0, 0, 0, KeepSize | KeepPosition | KeepOrder | DoNotActivate | FrameChanged))
                throw new Win32Exception();
            if (!transparent && !SetLayeredWindowAttributes(Handle, 0, DesktopOpacity, UseConstantAlpha))
                throw new Win32Exception();
            _presentationConfigured = true;
        }

        if (transparent)
        {
            var size = new DesktopWindow.Point(Width, Height);
            var origin = new DesktopWindow.Point();
            var blend = new BlendFunction { ConstantAlpha = DesktopOpacity, AlphaFormat = 1 };
            if (!UpdateLayeredWindow(Handle, 0, 0, ref size, _dc, ref origin, 0, ref blend, UsePerPixelAlpha))
                throw new Win32Exception();
        }
        else if (!RedrawWindow(Handle, 0, 0, InvalidateClient))
        {
            throw new Win32Exception();
        }
    }

    internal void Show()
    {
        var origin = GetOrigin();
        if (!SetWindowPos(Handle, Bottom, origin.X, origin.Y, 0, 0, KeepSize | DoNotActivate | ShowWindowFlag))
            throw new Win32Exception();
    }

    public void Dispose()
    {
        if (Handle != 0)
        {
            Windows.TryRemove(Handle, out _);
            DestroyWindow(Handle);
            Handle = 0;
        }
        if (_previousBitmap != 0)
            SelectObject(_dc, _previousBitmap);
        if (_bitmap != 0)
            DeleteObject(_bitmap);
        if (_dc != 0)
            DeleteDC(_dc);
        _previousBitmap = _bitmap = _dc = 0;
    }

    private static DesktopWindow.Point GetOrigin()
    {
        if (DesktopWindow.FindDisplayBoundsForFrame(Width, Height) is { } display)
            return ResolveDisplayOrigin(display, Width, Height);

        return ResolveParkingOrigin(DesktopWindow.FindVirtualDisplayBounds(), Width);
    }

    internal static DesktopWindow.Point ResolveDisplayOrigin(DesktopWindow.Rect display, int width, int height)
    {
        const int inset = 8;
        return new DesktopWindow.Point(display.Left + Math.Min(inset, display.Width - width),
            display.Top + Math.Min(inset, display.Height - height));
    }

    internal static DesktopWindow.Point ResolveParkingOrigin(DesktopWindow.Rect? displays, int width)
    {
        const int gap = 8;
        if (displays is not { } desktop)
            // Display discovery may briefly be unavailable during disconnect and reconfiguration.
            return new DesktopWindow.Point(-30000, -30000);

        // Use physical coordinates at the outer edge of the entire virtual desktop.
        return desktop.Right <= int.MaxValue - width - gap
            ? new DesktopWindow.Point(desktop.Right + gap, desktop.Top)
            : new DesktopWindow.Point(desktop.Left - width - gap, desktop.Top);
    }

    private void KeepParked(nint change)
    {
        var position = Marshal.PtrToStructure<WindowPosition>(change);
        if ((position.Flags & KeepPosition) != 0 && (position.Flags & KeepSize) != 0)
            return;

        if ((position.Flags & KeepPosition) == 0)
        {
            var origin = GetOrigin();
            position.X = origin.X;
            position.Y = origin.Y;
        }
        if ((position.Flags & KeepSize) == 0)
        {
            position.Width = Width;
            position.Height = Height;
        }
        Marshal.StructureToPtr(position, change, false);
    }

    private static void AvoidRoundedCorners(nint window)
    {
        const int cornerPreference = 33;
        const int doNotRound = 1;
        DwmSetWindowAttribute(window, cornerPreference, doNotRound, sizeof(int));
    }

    private static nint CheckHandle(nint handle) =>
        handle != 0 && handle != -1 ? handle : throw new Win32Exception();

    private static ushort GetWindowClass()
    {
        lock (WindowClassLock)
        {
            if (_windowClass == 0)
                _windowClass = RegisterWindowClass();

            return _windowClass;
        }
    }

    private static ushort RegisterWindowClass()
    {
        var definition = new WindowClassInfo
        {
            Size = (uint)Marshal.SizeOf<WindowClassInfo>(),
            Procedure = Marshal.GetFunctionPointerForDelegate(Callback),
            Instance = Module,
            Name = BroadcastWindow.WindowClass
        };
        var atom = RegisterClassEx(ref definition);
        return atom != 0 ? atom : throw new Win32Exception();
    }

    private static nint WindowMessage(nint window, int message, nint wParam, nint lParam)
    {
        if (!Windows.TryGetValue(window, out var instance))
            return DefWindowProc(window, message, wParam, lParam);

        switch (message)
        {
            case DesktopWindow.MouseActivate:
                return DesktopWindow.NoActivate;
            case DesktopWindow.HitTest:
                return DesktopWindow.HitTransparent;
            case Close:
                // The broadcast setting owns this capture window's lifetime through Dispose.
                return 0;
            case EraseBackground:
                return 1;
            case Paint:
                var target = BeginPaint(window, out var paint);
                if (!instance._transparent)
                    instance.Draw(target);
                EndPaint(window, ref paint);
                return 0;
            case PrintClient:
                instance.Draw(wParam);
                return 0;
            case WindowPositionChanging:
                instance.KeepParked(lParam);
                return 0;
            case DesktopWindow.DisplayChange:
            case DesktopWindow.SettingChange:
            case DpiChanged:
                var origin = GetOrigin();
                if (!DesktopWindow.GetWindowRect(window, out var rect) || rect.Left != origin.X || rect.Top != origin.Y)
                    DesktopWindow.Move(window, origin.X, origin.Y);
                return 0;
            default:
                return DefWindowProc(window, message, wParam, lParam);
        }
    }

    // The source DC owns a DIB section populated by the WPF surface. No desktop DC is read.
    private void Draw(nint target) => BitBlt(target, 0, 0, Width, Height, _dc, 0, 0, SourceCopy);

    private delegate nint WindowProc(nint window, int message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window;
        public nint InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassInfo
    {
        public uint Size;
        public uint Style;
        public nint Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string Name;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint HeaderSize;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitsPerPixel;
        public uint Compression;
        public uint ImageSize;
        public int PixelsPerMeterX;
        public int PixelsPerMeterY;
        public uint ColorsUsed;
        public uint ImportantColors;
        public uint ColorTableEntry;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte Operation;
        public byte Flags;
        public byte ConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential, Size = 72)]
    private struct PaintInfo
    {
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClassInfo definition);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, nint classAtom, string title, uint style,
        int x, int y, int width, int height, nint owner, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern nint DefWindowProc(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RedrawWindow(nint window, nint rect, nint region, uint flags);
    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint window, out PaintInfo paint);
    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint window, ref PaintInfo paint);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint window, nint target, nint targetPosition,
        ref DesktopWindow.Point size, nint source, ref DesktopWindow.Point sourcePosition,
        uint key, ref BlendFunction blend, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint colorUsage, out nint pixels,
        nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
}
