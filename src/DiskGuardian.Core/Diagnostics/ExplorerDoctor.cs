using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace DiskGuardian.Core.Diagnostics;

/// <summary>
/// 资源管理器与系统外壳诊断报告
/// </summary>
public sealed record ExplorerDiagnosisResult(
    bool HasAnomaly,
    bool IsWin11,
    bool IsModernShellBlocked,
    string BlockedLocations,
    bool SeparateProcessEnabled,
    string ShellArchitecture,
    string Summary,
    List<string> Details,
    string BlockedStatusDisplay,
    string SeparateProcessDisplay,
    string SystemVersionDisplay,
    string IntegrityStatusDisplay,
    int StuckSnippingCount = 0,
    bool IsSnippingStuck = false,
    string SnippingStatusDisplay = "正常",
    int GhostWindowCount = 0,
    string GhostWindowsDisplay = "无幽灵窗口 (正常)");

/// <summary>
/// 资源管理器与系统外壳修复报告
/// </summary>
public sealed record ExplorerRepairResult(
    bool Succeeded,
    List<string> ActionsTaken,
    string? ErrorMessage,
    bool RequiresRestart);

/// <summary>
/// Windows 资源管理器与桌面外壳健康医生 (ExplorerDoctor)：
/// 1. 深度检测 Win11 现代 Fluent 命令栏与多标签页是否被注册表阻断 (CLSID {e2bf9676-5f8f-435c-97eb-11607a5bedf7})；
/// 2. 探测导致多标签页宿主脱轨的独立进程设置 (SeparateProcess)；
/// 3. 诊断与一键自愈快捷键截图功能卡死 (SnippingTool 僵尸进程死锁堆积)；
/// 4. 提供一键安全还原 Win11 现代原生外壳能力；
/// 5. 遵守 Windows 桌面安全铁律：通过 Win32 API 广播外壳变更，严禁暴力杀死 explorer.exe，杜绝桌面微件坍塌。
/// </summary>
public static class ExplorerDoctor
{
    private const string Win11ModernCommandBarClsid = "{e2bf9676-5f8f-435c-97eb-11607a5bedf7}";
    private const string ShellExtensionsBlockedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";
    private const string ExplorerAdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    // Win32 API：外壳设置变更通知广播
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        UIntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    private static readonly IntPtr HWND_BROADCAST = new(0xffff);
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    /// <summary>
    /// 全面体检系统外壳、资源管理器与快捷键截图配置状态
    /// </summary>
    public static ExplorerDiagnosisResult Diagnose()
    {
        var details = new List<string>();
        bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
        int buildNumber = Environment.OSVersion.Version.Build;
        string sysVersionDisplay = isWin11 ? $"Win11 (Build {buildNumber})" : $"Win10/其他 (Build {buildNumber})";

        bool hkcuBlocked = false;
        bool hklmBlocked = false;
        bool separateProcess = false;

        // 1. 探测注册表 HKCU / HKLM 是否阻断现代命令栏
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(ShellExtensionsBlockedKey, false);
            if (hkcu != null && hkcu.GetValue(Win11ModernCommandBarClsid) != null)
            {
                hkcuBlocked = true;
            }
        }
        catch (Exception ex)
        {
            details.Add($"[排查异常] 读取 HKCU Blocked 注册表失败: {ex.Message}");
        }

        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(ShellExtensionsBlockedKey, false);
            if (hklm != null && hklm.GetValue(Win11ModernCommandBarClsid) != null)
            {
                hklmBlocked = true;
            }
        }
        catch (Exception ex)
        {
            details.Add($"[排查异常] 读取 HKLM Blocked 注册表失败: {ex.Message}");
        }

        // 2. 探测是否启用了独立进程模式
        try
        {
            using var adv = Registry.CurrentUser.OpenSubKey(ExplorerAdvancedKey, false);
            if (adv != null)
            {
                var val = adv.GetValue("SeparateProcess", 0);
                separateProcess = Convert.ToInt32(val) != 0;
            }
        }
        catch (Exception ex)
        {
            details.Add($"[排查异常] 读取 SeparateProcess 设置失败: {ex.Message}");
        }

        // 3. 探测截图工具 (SnippingTool / ScreenClippingHost) 僵死堆积状态
        int stuckSnippingCount = 0;
        var snipProcs = DetectSnippingProcesses();
        stuckSnippingCount = snipProcs.Count;
        bool isSnippingStuck = stuckSnippingCount >= 2;
        string snippingDisplay = isSnippingStuck
            ? $"⚠️ 堆积 {stuckSnippingCount} 个进程 (快捷键卡死)"
            : (stuckSnippingCount == 1 ? "1 个进程驻留 (就绪)" : "通道通畅 (空闲)");

        if (stuckSnippingCount > 0)
        {
            var pids = string.Join(", ", snipProcs.Select(p => $"PID:{p.Id}"));
            if (isSnippingStuck)
            {
                details.Add($"· [截图卡死警报] 检测到 {stuckSnippingCount} 个 SnippingTool 僵死进程堆积 ({pids})，导致 Win+Shift+S 屏幕捕获锁死，需一键重置。");
            }
            else
            {
                details.Add($"· [截图进程] 截图工具运行中 ({pids})，通道正常。");
            }
        }

        // 3.5 探测 Explorer 幽灵隐藏窗口 (Visible = False)
        var ghostWindows = DetectGhostExplorerWindows();
        int ghostWindowCount = ghostWindows.Count;
        bool hasGhostWindows = ghostWindowCount > 0;
        string ghostWindowsDisplay = hasGhostWindows
            ? $"⚠️ 发现 {ghostWindowCount} 个隐藏幽灵窗口"
            : "无幽灵窗口 (正常)";

        if (hasGhostWindows)
        {
            var sample = string.Join(", ", ghostWindows.Take(3));
            var suffix = ghostWindowCount > 3 ? $" 等共 {ghostWindowCount} 个" : "";
            details.Add($"· [幽灵窗口告警] 检测到 {ghostWindowCount} 个 Explorer 隐藏窗口 (Visible=False: {sample}{suffix})，通常由外部脚本误传 windowsHide:true 产生，建议一键清理。");
        }

        // 4. 探测当前运行上下文权限
        bool isElevated = false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            isElevated = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        string integrityDisplay = isElevated ? "管理员提权模式 (可能触发Win32回退)" : "标准用户权限 (正常)";

        // 汇总指标
        bool modernBlocked = hkcuBlocked || hklmBlocked;
        string blockedLocations = (hkcuBlocked, hklmBlocked) switch
        {
            (true, true) => "HKCU + HKLM 同时阻断",
            (true, false) => "HKCU 用户级阻断",
            (false, true) => "HKLM 系统级阻断",
            _ => "未阻断 (正常)"
        };

        string blockedDisplay = modernBlocked ? $"异常拦截 ({blockedLocations})" : "正常放行 (Fluent 原生)";
        string sepDisplay = separateProcess ? "已开启 (会破坏多标签页)" : "未开启 (单宿主共享)";

        bool hasAnomaly = modernBlocked || separateProcess || isSnippingStuck || hasGhostWindows;

        string shellArch;
        string summary;

        if (!isWin11)
        {
            shellArch = "Windows 10 经典 Ribbon 功能区";
            summary = "当前操作系统非 Windows 11，原生即为传统 Ribbon 架构。";
            details.Add("· [环境说明] 系统内核版本低于 22000，原生仅支持 Win30/Win10 传统 ExplorerFrame 界面。");
        }
        else if (hasAnomaly)
        {
            shellArch = modernBlocked || separateProcess ? "经典 Ribbon 降级模式 (Win10 回退)" : "Windows 11 现代 Fluent 多标签页 (XAML)";
            var issues = new List<string>();
            if (modernBlocked) issues.Add("现代 Fluent 命令栏被注册表屏蔽");
            if (separateProcess) issues.Add("开启了独立进程导致多标签页脱轨");
            if (isSnippingStuck) issues.Add($"截图工具僵死堆积 ({stuckSnippingCount} 进程)");
            if (hasGhostWindows) issues.Add($"存在 {ghostWindowCount} 个 Explorer 幽灵隐藏窗口");

            summary = $"检测到 {issues.Count} 项外壳异常：{string.Join("，", issues)}。";

            if (modernBlocked)
                details.Add($"· [阻断证据] 注册表命中 CLSID {Win11ModernCommandBarClsid}，强制屏蔽了 Windows 11 现代 Fluent 命令栏。");
            if (separateProcess)
                details.Add("· [设置冲突] Advanced\\SeparateProcess 为 1，多标签页宿主无法承载新建窗口，自动降级为 Win10 独立窗口。");
        }
        else
        {
            shellArch = "Windows 11 现代 Fluent 多标签页 (XAML)";
            summary = "系统外壳与截图通道健康！处于纯正的 Windows 11 原生多标签页与丝滑截图状态。";
            details.Add("· [外壳纯净] 现代 Fluent 命令栏 CLSID 未被拦截，各项参数正常。");
            details.Add("· [进程策略] 统一单进程宿主，标签页无缝承载。");
        }

        if (isElevated)
        {
            details.Add("· [权限提示] 当前检测程序以管理员权限运行。在 Windows 11 下，若直接调用 explorer.exe，系统出于隔离安全亦可能临时降级唤出 Win10 窗口。");
        }

        // 5. 整合 SystemTools\Explorer-角标开关 能力：扫描 ShellIconOverlayIdentifiers 数量
        try
        {
            using var overlayKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers");
            if (overlayKey != null)
            {
                int overlayCount = overlayKey.GetSubKeyNames().Length;
                details.Add(overlayCount > 15
                    ? $"· [角标告警] 图标叠加处理器共 {overlayCount} 个（超过 Windows 15 个限制，可能拖慢 Explorer，可在「启动项治理」查看）。"
                    : $"· [角标数量] 图标叠加处理器共 {overlayCount} 个（正常）。");
            }
        }
        catch { }

        return new ExplorerDiagnosisResult(
            hasAnomaly,
            isWin11,
            modernBlocked,
            blockedLocations,
            separateProcess,
            shellArch,
            summary,
            details,
            blockedDisplay,
            sepDisplay,
            sysVersionDisplay,
            integrityDisplay,
            stuckSnippingCount,
            isSnippingStuck,
            snippingDisplay,
            ghostWindowCount,
            ghostWindowsDisplay);
    }

    /// <summary>
    /// 一键安全重置截图工具 (SnippingTool / ScreenClippingHost)
    /// 清理所有挂起、死锁的截图进程，释放屏幕捕获独占句柄与剪贴板写锁
    /// </summary>
    public static (bool Succeeded, int CleanedCount, string Message) ResetSnippingTool()
    {
        try
        {
            var targets = new[] { "SnippingTool", "ScreenClippingHost" };
            int count = 0;
            foreach (var name in targets)
            {
                var procs = Process.GetProcessesByName(name);
                foreach (var p in procs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill();
                            count++;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }

            return (true, count, count > 0
                ? $"已成功清理 {count} 个僵死截图进程！屏幕捕获句柄与剪贴板锁已完全释放，按下 Win + Shift + S 即可极速截图。"
                : "当前后台无残留截图进程，截图通道已处于完全纯净状态。");
        }
        catch (Exception ex)
        {
            return (false, 0, $"重置截图工具遇到异常: {ex.Message}");
        }
    }

    private static List<string> DetectGhostExplorerWindows()
    {
        var ghosts = new List<string>();
        object? shell = null;
        object? windows = null;

        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return ghosts;

            shell = Activator.CreateInstance(shellType);
            if (shell == null) return ghosts;

            windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
            if (windows == null) return ghosts;

            int count = Convert.ToInt32(windows.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, windows, null));
            for (int i = 0; i < count; i++)
            {
                object? win = null;
                try
                {
                    win = windows.GetType().InvokeMember("Item", System.Reflection.BindingFlags.InvokeMethod, null, windows, new object[] { i });
                    if (win == null) continue;

                    var winType = win.GetType();
                    bool visible = Convert.ToBoolean(winType.InvokeMember("Visible", System.Reflection.BindingFlags.GetProperty, null, win, null));
                    if (!visible)
                    {
                        string? url = winType.InvokeMember("LocationURL", System.Reflection.BindingFlags.GetProperty, null, win, null)?.ToString();
                        string? name = winType.InvokeMember("LocationName", System.Reflection.BindingFlags.GetProperty, null, win, null)?.ToString();
                        string label = !string.IsNullOrWhiteSpace(url) ? url : (!string.IsNullOrWhiteSpace(name) ? name : "<未知隐藏窗口>");
                        ghosts.Add(label);
                    }
                }
                catch { }
                finally
                {
                    if (win != null && Marshal.IsComObject(win))
                    {
                        try { Marshal.ReleaseComObject(win); } catch { }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (windows != null && Marshal.IsComObject(windows))
            {
                try { Marshal.ReleaseComObject(windows); } catch { }
            }
            if (shell != null && Marshal.IsComObject(shell))
            {
                try { Marshal.ReleaseComObject(shell); } catch { }
            }
        }

        return ghosts;
    }

    /// <summary>
    /// 优雅清理所有 Explorer 幽灵隐藏窗口 (Shell.Application 中 Visible=False 的窗口)
    /// 绝不触碰可见窗口，也绝不暴力杀死 explorer.exe 宿主进程
    /// </summary>
    public static (bool Succeeded, int CleanedCount, string Message) CleanGhostWindows()
    {
        object? shell = null;
        object? windows = null;
        var toClose = new List<object>();

        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null)
                return (false, 0, "无法加载 Shell.Application COM 组件。");

            shell = Activator.CreateInstance(shellType);
            if (shell == null)
                return (false, 0, "无法实例化 Shell.Application。");

            windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
            if (windows == null)
                return (true, 0, "当前无活动的资源管理器窗口。");

            int count = Convert.ToInt32(windows.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, windows, null));
            for (int i = 0; i < count; i++)
            {
                object? win = null;
                try
                {
                    win = windows.GetType().InvokeMember("Item", System.Reflection.BindingFlags.InvokeMethod, null, windows, new object[] { i });
                    if (win == null) continue;

                    bool visible = Convert.ToBoolean(win.GetType().InvokeMember("Visible", System.Reflection.BindingFlags.GetProperty, null, win, null));
                    if (!visible)
                    {
                        toClose.Add(win);
                        win = null; // 移交所有权给 toClose 列表，稍后统一释放
                    }
                }
                catch { }
                finally
                {
                    if (win != null && Marshal.IsComObject(win))
                    {
                        try { Marshal.ReleaseComObject(win); } catch { }
                    }
                }
            }

            int cleaned = 0;
            foreach (var ghost in toClose)
            {
                try
                {
                    ghost.GetType().InvokeMember("Quit", System.Reflection.BindingFlags.InvokeMethod, null, ghost, null);
                    cleaned++;
                }
                catch { }
                finally
                {
                    if (Marshal.IsComObject(ghost))
                    {
                        try { Marshal.ReleaseComObject(ghost); } catch { }
                    }
                }
            }

            return (true, cleaned, cleaned > 0
                ? $"已安全关闭 {cleaned} 个 Explorer 幽灵隐藏窗口 (Visible=False)，正常可见窗口与桌面外壳未受任何影响。"
                : "当前系统干净，未发现 Explorer 幽灵隐藏窗口。");
        }
        catch (Exception ex)
        {
            foreach (var item in toClose)
            {
                if (Marshal.IsComObject(item))
                {
                    try { Marshal.ReleaseComObject(item); } catch { }
                }
            }
            return (false, 0, $"清理 Explorer 幽灵窗口时遇到异常: {ex.Message}");
        }
        finally
        {
            if (windows != null && Marshal.IsComObject(windows))
            {
                try { Marshal.ReleaseComObject(windows); } catch { }
            }
            if (shell != null && Marshal.IsComObject(shell))
            {
                try { Marshal.ReleaseComObject(shell); } catch { }
            }
        }
    }

    private static List<Process> DetectSnippingProcesses()
    {
        var list = new List<Process>();
        try
        {
            var names = new[] { "SnippingTool", "ScreenClippingHost" };
            foreach (var name in names)
            {
                var ps = Process.GetProcessesByName(name);
                list.AddRange(ps);
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 一键安全修复资源管理器外壳设置，恢复 Windows 11 纯正原生状态
    /// </summary>
    public static ExplorerRepairResult Repair()
    {
        var actions = new List<string>();

        try
        {
            // 1. 清理 HKCU Blocked 项
            using (var hkcu = Registry.CurrentUser.OpenSubKey(ShellExtensionsBlockedKey, true))
            {
                if (hkcu != null && hkcu.GetValue(Win11ModernCommandBarClsid) != null)
                {
                    hkcu.DeleteValue(Win11ModernCommandBarClsid, false);
                    actions.Add($"已从 HKCU 注册表中移除对现代命令栏 ({Win11ModernCommandBarClsid}) 的屏蔽项。");
                }
            }

            // 2. 清理 HKLM Blocked 项（需管理员权限，静默尝试）
            try
            {
                using var hklm = Registry.LocalMachine.OpenSubKey(ShellExtensionsBlockedKey, true);
                if (hklm != null && hklm.GetValue(Win11ModernCommandBarClsid) != null)
                {
                    hklm.DeleteValue(Win11ModernCommandBarClsid, false);
                    actions.Add("已从 HKLM 机器级注册表中移除对现代命令栏的屏蔽项。");
                }
            }
            catch (UnauthorizedAccessException)
            {
                actions.Add("提示: HKLM 机器级注册表需要管理员提权方可修改，当前用户级设置已优先修复。");
            }

            // 3. 重置 SeparateProcess 为 0
            using (var adv = Registry.CurrentUser.CreateSubKey(ExplorerAdvancedKey, true))
            {
                if (adv != null)
                {
                    var cur = adv.GetValue("SeparateProcess", 0);
                    if (Convert.ToInt32(cur) != 0)
                    {
                        adv.SetValue("SeparateProcess", 0, RegistryValueKind.DWord);
                        actions.Add("已将【在单独的进程中打开文件夹窗口】(SeparateProcess) 恢复为 0 (单进程共享)。");
                    }
                }
            }

            // 4. 广播外壳设置变更通知（绝不暴力杀 explorer.exe）
            try
            {
                SendMessageTimeout(
                    HWND_BROADCAST,
                    WM_SETTINGCHANGE,
                    UIntPtr.Zero,
                    "Shell",
                    SMTO_ABORTIFHUNG,
                    1500,
                    out _);
                actions.Add("已向 Windows 桌面外壳广播 WM_SETTINGCHANGE 设置刷新事件。");
            }
            catch (Exception ex)
            {
                actions.Add($"广播通知调用异常（不影响设置保存）: {ex.Message}");
            }

            if (actions.Count == 0)
            {
                actions.Add("未检测到需要修复的异常项，系统外壳已处于健康原生状态。");
            }

            return new ExplorerRepairResult(true, actions, null, true);
        }
        catch (Exception ex)
        {
            return new ExplorerRepairResult(false, actions, ex.Message, false);
        }
    }
}
