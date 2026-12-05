using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ControlPhone.Adb;

namespace ControlPhone.Core;

/// <summary>
/// Keep the authorized Android session awake independently of panel power.
/// Only temporarily change the two settings documented by scrcpy; never change
/// credentials, keyguard/security policy, device-admin policy or lock-screen settings.
/// The primary device (not each individual video session) owns the saved settings.
/// </summary>
public static class ScreenWakeGuard
{
    public const int LongTimeout = int.MaxValue;
    const string StayKey = "stay_on_while_plugged_in";
    const string TimeoutKey = "screen_off_timeout";
    const string ReadSettings = "echo \"CP_STAY=$(settings get global stay_on_while_plugged_in)\"; " +
        "echo \"CP_TIMEOUT=$(settings --user current get system screen_off_timeout)\"";
    public const string PowerCommand = "dumpsys power | grep -E 'mWakefulness=|mStayOn=|mScreenOffTimeoutSetting=|mMaximumScreenOffTimeoutFromDeviceAdmin=|mSleepTimeoutSetting=|mAttentiveTimeoutSetting=|Display Power: state='; " +
        "dumpsys window policy | grep -E 'mKeyguardShowing=|mShowingLockscreen=|isStatusBarKeyguard=|^[[:space:]]*showing='; true";

    sealed record Snapshot(string Stay, string Timeout, string AppliedStay, string AppliedTimeout);

