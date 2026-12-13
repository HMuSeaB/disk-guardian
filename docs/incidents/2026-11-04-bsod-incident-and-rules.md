# 蓝屏排障事实与禁区溯源台账 (2026-11-04 ~ 12-13)

> **核心定位**：本文件是 `disk-guardian` 规则体系的“事实出处（Provenance）”。
> 本项目的首要目标不是激进腾出空间，而是**将真实事故的惨痛教训固化为不可绕过的安全契约**。
> 没有本台账，`guardian.py` 中的 `HARD_DENY` 将失去其物理合法性。

---

## 1. 事故背景与物理环境

- **测试机型**：来酷 Bellator N176 笔记本
- **硬件配置**：
  - CPU: AMD Ryzen 9 8940HX
  - 显卡: NVIDIA GeForce RTX 5060 Laptop GPU + AMD Radeon 610M (核显)
  - 内存: 32 GB (Micron 16G + Sinker 16G 混插，DDR5-5200 JEDEC，未超频)
- **操作系统**：事发时 Windows 11 26100.7462 (24H2/25H2 预览分支)，开启 VBS-HVCI (基于虚拟化的安全性)；
  排障期间历经 **25H2 (26200.9711)**，2026-12-13 又被推到 **26H2 (26300.10251)**（详见第 5 节）
- **发生时间**：2026-11-04 首次爆发；2026-11-24 复发一次；此后进入观察期
- **排障现场与工具仓库**：
  - 排障工具链与完整取证长文归存于：`D:\4rchive\Code\DOUZHANZHE-Control\tools\crash\`
  - 符号级取证主报告：`D:\4rchive\Code\DOUZHANZHE-Control\tools\crash\crash-report-2026-11-04.md`（15 节）
  - 使用 WinDbg 官方 `cdb.exe` 配合微软符号服务器对 minidump 逐个进行 `!analyze -v` 符号级还原。

---

## 2. 事故核心结论与教训

1. **BugCheck 集中显形**：
   - 发生多次 `0x1E (KMODE_EXCEPTION_NOT_HANDLED)`、`0xA (IRQL_NOT_LESS_OR_EQUAL)`、`0x50 (PAGE_FAULT_IN_NONPAGED_AREA)`、`0xBE (ATTEMPTED_WRITE_TO_READONLY_MEMORY)` 与 `0x4D (PFN_LIST_CORRUPT)`。
   - 核心调用栈崩在 `nt!ExpGetPoolTagInfoTarget+0x1c5`，系内核在 CPU 空闲循环（`KiIdleLoop`）中遍历池标签时读到非法指针 `0xFFFFFFFFFFFFFFFF`。
2. **证据链断裂惨痛教训（前后两次）**：
   - 11-04 当天至少发生 6 次崩溃，但排障时发现早期的 `110426-8703-01.dmp` 与部分关键事件日志
     已被系统或传统清理机制擦除，导致定位一度陷入被动。
   - **2026-11-24 再次复发时，事件日志里连 1001/41/6008 都查不到**，只剩
     `C:\Windows\Minidump\112426-9187-01.dmp` 一个孤证。几乎可以确定是清理工具的
     「Windows 事件」规则删掉的（Dism++ 与 disk-guardian 类工具都有这条）——
     **自己的清理工具亲手毁掉了排查现场**，这是本项目 HARD_DENY 存在的直接理由。
3. **专用防御机制落地**：
   - 为确保蓝屏即使在系统盘极度紧张时也能完整落盘，系统配置了 `dedicateddumpfile.sys` 独立转储文件
     （8 GB，`CrashDumpEnabled=2`）。
   - ⚠ **Driver Verifier 实际从未启用**：2026-11-05 复核 `verifier /querysettings`，
     标志为 `0x00000000`、受验驱动为「无」。特殊池方案评估后认为对本机**不对症**
     （本次坏的是 nt 静态数据区/pool tracker 指针，不是驱动自己申请的池块），故未启用。

---

## 3. 事故教训与 disk-guardian 硬禁区 (HARD_DENY) 映射矩阵

`disk-guardian` 绝不使用通用的“推荐清理”逻辑。本工具所有的 `HARD_DENY` 代码常量，均直接由本次排障事实一对一派生：

| 受保护路径 / 对象 | 来源事故教训 | 为何绝对禁止清理 (HARD_DENY) | 对应工具对比 |
| :--- | :--- | :--- | :--- |
| `%SystemRoot%\System32\winevt\Logs` | 11-04 蓝屏事件证据断链 | Windows 事件日志记录了 BugCheck 发生前后的驱动状态与硬件错误（WHEA），一旦清空将彻底丧失根因定位能力。 | Dism++: L3（允许清）<br/>**disk-guardian: HARD_DENY** |
| `%SystemRoot%\MEMORY.DMP`<br/>`%SystemRoot%\Minidump`<br/>`%LOCALAPPDATA%\CrashDumps` | 5 次内核崩溃转储排障 | 当前正处于 25H2 观察期，保留 dmp 是判断内存混插与驱动验证器是否再次捕获野指针的唯一物证。 | 通用清理器: 默认列为垃圾<br/>**disk-guardian: HARD_DENY** |
| `*\dedicateddumpfile.sys` | 专用转储保障机制 | 本机通过脚本专门分配的应急转储文件，删除将导致系统蓝屏时无法生成崩溃转储。 | **disk-guardian: HARD_DENY** |
| `%SystemRoot%\Microsoft.NET\assembly`<br/>`%SystemRoot%\assembly` | 11-07 磁盘清理实测事故 | 清空 `NativeImages_*` 缓存后，系统后台 NGEN 服务会立即并发满载重编译，反向吞噬约 2.5 GiB 磁盘，并造成系统卡顿与干扰。 | Dism++: L2（推荐清）<br/>**disk-guardian: HARD_DENY** |
| `%SystemRoot%\Installer` | MSI 依赖完整性 | 存放软件卸载与修复基准包，清空会导致后续软件升级、卸载甚至系统补丁修复全面报错。 | Dism++: L0（带警告）<br/>**disk-guardian: HARD_DENY** |
| `%SystemRoot%\WinSxS`<br/>系统还原点 | 观察期系统回滚能力 | Dism++ 的“被取代组件清理”与“ResetBase”在 25H2 观察期极度危险，一旦更新引入新崩溃，清空后将无法卸载更新。 | Dism++: L2（推荐清）<br/>**disk-guardian: 观察期全面冻结** |

---

## 4. 机器状态契约 (Machine State Context)

根据 `docs/architecture/evidence-ledger-design.md` 的规范，策略编译必须输入当前机器状态：

```text
       [机器状态: OBSERVATION (观察期)]
                     │
    ┌────────────────┴────────────────┐
    ▼                                 ▼
