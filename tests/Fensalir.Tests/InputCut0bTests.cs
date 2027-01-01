using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts.Input;
using Fensalir.D3D12.Platform;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class InputCut0bTests
{
    private const long ExtendedKeyBit = 1L << 24;

    private static long MakeKeyLParam(int scanCode, bool extended = false, bool repeat = false)
    {
        long value = ((long)scanCode & 0xFF) << 16;
        if (extended)
        {
            value |= ExtendedKeyBit;
        }

        if (repeat)
        {
            value |= 1L << 30;
        }

        return value;
    }

    [Fact]
    public void Win32InputMap_MapsAll104AnsiKeysIncludingLeftRightAndNumPadEnter()
    {
        var cases = new List<(int Vk, long LParam, KeyCode Expected)>
        {
            // Letters A..Z (26)
            (0x41, 0, KeyCode.A), (0x42, 0, KeyCode.B), (0x43, 0, KeyCode.C), (0x44, 0, KeyCode.D),
            (0x45, 0, KeyCode.E), (0x46, 0, KeyCode.F), (0x47, 0, KeyCode.G), (0x48, 0, KeyCode.H),
            (0x49, 0, KeyCode.I), (0x4A, 0, KeyCode.J), (0x4B, 0, KeyCode.K), (0x4C, 0, KeyCode.L),
            (0x4D, 0, KeyCode.M), (0x4E, 0, KeyCode.N), (0x4F, 0, KeyCode.O), (0x50, 0, KeyCode.P),
            (0x51, 0, KeyCode.Q), (0x52, 0, KeyCode.R), (0x53, 0, KeyCode.S), (0x54, 0, KeyCode.T),
            (0x55, 0, KeyCode.U), (0x56, 0, KeyCode.V), (0x57, 0, KeyCode.W), (0x58, 0, KeyCode.X),
            (0x59, 0, KeyCode.Y), (0x5A, 0, KeyCode.Z),

            // Top-row digits 0..9 (10)
            (0x30, 0, KeyCode.Digit0), (0x31, 0, KeyCode.Digit1), (0x32, 0, KeyCode.Digit2),
            (0x33, 0, KeyCode.Digit3), (0x34, 0, KeyCode.Digit4), (0x35, 0, KeyCode.Digit5),
            (0x36, 0, KeyCode.Digit6), (0x37, 0, KeyCode.Digit7), (0x38, 0, KeyCode.Digit8),
            (0x39, 0, KeyCode.Digit9),

            // Function keys F1..F12 (12)
            (0x70, 0, KeyCode.F1), (0x71, 0, KeyCode.F2), (0x72, 0, KeyCode.F3), (0x73, 0, KeyCode.F4),
            (0x74, 0, KeyCode.F5), (0x75, 0, KeyCode.F6), (0x76, 0, KeyCode.F7), (0x77, 0, KeyCode.F8),
            (0x78, 0, KeyCode.F9), (0x79, 0, KeyCode.F10), (0x7A, 0, KeyCode.F11), (0x7B, 0, KeyCode.F12),

            // Control, nav, editing (19)
            (0x1B, 0, KeyCode.Escape),
            (0x09, 0, KeyCode.Tab),
            (0x14, 0, KeyCode.CapsLock),
            (0x08, 0, KeyCode.Backspace),
            (0x0D, 0, KeyCode.Enter),
            (0x20, 0, KeyCode.Space),
            (0x2D, ExtendedKeyBit, KeyCode.Insert),
            (0x2E, ExtendedKeyBit, KeyCode.Delete),
            (0x24, ExtendedKeyBit, KeyCode.Home),
            (0x23, ExtendedKeyBit, KeyCode.End),
            (0x21, ExtendedKeyBit, KeyCode.PageUp),
            (0x22, ExtendedKeyBit, KeyCode.PageDown),
            (0x25, ExtendedKeyBit, KeyCode.LeftArrow),
            (0x27, ExtendedKeyBit, KeyCode.RightArrow),
            (0x26, ExtendedKeyBit, KeyCode.UpArrow),
            (0x28, ExtendedKeyBit, KeyCode.DownArrow),
            (0x2C, ExtendedKeyBit, KeyCode.PrintScreen),
            (0x91, 0, KeyCode.ScrollLock),
            (0x13, 0, KeyCode.Pause),

            // OEM punctuation (11)
            (0xC0, 0, KeyCode.OemTilde),
            (0xBD, 0, KeyCode.OemMinus),
            (0xBB, 0, KeyCode.OemPlus),
            (0xDB, 0, KeyCode.OemOpenBrackets),
            (0xDD, 0, KeyCode.OemCloseBrackets),
            (0xDC, 0, KeyCode.OemBackslash),
            (0xBA, 0, KeyCode.OemSemicolon),
            (0xDE, 0, KeyCode.OemQuotes),
            (0xBC, 0, KeyCode.OemComma),
            (0xBE, 0, KeyCode.OemPeriod),
            (0xBF, 0, KeyCode.OemQuestion),

            // Modifiers & Menu (9)
            (0x10, MakeKeyLParam(0x2A), KeyCode.LeftShift),
            (0x10, MakeKeyLParam(0x36), KeyCode.RightShift),
            (0x11, MakeKeyLParam(0x1D, extended: false), KeyCode.LeftControl),
            (0x11, MakeKeyLParam(0x1D, extended: true), KeyCode.RightControl),
            (0x12, MakeKeyLParam(0x38, extended: false), KeyCode.LeftAlt),
            (0x12, MakeKeyLParam(0x38, extended: true), KeyCode.RightAlt),
            (0x5B, ExtendedKeyBit, KeyCode.LeftMeta),
            (0x5C, ExtendedKeyBit, KeyCode.RightMeta),
            (0x5D, ExtendedKeyBit, KeyCode.Menu),

            // Numpad (17)
            (0x90, ExtendedKeyBit, KeyCode.NumLock),
            (0x60, 0, KeyCode.NumPad0), (0x61, 0, KeyCode.NumPad1), (0x62, 0, KeyCode.NumPad2),
            (0x63, 0, KeyCode.NumPad3), (0x64, 0, KeyCode.NumPad4), (0x65, 0, KeyCode.NumPad5),
            (0x66, 0, KeyCode.NumPad6), (0x67, 0, KeyCode.NumPad7), (0x68, 0, KeyCode.NumPad8),
            (0x69, 0, KeyCode.NumPad9),
            (0x6F, ExtendedKeyBit, KeyCode.NumPadDivide),
            (0x6A, 0, KeyCode.NumPadMultiply),
            (0x6D, 0, KeyCode.NumPadSubtract),
            (0x6B, 0, KeyCode.NumPadAdd),
            (0x6E, 0, KeyCode.NumPadDecimal),
            (0x0D, ExtendedKeyBit, KeyCode.NumPadEnter),
        };

        Assert.Equal(104, cases.Count);
        var mappedKeys = new HashSet<KeyCode>();
        foreach (var (vk, lParam, expected) in cases)
        {
            Assert.True(Win32InputMap.TryMapVirtualKey(vk, lParam, out var actual), $"Failed VK 0x{vk:X2}");
            Assert.Equal(expected, actual);
            mappedKeys.Add(actual);
        }

        var distinctEnumValues = Enum.GetValues<KeyCode>().Distinct().ToHashSet();
        Assert.Equal(104, distinctEnumValues.Count);
        Assert.Equal(distinctEnumValues, mappedKeys);

        Assert.Equal(KeyCode.F1, KeyCode.RenderDebugCycle);
        Assert.Equal(KeyCode.F2, KeyCode.DebugUiToggle);
        Assert.Equal(KeyCode.LeftShift, KeyCode.Shift);
        Assert.False(Win32InputMap.TryMapVirtualKey(0xFF, 0, out _));
    }

    [Fact]
    public void Win32InputMap_TryCombineSurrogate_PairsAndRecoversCleanly()
    {
        char? pending = null;

        Assert.True(Win32InputMap.TryCombineSurrogate(ref pending, 'A', out var ascii));
        Assert.Equal("A", ascii);
        Assert.Null(pending);

        // Surrogate pair: U+1F600 (D83D DE00)
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0xD83D, out var wait));
        Assert.Equal(string.Empty, wait);
        Assert.Equal('\uD83D', pending);

        Assert.True(Win32InputMap.TryCombineSurrogate(ref pending, 0xDE00, out var emoji));
        Assert.Equal("\uD83D\uDE00", emoji);
        Assert.Null(pending);

        // Lone low surrogate is discarded cleanly
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0xDE00, out var loneLow));
        Assert.Equal(string.Empty, loneLow);
        Assert.Null(pending);

        // Lone high surrogate followed by normal BMP char clears stale state and emits BMP char
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0xD83D, out _));
        Assert.True(Win32InputMap.TryCombineSurrogate(ref pending, 'z', out var recovered));
        Assert.Equal("z", recovered);
        Assert.Null(pending);

        // Back-to-back high surrogates replace pending with latest high surrogate
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0xD83C, out _));
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0xD83D, out _));
        Assert.True(Win32InputMap.TryCombineSurrogate(ref pending, 0xDE80, out var rocket));
        Assert.Equal("\uD83D\uDE80", rocket);
        Assert.Null(pending);

        // Out-of-range UTF-16 unit clears pending and returns false
        pending = '\uD83D';
        Assert.False(Win32InputMap.TryCombineSurrogate(ref pending, 0x110000, out _));
        Assert.Null(pending);
    }

    [Fact]
    public void Win32InputMap_ExtractXButton_Maps1And2AndRejectsOthers()
    {
        Assert.Equal(MouseButton.XButton1, Win32InputMap.ExtractXButton(new IntPtr(1 << 16)));
        Assert.Equal(MouseButton.XButton2, Win32InputMap.ExtractXButton(new IntPtr((2 << 16) | 0x0040)));
        Assert.Null(Win32InputMap.ExtractXButton(IntPtr.Zero));
        Assert.Null(Win32InputMap.ExtractXButton(new IntPtr(3 << 16)));
    }

    [Fact]
    public void GamepadState_NormalizeThumbstick_And_NormalizeTrigger_MatchRadialDeadzone()
    {
        Assert.Equal(Vector2.Zero, GamepadState.NormalizeThumbstick(0, 0, 7849));
        Assert.Equal(Vector2.Zero, GamepadState.NormalizeThumbstick(5000, 5000, 7849));

        var maxX = GamepadState.NormalizeThumbstick(short.MaxValue, 0, 7849);
        Assert.InRange(maxX.X, 0.9999f, 1.0001f);
        Assert.InRange(maxX.Y, -0.0001f, 0.0001f);

        var minX = GamepadState.NormalizeThumbstick(short.MinValue, 0, 7849);
        Assert.InRange(minX.X, -1.0001f, -0.9999f);
        Assert.InRange(minX.Y, -0.0001f, 0.0001f);

        var corner = GamepadState.NormalizeThumbstick(short.MaxValue, short.MaxValue, 7849);
        Assert.InRange(corner.Length(), 0.9999f, 1.0001f);

        var mid = GamepadState.NormalizeThumbstick(20308, 0, 7849);
        Assert.InRange(mid.X, 0.49f, 0.51f);

        Assert.Equal(0.0f, GamepadState.NormalizeTrigger(0, 30));
        Assert.Equal(0.0f, GamepadState.NormalizeTrigger(30, 30));
        Assert.InRange(GamepadState.NormalizeTrigger(255, 30), 0.9999f, 1.0001f);
        Assert.True(GamepadState.NormalizeTrigger(142, 30) > 0.49f && GamepadState.NormalizeTrigger(142, 30) < 0.51f);
    }

    [Fact]
    public void XInputGamepadPoller_StructLayouts_EdgeTracking_And_SafeNoOpPoll()
    {
        Assert.Equal(12, Marshal.SizeOf<XInputGamepadPoller.XInputGamepad>());
        Assert.Equal(16, Marshal.SizeOf<XInputGamepadPoller.XInputState>());

        using var poller = new XInputGamepadPoller();
        var input = new InputState();

        // Safe no-op on non-Windows / headless environments without XInput DLL
        poller.Poll(input);

        var raw1 = new XInputGamepadPoller.XInputGamepad
        {
            wButtons = (ushort)(GamepadButtons.A | GamepadButtons.DPadUp),
            bLeftTrigger = 255,
            bRightTrigger = 10,
            sThumbLX = short.MaxValue,
            sThumbLY = 0,
            sThumbRX = 0,
            sThumbRY = 0,
        };
        var state1 = poller.BuildGamepadState(0, connected: true, raw1);
        input.SetGamepad(0, in state1);
        Assert.True(input.Gamepads[0].IsConnected);
        Assert.Equal(GamepadButtons.A | GamepadButtons.DPadUp, input.Gamepads[0].PressedButtons);
        Assert.Equal(GamepadButtons.None, input.Gamepads[0].ReleasedButtons);
        Assert.Equal(1.0f, input.Gamepads[0].LeftTrigger, precision: 4);
        Assert.Equal(0.0f, input.Gamepads[0].RightTrigger, precision: 4);

        var raw2 = new XInputGamepadPoller.XInputGamepad
        {
            wButtons = (ushort)(GamepadButtons.A | GamepadButtons.B),
        };
        var state2 = poller.BuildGamepadState(0, connected: true, raw2);
        Assert.Equal(GamepadButtons.B, state2.PressedButtons);
        Assert.Equal(GamepadButtons.DPadUp, state2.ReleasedButtons);

        var disconnected = poller.BuildGamepadState(0, connected: false, default);
        Assert.False(disconnected.IsConnected);
        Assert.Equal(GamepadButtons.A | GamepadButtons.B, disconnected.ReleasedButtons);
    }

    [Fact]
    public void ThingParityEnums_MatchExactValues()
    {
        Assert.Equal(0u, (uint)KeyModifiers.None);
        Assert.Equal(1u, (uint)KeyModifiers.Shift);
        Assert.Equal(2u, (uint)KeyModifiers.Ctrl);
        Assert.Equal(4u, (uint)KeyModifiers.Alt);
        Assert.Equal(8u, (uint)KeyModifiers.Meta);

        Assert.Equal(0u, (uint)CursorShape.Default);
        Assert.Equal(1u, (uint)CursorShape.Pointer);
        Assert.Equal(2u, (uint)CursorShape.Text);
        Assert.Equal(3u, (uint)CursorShape.EwResize);
        Assert.Equal(4u, (uint)CursorShape.NsResize);
        Assert.Equal(5u, (uint)CursorShape.Grab);
        Assert.Equal(6u, (uint)CursorShape.Grabbing);
        Assert.Equal(7u, (uint)CursorShape.Move);
        Assert.Equal(8u, (uint)CursorShape.NotAllowed);
        Assert.Equal(9u, (uint)CursorShape.Crosshair);
        Assert.Equal(10u, (uint)CursorShape.NeswResize);
        Assert.Equal(11u, (uint)CursorShape.NwseResize);
    }

    [Fact]
    public void InputState_OrderedEvents_Modifiers_Buttons_Wheel_Cursor_Ime_And_Snapshot()
    {
        var input = new InputState();

        input.SetFocused(true);
        input.SetCursorInside(true);
        Assert.True(input.CursorInside);

        input.SetKey(KeyCode.RightShift, true);
        input.SetKey(KeyCode.LeftControl, true);
        input.SetKey(KeyCode.A, true);
        input.SetKey(KeyCode.A, true, isRepeat: true);
        input.AddTextString("\uD83D\uDE00");
        input.SetImeComposition("niho", 2, 4);
        input.SetMousePosition(new Vector2(40.0f, 25.0f));
        input.SetMouseButton(MouseButton.Left, true);
        input.SetMouseButton(MouseButton.Right, true);
        input.SetMouseButton(MouseButton.XButton1, true);
        input.SetMouseButton(MouseButton.XButton2, true);
        input.AddWheelDelta(new Vector2(0.5f, -1.5f), isLines: false);
        input.SetKey(KeyCode.A, false);
        input.SetMouseButton(MouseButton.XButton1, false);
        input.SetCursorInside(false);

        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Ctrl, input.Modifiers);
        Assert.True(input.IsKeyDown(KeyCode.RightShift));
        Assert.True(input.IsKeyPressed(KeyCode.A));
        Assert.True(input.IsKeyReleased(KeyCode.A));
        Assert.False(input.IsKeyDown(KeyCode.A));

        Assert.True(input.IsMouseDown(MouseButton.XButton2));
        Assert.True(input.IsMousePressed(MouseButton.XButton1));
        Assert.True(input.IsMouseReleased(MouseButton.XButton1));
        Assert.Equal(1u | 2u | 16u, input.MouseButtonMask);

        Assert.Equal(new Vector2(0.5f, -1.5f), input.WheelDelta2D);
        Assert.Equal(-1.5f, input.WheelDelta);
        Assert.False(input.CursorInside);
        Assert.True(input.Ime.Active);
        Assert.Equal("niho", input.Ime.Text);
        Assert.Equal(2, input.Ime.CursorStart);
        Assert.Equal(4, input.Ime.CursorEnd);
        Assert.Equal(["\uD83D\uDE00"], input.TextStrings);
        Assert.Equal(['\uD83D', '\uDE00'], input.TextInput);

        var kinds = input.PendingEvents.Select(e => e.Kind).ToArray();
        Assert.Equal(
            [
                InputEventKind.Focus,
                InputEventKind.KeyDown,
                InputEventKind.KeyDown,
                InputEventKind.KeyDown,
                InputEventKind.KeyDown,
                InputEventKind.Text,
                InputEventKind.Compose,
                InputEventKind.PointerMove,
                InputEventKind.PointerDown,
                InputEventKind.PointerDown,
                InputEventKind.PointerDown,
                InputEventKind.PointerDown,
                InputEventKind.Wheel,
                InputEventKind.KeyUp,
                InputEventKind.PointerUp,
                InputEventKind.CursorLeft,
            ],
            kinds);

        Assert.False(input.PendingEvents[3].Repeat);
        Assert.True(input.PendingEvents[4].Repeat);
        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Ctrl, input.PendingEvents[3].Modifiers);
        Assert.Equal("\uD83D\uDE00", input.PendingEvents[5].Text);
        Assert.False(input.PendingEvents[12].WheelIsLines);
        Assert.Equal(new Vector2(0.5f, -1.5f), input.PendingEvents[12].WheelDelta);

        var snapshot = input.WithoutInteractiveInput();
        Assert.Equal(new Vector2(40.0f, 25.0f), snapshot.MousePosition);
        Assert.Equal(Vector2.Zero, snapshot.MouseDelta);
        Assert.Equal(Vector2.Zero, snapshot.WheelDelta2D);
        Assert.Equal(KeyModifiers.None, snapshot.Modifiers);
        Assert.Equal(0u, snapshot.MouseButtonMask);
        Assert.Empty(snapshot.PendingEvents);
        Assert.Empty(snapshot.TextStrings);
        Assert.Empty(snapshot.TextInput);
        Assert.False(snapshot.Ime.Active);
        Assert.False(snapshot.IsFocused);
        Assert.False(snapshot.CursorInside);

        input.BeginFrame();
        Assert.Empty(input.PendingEvents);
        Assert.Empty(input.TextStrings);
        Assert.Empty(input.TextInput);
        Assert.Equal(Vector2.Zero, input.WheelDelta2D);
        Assert.False(input.IsKeyReleased(KeyCode.A));
        Assert.False(input.IsMouseReleased(MouseButton.XButton1));
        Assert.True(input.Ime.Active);

        input.ClearHeldInput();
        Assert.Equal(KeyModifiers.None, input.Modifiers);
        Assert.Equal(0u, input.MouseButtonMask);
        Assert.False(input.Ime.Active);
        Assert.Equal(string.Empty, input.Ime.Text);
    }

    [Fact]
    public void InputState_RepeatWithoutDown_DoesNotTriggerPressed_And_DuplicateMouseDownEmitsOnce()
    {
        var input = new InputState();

        input.SetKey(KeyCode.K, true, isRepeat: true);
        Assert.True(input.IsKeyDown(KeyCode.K));
        Assert.False(input.IsKeyPressed(KeyCode.K));
        Assert.Single(input.PendingEvents);
        Assert.True(input.PendingEvents[0].Repeat);

        input.BeginFrame();
        input.SetMouseButton(MouseButton.Left, true);
        input.SetMouseButton(MouseButton.Left, true);

        Assert.True(input.IsMouseDown(MouseButton.Left));
        Assert.True(input.IsMousePressed(MouseButton.Left));
        Assert.Single(input.PendingEvents);
        Assert.Equal(InputEventKind.PointerDown, input.PendingEvents[0].Kind);
    }

    [Fact]
    public void XInputGamepadPoller_UnfocusedPollClearsState_And_CandidateFormMatchesWin32Abi()
    {
        Assert.Equal(32, Marshal.SizeOf<Win32Window.CANDIDATEFORM>());

        using var poller = new XInputGamepadPoller();
        var input = new InputState();
        input.SetFocused(true);

        var rawHeld = new XInputGamepadPoller.XInputGamepad
        {
            wButtons = (ushort)GamepadButtons.A,
            bLeftTrigger = 255,
            sThumbLX = short.MaxValue,
        };
        var activeState = poller.BuildGamepadState(0, connected: true, rawHeld);
        input.SetGamepad(0, in activeState);
        Assert.True(input.Gamepads[0].IsConnected);
        Assert.Equal(GamepadButtons.A, input.Gamepads[0].Buttons);

        // Losing focus and polling clears both InputState gamepad slot and poller's prevButtons
        input.SetFocused(false);
        poller.Poll(input);
        Assert.False(input.Gamepads[0].IsConnected);
        Assert.Equal(GamepadButtons.None, input.Gamepads[0].Buttons);

        // Refocusing while A is held treats A as freshly pressed (prevButtons was cleared)
        input.SetFocused(true);
        var refocusedState = poller.BuildGamepadState(0, connected: true, rawHeld);
        Assert.Equal(GamepadButtons.A, refocusedState.PressedButtons);
    }
}
