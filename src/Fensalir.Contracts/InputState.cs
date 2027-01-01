using System.Numerics;

namespace Fensalir.Contracts.Input;

public sealed class InputState
{
    private readonly HashSet<KeyCode> downKeys = [];
    private readonly HashSet<KeyCode> pressedKeys = [];
    private readonly HashSet<KeyCode> releasedKeys = [];
    private readonly HashSet<MouseButton> downMouseButtons = [];
    private readonly HashSet<MouseButton> pressedMouseButtons = [];
    private readonly HashSet<MouseButton> releasedMouseButtons = [];
    private readonly List<char> textInput = [];
    private readonly List<string> textStrings = [];
    private readonly List<InputEventRecord> pendingEvents = [];
    private readonly GamepadState[] gamepads = new GamepadState[4];

    public Vector2 MousePosition { get; private set; }

    public Vector2 MouseDelta { get; private set; }

    public Vector2 RawMouseDelta { get; private set; }

    public Vector2 WheelDelta2D { get; private set; }

    public float WheelDelta => WheelDelta2D.Y;

    public KeyModifiers Modifiers { get; private set; }

    public uint MouseButtonMask { get; private set; }

    public bool IsPointerLocked { get; private set; }

    public bool IsFocused { get; private set; }

    public bool CursorInside { get; private set; }

    public ImeComposition Ime { get; private set; } = new(false, string.Empty, null, null);

    public IReadOnlyList<char> TextInput => textInput;

    public IReadOnlyList<string> TextStrings => textStrings;

    public IReadOnlyList<InputEventRecord> PendingEvents => pendingEvents;

    public ReadOnlySpan<GamepadState> Gamepads => gamepads;

    public bool LeftMouseDown => IsMouseDown(MouseButton.Left);

    public bool MiddleMouseDown => IsMouseDown(MouseButton.Middle);

    public bool RightMouseDown => IsMouseDown(MouseButton.Right);

    public bool IsKeyDown(KeyCode key) => downKeys.Contains(key);

    public bool IsKeyPressed(KeyCode key) => pressedKeys.Contains(key);

    public bool IsKeyReleased(KeyCode key) => releasedKeys.Contains(key);

    public bool IsMouseDown(MouseButton button) => downMouseButtons.Contains(button);

    public bool IsMousePressed(MouseButton button) => pressedMouseButtons.Contains(button);

    public bool IsMouseReleased(MouseButton button) => releasedMouseButtons.Contains(button);

    public void BeginFrame()
    {
        MouseDelta = Vector2.Zero;
        RawMouseDelta = Vector2.Zero;
        WheelDelta2D = Vector2.Zero;
        pressedKeys.Clear();
        releasedKeys.Clear();
        pressedMouseButtons.Clear();
        releasedMouseButtons.Clear();
        textInput.Clear();
        textStrings.Clear();
        pendingEvents.Clear();

        for (var i = 0; i < gamepads.Length; i++)
        {
            gamepads[i] = gamepads[i] with
            {
                PressedButtons = GamepadButtons.None,
                ReleasedButtons = GamepadButtons.None,
            };
        }
    }

    public void AddRawMouseDelta(Vector2 delta)
    {
        RawMouseDelta += delta;
    }

    public void SetPointerLocked(bool locked)
    {
        IsPointerLocked = locked;
        if (!locked)
        {
            RawMouseDelta = Vector2.Zero;
        }
    }

