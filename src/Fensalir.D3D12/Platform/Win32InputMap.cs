using Fensalir.Contracts.Input;

namespace Fensalir.D3D12.Platform;

internal static class Win32InputMap
{
    private const int VK_BACK = 0x08;
    private const int VK_TAB = 0x09;
    private const int VK_RETURN = 0x0D;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_PAUSE = 0x13;
    private const int VK_CAPITAL = 0x14;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;
    private const int VK_PRIOR = 0x21;
    private const int VK_NEXT = 0x22;
    private const int VK_END = 0x23;
    private const int VK_HOME = 0x24;
    private const int VK_LEFT = 0x25;
    private const int VK_UP = 0x26;
    private const int VK_RIGHT = 0x27;
    private const int VK_DOWN = 0x28;
    private const int VK_SNAPSHOT = 0x2C;
    private const int VK_INSERT = 0x2D;
    private const int VK_DELETE = 0x2E;
    private const int VK_0 = 0x30;
    private const int VK_9 = 0x39;
    private const int VK_A = 0x41;
    private const int VK_Z = 0x5A;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_APPS = 0x5D;
    private const int VK_NUMPAD0 = 0x60;
    private const int VK_NUMPAD9 = 0x69;
    private const int VK_MULTIPLY = 0x6A;
    private const int VK_ADD = 0x6B;
    private const int VK_SUBTRACT = 0x6D;
    private const int VK_DECIMAL = 0x6E;
    private const int VK_DIVIDE = 0x6F;
    private const int VK_F1 = 0x70;
    private const int VK_F12 = 0x7B;
    private const int VK_NUMLOCK = 0x90;
    private const int VK_SCROLL = 0x91;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_OEM_1 = 0xBA;
    private const int VK_OEM_PLUS = 0xBB;
    private const int VK_OEM_COMMA = 0xBC;
    private const int VK_OEM_MINUS = 0xBD;
    private const int VK_OEM_PERIOD = 0xBE;
    private const int VK_OEM_2 = 0xBF;
    private const int VK_OEM_3 = 0xC0;
    private const int VK_OEM_4 = 0xDB;
    private const int VK_OEM_5 = 0xDC;
    private const int VK_OEM_6 = 0xDD;
    private const int VK_OEM_7 = 0xDE;

    private const int SCANCODE_RIGHT_SHIFT = 0x36;

