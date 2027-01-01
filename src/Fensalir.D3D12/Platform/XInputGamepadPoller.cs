using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts.Input;

namespace Fensalir.D3D12.Platform;

internal sealed unsafe class XInputGamepadPoller : IDisposable
{
    internal const short LeftThumbDeadzone = 7849;
    internal const short RightThumbDeadzone = 8689;
    internal const byte TriggerThreshold = 30;
    private const int MaxSlots = 4;

    private readonly IntPtr libraryHandle;
    private readonly delegate* unmanaged[Stdcall]<uint, XInputState*, uint> getState;
    private readonly GamepadButtons[] prevButtons = new GamepadButtons[MaxSlots];
    private bool disposed;

    public XInputGamepadPoller()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!NativeLibrary.TryLoad("xinput1_4.dll", out libraryHandle)
            && !NativeLibrary.TryLoad("xinput9_1_0.dll", out libraryHandle))
        {
            libraryHandle = IntPtr.Zero;
            return;
        }

        if (NativeLibrary.TryGetExport(libraryHandle, "XInputGetState", out var proc) && proc != IntPtr.Zero)
        {
            getState = (delegate* unmanaged[Stdcall]<uint, XInputState*, uint>)proc;
        }
        else
        {
            NativeLibrary.Free(libraryHandle);
            libraryHandle = IntPtr.Zero;
        }
    }

    public bool IsAvailable => getState != null;

    public void Poll(InputState input)
    {
        if (disposed)
        {
            return;
        }

        if (!input.IsFocused)
        {
            ResetState(input);
            return;
        }

        if (getState == null)
        {
            return;
        }

        for (uint slot = 0; slot < MaxSlots; slot++)
        {
            XInputState rawState = default;
            var result = getState(slot, &rawState);
            var connected = result == 0;
            var state = BuildGamepadState((int)slot, connected, rawState.Gamepad);
            input.SetGamepad((int)slot, in state);
        }
    }

    internal void ResetState(InputState input)
    {
        for (var slot = 0; slot < MaxSlots; slot++)
        {
            var previous = prevButtons[slot];
            prevButtons[slot] = GamepadButtons.None;
            if (previous != GamepadButtons.None
                || input.Gamepads[slot].IsConnected
                || input.Gamepads[slot].Buttons != GamepadButtons.None)
            {
                var cleared = new GamepadState(
                    IsConnected: false,
                    Buttons: GamepadButtons.None,
                    PressedButtons: GamepadButtons.None,
                    ReleasedButtons: previous,
                    LeftStick: Vector2.Zero,
                    RightStick: Vector2.Zero,
                    LeftTrigger: 0.0f,
                    RightTrigger: 0.0f);
                input.SetGamepad(slot, in cleared);
            }
        }
    }

    internal GamepadState BuildGamepadState(int slot, bool connected, in XInputGamepad raw)
    {
        var previous = prevButtons[slot];
        if (!connected)
        {
            prevButtons[slot] = GamepadButtons.None;
            return new GamepadState(
                IsConnected: false,
                Buttons: GamepadButtons.None,
                PressedButtons: GamepadButtons.None,
                ReleasedButtons: previous,
                LeftStick: Vector2.Zero,
                RightStick: Vector2.Zero,
                LeftTrigger: 0.0f,
                RightTrigger: 0.0f);
        }

        var buttons = (GamepadButtons)raw.wButtons;
        var pressed = buttons & ~previous;
        var released = previous & ~buttons;
        prevButtons[slot] = buttons;

        return new GamepadState(
            IsConnected: true,
            Buttons: buttons,
            PressedButtons: pressed,
            ReleasedButtons: released,
            LeftStick: GamepadState.NormalizeThumbstick(raw.sThumbLX, raw.sThumbLY, LeftThumbDeadzone),
            RightStick: GamepadState.NormalizeThumbstick(raw.sThumbRX, raw.sThumbRY, RightThumbDeadzone),
            LeftTrigger: GamepadState.NormalizeTrigger(raw.bLeftTrigger, TriggerThreshold),
            RightTrigger: GamepadState.NormalizeTrigger(raw.bRightTrigger, TriggerThreshold));
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (libraryHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(libraryHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }
}