    public void SetFocused(bool focused)
    {
        var changed = IsFocused != focused;
        IsFocused = focused;
        if (!focused)
        {
            ClearHeldInput();
            SetPointerLocked(false);
        }

        if (changed)
        {
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.Focus,
                Modifiers: Modifiers,
                Focused: focused));
        }
    }

    public void SetCursorInside(bool inside)
    {
        var wasInside = CursorInside;
        CursorInside = inside;
        if (wasInside && !inside)
        {
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.CursorLeft,
                Modifiers: Modifiers,
                Position: MousePosition,
                ButtonMask: MouseButtonMask));
        }
    }

    public void ClearHeldInput()
    {
        downKeys.Clear();
        pressedKeys.Clear();
        releasedKeys.Clear();
        downMouseButtons.Clear();
        pressedMouseButtons.Clear();
        releasedMouseButtons.Clear();
        textInput.Clear();
        textStrings.Clear();
        pendingEvents.Clear();
        MouseDelta = Vector2.Zero;
        RawMouseDelta = Vector2.Zero;
        WheelDelta2D = Vector2.Zero;
        Modifiers = KeyModifiers.None;
        MouseButtonMask = 0;
        Ime = new ImeComposition(false, string.Empty, null, null);
        Array.Clear(gamepads);
    }

    public void SetMousePosition(Vector2 position)
    {
        MouseDelta += position - MousePosition;
        MousePosition = position;
        pendingEvents.Add(new InputEventRecord(
            InputEventKind.PointerMove,
            Modifiers: Modifiers,
            Position: position,
            ButtonMask: MouseButtonMask));
    }

    public void AddWheelDelta(float delta) => AddWheelDelta(new Vector2(0.0f, delta), isLines: true);

    public void AddWheelDelta(Vector2 delta, bool isLines = true)
    {
        WheelDelta2D += delta;
        pendingEvents.Add(new InputEventRecord(
            InputEventKind.Wheel,
            Modifiers: Modifiers,
            Position: MousePosition,
            ButtonMask: MouseButtonMask,
            WheelDelta: delta,
            WheelIsLines: isLines));
    }

    public void SetMouseButton(MouseButton button, bool isDown)
    {
        if (isDown)
        {
            if (!downMouseButtons.Contains(button))
            {
                pressedMouseButtons.Add(button);
            }

            downMouseButtons.Add(button);
            UpdateMouseButtonMask();
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.PointerDown,
                Modifiers: Modifiers,
                Position: MousePosition,
                MouseButton: button,
                ButtonMask: MouseButtonMask));
        }
        else if (downMouseButtons.Remove(button))
        {
            releasedMouseButtons.Add(button);
            UpdateMouseButtonMask();
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.PointerUp,
                Modifiers: Modifiers,
                Position: MousePosition,
                MouseButton: button,
                ButtonMask: MouseButtonMask));
        }
    }

    public void SetKey(KeyCode key, bool isDown, bool isRepeat = false)
    {
        if (isDown)
        {
            if (!downKeys.Contains(key))
            {
                pressedKeys.Add(key);
            }

            downKeys.Add(key);
            UpdateModifiers();
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.KeyDown,
                KeyCode: key,
                Modifiers: Modifiers,
                Repeat: isRepeat));
        }
        else if (downKeys.Remove(key))
        {
            releasedKeys.Add(key);
            UpdateModifiers();
            pendingEvents.Add(new InputEventRecord(
                InputEventKind.KeyUp,
                KeyCode: key,
                Modifiers: Modifiers));
        }
    }

    public void AddTextInput(char value)
    {
        textInput.Add(value);
        var text = value.ToString();
        textStrings.Add(text);
        pendingEvents.Add(new InputEventRecord(
            InputEventKind.Text,
            Modifiers: Modifiers,
            Text: text));
    }

    public void AddTextString(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        textStrings.Add(text);
        for (var i = 0; i < text.Length; i++)
        {
            textInput.Add(text[i]);
        }

        pendingEvents.Add(new InputEventRecord(
            InputEventKind.Text,
            Modifiers: Modifiers,
            Text: text));
    }

    public void SetImeComposition(string text, int? cursorStart, int? cursorEnd, bool active = true)
    {
        var normalized = text ?? string.Empty;
        Ime = new ImeComposition(active, normalized, cursorStart, cursorEnd);
        pendingEvents.Add(new InputEventRecord(
            InputEventKind.Compose,
            Modifiers: Modifiers,
            Text: normalized,
            CursorStart: cursorStart,
            CursorEnd: cursorEnd));
    }

    public void SetGamepad(int index, in GamepadState state)
    {
        if ((uint)index >= (uint)gamepads.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Gamepad index must be between 0 and 3.");
        }

        gamepads[index] = state;
    }

    public InputState WithoutInteractiveInput()
    {
        var snapshot = new InputState
        {
            MousePosition = MousePosition,
        };
        return snapshot;
    }

    private void UpdateModifiers()
    {
        var modifiers = KeyModifiers.None;
        if (downKeys.Contains(KeyCode.LeftShift) || downKeys.Contains(KeyCode.RightShift))
        {
            modifiers |= KeyModifiers.Shift;
        }

        if (downKeys.Contains(KeyCode.LeftControl) || downKeys.Contains(KeyCode.RightControl))
        {
            modifiers |= KeyModifiers.Ctrl;
        }

        if (downKeys.Contains(KeyCode.LeftAlt) || downKeys.Contains(KeyCode.RightAlt))
        {
            modifiers |= KeyModifiers.Alt;
        }

        if (downKeys.Contains(KeyCode.LeftMeta) || downKeys.Contains(KeyCode.RightMeta))
        {
            modifiers |= KeyModifiers.Meta;
        }

        Modifiers = modifiers;
    }

    private void UpdateMouseButtonMask()
    {
        uint mask = 0;
        foreach (var button in downMouseButtons)
        {
            mask |= button switch
            {
                MouseButton.Left => 1u,
                MouseButton.Right => 2u,
                MouseButton.Middle => 4u,
                MouseButton.XButton1 => 8u,
                MouseButton.XButton2 => 16u,
                _ => 0u,
            };
        }

        MouseButtonMask = mask;
    }
}

public enum MouseButton
{
    Left = 0,
    Middle = 1,
    Right = 2,
    XButton1 = 3,
    XButton2 = 4,
}

