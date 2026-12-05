using System.Buffers.Binary;
using System.Text;
using System.Windows.Input;

namespace ControlPhone.Scrcpy;

/// <summary>scrcpy 5.0 UHID protocol and standard USB HID report layouts.
/// Wire format: scrcpy v5.0 ControlMessageReader.java. Descriptors follow USB HID 1.11.
/// </summary>
public static class HidPackets
{
    public const ushort KeyboardId = 1, MouseId = 2;
    public const string KeyboardName = "ControlPhone HID Keyboard", MouseName = "ControlPhone HID Mouse";
    public const byte CreateType = 12, InputType = 13, DestroyType = 14;
    // 8-byte boot keyboard: modifiers, reserved, six keys. LED output is accepted by ControlLoop.
    static readonly byte[] KeyboardDescriptor = [
        0x05,0x01, 0x09,0x06, 0xA1,0x01, 0x05,0x07,
        0x19,0xE0, 0x29,0xE7, 0x15,0x00, 0x25,0x01,
        0x75,0x01, 0x95,0x08, 0x81,0x02,
        0x75,0x08, 0x95,0x01, 0x81,0x01,
        0x05,0x08, 0x19,0x01, 0x29,0x05, 0x75,0x01, 0x95,0x05, 0x91,0x02,
        0x75,0x03, 0x95,0x01, 0x91,0x01,
        0x05,0x07, 0x19,0x00, 0x29,0x65, 0x15,0x00, 0x25,0x65,
        0x75,0x08, 0x95,0x06, 0x81,0x00, 0xC0
    ];
    // 5-byte relative mouse: buttons, X, Y, vertical wheel, AC Pan (horizontal wheel).
    static readonly byte[] MouseDescriptor = [
        0x05,0x01, 0x09,0x02, 0xA1,0x01, 0x09,0x01, 0xA1,0x00,
        0x05,0x09, 0x19,0x01, 0x29,0x05, 0x15,0x00, 0x25,0x01,
        0x95,0x05, 0x75,0x01, 0x81,0x02, 0x95,0x01, 0x75,0x03, 0x81,0x01,
        0x05,0x01, 0x09,0x30, 0x09,0x31, 0x09,0x38,
        0x15,0x81, 0x25,0x7F, 0x75,0x08, 0x95,0x03, 0x81,0x06,
        0x05,0x0C, 0x0A,0x38,0x02, 0x15,0x81, 0x25,0x7F, 0x75,0x08, 0x95,0x01, 0x81,0x06,
        0xC0, 0xC0
    ];

    static byte[] Create(ushort id, string name, byte[] descriptor)
    {
        byte[] n = Encoding.UTF8.GetBytes(name);
        if (n.Length > 127) throw new ArgumentOutOfRangeException(nameof(name));
        byte[] b = new byte[10 + n.Length + descriptor.Length];
        b[0] = CreateType;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), id);
        // vendor/product ids = 0 (virtual HID, not impersonating a real product).
        b[7] = (byte)n.Length;
        n.CopyTo(b, 8);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8 + n.Length), (ushort)descriptor.Length);
        descriptor.CopyTo(b, 10 + n.Length);
        return b;
    }
    public static byte[] CreateKeyboard() => Create(KeyboardId, KeyboardName, KeyboardDescriptor);
    public static byte[] CreateMouse() => Create(MouseId, MouseName, MouseDescriptor);
    public static byte[] Input(ushort id, byte[] report)
    {
        byte[] b = new byte[5 + report.Length];
        b[0] = InputType;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), id);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(3), checked((ushort)report.Length));
        report.CopyTo(b, 5);
        return b;
    }
    public static byte[] Destroy(ushort id)
    {
        byte[] b = [DestroyType, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), id);
        return b;
    }
    public static byte[] Mouse(byte buttons, int dx, int dy, int wheel = 0, int pan = 0) =>
        Input(MouseId, [(byte)(buttons & 0x1f), Signed(dx), Signed(dy), Signed(wheel), Signed(pan)]);
    static byte Signed(int v) => unchecked((byte)(sbyte)Math.Clamp(v, -127, 127));

    // Map physical WPF key events to the USB keyboard usage page (US physical key positions).
    // Android's configured physical keyboard layout determines the resulting characters.
    public static byte Usage(Key key)
    {
        if (key >= Key.A && key <= Key.Z) return (byte)(4 + (key - Key.A));
        if (key >= Key.D1 && key <= Key.D9) return (byte)(0x1e + (key - Key.D1));
        if (key >= Key.F1 && key <= Key.F12) return (byte)(0x3a + (key - Key.F1));
        if (key >= Key.NumPad1 && key <= Key.NumPad9) return (byte)(0x59 + (key - Key.NumPad1));
        return key switch
        {
            Key.D0 => 0x27, Key.Enter => 0x28, Key.Escape => 0x29, Key.Back => 0x2a,
            Key.Tab => 0x2b, Key.Space => 0x2c, Key.OemMinus => 0x2d, Key.OemPlus => 0x2e,
            Key.Oem4 => 0x2f, Key.Oem6 => 0x30, Key.Oem5 => 0x31, Key.Oem1 => 0x33,
            Key.Oem7 => 0x34, Key.Oem3 => 0x35, Key.OemComma => 0x36, Key.OemPeriod => 0x37,
            Key.Oem2 => 0x38, Key.CapsLock => 0x39,
            Key.Snapshot => 0x46, Key.Scroll => 0x47, Key.Pause => 0x48, Key.Insert => 0x49,
            Key.Home => 0x4a, Key.PageUp => 0x4b, Key.Delete => 0x4c, Key.End => 0x4d,
            Key.PageDown => 0x4e, Key.Right => 0x4f, Key.Left => 0x50, Key.Down => 0x51,
            Key.Up => 0x52, Key.NumLock => 0x53, Key.Divide => 0x54, Key.Multiply => 0x55,
            Key.Subtract => 0x56, Key.Add => 0x57, Key.NumPad0 => 0x62, Key.Decimal => 0x63,
            Key.Oem102 => 0x64, Key.Apps => 0x65,
            Key.LeftCtrl => 0xe0, Key.LeftShift => 0xe1, Key.LeftAlt => 0xe2, Key.LWin => 0xe3,
            Key.RightCtrl => 0xe4, Key.RightShift => 0xe5, Key.RightAlt => 0xe6, Key.RWin => 0xe7,
            _ => 0
        };
    }
}

/// <summary>One keyboard state per captured group. Repeat is generated by Android while a key is held.</summary>
public sealed class HidKeyboardState
{
    readonly SortedSet<byte> pressed = [];
    byte modifiers;
    public byte[]? Change(byte usage, bool down)
    {
        if (usage >= 0xe0 && usage <= 0xe7)
        {
            byte bit = (byte)(1 << (usage - 0xe0));
            byte next = down ? (byte)(modifiers | bit) : (byte)(modifiers & ~bit);
            if (next == modifiers) return null;
            modifiers = next;
        }
        else
        {
            if (usage == 0 || usage > 0x65) return null;
            if (!(down ? pressed.Add(usage) : pressed.Remove(usage))) return null;
        }
        byte[] report = new byte[8];
        report[0] = modifiers;
        if (pressed.Count > 6) Array.Fill(report, (byte)1, 2, 6);
        else { int i = 2; foreach (var k in pressed) report[i++] = k; }
        return HidPackets.Input(HidPackets.KeyboardId, report);
    }
}
