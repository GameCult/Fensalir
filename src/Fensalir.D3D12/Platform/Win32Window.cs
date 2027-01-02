using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts.Input;

namespace Fensalir.D3D12.Platform;

public sealed class Win32Window : IDisposable
{
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_ACTIVATE = 0x0006;
    private const uint WM_SETFOCUS = 0x0007;
    private const uint WM_KILLFOCUS = 0x0008;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_ACTIVATEAPP = 0x001C;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_SYSCHAR = 0x0106;
    private const uint WM_IME_STARTCOMPOSITION = 0x010D;
    private const uint WM_IME_ENDCOMPOSITION = 0x010E;
    private const uint WM_IME_COMPOSITION = 0x010F;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_ENTERSIZEMOVE = 0x0231;
    private const uint WM_EXITSIZEMOVE = 0x0232;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const int HTCLIENT = 1;
    private const uint TME_LEAVE = 0x00000002;
    private const uint GCS_COMPSTR = 0x0008;
    private const uint GCS_CURSORPOS = 0x0080;
    private const uint GCS_RESULTSTR = 0x0800;
    private const uint CFS_POINT = 0x0002;
    private const uint CFS_EXCLUDE = 0x0080;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int WA_INACTIVE = 0;
    private const int SIZE_MINIMIZED = 1;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIM_TYPEMOUSE = 0;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x01;
    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_MOUSE = 0x02;
    private const uint PM_REMOVE = 0x0001;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int GWL_STYLE = -16;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOZORDER = 0x0004;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
    private const int SW_SHOW = 5;
    private const uint WM_SETICON = 0x0080;
    private const nuint ICON_SMALL = 0;
    private const nuint ICON_BIG = 1;
    private const uint IMAGE_BITMAP = 0;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_CREATEDIBSECTION = 0x00002000;
    private const uint SRCCOPY = 0x00CC0020;
    private const int ICON_SIZE_LARGE = 32;
    private const int ICON_SIZE_SMALL = 16;
    private const int IDC_ARROW = 32512;
    private const int IDC_IBEAM = 32513;
    private const int IDC_CROSS = 32515;
    private const int IDC_SIZENWSE = 32642;
    private const int IDC_SIZENESW = 32643;
    private const int IDC_SIZEWE = 32644;
    private const int IDC_SIZENS = 32645;
    private const int IDC_SIZEALL = 32646;
    private const int IDC_NO = 32648;
    private const int IDC_HAND = 32649;
    private const int TRANSPARENT = 1;
    private const int FW_THIN = 100;
    private const int FW_REGULAR = 400;
    private const uint FR_PRIVATE = 0x00000010;
    private const uint DEFAULT_CHARSET = 1;
    private const uint OUT_DEFAULT_PRECIS = 0;
    private const uint CLIP_DEFAULT_PRECIS = 0;
    private const uint ANTIALIASED_QUALITY = 4;
    private const uint DEFAULT_PITCH = 0;
    private const uint FF_DONTCARE = 0;
    private const uint DT_CENTER = 0x00000001;
    private const uint DT_VCENTER = 0x00000004;
    private const uint DT_SINGLELINE = 0x00000020;
    private const int LOGPIXELSY = 90;
    private const int VK_RETURN = 0x0D;
    private const int WHEEL_DELTA = 120;

    private static int liveWindowCount;

    private readonly WndProc windowProcedure;
    private readonly string className;
    private readonly IntPtr moduleInstance;
    private readonly InputState input;
    private readonly XInputGamepadPoller gamepadPoller = new();
    private readonly IntPtr[] cursorHandles = new IntPtr[12];
    private readonly HashSet<string> loadedPrivateFonts = new(StringComparer.OrdinalIgnoreCase);
    private readonly IntPtr largeIcon;
    private readonly IntPtr smallIcon;
    private readonly IntPtr splashBitmap;
    private readonly int splashBitmapWidth;
    private readonly int splashBitmapHeight;
    private int destroyCounted;
    private bool isBorderlessFullscreen;
    private RECT savedWindowedRect;
    private bool hasSavedWindowedRect;
    private bool pointerLockRequested;
    private bool isPointerLocked;
    private bool isFocused;
    private bool isMinimized;
    private bool isInSizeMove;
    private bool rawMouseRegistered;
    private bool cursorHidden;
    private bool trackingMouseLeave;
    private int captureCount;
    private char? pendingHighSurrogate;
    private CursorShape cursorShape = CursorShape.Default;
    private float imeCaretX;
    private float imeCaretY;
    private float imeCaretW;
    private float imeCaretH;
    private RECT lastClipRect;
    private bool hasClipRect;
    private bool disposed;

    private Win32Window(
        IntPtr handle,
        string className,
        IntPtr moduleInstance,
        WndProc windowProcedure,
        InputState input,
        int width,
        int height,
        bool isBorderlessFullscreen,
        RECT savedWindowedRect,
        bool hasSavedWindowedRect,
        IntPtr largeIcon,
        IntPtr smallIcon,
        IntPtr splashBitmap,
        int splashBitmapWidth,
        int splashBitmapHeight)
    {
        Handle = handle;
        this.className = className;
        this.moduleInstance = moduleInstance;
        this.windowProcedure = windowProcedure;
        this.input = input;
        this.isBorderlessFullscreen = isBorderlessFullscreen;
        this.savedWindowedRect = savedWindowedRect;
        this.hasSavedWindowedRect = hasSavedWindowedRect;
        this.largeIcon = largeIcon;
        this.smallIcon = smallIcon;
        this.splashBitmap = splashBitmap;
        this.splashBitmapWidth = splashBitmapWidth;
        this.splashBitmapHeight = splashBitmapHeight;
        ClientWidth = width;
        ClientHeight = height;
        Interlocked.Increment(ref liveWindowCount);
    }

    public IntPtr Handle { get; }

    public int ClientWidth { get; private set; }

    public int ClientHeight { get; private set; }

    public bool IsBorderlessFullscreen => isBorderlessFullscreen;

    public bool IsPointerLocked => isPointerLocked;

    public bool IsFocused => isFocused;

    public bool IsMinimized => isMinimized;

    public bool IsClosed { get; private set; }

    public void SetPointerLock(bool requested)
    {
        pointerLockRequested = requested;
        SyncPointerLockState();
    }

