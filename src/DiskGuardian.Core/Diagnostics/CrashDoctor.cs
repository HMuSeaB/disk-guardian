using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using Microsoft.Win32;

namespace DiskGuardian.Core.Diagnostics;

public sealed class DumpFileInfo
{
    public string Name { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime Modified { get; set; }

    public string SizeDisplay => SizeBytes >= 1048576
        ? $"{SizeBytes / 1048576.0:F1} MB"
        : $"{SizeBytes / 1024.0:F0} KB";
}

/// <summary>
/// 内核健康与蓝屏观察期诊断报告。
/// 由 2026-11 那次连续蓝屏事故的排障事实驱动：判断当前是否仍在观察期、
/// WDDM 与显卡驱动是否错配、近期是否还有 BugCheck、转储证据是否还在。
/// </summary>
public sealed class CrashDiagnosticReport
{
    // ---- 系统 ----
    public string OsDisplayVersion { get; set; } = "?";
    public string OsBuild { get; set; } = "?";
    public string OsBuildDisplay => string.IsNullOrWhiteSpace(OsBuild)
        ? OsDisplayVersion
        : $"{OsDisplayVersion} ({OsBuild})";

    // ---- 观察期 ----
    public bool ObservationMode { get; set; }
    public DateTime? ObservationStart { get; set; }
    public int ObservationDays { get; set; }
    public string ObservationDisplay => ObservationMode
        ? $"OBSERVATION · 第 {ObservationDays} 天"
        : "NORMAL";

    // ---- 驱动错配 ----
    public string WddmVersion { get; set; } = "?";
    public DateTime? WddmDate { get; set; }
    public string GpuDriverVersion { get; set; } = "?";
    public DateTime? GpuDriverDate { get; set; }
    public double? MismatchMonths { get; set; }

    public bool MismatchWarning => MismatchMonths.HasValue && MismatchMonths.Value >= 6.0;

    public string MismatchDisplay => MismatchMonths.HasValue
        ? $"{MismatchMonths.Value:F1} 个月"
        : "--";

    // ---- 崩溃 ----
    public int BugCheckCount { get; set; }
    public DateTime? LastBugCheck { get; set; }

    /// <summary>观察窗口内的 Minidump 数量。事件日志被清理时，这是唯一剩下的证据。</summary>
    public int DumpCountInWindow { get; set; }

    /// <summary>综合事件日志与转储文件得到的「最近崩溃证据时间」。</summary>
    public DateTime? LastCrash { get; set; }

    public List<DumpFileInfo> Dumps { get; set; } = new();

    // ---- 转储配置 ----
    public bool DedicatedDumpConfigured { get; set; }
    public string DedicatedDumpPath { get; set; } = string.Empty;

    // ---- 结论 ----
    public string HealthRating { get; set; } = "optimal"; // optimal / observing / warning / danger

    public string HealthRatingDisplay => HealthRating switch
    {
        "danger" => "🔴 需处理",
        "warning" => "⚠️ 需关注",
        "observing" => "🟡 观察期中",
        _ => "✅ 正常"
    };

    public string SummaryMessage { get; set; } = string.Empty;
    public List<string> Details { get; set; } = new();
}

/// <summary>
/// 内核健康与蓝屏观察期医生 (CrashDoctor)。
/// 只读诊断，不做任何修改：读版本、读驱动日期、读事件日志、列转储文件。
/// </summary>
public static class CrashDoctor
{
    private const string MinidumpDir = @"C:\Windows\Minidump";
    private const string WddmSys = @"C:\Windows\System32\drivers\dxgmms2.sys";

    public static CrashDiagnosticReport Diagnose(int lookbackDays = 30)
    {
        var report = new CrashDiagnosticReport();

        try
        {
            ReadOsVersion(report);
            ReadWddm(report);
            ReadGpuDriver(report);
            ComputeMismatch(report);
            ReadDumps(report);
            ReadBugChecks(report, lookbackDays);
            ReadCrashControl(report);
            Evaluate(report, lookbackDays);
        }
        catch (Exception ex)
        {
            report.HealthRating = "warning";
            report.SummaryMessage = $"内核健康诊断异常: {ex.Message}";
            report.Details.Add(ex.ToString());
        }

        return report;
    }