[Flags]
public enum KeyModifiers : uint
{
    None = 0,
    Shift = 1,
    Ctrl = 2,
    Alt = 4,
    Meta = 8,
}

public enum CursorShape : uint
{
    Default = 0,
    Pointer = 1,
    Text = 2,
    EwResize = 3,
    NsResize = 4,
    Grab = 5,
    Grabbing = 6,
    Move = 7,
    NotAllowed = 8,
    Crosshair = 9,
    NeswResize = 10,
    NwseResize = 11,
}

public enum InputEventKind
{
    KeyDown,
    KeyUp,
    Text,
    Compose,
    PointerMove,
    PointerDown,
    PointerUp,
    Wheel,
    Focus,
    CursorLeft,
}

public readonly record struct InputEventRecord(
    InputEventKind Kind,
    KeyCode KeyCode = default,
    KeyModifiers Modifiers = KeyModifiers.None,
    bool Repeat = false,
    string? Text = null,
    int? CursorStart = null,
    int? CursorEnd = null,
    Vector2 Position = default,
    MouseButton MouseButton = MouseButton.Left,
    uint ButtonMask = 0,
    Vector2 WheelDelta = default,
    bool WheelIsLines = true,
    bool Focused = false);

public readonly record struct ImeComposition(bool Active, string Text, int? CursorStart, int? CursorEnd);

[Flags]
public enum GamepadButtons : ushort
{
    None = 0,
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

public readonly record struct GamepadState(
    bool IsConnected,
    GamepadButtons Buttons,
    GamepadButtons PressedButtons,
    GamepadButtons ReleasedButtons,
    Vector2 LeftStick,
    Vector2 RightStick,
    float LeftTrigger,
    float RightTrigger)
{
    public static Vector2 NormalizeThumbstick(short x, short y, short deadzone)
    {
        float fx = x;
        float fy = y;
        var magnitude = MathF.Sqrt(fx * fx + fy * fy);
        var dz = Math.Max(0, (int)deadzone);
        const float MaxRange = 32767.0f;

        if (magnitude <= dz || magnitude == 0.0f || dz >= MaxRange)
        {
            return Vector2.Zero;
        }

        var clampedMagnitude = MathF.Min(magnitude, MaxRange);
        var normalizedMagnitude = Math.Clamp((clampedMagnitude - dz) / (MaxRange - dz), 0.0f, 1.0f);
        return new Vector2(fx / magnitude, fy / magnitude) * normalizedMagnitude;
    }

    public static float NormalizeTrigger(byte value, byte threshold)
    {
        if (value <= threshold || threshold == byte.MaxValue)
        {
            return 0.0f;
        }

        return Math.Clamp((value - threshold) / (float)(byte.MaxValue - threshold), 0.0f, 1.0f);
    }
}

public enum KeyCode
{
    // Letters (A-Z)
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J,
    K,
    L,
    M,
    N,
    O,
    P,
    Q,
    R,
    S,
    T,
    U,
    V,
    W,
    X,
    Y,
    Z,

    // Top-row digits (0-9)
    Digit0,
    Digit1,
    Digit2,
    Digit3,
    Digit4,
    Digit5,
    Digit6,
    Digit7,
    Digit8,
    Digit9,

    // Function keys (F1-F12)
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,

    // Control, navigation, and editing keys
    Escape,
    Tab,
    CapsLock,
    Backspace,
    Enter,
    Space,
    Insert,
    Delete,
    Home,
    End,
    PageUp,
    PageDown,
    LeftArrow,
    RightArrow,
    UpArrow,
    DownArrow,
    PrintScreen,
    ScrollLock,
    Pause,

    // OEM punctuation keys (US ANSI-104)
    OemTilde,
    OemMinus,
    OemPlus,
    OemOpenBrackets,
    OemCloseBrackets,
    OemBackslash,
    OemSemicolon,
    OemQuotes,
    OemComma,
    OemPeriod,
    OemQuestion,

    // Modifiers and Menu
    LeftShift,
    RightShift,
    LeftControl,
    RightControl,
    LeftAlt,
    RightAlt,
    LeftMeta,
    RightMeta,
    Menu,

    // Numpad
    NumLock,
    NumPad0,
    NumPad1,
    NumPad2,
    NumPad3,
    NumPad4,
    NumPad5,
    NumPad6,
    NumPad7,
    NumPad8,
    NumPad9,
    NumPadDivide,
    NumPadMultiply,
    NumPadSubtract,
    NumPadAdd,
    NumPadDecimal,
    NumPadEnter,

    // Source-compatibility aliases (kept at end so earlier enum ordinals stay dense 0..103).
    // Note: Shift aliases LeftShift; check (Modifiers & KeyModifiers.Shift) != 0 or both LeftShift/RightShift to match either Shift key.
    RenderDebugCycle = F1,
    DebugUiToggle = F2,
    Shift = LeftShift,
}
