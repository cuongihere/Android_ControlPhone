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
/// Use scrcpy's native keep_active; do not change Android power/lock settings.
/// Legacy settings backups from 2.2.7 are restored conditionally.
/// </summary>
public static class ScreenWakeGuard
{
    public const int LongTimeout = int.MaxValue;
    const string StayKey = "stay_on_while_plugged_in";
    const string TimeoutKey = "screen_off_timeout";
    const string ReadSettings = "echo \"CP_STAY=$(settings get global stay_on_while_plugged_in)\"; " +
        "echo \"CP_TIMEOUT=$(settings --user current get system screen_off_timeout)\"";
    public const string PowerCommand = "dumpsys power | grep -E 'mWakefulness=|mStayOn=|mScreenOffTimeoutSetting=|mMaximumScreenOffTimeoutFromDeviceAdmin=|mSleepTimeoutSetting=|mAttentiveTimeoutSetting=|displayGroupId=|lastUserActivityTime=|mLastUserActivityTime=|Display Power: state='; " +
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

    public static bool StayOn(string power) =>
        Regex.IsMatch(power, @"\bmStayOn=true\b");

    public static long? LastUserActivity(string power)
    {
        // Android 12+ reports activity per display group; older versions use
        // mLastUserActivityTime. Prefer the primary display group (0).
        var groups = Regex.Matches(power, @"(?m)^[ \t]*displayGroupId\s*=\s*(\d+)[^\r\n]*");
        if (groups.Count > 0)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].Groups[1].Value != "0") continue;
                int start = groups[i].Index + groups[i].Length;
                int end = i + 1 < groups.Count ? groups[i + 1].Index : power.Length;
                return ReadActivity(power[start..end], "lastUserActivityTime");
            }
            return null;
        }
        // Ignore unrelated per-user/profile activity records.
        return ReadActivity(power, "lastUserActivityTime") ?? ReadActivity(power, "mLastUserActivityTime");
    }

    static long? ReadActivity(string power, string name)
    {
        var m = Regex.Match(power, @"(?m)^[ \t]*" + name + @"[ \t]*=[ \t]*(\d+)\b");
        return m.Success && long.TryParse(m.Groups[1].Value, out long v) ? v : null;
    }

    public static bool ActivityAdvanced(string before, string after) =>
        LastUserActivity(before) is long a && LastUserActivity(after) is long b && b > a;

    /// <summary>Only explicit Android sleep, keyguard, or enforced administrator
    /// limits justify a fallback. Missing OEM dumpsys fields are diagnostic only.</summary>
    public static string? UnsafeReason(string power)
    {
        var state = AwakeState(power);
        if (state is "Asleep" or "Dozing" or "Dreaming")
            return "Android đã chuyển sang trạng thái " + state + ".";
        if (KeyguardShowing(power)) return "Android đang hiện màn hình khóa. Mở khóa trực tiếp trên điện thoại.";
        var admin = Regex.Match(power, @"mMaximumScreenOffTimeoutFromDeviceAdmin=(\d+)(?:\s*\(enforced=(true|false)\))?");
        if (admin.Success && admin.Groups[2].Value != "false" &&
            long.TryParse(admin.Groups[1].Value, out long limit) && limit < LongTimeout)
            return "ROM/chính sách quản trị giới hạn thời gian sáng màn hình.";
        return null;
    }

    public static Task<string> ReadPowerAsync(string addr) =>
        AdbClient.ShellAsync(addr, PowerCommand, 10000);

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
