using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using DiskGuardian.Core.Engine;

namespace DiskGuardian.Core.Diagnostics;

/// <summary>
/// 检测到的幽灵/孤儿/重复堆积进程条目
/// </summary>
public sealed record GhostProcessItem(
    int Pid,
    int ParentPid,
    string ProcessName,
    string Category,
    string CategoryDisplay,
    string CommandLine,
    string CommandLineShort,
    int[] ListeningPorts,
    string PortsDisplay,
    long WorkingSetBytes,
    string MemoryHuman,
    DateTime? StartTime,
    string Reason);

/// <summary>
/// 通用开发期幽灵进程诊断报告
/// </summary>
public sealed record GhostProcessDiagnosisResult(
    bool HasGhosts,
    int TotalGhostCount,
    int ExplorerGhostWindowCount,
    long TotalMemoryBytes,
    string TotalMemoryHuman,
    string Summary,
    List<GhostProcessItem> Items);

/// <summary>
/// 通用幽灵进程清理结果
/// </summary>
public sealed record GhostProcessCleanResult(
    bool Succeeded,
    int KilledCount,
    int FailedCount,
    int CleanedExplorerGhosts,
    long FreedMemoryBytes,
    string FreedMemoryHuman,
    List<string> Details,
    string Message);

/// <summary>
/// 开发期幽灵进程与隐藏窗口治理医生 (GhostProcessDoctor)：
/// 1. 识别父进程已退出但仍在后台驻留的无主孤儿进程（node/python/dotnet/pwsh 等）；
/// 2. 识别同一命令行重复启动 >= 2 次的堆积实例（如多次调试未关的 dev server / SnippingTool）；
/// 3. 通过 Win32 GetExtendedTcpTable 零黑框关联本地监听端口，支持按关键字或端口精准过滤；
/// 4. 严格保护当前进程及其完整父进程链、IDE/AI 宿主进程，绝不误杀调用终端与编辑器。
/// </summary>
public static class GhostProcessDoctor
{
    private static readonly HashSet<string> TargetRuntimeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node.exe",
        "python.exe",
        "pythonw.exe",
        "dotnet.exe",
        "pwsh.exe",
        "powershell.exe",
        "cmd.exe",
        "uvicorn.exe",
        "vite.exe",
        "esbuild.exe",
        "tsx.exe",
        "SnippingTool.exe",
        "ScreenClippingHost.exe"
    };

    private static readonly HashSet<string> SystemCriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "smss.exe", "csrss.exe", "wininit.exe", "services.exe",
        "lsass.exe", "svchost.exe", "winlogon.exe", "dwm.exe", "explorer.exe",
        "SearchHost.exe", "StartMenuExperienceHost.exe", "ShellExperienceHost.exe",
        "RuntimeBroker.exe", "sihost.exe", "ctfmon.exe", "fontdrvhost.exe",
        "DiskGuardian.UI.exe", "DiskGuardian.Cli.exe", "DiskGuardian.Launcher.exe"
    };

    // 默认无过滤扫描时跳过的常见 IDE / AI 工具常驻子进程关键字
    private static readonly string[] IdeHostKeywords =
    {
        "vscode", ".vscode", "antigravity", ".gemini", "cursor", "windsurf",
        "language_server", "tsserver", "eslint", "prettier", "mcp-server",
        "agy-fast", "copilot", "claude", "codex", "devenv"
    };

    private static readonly string[] DevScriptIndicators =
    {
        ".js", ".mjs", ".cjs", ".ts", ".py", "runserver", "http.server",
        "uvicorn", "flask", "fastapi", "vite", "next", "webpack", "nodemon",
        "tsx", "bin\\debug", "bin\\release", "server.py", "watch"
    };

    private sealed record RawProcInfo(
        int Pid,
        int ParentPid,
        string Name,
        string CommandLine,
        string ExecutablePath,
        long WorkingSetBytes,
        DateTime? StartTime);

    /// <summary>
    /// 扫描系统中的开发期幽灵/孤儿/重复堆积进程
    /// </summary>
    public static GhostProcessDiagnosisResult Diagnose(string? filter = null, int? port = null)
    {
        var allProcs = QueryAllProcesses();
        var alivePids = new HashSet<int>(allProcs.Select(p => p.Pid));
        var protectedPids = BuildProtectedAncestorPids(allProcs);
        var portMap = GetListeningPortsByPid();

        bool hasExplicitFilter = !string.IsNullOrWhiteSpace(filter) || port.HasValue;
        string normalizedFilter = filter?.Trim() ?? string.Empty;

        var candidates = new List<RawProcInfo>();
        foreach (var p in allProcs)
        {
            if (p.Pid <= 4 || protectedPids.Contains(p.Pid)) continue;
            if (SystemCriticalNames.Contains(p.Name)) continue;

            if (!hasExplicitFilter && !TargetRuntimeNames.Contains(p.Name))
                continue;

            if (port.HasValue)
            {
                if (!portMap.TryGetValue(p.Pid, out var ports) || !ports.Contains(port.Value))
                    continue;
            }

            if (!string.IsNullOrWhiteSpace(normalizedFilter))
            {
                bool matchName = p.Name.Contains(normalizedFilter, StringComparison.OrdinalIgnoreCase);
                bool matchCmd = p.CommandLine.Contains(normalizedFilter, StringComparison.OrdinalIgnoreCase);
                bool matchPath = p.ExecutablePath.Contains(normalizedFilter, StringComparison.OrdinalIgnoreCase);
                if (!matchName && !matchCmd && !matchPath)
                    continue;
            }

            candidates.Add(p);
        }

        var items = new List<GhostProcessItem>();

        if (hasExplicitFilter)
        {
            // 显式按关键字或端口过滤时，直接列出所有命中项供预览/清理
            foreach (var p in candidates)
            {
                var ports = portMap.TryGetValue(p.Pid, out var ps) ? ps : Array.Empty<int>();
                string category = port.HasValue ? "PortMatch" : "FilterMatch";
                string categoryDisplay = port.HasValue ? "端口占用" : "关键字匹配";
                string reason = port.HasValue
                    ? $"占用本地端口 :{port.Value}"
                    : $"匹配过滤条件 \"{normalizedFilter}\"";

                items.Add(ToItem(p, category, categoryDisplay, ports, reason));
            }
        }
        else
        {
            // 默认智能扫描：识别「重复堆积」与「无主孤儿」
            var duplicateGroups = candidates
                .Where(p => !string.IsNullOrWhiteSpace(p.CommandLine) && !IsIdeManagedProcess(p.CommandLine))
                .GroupBy(p => NormalizeCommandKey(p.Name, p.CommandLine))
                .Where(g => g.Count() >= 2)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.StartTime ?? DateTime.MaxValue).ToList());

            var alreadyAdded = new HashSet<int>();

            // 1. 重复堆积（例如多次运行脚本/截图工具僵死堆积）
            foreach (var kv in duplicateGroups)
            {
                var group = kv.Value;
                bool isSnipping = group[0].Name.Equals("SnippingTool.exe", StringComparison.OrdinalIgnoreCase)
                               || group[0].Name.Equals("ScreenClippingHost.exe", StringComparison.OrdinalIgnoreCase);

                foreach (var p in group)
                {
                    // 仅当存在重复堆积且无可见窗口（或全部为截图僵死进程）时计入
                    if (!isSnipping && HasVisibleMainWindow(p.Pid)) continue;

                    var ports = portMap.TryGetValue(p.Pid, out var ps) ? ps : Array.Empty<int>();
                    items.Add(ToItem(
                        p,
                        "Duplicate",
                        "重复堆积",
                        ports,
                        $"同命令行重复启动了 {group.Count} 个实例"));
                    alreadyAdded.Add(p.Pid);
                }
            }

            // 2. 无主孤儿进程（父进程已退出 + 开发脚本特征 + 无主窗口）
            foreach (var p in candidates)
            {
                if (alreadyAdded.Contains(p.Pid)) continue;
                if (IsIdeManagedProcess(p.CommandLine)) continue;

                bool parentDead = p.ParentPid > 0 && !alivePids.Contains(p.ParentPid);
                if (!parentDead) continue;

                bool looksLikeDevTask = DevScriptIndicators.Any(ind =>
                    p.CommandLine.Contains(ind, StringComparison.OrdinalIgnoreCase));
                bool hasListeningPort = portMap.ContainsKey(p.Pid);

                if (!looksLikeDevTask && !hasListeningPort) continue;
                if (HasVisibleMainWindow(p.Pid)) continue;

                var ports = portMap.TryGetValue(p.Pid, out var ps) ? ps : Array.Empty<int>();
                string reason = hasListeningPort
                    ? $"父进程 (PID {p.ParentPid}) 已退出，但仍占用端口 {string.Join(",", ports)}"
                    : $"父进程 (PID {p.ParentPid}) 已退出，孤儿脚本仍在后台驻留";

                items.Add(ToItem(p, "Orphan", "无主孤儿", ports, reason));
            }
        }

        items = items
            .OrderByDescending(i => i.WorkingSetBytes)
            .ToList();

        // 同时统计 Explorer 幽灵隐藏窗口数
        int explorerGhostCount = 0;
        if (!hasExplicitFilter)
        {
            try
            {
                explorerGhostCount = ExplorerDoctor.Diagnose().GhostWindowCount;
            }
            catch { }
        }

        long totalMem = items.Sum(i => i.WorkingSetBytes);
        bool hasGhosts = items.Count > 0 || explorerGhostCount > 0;

        string summary;
        if (!hasGhosts)
        {
            summary = hasExplicitFilter
                ? "未扫描到符合条件的后台进程。"
                : "后台开发进程与桌面窗口均干净，未发现幽灵残留。";
        }
        else
        {
            var parts = new List<string>();
            if (items.Count > 0)
                parts.Add($"{items.Count} 个幽灵/重复进程（占内存 {CleanerEngine.HumanSize(totalMem)}）");
            if (explorerGhostCount > 0)
                parts.Add($"{explorerGhostCount} 个 Explorer 幽灵隐藏窗口");
            summary = $"发现 {string.Join("、", parts)}。";
        }

        return new GhostProcessDiagnosisResult(
            hasGhosts,
            items.Count,
            explorerGhostCount,
            totalMem,
            CleanerEngine.HumanSize(totalMem),
            summary,
            items);
    }

    /// <summary>
    /// 按指定的 PID 列表安全终止幽灵进程
    /// </summary>
    public static GhostProcessCleanResult KillProcesses(IEnumerable<int> pids, bool alsoCleanExplorerGhosts = false)
    {
        var allProcs = QueryAllProcesses();
        var protectedPids = BuildProtectedAncestorPids(allProcs);
        var procLookup = allProcs.ToDictionary(p => p.Pid, p => p);

        int killed = 0;
        int failed = 0;
        long freedBytes = 0;
        var details = new List<string>();

        foreach (int pid in pids.Distinct())
        {
            if (pid <= 4 || protectedPids.Contains(pid))
            {
                details.Add($"[跳过] PID {pid} 属于受保护的系统或当前调用链进程。");
                continue;
            }

            if (procLookup.TryGetValue(pid, out var info) && SystemCriticalNames.Contains(info.Name))
            {
                details.Add($"[跳过] {info.Name} (PID {pid}) 属于系统关键宿主，禁止终止。");
                continue;
            }

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) continue;

                long ws = info?.WorkingSetBytes ?? proc.WorkingSet64;
                string name = info?.Name ?? proc.ProcessName;

                proc.Kill(entireProcessTree: false);
                killed++;
                freedBytes += ws;
                details.Add($"[已清理] {name} (PID {pid}, 释放 {CleanerEngine.HumanSize(ws)})");
            }
            catch (ArgumentException)
            {
                // 进程已自行退出
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"[失败] PID {pid}: {ex.Message}");
            }
        }

        int cleanedExplorer = 0;
        if (alsoCleanExplorerGhosts)
        {
            var (ok, count, msg) = ExplorerDoctor.CleanGhostWindows();
            if (ok) cleanedExplorer = count;
            details.Add($"[Explorer] {msg}");
        }

        string freedHuman = CleanerEngine.HumanSize(freedBytes);
        string message = killed > 0 || cleanedExplorer > 0
            ? $"清理完成：终止 {killed} 个幽灵进程（释放约 {freedHuman}），关闭 {cleanedExplorer} 个 Explorer 隐藏窗口。"
            : "未执行清理或目标进程已提前退出。";

        return new GhostProcessCleanResult(
            failed == 0,
            killed,
            failed,
            cleanedExplorer,
            freedBytes,
            freedHuman,
            details,
            message);
    }

    /// <summary>
    /// 扫描并一键清理全部检测到的幽灵进程（可选同时清理 Explorer 隐藏窗口）
    /// </summary>
    public static GhostProcessCleanResult CleanAll(string? filter = null, int? port = null, bool alsoCleanExplorerGhosts = true)
    {
        var diag = Diagnose(filter, port);
        bool cleanExplorer = alsoCleanExplorerGhosts && string.IsNullOrWhiteSpace(filter) && !port.HasValue;
        return KillProcesses(diag.Items.Select(i => i.Pid), cleanExplorer);
    }

    private static GhostProcessItem ToItem(RawProcInfo p, string category, string categoryDisplay, int[] ports, string reason)
    {
        string cmd = string.IsNullOrWhiteSpace(p.CommandLine) ? p.ExecutablePath : p.CommandLine;
        string cmdShort = cmd.Length > 96 ? cmd[..93] + "..." : cmd;
        string portsDisplay = ports.Length > 0 ? string.Join(", ", ports.Select(pt => $":{pt}")) : "-";

        return new GhostProcessItem(
            p.Pid,
            p.ParentPid,
            p.Name,
            category,
            categoryDisplay,
            cmd,
            cmdShort,
            ports,
            portsDisplay,
            p.WorkingSetBytes,
            CleanerEngine.HumanSize(p.WorkingSetBytes),
            p.StartTime,
            reason);
    }

    private static bool IsIdeManagedProcess(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        return IdeHostKeywords.Any(k => commandLine.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeCommandKey(string name, string commandLine)
    {
        return $"{name.ToLowerInvariant()}|{string.Join(' ', commandLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}";
    }

    private static bool HasVisibleMainWindow(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainWindowHandle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<int> BuildProtectedAncestorPids(List<RawProcInfo> allProcs)
    {
        var protectedPids = new HashSet<int>();
        var parentLookup = allProcs.ToDictionary(p => p.Pid, p => p.ParentPid);

        int current = Environment.ProcessId;
        for (int depth = 0; depth < 32 && current > 4; depth++)
        {
            if (!protectedPids.Add(current)) break;
            if (!parentLookup.TryGetValue(current, out int parent)) break;
            current = parent;
        }

        return protectedPids;
    }

    private static List<RawProcInfo> QueryAllProcesses()
    {
        var list = new List<RawProcInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, ParentProcessId, Name, CommandLine, ExecutablePath, WorkingSetSize, CreationDate FROM Win32_Process");
            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    int pid = Convert.ToInt32(obj["ProcessId"]);
                    int ppid = Convert.ToInt32(obj["ParentProcessId"]);
                    string name = obj["Name"]?.ToString() ?? string.Empty;
                    string cmd = obj["CommandLine"]?.ToString() ?? string.Empty;
                    string path = obj["ExecutablePath"]?.ToString() ?? string.Empty;
                    long ws = obj["WorkingSetSize"] != null ? Convert.ToInt64(obj["WorkingSetSize"]) : 0L;

                    DateTime? startTime = null;
                    var rawDate = obj["CreationDate"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(rawDate))
                    {
                        try { startTime = ManagementDateTimeConverter.ToDateTime(rawDate); } catch { }
                    }

                    list.Add(new RawProcInfo(pid, ppid, name, cmd, path, ws, startTime));
                }
                catch { }
            }
        }
        catch { }

        return list;
    }

    #region Win32 GetExtendedTcpTable (零黑框获取 PID 监听端口)

    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    private static Dictionary<int, int[]> GetListeningPortsByPid()
    {
        var map = new Dictionary<int, HashSet<int>>();
        int bufferSize = 0;

        // 首次调用获取所需缓冲区大小
        GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
        if (bufferSize <= 0) return new Dictionary<int, int[]>();

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            uint ret = GetExtendedTcpTable(buffer, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (ret != 0) return new Dictionary<int, int[]>();

            int rowCount = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = buffer + 4;
            int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

            for (int i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                int pid = (int)row.owningPid;
                int port = (ushort)IPAddress.NetworkToHostOrder((short)(ushort)row.localPort);

                if (pid > 4 && port > 0)
                {
                    if (!map.TryGetValue(pid, out var set))
                    {
                        set = new HashSet<int>();
                        map[pid] = set;
                    }
                    set.Add(port);
                }

                rowPtr += rowSize;
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return map.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(p => p).ToArray());
    }

    #endregion
}
