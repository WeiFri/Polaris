using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SmartPCManager.Services;

/// <summary>
/// 定时计算的唯一入口：通用定时动作（<see cref="ScheduleService"/>）与电源定时任务
/// （SystemControlModule）共用，避免两套实现各算各的、行为不一致。
///
/// 约定：
/// - 模式：daily（每天定点）/ weekly（每周指定日）/ once（指定时间点）/ countdown（倒计时，只用于电源任务）。
/// - 星期用 int 表示，取值与 <see cref="DayOfWeek"/> 一致（0=周日 … 6=周六），可以多选。
/// - 到点才执行；到点时电脑在休眠或程序没在运行，视为错过，不补执行，直接等下一次。
/// </summary>
public static class ScheduleTime
{
    /// <summary>分段等待的单段上限：每段醒来都按当前时间重算，休眠或改系统时间后不会算错。</summary>
    public static readonly TimeSpan MaxWaitStep = TimeSpan.FromMinutes(1);

    /// <summary>允许的最大迟到。超过它说明到点时程序没在运行（休眠、挂起），按错过处理。</summary>
    public static readonly TimeSpan MissTolerance = TimeSpan.FromMinutes(2);

    private static readonly string[] DayNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    /// <summary>是否按周期重复（daily / weekly）。</summary>
    public static bool IsRepeating(string? mode)
        => string.Equals(mode, "daily", StringComparison.OrdinalIgnoreCase)
           || string.Equals(mode, "weekly", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否是受支持的模式。</summary>
    public static bool IsKnownMode(string? mode, bool allowCountdown)
        => IsRepeating(mode)
           || string.Equals(mode, "once", StringComparison.OrdinalIgnoreCase)
           || (allowCountdown && string.Equals(mode, "countdown", StringComparison.OrdinalIgnoreCase));

    /// <summary>解析执行时间，只接受 00:00–23:59 的 HH:mm（也接受 HH:mm:ss）。</summary>
    public static bool TryParseTimeOfDay(string? text, out TimeSpan timeOfDay)
    {
        timeOfDay = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeSpan.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1)) return false;

        timeOfDay = parsed;
        return true;
    }

    /// <summary>清洗星期列表：去掉越界值、去重并升序。</summary>
    public static List<int> NormalizeDays(IEnumerable<int>? days)
    {
        var set = new SortedSet<int>();
        if (days != null)
        {
            foreach (var day in days)
            {
                if (day is >= 0 and <= 6) set.Add(day);
            }
        }

        return new List<int>(set);
    }

    /// <summary>
    /// 下一次执行时间；null 表示不会再执行（模式未知、时间无效、没有可选星期、一次性任务已过期）。
    /// countdown 与 once 都按绝对时间 <paramref name="onceAt"/> 判定：
    /// 倒计时在创建时就落成截止时间，之后不再因为重启或改配置而重新计时。
    /// </summary>
    public static DateTime? NextRun(
        string? mode, string? dailyTime, DateTime? onceAt, IReadOnlyCollection<int>? days, DateTime now)
    {
        if (string.Equals(mode, "once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "countdown", StringComparison.OrdinalIgnoreCase))
        {
            return onceAt > now ? onceAt : null;
        }

        if (!TryParseTimeOfDay(dailyTime, out var time)) return null;

        if (string.Equals(mode, "daily", StringComparison.OrdinalIgnoreCase))
        {
            var today = now.Date + time;
            return today > now ? today : today.AddDays(1);
        }

        if (string.Equals(mode, "weekly", StringComparison.OrdinalIgnoreCase))
        {
            // 最多看 7 天：今天已过点时，同一个星期几要等到下周（偏移 7）
            for (var offset = 0; offset <= 7; offset++)
            {
                var date = now.Date.AddDays(offset);
                if (days == null || !days.Contains((int)date.DayOfWeek)) continue;

                var candidate = date + time;
                if (candidate > now) return candidate;
            }

            return null;
        }

        return null;
    }

    /// <summary>
    /// 等到 <paramref name="next"/>。返回 true 表示到点可以执行；返回 false 表示错过了（不补执行，
    /// 调用方应重新计算下一次）。取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<bool> WaitUntilAsync(DateTime next, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = next - DateTime.Now;
            if (remaining <= TimeSpan.Zero)
            {
                // 正常情况只迟到几秒到一分钟；超过容忍时间说明到点时程序没在运行
                return DateTime.Now - next <= MissTolerance;
            }

            await Task.Delay(remaining < MaxWaitStep ? remaining : MaxWaitStep, ct).ConfigureAwait(false);
        }
    }

    /// <summary>把星期列表写成一句话：周一、周三；全选时写"每天"；空列表写"未选择星期"。</summary>
    public static string DescribeDays(IEnumerable<int>? days)
    {
        var list = NormalizeDays(days);
        if (list.Count == 0) return "未选择星期";
        if (list.Count == 7) return "每天";

        // 与界面一致：周一在前、周日排在最后（NormalizeDays 是按 0=周日升序排的）
        return string.Join("、", list.OrderBy(d => (d + 6) % 7).Select(d => DayNames[d]));
    }

    /// <summary>界面与日志共用的一句话描述。</summary>
    public static string Describe(
        string? mode, string? dailyTime, DateTime? onceAt, IEnumerable<int>? days, int delaySeconds)
    {
        if (string.Equals(mode, "countdown", StringComparison.OrdinalIgnoreCase)) return $"倒计时 {delaySeconds} 秒";
        if (string.Equals(mode, "daily", StringComparison.OrdinalIgnoreCase)) return $"每天 {dailyTime}";
        if (string.Equals(mode, "weekly", StringComparison.OrdinalIgnoreCase))
        {
            var text = DescribeDays(days);
            return text == "每天" ? $"每天 {dailyTime}" : $"每周 {text} {dailyTime}";
        }
        if (string.Equals(mode, "once", StringComparison.OrdinalIgnoreCase))
            return onceAt.HasValue ? $"一次 {onceAt.Value:yyyy-MM-dd HH:mm}" : "一次（时间无效）";

        return mode ?? string.Empty;
    }
}