【永久禁区】                       【观察期专属禁区】
• winevt 事件日志                 • 崩溃转储 (dmp)
• dedicateddumpfile.sys           • WinSxS 组件存储清理
• NET 程序集缓存 (assembly)       • 系统还原点
• Installer 目录
```

- **当前生效状态**：`OBSERVATION`（2026-11-04 起生效，2026-12-13 因 26H2 落地**重新起算**，见第 5 节）。
- **解除条件**：连续 30 天无 BugCheck 记录，且经人工审核后方可将机器状态迁至 `NORMAL`；即使进入 `NORMAL`，事件日志与专用转储仍受保护。

---

## 5. 2026-11-24 复发 与 2026-12-13 被推上 26H2

### 5.1 第十一次崩溃（11-24）

- 转储：`C:\Windows\Minidump\112426-9187-01.dmp`（7.70 MB，2026-11-24 10:41）
- **BugCheck `0x1E`**，参数1 `0xFFFFFFFFC0000005`（STATUS_ACCESS_VIOLATION），
  参数2 `0xFFFFF802CCF83D28`
- 逐条核对转储内 267 个驱动的地址范围：**参数2 不落在任何已加载模块内**，
  比最高模块地址还高出约 790 MB → 指向未映射区域，野指针或被写坏的内核地址
- 与 11-04 那批**同一形状**（`0x1E` + 访问违例 + 地址异常）。说明 25H2 没有根治根因，
  只是把频率从「一天 5 次」压到了「35 天 1 次」
- 解析方法备忘：minidump 的 BugCheckCode 在**文件偏移 `0x38`**，不在 triage 头（`0x2000`）；
  驱动列表在 `0x2000 + DriverListOffset`，条目步长 `0x90`，`DllBase` 在 `+0x28`、`SizeOfImage` 在 `+0x58`

### 5.2 26H2 强制落地（12-13）

- 12-12 按用户要求禁用了 `wuauserv` / `UsoSvc` / `WaaSMedicSvc`（`Start=4`）并设 `NoAutoUpdate=1`。
- **但禁用拦不住已 staged 的 pending 安装**：12-13 10:36 由 Windows Setup 在启动早期装入，
  结果 `Windows 11 26H2 / Build 26300.10251`。
- 同期 `KB5137282`（.NET 安全更新）安装失败，`0x8024202A`；
  Defender 智能更新 `KB2267602` 正常（不走 wuauserv）。
- 26H2 把 `wuauserv` 重置回 `Start=3`，已重新改回 `4` 并清空 `SoftwareDistribution\Download`。
- `C:\Windows.old` 不存在 → **已无法回退到 25H2**。
- **经验**：要真正挡住功能更新，必须在禁用服务**之前**清空 pending 队列，
  否则重启时 SetupHost 照装不误。

### 5.3 新隐患：WDDM 与显卡驱动错配扩大到 8 个月

| 组件 | 版本 | 日期 |
| :--- | :--- | :--- |
| `dxgmms2.sys` / `dxgkrnl.sys`（WDDM 内核） | `10.0.26100.10248` | **2026-12-12** |
| `nvlddmkm.sys`（NVIDIA 驱动） | `32.0.15.9247` | **2026-04-22** |

25H2 时错配是 4.5 个月，26H2 之后扩大到 **8 个月**。
26H2 落地后 40 分钟内零 `1001`/`41` 事件；**若再出现崩溃，第一嫌疑就是这个错配**，
届时优先考虑更新 NVIDIA 驱动而非再刷 BIOS。

### 5.4 对安全契约的影响

- 观察期**不因 26H2 结束**，反而计时重置：从 `2026-12-13` 重新起算 30 天。
- `dedicateddumpfile.sys`（8 GB）在错配未消除前**不得删除**。
- `WinSxS` / 系统还原点在观察期内继续冻结——26H2 虽已无法回退，
  但保留组件存储仍是后续补丁卸载的唯一手段。

