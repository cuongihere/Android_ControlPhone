using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using ControlPhone.Core;
using ControlPhone.Scrcpy;

namespace ControlPhone;

public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)]
    struct HidPoint { public int X, Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out HidPoint point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetCursorPos(int x, int y);

    sealed class HidCapture
    {
        public required FrameworkElement Box;
        public required List<(PhoneDevice Device, ScrcpySession Session)> Targets;
        public required HidPoint Center;
        public required HidPoint Original;
        public Cursor? PreviousCursor;
        public byte Buttons;
        public bool IgnoreInitialUp = true;
        public bool CopyPending;
        public int WheelRemainder;
        public HidKeyboardState Keyboard = new();
    }
    HidCapture? hidCapture;
    readonly DispatcherTimer hidWatch = new() { Interval = TimeSpan.FromMilliseconds(250) };

    void InitHidInput()
    {
        PreviewMouseDown += HidMouseDown;
        PreviewMouseMove += HidMouseMove;
        PreviewMouseUp += HidMouseUp;
        PreviewMouseWheel += HidMouseWheel;
        LostMouseCapture += (_, _) =>
        {
            if (hidCapture is { } c && Mouse.Captured != c.Box) ReleaseHidCapture();
        };
        Deactivated += (_, _) => ReleaseHidCapture();
        hidWatch.Tick += (_, _) => { _ = ValidHidCapture(); };
    }

    void SetHidMode(List<string> ids, bool enabled)
    {
        ReleaseHidCapture();
        FlushText();
        int n = 0;
        foreach (string id in ids.Distinct())
            if (manager.Get(id) is { Pending: false } d)
            {
                Store.Meta(id).HidControl = enabled;
                d.Changed();
                n++;
            }
        if (n == 0) return;
        Store.Save();
        UpdateViewerHead();
        Ui.Toast(enabled
            ? $"UHID: {n} máy. Click màn hình để giữ chuột; Esc để trả chuột về PC."
            : $"SDK: {n} máy. Điều khiển cảm ứng như trước.", "ok", 5000);
    }

    void ShowHidModeMenu(List<string> ids)
    {
        if (ids.Count == 0) return;
        Ui.ShowMenu([
            new MenuSpec("SDK — điều khiển cảm ứng", "phone", () => SetHidMode(ids, false)),
            new MenuSpec("UHID — chuột + bàn phím vật lý (Xiaomi)", "keyboard", () => SetHidMode(ids, true))
        ]);
    }

    bool CheckSdkGroup(List<PhoneDevice> targets)
    {
        if (!targets.Any(d => d.UseHid)) return true;
        Ui.Toast(targets.All(d => d.UseHid)
            ? "UHID: click màn hình để giữ chuột trước khi điều khiển."
            : "Nhóm đang trộn SDK và UHID. Chọn cùng chế độ cho cả nhóm hoặc tắt đồng bộ (F3).", "err", 5000);
        return false;
    }

    void BeginHidCapture(PhoneDevice d, FrameworkElement box)
    {
        if (hidCapture != null) return;
        var targets = TargetsFor(d);
        if (targets.Any(x => !x.UseHid || x.InRecovery))
        {
            Ui.Toast("Chọn cùng chế độ UHID cho cả nhóm hoặc tắt đồng bộ (F3).", "err", 5000);
            return;
        }
        var sessions = new List<(PhoneDevice Device, ScrcpySession Session)>();
        foreach (var x in targets)
        {
            if (x.ControlSession is not { Running: true } s)
            {
                Ui.Toast($"#{x.Num:00}: luồng điều khiển chưa sẵn sàng.", "err");
                return;
            }
            sessions.Add((x, s));
        }
        if (sessions.Count == 0 || !GetCursorPos(out var old)) return;
        Point center = box.PointToScreen(new Point(box.ActualWidth / 2, box.ActualHeight / 2));
        var c = new HidCapture
        {
            Box = box, Targets = sessions, Original = old,
            Center = new HidPoint { X = (int)Math.Round(center.X), Y = (int)Math.Round(center.Y) },
            PreviousCursor = Mouse.OverrideCursor
        };
        FlushText();
        if (!Mouse.Capture(box, CaptureMode.Element)) { Ui.Toast("Không giữ được chuột.", "err"); return; }
        hidCapture = c;
        Mouse.OverrideCursor = Cursors.None;
        if (!SetCursorPos(c.Center.X, c.Center.Y))
        {
            ReleaseHidCapture("Không lấy được chuyển động chuột.");
            return;
        }
        // Each control socket owns its two virtual devices. No second scrcpy process.
        foreach (var (_, session) in c.Targets)
        {
            if (!session.Send(HidPackets.CreateKeyboard()) || !session.Send(HidPackets.CreateMouse()))
            {
                ReleaseHidCapture("Không tạo được thiết bị UHID.");
                return;
            }
        }
        hidWatch.Start();
        Ui.Toast($"UHID: đang điều khiển {sessions.Count} máy. Nhấn Esc để thoát.", "ok", 6000);
        _ = VerifyHidAsync(c);
    }

    async Task VerifyHidAsync(HidCapture c)
    {
        // CREATE has no protocol acknowledgement. Android input-device enumeration is a best-effort diagnostic.
        await Task.Delay(1000);
        if (hidCapture != c) return;
        var results = await Task.WhenAll(c.Targets.Select(async target =>
        {
            try
            {
                string info = await ControlPhone.Adb.AdbClient.ShellAsync(target.Session.Addr,
                    "dumpsys input | grep -F 'ControlPhone HID' ", 6000);
                return (target.Device, Found: info.Contains(HidPackets.KeyboardName) && info.Contains(HidPackets.MouseName));
            }
            catch { return (target.Device, Found: false); }
        }));
        if (hidCapture != c) return;
        var missing = results.Where(x => !x.Found).Select(x => $"#{x.Device.Num:00}").ToArray();
        if (missing.Length > 0)
            Ui.Toast($"UHID chưa xác minh được trên {string.Join(", ", missing)}. Nếu không điều khiển được, kiểm tra Android/ROM.", "err", 6500);
    }

    HidCapture? ValidHidCapture()
    {
        if (hidCapture is not { } c) return null;
        if (Mouse.Captured != c.Box || !c.Box.IsVisible || !IsActive)
        {
            ReleaseHidCapture();
            return null;
        }
        if (c.Targets.Any(x => !x.Device.UseHid || !x.Session.Running || x.Device.ControlSession != x.Session))
        {
            var why = "Phiên điều khiển thay đổi hoặc UHID không khả dụng. Click màn hình để kết nối lại.";
            LogHidFailure(c);
            ReleaseHidCapture(why);
            return null;
        }
        return c;
    }

    static void LogHidFailure(HidCapture c)
    {
        try
        {
            var dir = Path.Combine(Store.DataDir, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "uhid.log"), DateTime.Now.ToString("s") + Environment.NewLine +
                string.Join(Environment.NewLine, c.Targets.Select(t => $"{t.Device.Id}: {t.Session.LogText}")) + Environment.NewLine);
        }
        catch { }
    }

    void ReleaseHidCapture(string? reason = null)
    {
        if (hidCapture is not { } c) return;
        hidCapture = null; // prevent recursion from LostMouseCapture and synthetic mouse moves
        hidWatch.Stop();
        foreach (var (_, s) in c.Targets)
        {
            s.Send(HidPackets.Mouse(0, 0, 0));
            s.Send(HidPackets.Input(HidPackets.KeyboardId, new byte[8]));
            s.Send(HidPackets.Destroy(HidPackets.MouseId));
            s.Send(HidPackets.Destroy(HidPackets.KeyboardId));
        }
        Mouse.OverrideCursor = c.PreviousCursor;
        if (Mouse.Captured == c.Box) Mouse.Capture(null);
        if (IsActive) SetCursorPos(c.Original.X, c.Original.Y);
        if (reason != null) Ui.Toast(reason, "err", 5000);
    }

    static void BroadcastHid(HidCapture c, byte[] report)
    {
        foreach (var (_, s) in c.Targets) s.Send(report);
    }

    static byte MouseBit(MouseButton b) => b switch
    {
        MouseButton.Left => 1, MouseButton.Right => 2, MouseButton.Middle => 4,
        MouseButton.XButton1 => 8, MouseButton.XButton2 => 16, _ => 0
    };

    void HidMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (hidCapture == null) return;
        e.Handled = true;
        if (ValidHidCapture() is not { } c) return;
        c.Buttons |= MouseBit(e.ChangedButton);
        BroadcastHid(c, HidPackets.Mouse(c.Buttons, 0, 0));
    }

    void HidMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (hidCapture == null) return;
        e.Handled = true;
        if (ValidHidCapture() is not { } c) return;
        if (c.IgnoreInitialUp && e.ChangedButton == MouseButton.Left) { c.IgnoreInitialUp = false; return; }
        c.Buttons = (byte)(c.Buttons & ~MouseBit(e.ChangedButton));
        BroadcastHid(c, HidPackets.Mouse(c.Buttons, 0, 0));
    }

    void HidMouseMove(object sender, MouseEventArgs e)
    {
        if (hidCapture == null) return;
        e.Handled = true;
        if (ValidHidCapture() is not { } c || !GetCursorPos(out var p)) return;
        int dx = p.X - c.Center.X, dy = p.Y - c.Center.Y;
        if (dx == 0 && dy == 0) return; // synthetic movement from recenter
        if (!SetCursorPos(c.Center.X, c.Center.Y)) { ReleaseHidCapture("Mất điều khiển chuột."); return; }
        // Preserve relative displacement across multiple signed-byte reports (do not drop large deltas).
        dx = Math.Clamp(dx, -2048, 2048);
        dy = Math.Clamp(dy, -2048, 2048);
        while (dx != 0 || dy != 0)
        {
            int x = Math.Clamp(dx, -127, 127), y = Math.Clamp(dy, -127, 127);
            BroadcastHid(c, HidPackets.Mouse(c.Buttons, x, y));
            dx -= x; dy -= y;
        }
    }

    void HidMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (hidCapture == null) return;
        e.Handled = true;
        if (ValidHidCapture() is not { } c) return;
        c.WheelRemainder += e.Delta;
        int steps = c.WheelRemainder / 120;
        c.WheelRemainder %= 120;
        if (steps != 0) BroadcastHid(c, HidPackets.Mouse(c.Buttons, 0, 0, steps));
    }

    static Key PhysicalKey(KeyEventArgs e) =>
        e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;

    bool HandleHidKey(KeyEventArgs e, bool down)
    {
        if (hidCapture == null) return false;
        e.Handled = true;
        if (ValidHidCapture() is not { } c) return true;
        var key = PhysicalKey(e);
        if (key == Key.Escape)
        {
            if (down) ReleaseHidCapture();
            return true;
        }
        if (key == Key.F3)
        {
            if (down && !e.IsRepeat) { ReleaseHidCapture(); SetSyncOff(!syncOff); }
            return true;
        }
        if (down && !e.IsRepeat && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (key == Key.V)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        // Set clipboard first, then send actual physical Ctrl+V (not SDK paste injection).
                        var text = Clipboard.GetText();
                        BroadcastHid(c, ControlMessages.SetClipboardMsg(text, paste: false));
                    }
                }
                catch { }
            }
            else if (key == Key.C) c.CopyPending = true;
        }
        if (c.Keyboard.Change(HidPackets.Usage(key), down) is { } msg) BroadcastHid(c, msg);
        if (!down && key == Key.C && c.CopyPending)
        {
            c.CopyPending = false;
            _ = ReadHidClipboardAsync(c);
        }
        return true;
    }

    async Task ReadHidClipboardAsync(HidCapture c)
    {
        await Task.Delay(150);
        if (hidCapture == c && c.Targets.Count > 0)
            c.Targets[0].Session.Send(ControlMessages.GetClipboardMsg(0));
    }
}
