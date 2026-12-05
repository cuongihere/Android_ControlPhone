using System.IO;
using ControlPhone.Scrcpy;

namespace ControlPhone.Core;

public sealed partial class DeviceManager
{
    bool screenShutdown;

    static string GuardId(PhoneDevice d) => d.Id + "|" + (d.AndroidId != "" ? d.AndroidId : d.Meta.AndroidId ?? "");

    bool WantsBlank(PhoneDevice d) =>
        !d.ScreenBlankSuppressed && (d.ScreenBlankRequested ?? Store.Settings.ScreenOffOnConnect);

    bool IsCurrentScreenSession(PhoneDevice d, ScrcpySession s) =>
        !stopping && !screenShutdown && !d.Pending && !IsRecovery(d) &&
        d.ActiveAddr == s.Addr && d.ControlSession == s && s.Running;

    void WriteScreenGuardLog(PhoneDevice d, string message)
    {
        try
        {
            var dir = Path.Combine(Store.DataDir, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "screen-guard.log"),
                $"{DateTime.Now:s} {d.Id}: {message}{Environment.NewLine}");
        }
        catch { }
    }

    void ScreenNote(PhoneDevice d, string message, bool error = false)
    {
        d.ScreenGuardStatus = message;
        d.Changed();
        if (error)
        {
            WriteScreenGuardLog(d, message);
            Log?.Invoke($"{LabelOf(d)}: {message}", true);
        }
    }

    // Explicit UI display power commands use the same gate as startup, not Android POWER/SLEEP.
    void SetPhysicalDisplay(PhoneDevice d, bool on)
    {
        d.ScreenBlankRequested = !on;
        d.ScreenBlankSuppressed = false;
        if (d.ControlSession is { Running: true } s)
            _ = ApplyScreenPolicyAsync(d, s, forceOn: on);
    }

    public void ResetScreenBlankOverrides()
    {
        foreach (var d in byId.Values)
        {
            d.ScreenBlankRequested = null;
            d.ScreenBlankSuppressed = false;
        }
    }

    async Task RestoreGuardAsync(PhoneDevice d, string id, string addr)
    {
        try { await ScreenWakeGuard.RestoreAsync(id, addr); }
        catch (Exception e)
        {
            WriteScreenGuardLog(d, "Restore pending: " + e.Message);
            if (!screenShutdown) ScreenNote(d, "Chưa khôi phục được cài đặt nguồn; sẽ thử lại khi kết nối.", true);
        }
    }

    // Never turn off a display if Android would also sleep/lock. Do not attempt to
    // bypass an existing lock; panel-on and an explicit warning are the safe fallback.
    async Task RejectBlankAsync(PhoneDevice d, ScrcpySession sess, string id, string reason)
    {
        if (d.ActiveAddr != sess.Addr) return;
        d.ScreenBlankSuppressed = true;
        d.ScreenBlankActive = false;
        d.ScreenLastActivity = null;
        if (d.ControlSession is { Running: true } current)
            current.Send(ControlMessages.DisplayPower(true));
        ScreenNote(d, "Giữ màn hình thật bật: " + reason, true);
        await RestoreGuardAsync(d, id, sess.Addr);
    }

    async Task ApplyScreenPolicyAsync(PhoneDevice d, ScrcpySession sess, bool forceOn = false)
    {
        await d.ScreenGate.WaitAsync();
        try
        {
            if (!IsCurrentScreenSession(d, sess)) return;
            string id = GuardId(d);
            if (!WantsBlank(d))
            {
                if (forceOn || d.ScreenBlankActive)
                    sess.Send(ControlMessages.DisplayPower(true));
                d.ScreenBlankActive = false;
                d.ScreenLastActivity = null;
                d.ScreenGuardStatus = d.ScreenBlankSuppressed ? d.ScreenGuardStatus : "";
                d.Changed();
                await RestoreGuardAsync(d, id, sess.Addr);
                return;
            }
            try
            {
                // A replaced scrcpy session may restore the panel on cleanup. Wait for it
                // before blanking again, and keep the same device-level settings backup.
                await Task.Delay(600);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                // Restore the original auto-blank behavior: send the actual
                // scrcpy display-power command as soon as the control socket is
                // ready. keep_active runs independently on the primary server.
                // Do not gate it on a vendor-specific dumpsys activity timestamp.
                if (!sess.Send(ControlMessages.DisplayPower(false)))
                    throw new IOException("Luồng điều khiển chưa sẵn sàng.");
                d.ScreenBlankActive = true;
                d.ScreenLastActivity = null;
                ScreenNote(d, "Đã gửi lệnh tắt màn hình vật lý; keep_active chạy song song.");
                WriteScreenGuardLog(d, $"Panel-off sent; keep_active={sess.Options.KeepActive}; addr={sess.Addr}");
                // A leftover 2.2.7 backup must not delay the display command.
                await RestoreGuardAsync(d, id, sess.Addr);
                await Task.Delay(1200);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                string power;
                try { power = await ScreenWakeGuard.ReadPowerAsync(sess.Addr); }
                catch (Exception e)
                {
                    WriteScreenGuardLog(d, "Power diagnostics unavailable: " + e.Message);
                    return; // missing diagnostics alone do not turn the panel back on
                }
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                WriteScreenGuardLog(d, power + "\n" + sess.LogText);
                if (ScreenWakeGuard.UnsafeReason(power) is { } unsafeAfter)
                {
                    await RejectBlankAsync(d, sess, id, unsafeAfter);
                    return;
                }
                var state = ScreenWakeGuard.AwakeState(power);
                d.DeviceAwake = state == null ? null : state == "Awake";
                d.ScreenLastActivity = ScreenWakeGuard.LastUserActivity(power);
                d.ScreenGuardStatus = sess.KeepActiveFailed
                    ? "Đã gửi lệnh tắt panel; scrcpy báo lỗi giữ thức (xem nhật ký)."
                    : "Đã gửi lệnh tắt panel — scrcpy keep_active.";
                d.Changed();
            }
            catch (Exception e)
            {
                if (IsCurrentScreenSession(d, sess) && WantsBlank(d))
                    await RejectBlankAsync(d, sess, id, e.Message);
            }
        }
        finally { d.ScreenGate.Release(); }
    }

    void CheckBlankHealth(PhoneDevice d, string addr, string power)
    {
        if (screenShutdown || !d.ScreenBlankActive || d.ActiveAddr != addr ||
            d.ScreenGate.CurrentCount == 0 || d.ScreenBlankSuppressed || !WantsBlank(d)) return;
        var sessNow = d.ControlSession;
        var current = ScreenWakeGuard.LastUserActivity(power);
        d.ScreenLastActivity = current ?? d.ScreenLastActivity;
        // AOSP and Xiaomi expose different optional diagnostics. Neither a
        // missing nor an unchanged activity timestamp proves the device slept.
        if (ScreenWakeGuard.UnsafeReason(power) is not { } reason)
        {
            if (sessNow is { KeepActiveFailed: true } && !ScreenWakeGuard.StayOn(power))
                d.ScreenGuardStatus = "scrcpy báo lỗi giữ thức; đang theo dõi trạng thái Android.";
            return;
        }
        WriteScreenGuardLog(d, power + "\n" + (sessNow?.LogText ?? ""));
        d.ScreenBlankSuppressed = true;
        ScreenNote(d, "ROM không giữ được Android thức. Bật lại panel: " + reason, true);
        if (d.ControlSession is { Running: true } sess)
            _ = ApplyScreenPolicyAsync(d, sess, forceOn: true);
    }

    /// <summary>Finish restoring temporary Android settings before terminating ADB or scrcpy.</summary>
    public async Task RestoreDisplaySettingsAsync()
    {
        screenShutdown = true;
        infoTimer?.Stop();
        var targets = byId.Values.Where(d => !d.Pending && !IsRecovery(d) && d.ActiveAddr != null).ToList();
        await Task.WhenAll(targets.Select(async d =>
        {
            await d.ScreenGate.WaitAsync();
            try
            {
                if (d.ActiveAddr is not { } addr) return;
                if (d.ScreenBlankActive && d.ControlSession is { Running: true } sess)
                    sess.Send(ControlMessages.DisplayPower(true));
                d.ScreenBlankActive = false;
                await RestoreGuardAsync(d, GuardId(d), addr);
            }
            finally { d.ScreenGate.Release(); }
        }));
    }
}