    private static void ReadOsVersion(CrashDiagnosticReport report)
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key == null) return;

        var display = key.GetValue("DisplayVersion") as string;
        var build = key.GetValue("CurrentBuildNumber") as string;
        var ubr = key.GetValue("UBR");

        report.OsDisplayVersion = string.IsNullOrWhiteSpace(display) ? "?" : display!;
        report.OsBuild = build == null
            ? "?"
            : (ubr is int n ? $"{build}.{n}" : build);
    }

    private static void ReadWddm(CrashDiagnosticReport report)
    {
        var info = new FileInfo(WddmSys);
        if (!info.Exists) return;

        report.WddmVersion = FileVersionInfo.GetVersionInfo(WddmSys).FileVersion ?? "?";
        report.WddmDate = info.LastWriteTime.Date;
    }

    private static void ReadGpuDriver(CrashDiagnosticReport report)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceName, DriverVersion, DriverDate, DriverProviderName " +
                "FROM Win32_PnPSignedDriver WHERE DeviceClass='DISPLAY'");

            ManagementObject? best = null;
            foreach (ManagementObject mo in searcher.Get())
            {
                var provider = mo["DriverProviderName"] as string ?? string.Empty;

                // 微软基础显示适配器（Microsoft Basic Display Adapter）不是真实显卡驱动：
                // 它的 DriverDate 是 2006-06-21 这种占位值，纳入计算会得出 244 个月之类的
                // 荒谬错配（2026-12-13 在 CI runner 上实测暴露）。
                if (provider.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 优先取独显（NVIDIA / AMD 独立显卡），核显日期通常跟随系统
                if (provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                    provider.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase))
                {
                    best = mo;
                    if (provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) break;
                }
                best ??= mo;
            }

            if (best == null) return;

            report.GpuDriverVersion = best["DriverVersion"] as string ?? "?";

            var raw = best["DriverDate"];
            if (raw != null)
            {
                try
                {
                    var dt = ManagementDateTimeConverter.ToDateTime(raw.ToString());
                    // 早于 2015 年的日期基本都是占位/未安装驱动的默认值，不予采信
                    if (dt.Year >= 2015)
                    {
                        report.GpuDriverDate = dt.Date;
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            report.Details.Add($"[WMI] 读取显示适配器驱动失败: {ex.Message}");
        }
    }

    private static void ComputeMismatch(CrashDiagnosticReport report)
    {
        if (report.WddmDate == null || report.GpuDriverDate == null) return;

        var days = Math.Abs((report.WddmDate.Value - report.GpuDriverDate.Value).TotalDays);
        report.MismatchMonths = Math.Round(days / 30.44, 1);
    }

    private static void ReadDumps(CrashDiagnosticReport report)
    {
        if (!Directory.Exists(MinidumpDir)) return;

        foreach (var f in new DirectoryInfo(MinidumpDir)
                     .GetFiles("*.dmp")
                     .OrderByDescending(x => x.LastWriteTime))
        {
            report.Dumps.Add(new DumpFileInfo
            {
                Name = f.Name,
                SizeBytes = f.Length,
                Modified = f.LastWriteTime
            });
        }
    }

    private static void ReadBugChecks(CrashDiagnosticReport report, int lookbackDays)
    {
        var since = DateTime.Now.AddDays(-lookbackDays);

        // 1001 = BugCheck 报告；41 = 系统未正常关机（Kernel-Power）
        string query =
            "*[System[(EventID=1001 or EventID=41) and " +
            $"TimeCreated[@SystemTime>='{since.ToUniversalTime():O}']]]";

        try
        {
            var q = new EventLogQuery("System", PathType.LogName, query)
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(q);
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null)
            {
                using (rec)
                {
                    report.BugCheckCount++;
                    if (report.LastBugCheck == null && rec.TimeCreated.HasValue)
                    {
                        report.LastBugCheck = rec.TimeCreated.Value;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            report.Details.Add($"[EventLog] 读取崩溃事件失败（可能需要管理员）: {ex.Message}");
        }
    }

    private static void ReadCrashControl(CrashDiagnosticReport report)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\CrashControl");
            if (key == null) return;

            var path = key.GetValue("DedicatedDumpFile") as string;
            if (!string.IsNullOrWhiteSpace(path))
            {
                report.DedicatedDumpConfigured = true;
                report.DedicatedDumpPath = path!;
            }
        }
        catch (Exception ex)
        {
            report.Details.Add($"[Registry] 读取 CrashControl 失败: {ex.Message}");
        }
    }

    private static void Evaluate(CrashDiagnosticReport report, int lookbackDays)
    {
        // 窗口内的崩溃转储也算证据。2026-12-13 实测：11-24 崩过一次，但事件日志里的
        // 1001/41 已被清理工具删光，只剩 Minidump 里的孤证。只看事件日志会误判成「无崩溃」。
        var windowStart = DateTime.Now.AddDays(-lookbackDays);
        var recentDumps = report.Dumps.Where(d => d.Modified >= windowStart).ToList();
        report.DumpCountInWindow = recentDumps.Count;

        DateTime? lastDump = recentDumps.Count > 0 ? recentDumps[0].Modified : null;

        DateTime? lastCrash = report.LastBugCheck;
        if (lastDump.HasValue && (!lastCrash.HasValue || lastDump.Value > lastCrash.Value))
        {
            lastCrash = lastDump;
        }

        report.LastCrash = lastCrash;

        // 观察期判定：近期仍有崩溃证据，或仍在为取证保留专用转储 → 视为观察期
        bool hasCrash = lastCrash.HasValue;
        report.ObservationMode = hasCrash || report.DedicatedDumpConfigured;

        // 起算点取「最近一次重大变更」：最后崩溃证据 与 WDDM 更新日期 中较晚的那个。
        // 26H2 之类的大版本落地会重置观察期计时。
        var candidates = new List<DateTime>();
        if (lastCrash.HasValue) candidates.Add(lastCrash.Value.Date);
        if (report.WddmDate.HasValue) candidates.Add(report.WddmDate.Value.Date);

        var anchor = candidates.Count > 0 ? candidates.Max() : DateTime.Today;
        report.ObservationStart = anchor;
        report.ObservationDays = Math.Max(0, (DateTime.Today - anchor).Days);

        // 评级要区分两件事：
        //   1) 最近一次崩溃之后有没有「重大变更」——Windows 大版本更新或显卡驱动更新；
        //   2) 当前是否还存在「驱动错配」这个可修的问题。
        // 场景（2026-12-15 实测）：装完 NVIDIA 621.47 后，错配从 7.7 个月降到 0.5 个月，
        // 但 30 天内仍有 2 次崩溃的旧记录。旧逻辑只按键值算，把已修好的问题也算成「需关注」。
        // 此时正确状态是「观察中」：不是 optimal（毕竟刚崩过），也不是 warning（问题已修）。
        bool mismatch = report.MismatchWarning;

        DateTime? lastMajorChange = null;
        if (report.WddmDate.HasValue) lastMajorChange = report.WddmDate.Value.Date;
        if (report.GpuDriverDate.HasValue &&
            (!lastMajorChange.HasValue || report.GpuDriverDate.Value.Date > lastMajorChange.Value))
        {
            lastMajorChange = report.GpuDriverDate.Value.Date;
        }

        // 只有「崩溃发生在最后一次重大变更之后」才算仍活跃的问题。
        // 精确到日期即可：同一天内先崩后装驱动也会被算作「变更前的崩溃」。
        bool crashSinceChange = hasCrash && lastMajorChange.HasValue &&
                               lastCrash!.Value.Date > lastMajorChange.Value;

        if (crashSinceChange && mismatch) report.HealthRating = "danger";
        else if (crashSinceChange || mismatch) report.HealthRating = "warning";
        else if (hasCrash && !crashSinceChange) report.HealthRating = "observing";
        else report.HealthRating = "optimal";

        var parts = new List<string>();

        if (hasCrash)
        {
            if (report.BugCheckCount > 0 && report.DumpCountInWindow > 0)
            {
                parts.Add($"{lookbackDays} 天内 {report.BugCheckCount} 条崩溃事件 + " +
                          $"{report.DumpCountInWindow} 个崩溃转储");
            }
            else if (report.BugCheckCount > 0)
            {
                parts.Add($"{lookbackDays} 天内出现 {report.BugCheckCount} 次蓝屏/异常关机");
            }
            else
            {
                parts.Add($"{lookbackDays} 天内存在 {report.DumpCountInWindow} 个崩溃转储" +
                          "（事件日志无对应记录，可能已被清理）");
            }
        }

        if (mismatch)
        {
            parts.Add($"WDDM 与显卡驱动错配 {report.MismatchDisplay}");
        }

        if (parts.Count == 0)
        {
            // 错配算不出来（缺显卡驱动日期）时不能断言"协调"，那只会在无驱动环境下误导人
            report.SummaryMessage = report.MismatchMonths.HasValue
                ? $"近 {lookbackDays} 天无崩溃，WDDM 与显卡驱动版本协调（错配 {report.MismatchDisplay}）。"
                : $"近 {lookbackDays} 天无崩溃；显卡驱动信息缺失，错配无法判定。";
        }
        else if (!crashSinceChange && hasCrash && !mismatch)
        {
            // 崩溃都发生在最后一次重大变更之前，且现在没有错配 → 观察期，不是继续告警
            report.SummaryMessage =
                $"观察期中：{string.Join("；", parts)}。" +
                $"这些崩溃都发生在 {lastMajorChange:yyyy-MM-dd} 的变更之前；" +
                $"错配已降至 {report.MismatchDisplay}，需观察 {lookbackDays} 天看是否复发。";
        }
        else
        {
            report.SummaryMessage = $"内核健康需关注：{string.Join("；", parts)}。";
        }

        // 明细
        report.Details.Add($"系统版本: {report.OsBuildDisplay}");
        report.Details.Add($"观察期: {report.ObservationDisplay}（起算 {report.ObservationStart.Value:yyyy-MM-dd}）");

        report.Details.Add(
            $"WDDM 内核: dxgmms2.sys {report.WddmVersion}" +
            (report.WddmDate.HasValue ? $"（{report.WddmDate.Value:yyyy-MM-dd}）" : ""));

        report.Details.Add(
            $"显卡驱动: {report.GpuDriverVersion}" +
            (report.GpuDriverDate.HasValue ? $"（{report.GpuDriverDate.Value:yyyy-MM-dd}）" : ""));

        report.Details.Add($"错配跨度: {report.MismatchDisplay}" +
                           (mismatch ? " —— 超过 6 个月，若再崩溃应优先怀疑此项" : ""));

        if (report.LastCrash.HasValue)
        {
            var src = report.BugCheckCount > 0 && report.DumpCountInWindow > 0
                ? "事件日志 + 转储"
                : (report.BugCheckCount > 0 ? "仅事件日志" : "仅转储文件（事件日志已缺失）");
            report.Details.Add($"最后崩溃证据: {report.LastCrash.Value:yyyy-MM-dd HH:mm}（来源: {src}）");
        }
        else
        {
            report.Details.Add($"近 {lookbackDays} 天无崩溃证据（事件日志与转储均为空）");
        }

        if (report.Dumps.Count > 0)
        {
            report.Details.Add($"Minidump 现存 {report.Dumps.Count} 个（近 {lookbackDays} 天内 " +
                               $"{report.DumpCountInWindow} 个），最新: " +
                               $"{report.Dumps[0].Name}（{report.Dumps[0].SizeDisplay}，" +
                               $"{report.Dumps[0].Modified:yyyy-MM-dd}）");
        }
        else
        {
            report.Details.Add("Minidump 目录为空 —— 若此前确实崩过，说明证据已被清理");
        }

        report.Details.Add(report.DedicatedDumpConfigured
            ? $"专用转储: 已配置 → {report.DedicatedDumpPath}"
            : "专用转储: 未配置（系统盘紧张时完整转储可能写不出来）");
    }
}