    static string Journal(string id)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        return Path.Combine(Store.DataDir, "screen-guard", name + ".json");
    }

    public static bool HasBackup(string id) => File.Exists(Journal(id));

    static bool ValidSetting(string? value) => value == "null" ||
        (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v >= 0);

    public static (string Stay, string Timeout) ParseSettings(string output)
    {
        string Value(string name)
        {
            var m = Regex.Match(output, @"(?m)^" + name + @"=(null|\d+)\s*$");
            if (!m.Success || !ValidSetting(m.Groups[1].Value))
                throw new IOException("Không đọc được thiết lập Android: " + name);
            return m.Groups[1].Value;
        }
        return (Value("CP_STAY"), Value("CP_TIMEOUT"));
    }

    static async Task<(string Stay, string Timeout)> ReadAsync(string addr) =>
        ParseSettings(await AdbClient.ShellAsync(addr, ReadSettings, 8000).ConfigureAwait(false));

    static string WriteSetting(string table, string key, string value)
    {
        if (!ValidSetting(value)) throw new IOException("Invalid saved screen setting.");
        string prefix = table == "system" ? "settings --user current" : "settings";
        return value == "null" ? $"{prefix} delete {table} {key}" : $"{prefix} put {table} {key} {value}";
    }

    static Snapshot Load(string path)
    {
        var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path)) ??
            throw new IOException("Screen guard backup is empty.");
        if (!ValidSetting(s.Stay) || !ValidSetting(s.Timeout) ||
            !ValidSetting(s.AppliedStay) || s.AppliedStay == "null" ||
            s.AppliedTimeout != LongTimeout.ToString(CultureInfo.InvariantCulture))
            throw new IOException("Screen guard backup is invalid; not modifying Android settings.");
        return s;
    }

    static void Save(string path, Snapshot s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(s));
        File.Move(temp, path, true);
    }

    public static string? AwakeState(string power)
    {
        var m = Regex.Match(power, @"\bmWakefulness=(\w+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    public static bool KeyguardShowing(string power) =>
        Regex.IsMatch(power, @"(?m)^\s*(?:mKeyguardShowing|mShowingLockscreen|isStatusBarKeyguard|showing)\s*=\s*true\b");

    public static string? PanelState(string power)
    {
        var m = Regex.Match(power, @"Display Power:\s*state=(\w+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Fail closed if the OS has already slept/locked or a known timer limits the awake policy.</summary>
    public static string? UnsafeReason(string power, bool prepared)
    {
        if (AwakeState(power) != "Awake") return "Android không ở trạng thái Awake.";
        if (KeyguardShowing(power)) return "Android đang hiện màn hình khóa. Mở khóa trực tiếp trên điện thoại.";
        var admin = Regex.Match(power, @"mMaximumScreenOffTimeoutFromDeviceAdmin=(\d+)(?:\s*\(enforced=(true|false)\))?");
        if (admin.Success && admin.Groups[2].Value != "false" &&
            long.TryParse(admin.Groups[1].Value, out long limit) && limit < LongTimeout)
            return "ROM/chính sách quản trị giới hạn thời gian sáng màn hình.";
        if (!prepared) return null;
        bool stayOn = Regex.IsMatch(power, @"\bmStayOn=true\b");
        if (!stayOn)
        {
            var timeout = Regex.Match(power, @"mScreenOffTimeoutSetting=(\d+)");
            if (timeout.Success && timeout.Groups[1].Value != LongTimeout.ToString(CultureInfo.InvariantCulture))
                return "Android không áp dụng thời gian chờ giữ máy thức.";
            foreach (string name in new[] { "mSleepTimeoutSetting", "mAttentiveTimeoutSetting" })
            {
                var m = Regex.Match(power, name + @"=(-?\d+)");
                if (m.Success && long.TryParse(m.Groups[1].Value, out long ms) && ms >= 0 && ms < LongTimeout)
                    return "Android có giới hạn ngủ riêng (" + name + ").";
            }
        }
        return null;
    }

    public static Task<string> ReadPowerAsync(string addr) =>
        AdbClient.ShellAsync(addr, PowerCommand, 10000);

    /// <summary>Snapshot before changing anything; validate both settings after applying.</summary>
    public static async Task PrepareAsync(string id, string addr)
    {
        string power = await ReadPowerAsync(addr).ConfigureAwait(false);
        if (UnsafeReason(power, prepared: false) is { } reason) throw new IOException(reason);
        string path = Journal(id);
        var current = await ReadAsync(addr).ConfigureAwait(false);
        Snapshot snapshot;
        if (File.Exists(path))
        {
            snapshot = Load(path);
            // If the user changed a setting while the lease was held, do not overwrite it.
            if ((current.Stay != snapshot.Stay && current.Stay != snapshot.AppliedStay) ||
                (current.Timeout != snapshot.Timeout && current.Timeout != snapshot.AppliedTimeout))
                throw new IOException("Thiết lập nguồn đã thay đổi bên ngoài ControlPhone.");
        }
        else
        {
            int stay = int.TryParse(current.Stay, out int n) ? n : 0;
            snapshot = new Snapshot(current.Stay, current.Timeout,
                (stay | 7).ToString(CultureInfo.InvariantCulture),
                LongTimeout.ToString(CultureInfo.InvariantCulture));
            Save(path, snapshot); // durable backup, including after app/PC crash
        }
        var commands = new List<string>();
        if (current.Stay != snapshot.AppliedStay)
            commands.Add(WriteSetting("global", StayKey, snapshot.AppliedStay));
        if (current.Timeout != snapshot.AppliedTimeout)
            commands.Add(WriteSetting("system", TimeoutKey, snapshot.AppliedTimeout));
        if (commands.Count > 0)
            await AdbClient.ShellAsync(addr, string.Join("; ", commands), 10000).ConfigureAwait(false);
        var after = await ReadAsync(addr).ConfigureAwait(false);
        if (after.Stay != snapshot.AppliedStay || after.Timeout != snapshot.AppliedTimeout)
            throw new IOException("ROM từ chối thiết lập giữ máy thức.");
    }

    /// <summary>Only revert values still owned by us; preserve external/user changes.</summary>
    public static async Task RestoreAsync(string id, string addr)
    {
        string path = Journal(id);
        if (!File.Exists(path)) return;
        var snapshot = Load(path);
        var current = await ReadAsync(addr).ConfigureAwait(false);
        bool restoreStay = current.Stay == snapshot.AppliedStay && current.Stay != snapshot.Stay;
        bool restoreTimeout = current.Timeout == snapshot.AppliedTimeout && current.Timeout != snapshot.Timeout;
        var commands = new List<string>();
        if (restoreStay) commands.Add(WriteSetting("global", StayKey, snapshot.Stay));
        if (restoreTimeout) commands.Add(WriteSetting("system", TimeoutKey, snapshot.Timeout));
        if (commands.Count > 0)
        {
            await AdbClient.ShellAsync(addr, string.Join("; ", commands), 10000).ConfigureAwait(false);
            var after = await ReadAsync(addr).ConfigureAwait(false);
            if ((restoreStay && after.Stay != snapshot.Stay) || (restoreTimeout && after.Timeout != snapshot.Timeout))
                throw new IOException("Chưa khôi phục được thiết lập nguồn; giữ bản sao để thử lại khi kết nối.");
        }
        File.Delete(path);
    }
}
