using System;
using System.IO;
using System.Linq;
using DiskGuardian.Core.Diagnostics;
using DiskGuardian.Core.Discovery;
using DiskGuardian.Core.Engine;
using DiskGuardian.Core.Safety;

namespace DiskGuardian.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Contains("--create-shortcut"))
        {
            var (ok, path, err) = ShortcutManager.CreateDesktopShortcut();
            if (ok)
            {
                Console.WriteLine($"[成功] 已在桌面创建快捷方式: {path}");
                return 0;
            }
            Console.WriteLine($"[失败] 创建桌面快捷方式失败: {err}");
            return 1;
        }

        if (args.Contains("--check-rules"))
        {
            return RunCheckRules();
        }

        if (args.Contains("--check-proxy"))
        {
            return RunCheckProxy();
        }

        if (args.Contains("--fix-proxy"))
        {
            return RunFixProxy();
        }

        if (args.Contains("--direct") || args.Contains("--force-direct"))
        {
            return RunSwitchToPureDirect();
        }

        if (args.Contains("--harden-ide-proxy"))
        {
            return RunHardenIdeProxy();
        }

        if (args.Contains("--check-shell"))
        {
            return RunCheckShell();
        }

        if (args.Contains("--fix-shell"))
        {
            return RunFixShell();
        }

        if (args.Contains("--reset-snipping"))
        {
            return RunResetSnipping();
        }

        if (args.Contains("--clean-explorer-ghosts"))
        {
            return RunCleanExplorerGhosts();
        }

        if (args.Contains("--check-ghosts"))
        {
            return RunCheckGhosts(args);
        }

        if (args.Contains("--clean-ghosts"))
        {
            return RunCleanGhosts(args);
        }

        if (args.Contains("--check-browser"))
        {
            return RunCheckBrowser();
        }

        if (args.Contains("--fix-browser"))
        {
            return RunFixBrowser();
        }

        if (args.Contains("--check-devices"))
        {
            return RunCheckDevices();
        }

        if (args.Contains("--disable-error-devices"))
        {
            return RunDisableErrorDevices();
        }

        if (args.Contains("--reset-input"))
        {
            return RunResetInput();
        }

        if (args.Contains("--check-startup"))
        {
            return RunCheckStartup();
        }

        if (args.Contains("--optimize-startup"))
        {
            return RunOptimizeStartup();
        }

        if (args.Contains("--check-power"))
        {
            return RunCheckPower();
        }

        if (args.Contains("--optimize-power"))
        {
            return RunOptimizePower();
        }

        if (args.Contains("--restore-power"))
        {
            return RunRestorePower();
        }

        if (args.Contains("--check-crash"))
        {
            return RunCheckCrash();
        }

        int level = 1;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--level" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedLevel))
            {
                level = Math.Clamp(parsedLevel, 1, 3);
            }
        }

        bool apply = args.Contains("--apply");
        bool purge = args.Contains("--purge");

        if (purge)
        {
            Console.WriteLine("=== disk-guardian 清空回收站 (安全防卡死模式) ===");
            var (count, failed) = RecycleManager.EmptySafely();
            Console.WriteLine($"已成功清理 {count} 个文件/目录项。失败: {failed.Count} 项。");
            return failed.Count > 0 ? 1 : 0;
        }

        Console.WriteLine($"=== disk-guardian start | mode={(apply ? "apply" : "preview")} | level<={level} ===");

        try
        {
            var engine = new CleanerEngine();
            var plan = engine.BuildPlan(level);

            Console.WriteLine($"\n{"LV",-3} {"ID",-26} {"SIZE",-10} {"FILES",-6} {"STATUS",-10} NAME");
            Console.WriteLine(new string('-', 85));

            long totalReadyBytes = 0;
            foreach (var row in plan)
            {
                Console.WriteLine($"{row.Level,-3} {row.Id,-26} {row.SizeHuman,-10} {row.FilesCount,-6} {row.Status,-10} {row.Name}");
                if (row.Status == "ready") totalReadyBytes += row.SizeBytes;
            }

            Console.WriteLine(new string('-', 85));
            Console.WriteLine($"可清理合计: {CleanerEngine.HumanSize(totalReadyBytes)} (仅统计 status=ready)");

            if (!apply)
            {
                Console.WriteLine("\n[提示] 当前为只读预览模式。如需真正执行，请加参数 --apply 并输入确认令牌。");
                return 0;
            }

            Console.Write("\n警告：此操作将把可清理项移入回收站。请输入 'DELETE' 确认: ");
            var token = Console.ReadLine()?.Trim();
            if (token != "DELETE")
            {
                Console.WriteLine("令牌不匹配，已取消操作。");
                return 2;
            }

            var logFile = Path.Combine(engine.RootDir, "out", $"cli_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            using var logger = new AuditLogger(logFile);
            var (freed, count, failed) = engine.ExecutePlan(plan, plan.Where(r => r.Status == "ready").Select(r => r.Id), logger);

            Console.WriteLine($"\n清理完成！共释放空间: {CleanerEngine.HumanSize(freed)}，处理文件: {count} 个。失败: {failed.Count} 个。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"运行失败: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    private static int RunCheckRules()
    {
        Console.WriteLine("=== disk-guardian C# 核心自检 | mode=check | level<=1 ===");
        Console.WriteLine("--- HARD_DENY self-test (18 条安全断言) ---");

        var (hardOk, hardLogs) = HardDeny.RunSelfTest();
        foreach (var l in hardLogs)
        {
            Console.WriteLine(l);
        }

        Console.WriteLine("\n--- ProjectDiscoverer self-test (3 条发现断言) ---");
        var (discOk, discLogs) = ProjectDiscoverer.RunDiscoverSelfTest();
        foreach (var l in discLogs)
        {
            Console.WriteLine(l);
        }

        Console.WriteLine("--- end self-test ---\n");

        if (hardOk && discOk)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("ALL 21 SELF-TEST ASSERTIONS PASSED! 核心安全与防误杀机制运行正常。");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("SELF-TEST FAILED! 存在安全缺陷，请检查阻断逻辑。");
        Console.ResetColor();
        return 1;
    }

    private static int RunCheckProxy()
    {
        Console.WriteLine("=== disk-guardian 系统网络与幽灵代理体检 (ProxyDoctor) ===\n");
        var report = ProxyDoctor.Diagnose();
        Console.WriteLine($"【总体结论】: {report.Summary}\n");

        Console.WriteLine("--- 代理核心配置概览 ---");
        Console.WriteLine($"  * 工作模式:     {report.ProxyTypeDisplay}");
        Console.WriteLine($"  * 服务器地址:   {(string.IsNullOrEmpty(report.ProxyHost) ? "(无)" : report.ProxyHost)}");
        Console.WriteLine($"  * 代理端口:     {(report.ProxyPort.HasValue ? report.ProxyPort.Value.ToString() : "(无)")}");
        Console.WriteLine($"  * 本地端口状态: {report.PortStatusDisplay}");
        Console.WriteLine($"  * WinINET标志:  {report.BinaryFlagDescription}");
        if (!string.IsNullOrEmpty(report.AutoConfigUrl))
            Console.WriteLine($"  * PAC 脚本:     {report.AutoConfigUrl}");
        if (!string.IsNullOrEmpty(report.ProxyOverride))
            Console.WriteLine($"  * 绕过名单:     {report.ProxyOverride}");

        Console.WriteLine("\n--- 下游环境与主流 Agent IDE 防线 ---");
        Console.WriteLine($"  * 用户环境变量: {report.EnvStatusDisplay}");
        Console.WriteLine($"  * Git 全局代理: {report.GitStatusDisplay}");
        Console.WriteLine($"  * IDE 代理综合: {report.AppHardeningDisplay}");

        if (report.IdeList.Count > 0)
        {
            Console.WriteLine("\n--- 已识别 Agent IDE 独立诊断 ---");
            foreach (var ide in report.IdeList)
            {
                Console.WriteLine($"  [{ide.Name}] {ide.StatusDisplay}");
                Console.WriteLine($"     路径: {ide.SettingsPath}");
            }
        }

        if (report.RunningProxyClients.Count > 0)
        {
            Console.WriteLine("\n--- 后台常驻代理客户端/系统服务 ---");
            foreach (var client in report.RunningProxyClients)
            {
                Console.WriteLine($"  * {client}");
            }
        }

        if (report.Details.Count > 0)
        {
            Console.WriteLine("\n--- 详细技术排查诊断取证 ---");
            foreach (var d in report.Details)
            {
                Console.WriteLine($"  - {d}");
            }
        }

        Console.WriteLine("\n" + (report.HasAnomaly ? "【告警】检测到异常！建议执行: disk-guardian --fix-proxy 进行一键安全清洗。" : "【网络概况】" + (report.ProxyEnable ? "当前代理工作中。若需打游戏直连，请执行: disk-guardian --direct" : "纯净直连模式，无代理干扰。")));
        return report.HasAnomaly ? 1 : 0;
    }

    private static int RunFixProxy()
    {
        Console.WriteLine("=== disk-guardian 幽灵代理安全清洗与修复 ===\n");
        var res = ProxyDoctor.Repair(hardenWorkBuddy: true);
        if (res.Succeeded)
        {
            Console.WriteLine("[修复成功] 已执行以下安全恢复步骤:");
            foreach (var act in res.ActionsTaken)
            {
                Console.WriteLine($"  ✓ {act}");
            }
            Console.WriteLine($"\n系统设置已向操作系统全量广播生效。备份文件保存在:\n  {res.BackupPath}");
            return 0;
        }
        else
        {
            Console.WriteLine($"[修复失败]: {res.ErrorMessage}");
            return 1;
        }
    }

    private static int RunSwitchToPureDirect()
    {
        Console.WriteLine("=== disk-guardian 一键切回纯净直连模式 (游戏/低延迟模式) ===\n");
        var res = ProxyDoctor.SwitchToPureDirect(terminateRunningClients: true);
        if (res.Succeeded)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[直连切换成功] 已彻底消除系统代理与后台驻留:");
            Console.ResetColor();
            foreach (var act in res.ActionsTaken)
            {
                Console.WriteLine($"  ✓ {act}");
            }
            Console.WriteLine($"\n系统设置与 DNS 解析缓存已全量即刻生效。备份已归档至:\n  {res.BackupPath}");
            Console.WriteLine("提示: 您的 FlClash 配置与订阅已完整保留，下次需要时直接重新启动 FlClash 即可。");
            return 0;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[切换失败]: {res.ErrorMessage}");
            Console.ResetColor();
            return 1;
        }
    }

    private static int RunHardenIdeProxy()
    {
        Console.WriteLine("=== disk-guardian 主流 Agent IDE 代理防线一键加固 ===\n");
        Console.WriteLine("正在探测 VS Code, Cursor, Trae, WorkBuddy, Windsurf 等并注入 proxySupport 与活跃代理...\n");

        var (count, logs) = ProxyDoctor.HardenAllIdeProxies();
        foreach (var l in logs)
        {
            Console.WriteLine($"  ✓ {l}");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[加固完成] 共为 {count} 款已安装的 Agent IDE 成功开启代理支持与本地绑定！");
        Console.WriteLine("重启对应 IDE 后，自定义海外模型（DeepSeek、Claude、OpenAI、TokenHarbor 等）即可顺畅连通。");
        Console.ResetColor();
        return 0;
    }

    private static int RunCheckShell()
    {
        Console.WriteLine("=== disk-guardian 桌面外壳与资源管理器健康体检 (ExplorerDoctor) ===\n");
        var report = ExplorerDoctor.Diagnose();
        Console.WriteLine($"【总体结论】: {report.Summary}\n");

        Console.WriteLine("--- 外壳与资源管理器核心指标 ---");
        Console.WriteLine($"  * 系统内核版本:     {report.SystemVersionDisplay}");
        Console.WriteLine($"  * 当前外壳架构:     {report.ShellArchitecture}");
        Console.WriteLine($"  * 现代Fluent命令栏: {report.BlockedStatusDisplay}");
        Console.WriteLine($"  * 窗口多进程策略:   {report.SeparateProcessDisplay}");
        Console.WriteLine($"  * 快捷截图工具:     {report.SnippingStatusDisplay}");
        Console.WriteLine($"  * 幽灵隐藏窗口:     {report.GhostWindowsDisplay}");
        Console.WriteLine($"  * 运行权限环境:     {report.IntegrityStatusDisplay}");

        if (report.Details.Count > 0)
        {
            Console.WriteLine("\n--- 底层排查诊断取证 ---");
            foreach (var d in report.Details)
            {
                Console.WriteLine($"  {d}");
            }
        }

        Console.WriteLine();
        if (report.HasAnomaly)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("【建议】检测到系统外壳降级/阻断或幽灵窗口风险！可执行: disk-guardian --fix-shell 或 --clean-explorer-ghosts");
            Console.ResetColor();
            return 1;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("【健康】资源管理器配置纯正，处于 Windows 11 原生多标签页与现代 Fluent 状态。");
        Console.ResetColor();
        return 0;
    }

    private static int RunFixShell()
    {
        Console.WriteLine("=== disk-guardian 恢复 Windows 11 原生资源管理器外壳 ===\n");
        var res = ExplorerDoctor.Repair();
        if (res.Succeeded)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[修复成功] 已执行以下安全恢复步骤:");
            Console.ResetColor();
            foreach (var act in res.ActionsTaken)
            {
                Console.WriteLine($"  ✓ {act}");
            }

            Console.WriteLine("\n[生效说明]:");
            Console.WriteLine("  1. 已通过 Win32 API 广播外壳刷新通知（零黑框、绝不暴力杀 explorer.exe）。");
            Console.WriteLine("  2. 新打开的资源管理器窗口（Win + E）将即刻生效 Win11 现代标签页。");
            Console.WriteLine("  3. 若需当前旧窗口立即变更为新版，可在任务管理器中右键【Windows 资源管理器】点击【重新启动】。");
            return 0;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[修复失败]: {res.ErrorMessage}");
            Console.ResetColor();
            return 1;
        }
    }

    private static int RunCheckBrowser()
    {
        Console.WriteLine("=== disk-guardian 浏览器健康体检 (BrowserDoctor) ===");
        var report = BrowserDoctor.Diagnose("msedge");
        Console.WriteLine($"目标浏览器: {report.DisplayName} (主进程 PID: {(report.IsRunning ? report.MainProcessId : "未运行")})");
        Console.WriteLine($"健康评级: {report.HealthRatingDisplay}");
        Console.WriteLine($"进程总数: {report.TotalProcessCount} 个");
        Console.WriteLine($"总物理内存: {report.TotalMemoryHuman}");
        Console.WriteLine($"GPU 显存开销: {report.GpuMemoryHuman} ({(report.IsGpuBloated ? "⚠️ 显存严重膨胀，建议释放" : "正常")})");
        Console.WriteLine($"活跃网页渲染: {report.RendererCount} 个 | 扩展插件: {report.ExtensionCount} 个 | 网络与辅助: {report.UtilityCount} 个");
        Console.WriteLine($"\n[诊断结论]: {report.SummaryMessage}");

        if (report.TopProcesses.Count > 0)
        {
            Console.WriteLine("\n[内存占用最高的前 5 个子进程]:");
            foreach (var p in report.TopProcesses.Take(5))
            {
                Console.WriteLine($"  · PID {p.Id,-6} | {p.WorkingSetHuman,-10} | {p.TypeDisplay} {(string.IsNullOrEmpty(p.Detail) ? "" : $"({p.Detail})")}");
            }
        }

        return report.HealthRating == "critical" ? 1 : 0;
    }

    private static int RunFixBrowser()
    {
        Console.WriteLine("=== disk-guardian 浏览器无损性能自愈 (BrowserDoctor) ===");
        Console.WriteLine("1. 正在无损重启 GPU 显存渲染通道 (零网页关闭、零数据丢失)...");
        var (gpuOk, gpuMsg, gpuFreed) = BrowserDoctor.ReleaseGpuMemory("msedge");
        Console.WriteLine($"   {(gpuOk ? "[成功]" : "[提示]")} {gpuMsg}");

        Console.WriteLine("\n2. 正在对闲置标签页执行内存修剪 (EmptyWorkingSet)...");
        var (trimOk, trimMsg, trimFreed) = BrowserDoctor.TrimMemory("msedge");
        Console.WriteLine($"   {(trimOk ? "[成功]" : "[提示]")} {trimMsg}");

        Console.WriteLine($"\n总计自愈释放空间: {CleanerEngine.HumanSize(gpuFreed + trimFreed)}，浏览器已彻底恢复丝滑！");
        return 0;
    }

    private static int RunResetSnipping()
    {
        Console.WriteLine("=== disk-guardian 快捷截图工具一键重置 (SnippingTool) ===");
        var (ok, count, msg) = ExplorerDoctor.ResetSnippingTool();
        if (ok)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[成功] {msg}");
            Console.ResetColor();
            return 0;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[失败] {msg}");
            Console.ResetColor();
            return 1;
        }
    }

    private static int RunCheckDevices()
    {
        Console.WriteLine("=== disk-guardian 硬件重连风暴与桌面输入体检 (DeviceDoctor) ===");
        var report = DeviceDoctor.Diagnose();
        Console.WriteLine($"健康评级: {report.HealthRatingDisplay}");
        Console.WriteLine($"近15分钟风暴事件: {report.TotalStormEvents} 次 (BTHUSB={report.BthStormCount}, USB={report.UsbResetCount})");
        Console.WriteLine($"蓝牙适配器: {report.BluetoothAdapterName} ({(report.BluetoothAdapterHealthy ? "正常" : "异常")})");
        if (!string.IsNullOrWhiteSpace(report.LastStormSummary))
        {
            Console.WriteLine($"最近一次风暴: [{report.LastStormTime:HH:mm:ss}] {report.LastStormSummary}");
        }

        if (report.InputHosts.Count > 0)
        {
            Console.WriteLine("\n[桌面输入与菜单宿主状态]:");
            foreach (var h in report.InputHosts)
            {
                Console.WriteLine($"  · {h.ProcessName,-24} PID={h.Pid,-6} | {h.WorkingSetHuman,-10} | {h.ThreadCount} 线程{(h.IsBloated ? " [⚠️ 膨胀]" : "")}");
            }
        }

        if (report.ErrorDevices.Count > 0)
        {
            Console.WriteLine($"\n[异常 PnP 设备 ({report.ErrorDevices.Count} 个)]:");
            foreach (var dev in report.ErrorDevices)
            {
                var hint = dev.IsSafeToDisable ? " [可安全禁用重复虚拟实例]" : "";
                Console.WriteLine($"  · Code {dev.ErrorCode,-2} | {dev.Name} ({dev.DeviceId}){hint}");
            }
        }

        Console.WriteLine($"\n[诊断结论]: {report.SummaryMessage}");
        return report.HealthRating == "storm" ? 1 : 0;
    }

    private static int RunDisableErrorDevices()
    {
        Console.WriteLine("=== disk-guardian 禁用重复异常虚拟设备 (DeviceDoctor) ===");
        var report = DeviceDoctor.Diagnose();
        var targets = report.ErrorDevices.Where(d => d.IsSafeToDisable).ToList();
        if (targets.Count == 0)
        {
            Console.WriteLine("当前未发现可安全禁用的 Code 10 重复虚拟设备。");
            return 0;
        }

        var (ok, fail, logs) = DeviceDoctor.DisableSafeErrorDevices(targets);
        foreach (var l in logs)
        {
            Console.WriteLine($"  {l}");
        }
        Console.WriteLine($"\n[完成] 成功禁用 {ok} 项，失败 {fail} 项。");
        return fail > 0 ? 1 : 0;
    }

    private static int RunResetInput()
    {
        Console.WriteLine("=== disk-guardian 安全刷新桌面输入与开始菜单宿主 (DeviceDoctor) ===");
        var (ok, _, msg) = DeviceDoctor.ResetInputHosts();
        Console.WriteLine($"{(ok ? "[成功]" : "[提示]")} {msg}");
        return ok ? 0 : 1;
    }

    private static int RunCheckStartup()
    {
        Console.WriteLine("=== disk-guardian 8维启动项全量体检 (StartupDoctor) ===");
        var report = StartupDoctor.Scan();
        Console.WriteLine(report.SummaryMessage);
        Console.WriteLine($"网络栈联动诊断: {ProxyDoctor.CheckNetworkStackHealth().Summary}");

        var optimizable = report.Items.Where(i => i.RiskLevel == "SafeToDisable" && i.IsEnabled).ToList();
        if (optimizable.Count > 0)
        {
            Console.WriteLine($"\n[建议可优化/冗余项 ({optimizable.Count} 个)]:");
            foreach (var item in optimizable.Take(15))
            {
                Console.WriteLine($"  · {item.CategoryDisplay} | {item.Name} -> {item.Command}");
            }
        }
        return 0;
    }

    private static int RunOptimizeStartup()
    {
        Console.WriteLine("=== disk-guardian 一键无损优化冗余启动项 (StartupDoctor) ===");
        var report = StartupDoctor.Scan();
        var targets = report.Items.Where(i => i.RiskLevel == "SafeToDisable" && i.IsEnabled && i.CanToggle).ToList();
        if (targets.Count == 0)
        {
            Console.WriteLine("当前没有需要优化的已启用冗余启动项（CrossDesk 等远控服务与核心驱动已保留）。");
            return 0;
        }

        var (okCount, failCount, logs) = StartupDoctor.DisableAllOptimizable(targets);
        foreach (var l in logs)
        {
            Console.WriteLine($"  {l}");
        }
        Console.WriteLine($"\n[完成] 成功无损禁用 {okCount} 项，失败 {failCount} 项（系统服务/高权限任务需以管理员运行）。");
        return failCount > 0 ? 1 : 0;
    }

    private static int RunCheckCrash()
    {
        Console.WriteLine("=== disk-guardian 内核健康与蓝屏观察期体检 (CrashDoctor) ===");
        Console.WriteLine();
        var report = CrashDoctor.Diagnose();

        Console.WriteLine($"健康评级: {report.HealthRatingDisplay}");
        Console.WriteLine($"系统版本: {report.OsBuildDisplay}");
        Console.WriteLine($"观察期  : {report.ObservationDisplay}");
        Console.WriteLine($"WDDM    : {report.WddmVersion}（{(report.WddmDate.HasValue ? report.WddmDate.Value.ToString("yyyy-MM-dd") : "?")}）");
        Console.WriteLine($"显卡驱动: {report.GpuDriverVersion}（{(report.GpuDriverDate.HasValue ? report.GpuDriverDate.Value.ToString("yyyy-MM-dd") : "?")}）");
        Console.WriteLine($"错配跨度: {report.MismatchDisplay}");
        Console.WriteLine();
        Console.WriteLine($"[诊断结论]: {report.SummaryMessage}");
        foreach (var d in report.Details)
        {
            Console.WriteLine($"  · {d}");
        }

        return report.HealthRating == "danger" ? 2 : 0;
    }

    private static int RunCheckPower()
    {
        Console.WriteLine("=== disk-guardian 电源调度与温控偏好体检 (PowerDoctor) ===");
        var report = PowerDoctor.Diagnose();
        Console.WriteLine($"健康评级: {report.HealthRatingDisplay}");
        Console.WriteLine($"当前方案: {report.ActiveSchemeName} ({report.ActiveSchemeGuid})");
        Console.WriteLine($"性能核偏好 (PERFEPP):  {report.EppDisplay}");
        Console.WriteLine($"能效核偏好 (PERFEPP1): {report.Epp1Display}");
        Console.WriteLine($"核心休止 (CPMINCORES): {report.CoreParkDisplay}");
        Console.WriteLine($"增强模式 (BOOSTMODE):  {report.BoostModeDisplay}");
        Console.WriteLine($"\n[诊断结论]: {report.SummaryMessage}");
        foreach (var d in report.Details)
        {
            Console.WriteLine($"  · {d}");
        }
        return 0;
    }

    private static int RunOptimizePower()
    {
        Console.WriteLine("=== disk-guardian 电源调度温和降温调优 (PowerDoctor) ===");
        var (ok, msg) = PowerDoctor.OptimizeGentle();
        Console.WriteLine($"{(ok ? "[成功]" : "[失败]")} {msg}");
        return ok ? 0 : 1;
    }

    private static int RunRestorePower()
    {
        Console.WriteLine("=== disk-guardian 恢复电源默认偏好 (PowerDoctor) ===");
        var (ok, msg) = PowerDoctor.RestoreDefault();
        Console.WriteLine($"{(ok ? "[成功]" : "[失败]")} {msg}");
        return ok ? 0 : 1;
    }

    private static int RunCleanExplorerGhosts()
    {
        Console.WriteLine("=== disk-guardian 清理 Explorer 幽灵隐藏窗口 (Visible=False) ===");
        var (ok, count, msg) = ExplorerDoctor.CleanGhostWindows();
        Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"{(ok ? "[成功]" : "[失败]")} {msg}");
        Console.ResetColor();
        return ok ? 0 : 1;
    }

    private static (string? filter, int? port) ParseGhostArgs(string[] args)
    {
        string? filter = null;
        int? port = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--filter" && i + 1 < args.Length)
            {
                filter = args[++i];
            }
            else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out int p))
            {
                port = p;
            }
        }
        return (filter, port);
    }

    private static int RunCheckGhosts(string[] args)
    {
        var (filter, port) = ParseGhostArgs(args);
        Console.WriteLine("=== disk-guardian 开发期幽灵进程与隐藏窗口体检 (GhostProcessDoctor) ===\n");
        if (!string.IsNullOrWhiteSpace(filter) || port.HasValue)
        {
            Console.WriteLine($"过滤条件: filter=\"{filter ?? "*"}\"  port={(port.HasValue ? port.Value.ToString() : "*")}\n");
        }

        var report = GhostProcessDoctor.Diagnose(filter, port);
        Console.WriteLine($"【扫描结论】: {report.Summary}");
        Console.WriteLine($"  * 幽灵/重复进程数: {report.TotalGhostCount} 个 (总内存 {report.TotalMemoryHuman})");
        if (!port.HasValue && string.IsNullOrWhiteSpace(filter))
        {
            Console.WriteLine($"  * Explorer 隐藏窗: {report.ExplorerGhostWindowCount} 个");
        }

        if (report.Items.Count > 0)
        {
            Console.WriteLine("\n--- 疑似幽灵进程清单 ---");
            foreach (var item in report.Items)
            {
                Console.WriteLine($"  · [{item.CategoryDisplay}] {item.ProcessName,-18} PID={item.Pid,-6} 内存={item.MemoryHuman,-9} 端口={item.PortsDisplay,-8}");
                Console.WriteLine($"    原因: {item.Reason}");
                Console.WriteLine($"    命令: {item.CommandLineShort}");
            }
            Console.WriteLine("\n提示: 如确认清理上述进程，请追加 --yes 参数运行: disk-guardian --clean-ghosts --yes");
        }

        return report.HasGhosts ? 1 : 0;
    }

    private static int RunCleanGhosts(string[] args)
    {
        var (filter, port) = ParseGhostArgs(args);
        bool confirmed = args.Contains("--yes") || args.Contains("-y");

        Console.WriteLine("=== disk-guardian 开发期幽灵进程与隐藏窗口清理 (GhostProcessDoctor) ===\n");
        var report = GhostProcessDoctor.Diagnose(filter, port);

        if (!report.HasGhosts)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[干净] 未发现可清理的幽灵进程或 Explorer 隐藏窗口。");
            Console.ResetColor();
            return 0;
        }

        Console.WriteLine($"[预览] {report.Summary}");
        foreach (var item in report.Items)
        {
            Console.WriteLine($"  · [{item.CategoryDisplay}] {item.ProcessName} (PID={item.Pid}, {item.MemoryHuman}, 端口={item.PortsDisplay}) - {item.CommandLineShort}");
        }

        if (!confirmed && report.Items.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("\n[安全保护] 仅扫描预览，未终止进程。确认清理请加上 --yes 参数。");
            Console.ResetColor();
            return 1;
        }

        var res = GhostProcessDoctor.KillProcesses(
            report.Items.Select(i => i.Pid),
            alsoCleanExplorerGhosts: !port.HasValue && string.IsNullOrWhiteSpace(filter));

        foreach (var d in res.Details)
        {
            Console.WriteLine($"  {d}");
        }
        Console.ForegroundColor = res.Succeeded ? ConsoleColor.Green : ConsoleColor.Yellow;
        Console.WriteLine($"\n[结果] {res.Message}");
        Console.ResetColor();
        return res.Succeeded ? 0 : 1;
    }
}
