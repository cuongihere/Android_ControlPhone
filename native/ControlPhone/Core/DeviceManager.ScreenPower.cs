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
                await ScreenWakeGuard.PrepareAsync(id, sess.Addr);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                string power = await ScreenWakeGuard.ReadPowerAsync(sess.Addr);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                if (ScreenWakeGuard.UnsafeReason(power, prepared: true) is { } reason)
                {
                    await RejectBlankAsync(d, sess, id, reason);
                    return;
                }
                // Only panel power; never send KEYCODE_POWER or KEYCODE_SLEEP here.
                if (!sess.Send(ControlMessages.DisplayPower(false)))
                    throw new IOException("Luồng điều khiển chưa sẵn sàng.");
                d.ScreenBlankActive = true;
                ScreenNote(d, "Đã yêu cầu tắt panel, đang kiểm tra trạng thái Awake.");
                await Task.Delay(1200);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                power = await ScreenWakeGuard.ReadPowerAsync(sess.Addr);
                if (!IsCurrentScreenSession(d, sess) || !WantsBlank(d)) return;
                if (ScreenWakeGuard.UnsafeReason(power, prepared: true) is { } unsafeAfter)
                {
                    await RejectBlankAsync(d, sess, id, unsafeAfter);
                    return;
                }
                d.DeviceAwake = true;
                d.ScreenGuardStatus = "Đã giữ Android thức (panel điều khiển riêng).";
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
        if (ScreenWakeGuard.UnsafeReason(power, prepared: true) is not { } reason) return;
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