    public void SetCursorShape(CursorShape shape)
    {
        cursorShape = shape;
        if (!disposed && Handle != IntPtr.Zero && !isPointerLocked && input.CursorInside)
        {
            SetCursor(ResolveCursorHandle(shape));
        }
    }

    public void SetImeCaretRect(float x, float y, float w, float h)
    {
        imeCaretX = x;
        imeCaretY = y;
        imeCaretW = w;
        imeCaretH = h;
        if (!disposed && Handle != IntPtr.Zero)
        {
            ApplyImeCaretRect();
        }
    }

    public string? GetClipboardText()
    {
        if (disposed || Handle == IntPtr.Zero || !IsClipboardFormatAvailable(CF_UNICODETEXT))
        {
            return null;
        }

        if (!OpenClipboard(Handle))
        {
            return null;
        }

        try
        {
            var handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var locked = GlobalLock(handle);
            if (locked == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(locked);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public unsafe bool SetClipboardText(string text)
    {
        if (text is null || disposed || Handle == IntPtr.Zero)
        {
            return false;
        }

        if (!OpenClipboard(Handle))
        {
            return false;
        }

        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }

            var byteCount = checked((nuint)((text.Length + 1) * sizeof(char)));
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE, byteCount);
            if (hGlobal == IntPtr.Zero)
            {
                return false;
            }

            var locked = GlobalLock(hGlobal);
            if (locked == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }

            try
            {
                fixed (char* src = text)
                {
                    Buffer.MemoryCopy(src, (void*)locked, byteCount, (nuint)(text.Length * sizeof(char)));
                }

                ((char*)locked)[text.Length] = '\0';
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    internal readonly record struct PolledWindowFocusUpdate(
        bool IsFocused,
        bool IsMinimized,
        bool ShouldSyncInputFocus,
        bool ShouldReleasePointerLock);

    internal static bool ShouldEngagePointerLock(bool requested, bool isFocused, bool isMinimized, bool isInSizeMove) =>
        requested && isFocused && !isMinimized && !isInSizeMove;

    internal static PolledWindowFocusUpdate EvaluatePolledWindowFocus(
        bool foregroundFocused,
        bool iconic,
        bool currentFocused,
        bool currentMinimized,
        bool currentPointerLocked,
        bool inputFocused,
        bool inputPointerLocked)
    {
        var nextFocused = foregroundFocused && !iconic;
        if (!nextFocused)
        {
            var needsRelease = currentFocused
                || currentMinimized != iconic
                || currentPointerLocked
                || inputFocused
                || inputPointerLocked;
            return new PolledWindowFocusUpdate(false, iconic, needsRelease, needsRelease);
        }

        var syncInputFocus = !currentFocused || !inputFocused;
        return new PolledWindowFocusUpdate(true, false, syncInputFocus, false);
    }

    internal static bool TryExtractRelativeRawMouseDelta(ushort flags, int lastX, int lastY, out Vector2 delta)
    {
        if ((flags & MOUSE_MOVE_ABSOLUTE) != 0)
        {
            delta = Vector2.Zero;
            return false;
        }

        delta = new Vector2(lastX, lastY);
        return true;
    }

    public static Win32Window Create(
        string title,
        int width,
        int height,
        InputState input,
        string? iconPath = null,
        string? splashBitmapPath = null,
        bool visible = true,
        bool borderlessFullscreen = true)
    {
        TryEnablePerMonitorDpiAwareness();

        var className = $"AquariumEngineWindow-{Guid.NewGuid():N}";
        var instance = GetModuleHandle(null);
        var largeIcon = LoadIconFromPath(iconPath, ICON_SIZE_LARGE);
        var smallIcon = LoadIconFromPath(iconPath, ICON_SIZE_SMALL);
        var splashBitmap = LoadSplashBitmapFromPath(splashBitmapPath, out var splashBitmapWidth, out var splashBitmapHeight);
        var classNamePointer = Marshal.StringToHGlobalUni(className);
        var titlePointer = Marshal.StringToHGlobalUni(title);
        WndProc? windowProcedure = null;
        Win32Window? createdWindow = null;
        var classRegistered = false;
        var handle = IntPtr.Zero;

        try
        {
            windowProcedure = (hwnd, message, wParam, lParam) =>
            {
                switch (message)
                {
                    case WM_CLOSE:
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    case WM_DESTROY:
                        createdWindow?.OnDestroyed();
                        return IntPtr.Zero;
                    case WM_SETFOCUS:
                        createdWindow?.OnFocusChanged(true);
                        break;
                    case WM_KILLFOCUS:
                        createdWindow?.OnFocusChanged(false);
                        break;
                    case WM_ACTIVATE:
                        createdWindow?.OnActivate((int)((long)wParam & 0xFFFF), hwnd);
                        break;
                    case WM_ACTIVATEAPP:
                        if (wParam == IntPtr.Zero)
                        {
                            createdWindow?.OnFocusChanged(false);
                        }
                        else
                        {
                            createdWindow?.SyncPointerLockState();
                        }
                        break;
                    case WM_SIZE:
                        createdWindow?.OnSize((int)((long)wParam & 0xFFFF), lParam);
                        break;
                    case WM_ENTERSIZEMOVE:
                        createdWindow?.OnSizeMoveChanged(true);
                        break;
                    case WM_EXITSIZEMOVE:
                        createdWindow?.OnSizeMoveChanged(false);
                        break;
                    case WM_INPUT:
                        createdWindow?.HandleRawInput(lParam);
                        break;
                    case WM_MOUSEMOVE:
                        if (createdWindow != null)
                        {
                            createdWindow.HandleMouseMove(lParam);
                        }
                        else
                        {
                            input.SetMousePosition(new Vector2(GetSignedLowWord(lParam), GetSignedHighWord(lParam)));
                        }
                        return IntPtr.Zero;
                    case WM_MOUSELEAVE:
                        createdWindow?.HandleMouseLeave();
                        return IntPtr.Zero;
                    case WM_MOUSEWHEEL:
                        input.AddWheelDelta(
                            new Vector2(0.0f, GetSignedHighWord(wParam) / (float)WHEEL_DELTA),
                            isLines: true);
                        return IntPtr.Zero;
                    case WM_MOUSEHWHEEL:
                        input.AddWheelDelta(
                            new Vector2(GetSignedHighWord(wParam) / (float)WHEEL_DELTA, 0.0f),
                            isLines: true);
                        return IntPtr.Zero;
                    case WM_LBUTTONDOWN:
                        createdWindow?.HandleMouseButton(MouseButton.Left, true);
                        return IntPtr.Zero;
                    case WM_LBUTTONUP:
                        createdWindow?.HandleMouseButton(MouseButton.Left, false);
                        return IntPtr.Zero;
                    case WM_MBUTTONDOWN:
                        createdWindow?.HandleMouseButton(MouseButton.Middle, true);
                        return IntPtr.Zero;
                    case WM_MBUTTONUP:
                        createdWindow?.HandleMouseButton(MouseButton.Middle, false);
                        return IntPtr.Zero;
                    case WM_RBUTTONDOWN:
                        createdWindow?.HandleMouseButton(MouseButton.Right, true);
                        return IntPtr.Zero;
                    case WM_RBUTTONUP:
                        createdWindow?.HandleMouseButton(MouseButton.Right, false);
                        return IntPtr.Zero;
                    case WM_XBUTTONDOWN:
                        if (Win32InputMap.ExtractXButton(wParam) is MouseButton xDownButton)
                        {
                            createdWindow?.HandleMouseButton(xDownButton, true);
                        }
                        return new IntPtr(1);
                    case WM_XBUTTONUP:
                        if (Win32InputMap.ExtractXButton(wParam) is MouseButton xUpButton)
                        {
                            createdWindow?.HandleMouseButton(xUpButton, false);
                        }
                        return new IntPtr(1);
                    case WM_CAPTURECHANGED:
                        createdWindow?.OnCaptureChanged();
                        break;
                    case WM_SETCURSOR:
                        if (createdWindow != null && createdWindow.HandleSetCursor(lParam))
                        {
                            return new IntPtr(1);
                        }
                        break;
                    case WM_KEYDOWN:
                        if (Win32InputMap.TryMapVirtualKey(wParam.ToInt32(), lParam.ToInt64(), out var keyDown))
                        {
                            var isRepeat = (lParam.ToInt64() & (1L << 30)) != 0;
                            input.SetKey(keyDown, true, isRepeat);
                        }
                        return IntPtr.Zero;
                    case WM_KEYUP:
                        if (Win32InputMap.TryMapVirtualKey(wParam.ToInt32(), lParam.ToInt64(), out var keyUp))
                        {
                            input.SetKey(keyUp, false);
                        }
                        return IntPtr.Zero;
                    case WM_SYSKEYDOWN:
                        if (Win32InputMap.TryMapVirtualKey(wParam.ToInt32(), lParam.ToInt64(), out var sysKeyDown))
                        {
                            var isRepeat = (lParam.ToInt64() & (1L << 30)) != 0;
                            input.SetKey(sysKeyDown, true, isRepeat);
                        }
                        break;
                    case WM_SYSKEYUP:
                        if (Win32InputMap.TryMapVirtualKey(wParam.ToInt32(), lParam.ToInt64(), out var sysKeyUp))
                        {
                            input.SetKey(sysKeyUp, false);
                        }
                        break;
                    case WM_CHAR:
                        if (createdWindow != null)
                        {
                            createdWindow.HandleChar(wParam);
                        }
                        else
                        {
                            char? none = null;
                            if (Win32InputMap.TryCombineSurrogate(ref none, unchecked((uint)wParam.ToInt64()), out var text)
                                && Win32InputMap.IsAllowedText(text))
                            {
                                input.AddTextString(text);
                            }
                        }
                        return IntPtr.Zero;
                    case WM_SYSCHAR:
                        if (wParam.ToInt32() == VK_RETURN)
                        {
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_IME_STARTCOMPOSITION:
                        createdWindow?.HandleImeStartComposition();
                        return IntPtr.Zero;
                    case WM_IME_COMPOSITION:
                        createdWindow?.HandleImeComposition(lParam);
                        return IntPtr.Zero;
                    case WM_IME_ENDCOMPOSITION:
                        createdWindow?.HandleImeEndComposition();
                        return IntPtr.Zero;
                }

                return DefWindowProc(hwnd, message, wParam, lParam);
            };

            var windowClass = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = windowProcedure,
                hInstance = instance,
                hIcon = largeIcon,
                hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
                lpszClassName = classNamePointer,
                hIconSm = smallIcon,
            };

            if (RegisterClassEx(ref windowClass) == 0)
            {
                throw new InvalidOperationException($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
            }

            classRegistered = true;

            var useBorderless = visible && borderlessFullscreen;
            var posX = CW_USEDEFAULT;
            var posY = CW_USEDEFAULT;
            var winW = width;
            var winH = height;
            uint style = useBorderless ? WS_POPUP : WS_OVERLAPPEDWINDOW;
            if (visible)
            {
                style |= WS_VISIBLE;
            }

            if (useBorderless && TryGetPrimaryMonitorRect(out var monitorRect))
            {
                posX = monitorRect.left;
                posY = monitorRect.top;
                winW = Math.Max(64, monitorRect.right - monitorRect.left);
                winH = Math.Max(64, monitorRect.bottom - monitorRect.top);
            }
            else
            {
                useBorderless = false;
            }

            var savedRect = new RECT
            {
                left = 80,
                top = 60,
                right = 80 + Math.Max(64, width),
                bottom = 60 + Math.Max(64, height),
            };

            handle = CreateWindowEx(
                0,
                classNamePointer,
                titlePointer,
                style,
                posX,
                posY,
                winW,
                winH,
                IntPtr.Zero,
                IntPtr.Zero,
                instance,
                IntPtr.Zero);

            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
            }

            var clientW = winW;
            var clientH = winH;
            if (GetClientRect(handle, out var initialClientRect))
            {
                clientW = Math.Max(1, initialClientRect.right - initialClientRect.left);
                clientH = Math.Max(1, initialClientRect.bottom - initialClientRect.top);
            }

            createdWindow = new Win32Window(
                handle,
                className,
                instance,
                windowProcedure,
                input,
                clientW,
                clientH,
                useBorderless,
                savedRect,
                hasSavedWindowedRect: true,
                largeIcon,
                smallIcon,
                splashBitmap,
                splashBitmapWidth,
                splashBitmapHeight);

            if (visible)
            {
                ShowWindow(handle, SW_SHOW);
            }

            if (largeIcon != IntPtr.Zero)
            {
                SendMessage(handle, WM_SETICON, ICON_BIG, largeIcon);
            }

            if (smallIcon != IntPtr.Zero)
            {
                SendMessage(handle, WM_SETICON, ICON_SMALL, smallIcon);
            }

            if (visible)
            {
                UpdateWindow(handle);
            }

            SetWindowText(handle, title);

            createdWindow.SyncInitialFocusAndClientSize();
            return createdWindow;
        }
        catch
        {
            if (createdWindow is not null)
            {
                createdWindow.suppressQuitOnDestroy = true;
                createdWindow.Dispose();
            }
            else
            {
                if (handle != IntPtr.Zero)
                {
                    DestroyWindow(handle);
                }

                if (classRegistered)
                {
                    UnregisterClass(className, instance);
                }

                if (largeIcon != IntPtr.Zero)
                {
                    DestroyIcon(largeIcon);
                }

                if (smallIcon != IntPtr.Zero)
                {
                    DestroyIcon(smallIcon);
                }

                if (splashBitmap != IntPtr.Zero)
                {
                    DeleteObject(splashBitmap);
                }
            }

            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(classNamePointer);
            Marshal.FreeHGlobal(titlePointer);
        }
    }

    public void ToggleBorderlessFullscreen()
    {
        if (disposed || Handle == IntPtr.Zero)
        {
            return;
        }

        if (!isBorderlessFullscreen)
        {
            if (GetWindowRect(Handle, out var currentRect))
            {
                savedWindowedRect = currentRect;
                hasSavedWindowedRect = true;
            }

            if (!TryGetNearestMonitorRect(Handle, out var monitorRect))
            {
                return;
            }

            SetWindowLongPtr(Handle, GWL_STYLE, new IntPtr(unchecked((int)(WS_POPUP | WS_VISIBLE))));
            SetWindowPos(
                Handle,
                HWND_TOP,
                monitorRect.left,
                monitorRect.top,
                Math.Max(64, monitorRect.right - monitorRect.left),
                Math.Max(64, monitorRect.bottom - monitorRect.top),
                SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
            isBorderlessFullscreen = true;
        }
        else
        {
            var r = hasSavedWindowedRect
                ? savedWindowedRect
                : new RECT { left = 80, top = 60, right = 1360, bottom = 780 };
            SetWindowLongPtr(Handle, GWL_STYLE, new IntPtr(unchecked((int)(WS_OVERLAPPEDWINDOW | WS_VISIBLE))));
            SetWindowPos(
                Handle,
                HWND_TOP,
                r.left,
                r.top,
                Math.Max(64, r.right - r.left),
                Math.Max(64, r.bottom - r.top),
                SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
            isBorderlessFullscreen = false;
        }

        if (GetClientRect(Handle, out var clientRect))
        {
            ClientWidth = Math.Max(1, clientRect.right - clientRect.left);
            ClientHeight = Math.Max(1, clientRect.bottom - clientRect.top);
        }
    }

    private static void TryEnablePerMonitorDpiAwareness()
    {
        try
        {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (DllNotFoundException)
        {
        }
    }

    private static bool TryGetPrimaryMonitorRect(out RECT monitorRect)
    {
        var monitor = MonitorFromPoint(new POINT { x = 0, y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            monitorRect = info.rcMonitor;
            return true;
        }

        monitorRect = default;
        return false;
    }

    private static bool TryGetNearestMonitorRect(IntPtr hwnd, out RECT monitorRect)
    {
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            monitorRect = info.rcMonitor;
            return true;
        }

        return TryGetPrimaryMonitorRect(out monitorRect);
    }

    public void PaintSplash(string header = "Fensalir", string message = "Preparing runtime")
    {
        if (!GetClientRect(Handle, out var rect))
        {
            return;
        }

        ClientWidth = Math.Max(1, rect.right - rect.left);
        ClientHeight = Math.Max(1, rect.bottom - rect.top);

        var deviceContext = GetDC(Handle);
        if (deviceContext == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (splashBitmap != IntPtr.Zero)
            {
                PaintSplashBitmap(deviceContext, ClientWidth, ClientHeight);
            }
            else
            {
                PaintDiagonalGradient(deviceContext, ClientWidth, ClientHeight);
            }

            PaintSplashText(deviceContext, ClientWidth, ClientHeight, header, message);
            GdiFlush();
        }
        finally
        {
            ReleaseDC(Handle, deviceContext);
        }
    }

    public bool PumpMessages()
    {
        while (PeekMessage(out var message, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            if (message.message == 0x0012)
            {
                ReleasePointerLock();
                return false;
            }

            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        var iconic = Handle != IntPtr.Zero && IsIconic(Handle);
        if (!IsClosed && !isMinimized && !iconic && Handle != IntPtr.Zero && GetClientRect(Handle, out var rect))
        {
            ClientWidth = Math.Max(1, rect.right - rect.left);
            ClientHeight = Math.Max(1, rect.bottom - rect.top);
        }

        var foregroundFocused = Handle != IntPtr.Zero && GetForegroundWindow() == Handle;
        var focusUpdate = EvaluatePolledWindowFocus(
            foregroundFocused,
            iconic,
            isFocused,
            isMinimized,
            isPointerLocked,
            input.IsFocused,
            input.IsPointerLocked);
        if (focusUpdate.ShouldReleasePointerLock)
        {
            isFocused = focusUpdate.IsFocused;
            isMinimized = focusUpdate.IsMinimized;
            if (focusUpdate.ShouldSyncInputFocus)
            {
                if (!focusUpdate.IsFocused)
                {
                    pendingHighSurrogate = null;
                    ResetMouseCapture();
                }

                input.SetFocused(focusUpdate.IsFocused);
            }

            ReleasePointerLock();
        }
        else if (focusUpdate.IsFocused)
        {
            isMinimized = focusUpdate.IsMinimized;
            if (focusUpdate.ShouldSyncInputFocus)
            {
                isFocused = focusUpdate.IsFocused;
                input.SetFocused(focusUpdate.IsFocused);
            }

            SyncPointerLockState();
        }

        gamepadPoller.Poll(input);
        return true;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        IsClosed = true;
        suppressQuitOnDestroy = true;
        ResetMouseCapture();
        ReleasePointerLock();
        gamepadPoller.Dispose();

        if (Handle != IntPtr.Zero)
        {
            DestroyWindow(Handle);
        }

        UnregisterClass(className, moduleInstance);

        if (largeIcon != IntPtr.Zero)
        {
            DestroyIcon(largeIcon);
        }

        if (smallIcon != IntPtr.Zero)
        {
            DestroyIcon(smallIcon);
        }

        if (splashBitmap != IntPtr.Zero)
        {
            DeleteObject(splashBitmap);
        }

        foreach (var fontPath in loadedPrivateFonts)
        {
            RemoveFontResourceEx(fontPath, FR_PRIVATE, IntPtr.Zero);
        }

        loadedPrivateFonts.Clear();

        GC.SuppressFinalize(this);
    }

    private bool suppressQuitOnDestroy;

    private void OnDestroyed()
    {
        IsClosed = true;
        ReleasePointerLock();
        if (EvaluateWindowDestroyQuit(ref liveWindowCount, ref destroyCounted) && !suppressQuitOnDestroy)
        {
            PostQuitMessage(0);
        }
    }

    internal static bool EvaluateWindowDestroyQuit(ref int liveCount, ref int destroyCountedFlag)
    {
        if (Interlocked.Exchange(ref destroyCountedFlag, 1) != 0)
        {
            return false;
        }

        return Interlocked.Decrement(ref liveCount) == 0;
    }

    private static void PaintDiagonalGradient(IntPtr deviceContext, int width, int height)
    {
        var pixels = new uint[width * height];
        var denominator = Math.Max(1.0f, width + height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var diagonal = (x + y) / denominator;
                var vignetteX = x / Math.Max(1.0f, width - 1.0f) - 0.5f;
                var vignetteY = y / Math.Max(1.0f, height - 1.0f) - 0.5f;
                var vignette = Math.Clamp(1.0f - (vignetteX * vignetteX + vignetteY * vignetteY) * 0.72f, 0.0f, 1.0f);
                var t = SmoothStep(0.0f, 1.0f, diagonal);
                pixels[y * width + x] = LerpColor(0x05, 0x08, 0x18, 0x06, 0x1A, 0x3A, t, vignette);
            }
        }

        var bitmapInfo = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            StretchDIBits(
                deviceContext,
                0,
                0,
                width,
                height,
                0,
                0,
                width,
                height,
                handle.AddrOfPinnedObject(),
                ref bitmapInfo,
                0,
                0x00CC0020);
        }
        finally
        {
            handle.Free();
        }
    }

    private void PaintSplashBitmap(IntPtr deviceContext, int width, int height)
    {
        var memoryDeviceContext = CreateCompatibleDC(deviceContext);
        if (memoryDeviceContext == IntPtr.Zero)
        {
            PaintDiagonalGradient(deviceContext, width, height);
            return;
        }

        var oldBitmap = SelectObject(memoryDeviceContext, splashBitmap);
        try
        {
            var sourceX = 0;
            var sourceY = 0;
            var sourceWidth = splashBitmapWidth;
            var sourceHeight = splashBitmapHeight;
            var sourceAspect = splashBitmapWidth / Math.Max(1.0f, splashBitmapHeight);
            var targetAspect = width / Math.Max(1.0f, height);

            if (sourceAspect > targetAspect)
            {
                sourceWidth = Math.Max(1, (int)MathF.Round(splashBitmapHeight * targetAspect));
                sourceX = Math.Max(0, (splashBitmapWidth - sourceWidth) / 2);
            }
            else if (sourceAspect < targetAspect)
            {
                sourceHeight = Math.Max(1, (int)MathF.Round(splashBitmapWidth / targetAspect));
                sourceY = Math.Max(0, (splashBitmapHeight - sourceHeight) / 2);
            }

            StretchBlt(
                deviceContext,
                0,
                0,
                width,
                height,
                memoryDeviceContext,
                sourceX,
                sourceY,
                sourceWidth,
                sourceHeight,
                SRCCOPY);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero)
            {
                SelectObject(memoryDeviceContext, oldBitmap);
            }

            DeleteDC(memoryDeviceContext);
        }
    }

    private void PaintSplashText(IntPtr deviceContext, int width, int height, string header, string message)
    {
        LoadPrivateSplashFont("Montserrat[wght].ttf");
        LoadPrivateSplashFont("UbuntuSans[wdth,wght].ttf");

        var oldBackgroundMode = SetBkMode(deviceContext, TRANSPARENT);
        var oldTextColor = SetTextColor(deviceContext, ColorRef(224, 244, 255));
        var headerFont = CreateSplashFont(deviceContext, 26, FW_THIN, "Montserrat");
        var messageFont = CreateSplashFont(deviceContext, 12, FW_REGULAR, "Ubuntu Sans");

        try
        {
            var anchorY = Math.Clamp((int)MathF.Round(height * 0.84f), 120, Math.Max(120, height - 56));
            var headerText = header.ToUpperInvariant();
            var headerRect = new RECT
            {
                left = 0,
                top = anchorY - 30,
                right = width,
                bottom = anchorY + 24
            };
            var messageRect = new RECT
            {
                left = Math.Max(0, width / 2 - 360),
                top = anchorY + 28,
                right = Math.Min(width, width / 2 + 360),
                bottom = anchorY + 56
            };

            var oldFont = SelectObject(deviceContext, headerFont);
            DrawText(deviceContext, headerText, headerText.Length, ref headerRect, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            SelectObject(deviceContext, messageFont);
            SetTextColor(deviceContext, ColorRef(142, 179, 190));
            DrawText(deviceContext, message, message.Length, ref messageRect, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            SelectObject(deviceContext, oldFont);
        }
        finally
        {
            DeleteObject(messageFont);
            DeleteObject(headerFont);
            SetTextColor(deviceContext, oldTextColor);
            SetBkMode(deviceContext, oldBackgroundMode);
        }
    }

    private static IntPtr CreateSplashFont(IntPtr deviceContext, int pointSize, int weight, string faceName)
    {
        var dpiY = Math.Max(1, GetDeviceCaps(deviceContext, LOGPIXELSY));
        var height = -MulDiv(pointSize, dpiY, 72);
        return CreateFont(
            height,
            0,
            0,
            0,
            weight,
            0,
            0,
            0,
            DEFAULT_CHARSET,
            OUT_DEFAULT_PRECIS,
            CLIP_DEFAULT_PRECIS,
            ANTIALIASED_QUALITY,
            DEFAULT_PITCH | FF_DONTCARE,
            faceName);
    }

    private void LoadPrivateSplashFont(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", fileName);
        if (!loadedPrivateFonts.Contains(path) && File.Exists(path) && AddFontResourceEx(path, FR_PRIVATE, IntPtr.Zero) > 0)
        {
            loadedPrivateFonts.Add(path);
        }
    }

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        var t = Math.Clamp((value - edge0) / Math.Max(edge1 - edge0, 0.0001f), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private static uint LerpColor(byte r0, byte g0, byte b0, byte r1, byte g1, byte b1, float t, float intensity)
    {
        var r = (byte)Math.Clamp(MathF.Round((r0 + (r1 - r0) * t) * intensity), byte.MinValue, byte.MaxValue);
        var g = (byte)Math.Clamp(MathF.Round((g0 + (g1 - g0) * t) * intensity), byte.MinValue, byte.MaxValue);
        var b = (byte)Math.Clamp(MathF.Round((b0 + (b1 - b0) * t) * intensity), byte.MinValue, byte.MaxValue);
        return (uint)(b | (g << 8) | (r << 16));
    }

    private static uint ColorRef(byte red, byte green, byte blue)
    {
        return (uint)(red | (green << 8) | (blue << 16));
    }

    private static IntPtr LoadIconFromPath(string? iconPath, int size)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
        {
            return IntPtr.Zero;
        }

        return LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
    }

    private static IntPtr LoadSplashBitmapFromPath(string? bitmapPath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(bitmapPath) || !File.Exists(bitmapPath))
        {
            return IntPtr.Zero;
        }

        var bitmap = LoadImage(IntPtr.Zero, bitmapPath, IMAGE_BITMAP, 0, 0, LR_LOADFROMFILE | LR_CREATEDIBSECTION);
        if (bitmap == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (GetObject(bitmap, Marshal.SizeOf<BITMAP>(), out var bitmapInfo) == 0)
        {
            DeleteObject(bitmap);
            return IntPtr.Zero;
        }

        width = Math.Max(1, bitmapInfo.bmWidth);
        height = Math.Max(1, bitmapInfo.bmHeight);
        return bitmap;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint extendedStyle,
        IntPtr className,
        IntPtr windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int commandShow);

    [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetWindowText(IntPtr handle, string text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string imageName, uint type, int desiredWidth, int desiredHeight, uint load);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr handle, IntPtr deviceContext);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr handle, uint message, nuint wParam, IntPtr lParam);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int StretchDIBits(
        IntPtr deviceContext,
        int destinationX,
        int destinationY,
        int destinationWidth,
        int destinationHeight,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        IntPtr bits,
        ref BITMAPINFO bitmapInfo,
        uint usage,
        uint rasterOperation);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr destinationDeviceContext,
        int destinationX,
        int destinationY,
        int destinationWidth,
        int destinationHeight,
        IntPtr sourceDeviceContext,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        uint rasterOperation);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
    private static extern int GetObject(IntPtr gdiObject, int bufferSize, out BITMAP bitmap);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll", EntryPoint = "AddFontResourceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int AddFontResourceEx(string name, uint flags, IntPtr reserved);

    [DllImport("gdi32.dll", EntryPoint = "RemoveFontResourceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveFontResourceEx(string name, uint flags, IntPtr reserved);

    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFont(
        int height,
        int width,
        int escapement,
        int orientation,
        int weight,
        uint italic,
        uint underline,
        uint strikeOut,
        uint charSet,
        uint outputPrecision,
        uint clipPrecision,
        uint quality,
        uint pitchAndFamily,
        string faceName);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr gdiObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int SetBkMode(IntPtr deviceContext, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern uint SetTextColor(IntPtr deviceContext, uint color);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDeviceCaps(IntPtr deviceContext, int index);

    [DllImport("kernel32.dll")]
    private static extern int MulDiv(int number, int numerator, int denominator);

    [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DrawText(IntPtr deviceContext, string text, int textLength, ref RECT rect, uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateWindow(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = true)]
    private static extern IntPtr DefWindowProc(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", SetLastError = true)]
    private static extern bool PeekMessage(out MSG message, IntPtr handle, uint filterMin, uint filterMax, uint removeMessage);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW", SetLastError = true)]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursorName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr handle, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr handle, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(IntPtr hIMC, uint dwIndex, byte[]? lpBuf, uint dwBufLen);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmSetCompositionWindow(IntPtr hIMC, ref COMPOSITIONFORM lpCompForm);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmSetCandidateWindow(IntPtr hIMC, ref CANDIDATEFORM lpCandidate);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr handle, ref POINT point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(ref RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(IntPtr rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int ShowCursor([MarshalAs(UnmanagedType.Bool)] bool show);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(
        [In] RawInputDevice[] rawInputDevices,
        uint numDevices,
        uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput,
        uint command,
        IntPtr data,
        ref uint size,
        uint sizeHeader);

    private void SyncInitialFocusAndClientSize()
    {
        if (GetClientRect(Handle, out var clientRect))
        {
            ClientWidth = Math.Max(1, clientRect.right - clientRect.left);
            ClientHeight = Math.Max(1, clientRect.bottom - clientRect.top);
        }

        isMinimized = IsIconic(Handle);
        isFocused = GetForegroundWindow() == Handle && !isMinimized;
        input.SetFocused(isFocused);
    }

    private void OnFocusChanged(bool focused)
    {
        isFocused = focused && !isMinimized;
        if (!isFocused)
        {
            pendingHighSurrogate = null;
            ResetMouseCapture();
        }

        input.SetFocused(isFocused);
        SyncPointerLockState();
    }

    private void OnActivate(int activeState, IntPtr handle)
    {
        if (activeState == WA_INACTIVE)
        {
            isFocused = false;
            pendingHighSurrogate = null;
            ResetMouseCapture();
            input.SetFocused(false);
        }
        else
        {
            isMinimized = IsIconic(handle);
            isFocused = !isMinimized;
            input.SetFocused(isFocused);
        }

        SyncPointerLockState();
    }

    private void OnSize(int sizeType, IntPtr lParam)
    {
        isMinimized = sizeType == SIZE_MINIMIZED;
        if (isMinimized)
        {
            ReleasePointerLock();
            return;
        }

        ClientWidth = Math.Max(1, (int)GetSignedLowWord(lParam));
        ClientHeight = Math.Max(1, (int)GetSignedHighWord(lParam));
        SyncPointerLockState();
    }

    private void OnSizeMoveChanged(bool inSizeMove)
    {
        isInSizeMove = inSizeMove;
        SyncPointerLockState();
    }

    private unsafe void HandleRawInput(IntPtr lParam)
    {
        if (!isPointerLocked)
        {
            return;
        }

        uint dataSize = 0;
        var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref dataSize, headerSize) != 0)
        {
            return;
        }

        var minSize = headerSize + (uint)Marshal.SizeOf<RawMouse>();
        if (dataSize < minSize || dataSize > 512)
        {
            return;
        }

        byte* buffer = stackalloc byte[(int)dataSize];
        if (GetRawInputData(lParam, RID_INPUT, (IntPtr)buffer, ref dataSize, headerSize) != dataSize)
        {
            return;
        }

        var header = *(RawInputHeader*)buffer;
        if (header.Type != RIM_TYPEMOUSE)
        {
            return;
        }

        var mouse = *(RawMouse*)(buffer + headerSize);
        if (TryExtractRelativeRawMouseDelta(mouse.Flags, mouse.LastX, mouse.LastY, out var rawDelta)
            && rawDelta != Vector2.Zero)
        {
            input.AddRawMouseDelta(rawDelta);
        }
    }

    private void SyncPointerLockState()
    {
        var shouldLock = !disposed
            && Handle != IntPtr.Zero
            && ShouldEngagePointerLock(pointerLockRequested, isFocused, isMinimized, isInSizeMove);
        if (shouldLock)
        {
            EngagePointerLock();
        }
        else
        {
            ReleasePointerLock();
        }
    }

    private void EngagePointerLock()
    {
        if (!TryGetClientScreenRect(Handle, out var clipRect))
        {
            ReleasePointerLock();
            return;
        }

        if (!rawMouseRegistered)
        {
            var devices = new[]
            {
                new RawInputDevice
                {
                    UsagePage = HID_USAGE_PAGE_GENERIC,
                    Usage = HID_USAGE_GENERIC_MOUSE,
                    Flags = 0,
                    Target = Handle,
                },
            };

            if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>()))
            {
                ReleasePointerLock();
                return;
            }

            rawMouseRegistered = true;
        }

        var wasLocked = isPointerLocked;
        if (!wasLocked || !hasClipRect || !RectsEqual(clipRect, lastClipRect))
        {
            if (!ClipCursor(ref clipRect))
            {
                ReleasePointerLock();
                return;
            }

            lastClipRect = clipRect;
            hasClipRect = true;
        }

        if (!wasLocked)
        {
            SetCursorPos((clipRect.left + clipRect.right) / 2, (clipRect.top + clipRect.bottom) / 2);
            if (!cursorHidden)
            {
                ShowCursor(false);
                cursorHidden = true;
            }

            isPointerLocked = true;
            input.SetPointerLocked(true);
        }
    }

    private void ReleasePointerLock()
    {
        if (rawMouseRegistered)
        {
            var devices = new[]
            {
                new RawInputDevice
                {
                    UsagePage = HID_USAGE_PAGE_GENERIC,
                    Usage = HID_USAGE_GENERIC_MOUSE,
                    Flags = RIDEV_REMOVE,
                    Target = IntPtr.Zero,
                },
            };

            RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>());
            rawMouseRegistered = false;
        }

        if (hasClipRect || isPointerLocked || disposed)
        {
            ClipCursor(IntPtr.Zero);
            hasClipRect = false;
            lastClipRect = default;
        }

        if (cursorHidden)
        {
            ShowCursor(true);
            cursorHidden = false;
        }

        if (isPointerLocked || input.IsPointerLocked)
        {
            isPointerLocked = false;
            input.SetPointerLocked(false);
        }
    }

    private static bool TryGetClientScreenRect(IntPtr handle, out RECT screenRect)
    {
        if (!GetClientRect(handle, out var clientRect))
        {
            screenRect = default;
            return false;
        }

        var topLeft = new POINT { x = clientRect.left, y = clientRect.top };
        var bottomRight = new POINT { x = clientRect.right, y = clientRect.bottom };
        if (!ClientToScreen(handle, ref topLeft) || !ClientToScreen(handle, ref bottomRight))
        {
            screenRect = default;
            return false;
        }

        if (bottomRight.x <= topLeft.x || bottomRight.y <= topLeft.y)
        {
            screenRect = default;
            return false;
        }

        screenRect = new RECT
        {
            left = topLeft.x,
            top = topLeft.y,
            right = bottomRight.x,
            bottom = bottomRight.y,
        };
        return true;
    }

    private static bool RectsEqual(RECT a, RECT b) =>
        a.left == b.left && a.top == b.top && a.right == b.right && a.bottom == b.bottom;

    private void HandleMouseMove(IntPtr lParam)
    {
        if (!trackingMouseLeave && Handle != IntPtr.Zero)
        {
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = Handle,
                dwHoverTime = 0,
            };
            if (TrackMouseEvent(ref tme))
            {
                trackingMouseLeave = true;
            }
        }

        input.SetCursorInside(true);
        input.SetMousePosition(new Vector2(GetSignedLowWord(lParam), GetSignedHighWord(lParam)));
    }

    private void HandleMouseLeave()
    {
        trackingMouseLeave = false;
        input.SetCursorInside(false);
    }

    private void HandleMouseButton(MouseButton button, bool isDown)
    {
        if (isDown)
        {
            if (!input.IsMouseDown(button))
            {
                AcquireMouseCapture();
            }

            input.SetMouseButton(button, true);
        }
        else
        {
            var wasDown = input.IsMouseDown(button);
            input.SetMouseButton(button, false);
            if (wasDown)
            {
                ReleaseMouseCapture();
            }
        }
    }

    private void AcquireMouseCapture()
    {
        if (captureCount == 0 && Handle != IntPtr.Zero)
        {
            SetCapture(Handle);
        }

        captureCount++;
    }

    private void ReleaseMouseCapture()
    {
        if (captureCount <= 0)
        {
            captureCount = 0;
            return;
        }

        captureCount--;
        if (captureCount == 0)
        {
            ReleaseCapture();
        }
    }

    private void ResetMouseCapture()
    {
        if (captureCount > 0)
        {
            captureCount = 0;
            ReleaseCapture();
        }
    }

    private void OnCaptureChanged()
    {
        captureCount = 0;
        input.SetMouseButton(MouseButton.Left, false);
        input.SetMouseButton(MouseButton.Middle, false);
        input.SetMouseButton(MouseButton.Right, false);
        input.SetMouseButton(MouseButton.XButton1, false);
        input.SetMouseButton(MouseButton.XButton2, false);
    }

    private bool HandleSetCursor(IntPtr lParam)
    {
        var hitTest = unchecked((short)((long)lParam & 0xFFFF));
        if (hitTest != HTCLIENT || isPointerLocked)
        {
            return false;
        }

        var cursor = ResolveCursorHandle(cursorShape);
        if (cursor == IntPtr.Zero)
        {
            return false;
        }

        SetCursor(cursor);
        return true;
    }

    private IntPtr ResolveCursorHandle(CursorShape shape)
    {
        var index = (int)shape;
        if ((uint)index >= (uint)cursorHandles.Length)
        {
            index = 0;
        }

        if (cursorHandles[index] == IntPtr.Zero)
        {
            var idc = (CursorShape)index switch
            {
                CursorShape.Pointer => IDC_HAND,
                CursorShape.Text => IDC_IBEAM,
                CursorShape.EwResize => IDC_SIZEWE,
                CursorShape.NsResize => IDC_SIZENS,
                CursorShape.Grab => IDC_HAND,
                CursorShape.Grabbing => IDC_SIZEALL,
                CursorShape.Move => IDC_SIZEALL,
                CursorShape.NotAllowed => IDC_NO,
                CursorShape.Crosshair => IDC_CROSS,
                CursorShape.NeswResize => IDC_SIZENESW,
                CursorShape.NwseResize => IDC_SIZENWSE,
                _ => IDC_ARROW,
            };
            cursorHandles[index] = LoadCursor(IntPtr.Zero, idc);
        }

        return cursorHandles[index];
    }

    private void HandleChar(IntPtr wParam)
    {
        var utf16Unit = unchecked((uint)wParam.ToInt64());
        if (Win32InputMap.TryCombineSurrogate(ref pendingHighSurrogate, utf16Unit, out var text)
            && Win32InputMap.IsAllowedText(text))
        {
            input.AddTextString(text);
        }
    }

    private void HandleImeStartComposition()
    {
        ApplyImeCaretRect();
        input.SetImeComposition(string.Empty, 0, 0, active: true);
    }

    private void HandleImeComposition(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
        {
            input.SetImeComposition(string.Empty, null, null, active: false);
            return;
        }

        var flags = lParam.ToInt64();
        var himc = ImmGetContext(Handle);
        if (himc == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if ((flags & GCS_RESULTSTR) != 0)
            {
                var result = ReadImeCompositionString(himc, GCS_RESULTSTR);
                if (!string.IsNullOrEmpty(result))
                {
                    input.AddTextString(result);
                }

                if ((flags & GCS_COMPSTR) == 0 && input.Ime.Active)
                {
                    input.SetImeComposition(string.Empty, null, null, active: false);
                }
            }

            if ((flags & GCS_COMPSTR) != 0)
            {
                var comp = ReadImeCompositionString(himc, GCS_COMPSTR);
                var rawCursor = ImmGetCompositionStringW(himc, GCS_CURSORPOS, null, 0);
                int? cursorPos = rawCursor >= 0 ? Math.Clamp(rawCursor, 0, comp.Length) : null;
                input.SetImeComposition(comp, cursorPos, cursorPos, active: true);
            }
        }
        finally
        {
            ImmReleaseContext(Handle, himc);
        }
    }

    private void HandleImeEndComposition()
    {
        if (input.Ime.Active)
        {
            input.SetImeComposition(string.Empty, null, null, active: false);
        }
    }

    private void ApplyImeCaretRect()
    {
        var himc = ImmGetContext(Handle);
        if (himc == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var left = (int)MathF.Round(imeCaretX);
            var top = (int)MathF.Round(imeCaretY);
            var width = Math.Max(1, (int)MathF.Round(imeCaretW));
            var height = Math.Max(1, (int)MathF.Round(imeCaretH));
            var caretPos = new POINT { x = left, y = top + height };
            var compForm = new COMPOSITIONFORM
            {
                dwStyle = CFS_POINT,
                ptCurrentPos = caretPos,
            };
            ImmSetCompositionWindow(himc, ref compForm);

            var candidateForm = new CANDIDATEFORM
            {
                dwIndex = 0,
                dwStyle = CFS_EXCLUDE,
                ptCurrentPos = caretPos,
                rcArea = new RECT
                {
                    left = left,
                    top = top,
                    right = left + width,
                    bottom = top + height,
                },
            };
            ImmSetCandidateWindow(himc, ref candidateForm);
        }
        finally
        {
            ImmReleaseContext(Handle, himc);
        }
    }

    private static string ReadImeCompositionString(IntPtr himc, uint index)
    {
        var byteLength = ImmGetCompositionStringW(himc, index, null, 0);
        if (byteLength <= 0)
        {
            return string.Empty;
        }

        var buffer = new byte[byteLength];
        var readBytes = ImmGetCompositionStringW(himc, index, buffer, (uint)byteLength);
        if (readBytes <= 0)
        {
            return string.Empty;
        }

        return Encoding.Unicode.GetString(buffer, 0, readBytes);
    }

    private static short GetSignedLowWord(IntPtr value) => unchecked((short)((long)value & 0xFFFF));

    private static short GetSignedHighWord(IntPtr value) => unchecked((short)(((long)value >> 16) & 0xFFFF));

    private static short GetSignedHighWord(UIntPtr value) => unchecked((short)(((long)value >> 16) & 0xFFFF));

    private delegate IntPtr WndProc(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMPOSITIONFORM
    {
        public uint dwStyle;
        public POINT ptCurrentPos;
        public RECT rcArea;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CANDIDATEFORM
    {
        public uint dwIndex;
        public uint dwStyle;
        public POINT ptCurrentPos;
        public RECT rcArea;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public UIntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawMouse
    {
        public ushort Flags;
        public uint Buttons;
        public uint RawButtons;
        public int LastX;
        public int LastY;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }
}