    public static bool TryMapVirtualKey(int vk, long lParam, out KeyCode key)
    {
        if (vk is >= VK_A and <= VK_Z)
        {
            key = KeyCode.A + (vk - VK_A);
            return true;
        }

        if (vk is >= VK_0 and <= VK_9)
        {
            key = KeyCode.Digit0 + (vk - VK_0);
            return true;
        }

        if (vk is >= VK_F1 and <= VK_F12)
        {
            key = KeyCode.F1 + (vk - VK_F1);
            return true;
        }

        if (vk is >= VK_NUMPAD0 and <= VK_NUMPAD9)
        {
            key = KeyCode.NumPad0 + (vk - VK_NUMPAD0);
            return true;
        }

        var isExtended = (lParam & (1L << 24)) != 0;
        var scanCode = (int)((lParam >> 16) & 0xFF);

        switch (vk)
        {
            case VK_BACK:
                key = KeyCode.Backspace;
                return true;
            case VK_TAB:
                key = KeyCode.Tab;
                return true;
            case VK_RETURN:
                key = isExtended ? KeyCode.NumPadEnter : KeyCode.Enter;
                return true;
            case VK_SHIFT:
                key = scanCode == SCANCODE_RIGHT_SHIFT ? KeyCode.RightShift : KeyCode.LeftShift;
                return true;
            case VK_LSHIFT:
                key = KeyCode.LeftShift;
                return true;
            case VK_RSHIFT:
                key = KeyCode.RightShift;
                return true;
            case VK_CONTROL:
                key = isExtended ? KeyCode.RightControl : KeyCode.LeftControl;
                return true;
            case VK_LCONTROL:
                key = KeyCode.LeftControl;
                return true;
            case VK_RCONTROL:
                key = KeyCode.RightControl;
                return true;
            case VK_MENU:
                key = isExtended ? KeyCode.RightAlt : KeyCode.LeftAlt;
                return true;
            case VK_LMENU:
                key = KeyCode.LeftAlt;
                return true;
            case VK_RMENU:
                key = KeyCode.RightAlt;
                return true;
            case VK_PAUSE:
                key = KeyCode.Pause;
                return true;
            case VK_CAPITAL:
                key = KeyCode.CapsLock;
                return true;
            case VK_ESCAPE:
                key = KeyCode.Escape;
                return true;
            case VK_SPACE:
                key = KeyCode.Space;
                return true;
            case VK_PRIOR:
                key = KeyCode.PageUp;
                return true;
            case VK_NEXT:
                key = KeyCode.PageDown;
                return true;
            case VK_END:
                key = KeyCode.End;
                return true;
            case VK_HOME:
                key = KeyCode.Home;
                return true;
            case VK_LEFT:
                key = KeyCode.LeftArrow;
                return true;
            case VK_UP:
                key = KeyCode.UpArrow;
                return true;
            case VK_RIGHT:
                key = KeyCode.RightArrow;
                return true;
            case VK_DOWN:
                key = KeyCode.DownArrow;
                return true;
            case VK_SNAPSHOT:
                key = KeyCode.PrintScreen;
                return true;
            case VK_INSERT:
                key = KeyCode.Insert;
                return true;
            case VK_DELETE:
                key = KeyCode.Delete;
                return true;
            case VK_LWIN:
                key = KeyCode.LeftMeta;
                return true;
            case VK_RWIN:
                key = KeyCode.RightMeta;
                return true;
            case VK_APPS:
                key = KeyCode.Menu;
                return true;
            case VK_MULTIPLY:
                key = KeyCode.NumPadMultiply;
                return true;
            case VK_ADD:
                key = KeyCode.NumPadAdd;
                return true;
            case VK_SUBTRACT:
                key = KeyCode.NumPadSubtract;
                return true;
            case VK_DECIMAL:
                key = KeyCode.NumPadDecimal;
                return true;
            case VK_DIVIDE:
                key = KeyCode.NumPadDivide;
                return true;
            case VK_NUMLOCK:
                key = KeyCode.NumLock;
                return true;
            case VK_SCROLL:
                key = KeyCode.ScrollLock;
                return true;
            case VK_OEM_1:
                key = KeyCode.OemSemicolon;
                return true;
            case VK_OEM_PLUS:
                key = KeyCode.OemPlus;
                return true;
            case VK_OEM_COMMA:
                key = KeyCode.OemComma;
                return true;
            case VK_OEM_MINUS:
                key = KeyCode.OemMinus;
                return true;
            case VK_OEM_PERIOD:
                key = KeyCode.OemPeriod;
                return true;
            case VK_OEM_2:
                key = KeyCode.OemQuestion;
                return true;
            case VK_OEM_3:
                key = KeyCode.OemTilde;
                return true;
            case VK_OEM_4:
                key = KeyCode.OemOpenBrackets;
                return true;
            case VK_OEM_5:
                key = KeyCode.OemBackslash;
                return true;
            case VK_OEM_6:
                key = KeyCode.OemCloseBrackets;
                return true;
            case VK_OEM_7:
                key = KeyCode.OemQuotes;
                return true;
            default:
                key = default;
                return false;
        }
    }

    public static bool TryCombineSurrogate(ref char? pendingHighSurrogate, uint utf16Unit, out string text)
    {
        if (utf16Unit > 0xFFFF)
        {
            pendingHighSurrogate = null;
            text = string.Empty;
            return false;
        }

        var ch = (char)utf16Unit;
        if (char.IsHighSurrogate(ch))
        {
            pendingHighSurrogate = ch;
            text = string.Empty;
            return false;
        }

        if (char.IsLowSurrogate(ch))
        {
            if (pendingHighSurrogate is char high)
            {
                pendingHighSurrogate = null;
                text = new string([high, ch]);
                return true;
            }

            text = string.Empty;
            return false;
        }

        pendingHighSurrogate = null;
        text = ch.ToString();
        return true;
    }

    public static bool IsAllowedText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Length == 1)
        {
            var ch = text[0];
            return !char.IsControl(ch) || ch is '\r' or '\n' or '\b';
        }

        return true;
    }

    public static MouseButton? ExtractXButton(IntPtr wParam)
    {
        var buttonId = (int)(((long)wParam >> 16) & 0xFFFF);
        return buttonId switch
        {
            1 => MouseButton.XButton1,
            2 => MouseButton.XButton2,
            _ => null,
        };
    }
}
