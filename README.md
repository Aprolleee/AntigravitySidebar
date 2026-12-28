# Antigravity 右侧悬浮一体化侧边栏 (`AntigravitySidebar`)

专为 Windows 11 高分屏（`3072×1920 @ 200% DPI` 等 Per-Monitor DPI v2 环境）打造的原生零依赖 C# 单文件侧边栏守护程序。将桌面版 **Google Antigravity** 变为随叫随到的右侧 `35%` 悬浮抽屉，并在顶部无缝融合一体化项目切换栏，同时保证从桌面图标、任务栏或右下角托盘打开时始终恢复标准全屏桌面版。

---

## 1. 目录结构

```text
<ProjectRoot>\
├── AntigravitySidebar.sln        # Visual Studio 解决方案
├── AntigravitySidebar.csproj     # .NET Framework 4.8 WinExe 工程配置（零警告构建）
├── AntigravitySidebar.cs         # 核心单文件源码（Win32 / DWM / GDI+ Layered / UIA）
├── AntigravitySidebar.exe        # 编译产物（常驻热待命约 2~4 MB 内存，0% CPU）
├── config.ini                    # 尺寸、热键、鼠标侧键、动画与防误触规则配置
├── projects.txt                  # 顶部快捷项目/对话标签清单（支持热重载）
├── state.ini                     # 运行时窗口状态与边框缓存（自动生成，Git 忽略）
├── AGENTS.md                     # AI 代理协作规范、核心状态机不变量与防回退红线
├── scripts\
│   └── build.ps1                 # 一键停旧进程 → 零警告编译 → WMI 独立热启动守护进程
└── tests\
    └── verify_stability.ps1      # 自动化健康度、托盘隔离、防误触与冷启动零闪烁验收脚本
```

> **兼容说明**：旧路径 `%USERPROFILE%\.gemini\antigravity\scratch\AntigravitySidebar\AntigravitySidebar.exe` 已替换为永久轻量转发器（在守护进程运行时直接触发内核命名事件，未运行时自动转发拉起 `<ProjectRoot>\AntigravitySidebar.exe`），因此 `H-Super` 中绑定的 `F11` 无需改动即可永久直达本项目最新版本。

---

## 2. 核心交互功能

### 呼出与收起方式（三通道并存）
1. **鼠标前进侧键**（`config.ini` 中 `MouseSideButton=Forward`）：独立低延迟钩子线程拦截，全屏游戏自动放行（`PauseMouseInFullscreenGame=1`）。
2. **全局键盘热键**（默认 `Hotkey=Ctrl+Alt+Space`）：内核 `RegisterHotKey` 直连，`< 1ms` 响应。
3. **笔记本 `F11` 键**：通过 `H-Super` 触发同进程命名事件 `Local\AntigravitySidebarToggleEvent_v6` 秒级唤醒。

### 防误触与桌面版保护规则
- **桌面版前台不缩侧栏**（`IgnoreWhenDesktopForeground=1`）：当 Antigravity 已以全屏/桌面窗口处于最前方焦点时，按鼠标侧键、`F11` 或快捷键**不会**把它缩成侧边栏，且鼠标前进侧键原样透传给 Antigravity。
- **桌面/任务栏/右下角托盘零轮廓零黑闪恢复保护**：非侧边栏快捷键唤醒（如点桌面快捷方式、任务栏图标、右下角系统托盘冷启动或恢复）时，自动自愈 `%APPDATA%\Antigravity\window_state.json` 窄栏残留，并通过 `EVENT_OBJECT_CREATE` 预显隐身 + `rcWork` 幕后全分辨率预渲染管线，彻底消除桌面冷启动时的“先闪窄侧边栏轮廓再黑屏一下”现象，单帧直出完整全屏桌面界面。
- **失焦自动滑回**：未固定时点击外部窗口自动平滑向右收起；侧边栏内部打开菜单/模型下拉框不会误收起；点击右下角系统托盘右键菜单互不干扰。

### 顶部一体化项目栏
- **默认按项目智能聚合靠前 5 个活跃项目**（`ProjectSource=Auto`，`AutoProjectCount=5`）：以零依赖只读方式联动解析 Antigravity 摘要状态与 `.gemini\config\projects\*.json` 项目配置，过滤已归档对话，按「Running 运行中优先、其次最近活跃」自动按项目去重聚合（同项目多条对话不再重复刷屏挤占顶栏），名称较长时自动水满弹性省略，鼠标悬停显示 `项目名 · 当前活跃对话` 完整提示。可在设置中随时切换为自定义 `projects.txt`（同样自动智能绑定最新 UUID）。
- **左键点项目胶囊（双层原生无感切换）**：
  - **Tier-1 原生 SPA 内存路由直达（主力通道，~30~65ms）**：后台预先唤醒 Chromium Web UIA 树，点击胶囊直接通过精确 UUID 对底层 `<a href="/c/...">` 节点执行 `InvokePattern.Invoke()`，触发 React Router 原生无感切换——**零搜索弹窗、零冻屏顿挫、零键盘输入、零左侧栏展开**，并实时记忆每个项目最后浏览的对话。
  - **Tier-2 按需硬件遮罩静默兜底**：仅在目标项目分组被手动折叠或切换深层历史老对话时，按需升起 `ULW_OPAQUE` 硬件同步遮罩并在幕后通过中英双语 UIA 搜索模态框完成跳转，**100% 零搜索框外露**，支持快速连点合并（Latest-Click-Wins）与切换途中按侧键排队收起。
- **右上角三矢量图标**：
  - **`+` 图标**：左键直接在当前窗口新建对话（`Ctrl+N`）。
  - **`⚙` 设置图标**（或右键顶栏任意区域）：打开可视化设置窗口，支持直接按键录制全局唤醒快捷键（冲突即时检测、保存即刻生效）、切换鼠标侧键（前进/后退/关闭）、配置免打扰开关及切换顶部项目来源（自动同步靠前 N 项 / 自定义 `projects.txt`）。
  - **图钉图标**：倾斜空心图钉 = 未固定（点外部自动收起）；垂直实心蓝图钉 = 已固定（可边看左边窗口边对照侧边栏）。
- **后台配置热生效**：无论通过设置窗口保存还是直接编辑 `config.ini`，后台守护进程都会自动零轮询感知并立即应用新的快捷键与鼠标侧键配置。

---

## 3. 日常构建与测试命令

在 PowerShell 中进入本项目目录执行：

```powershell
# 一键零警告重新编译并热重启后台 --standby 守护进程
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# 编译并同步刷新注册表开机自启路径
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -UpdateAutorun

# 仅查看当前常驻守护进程内存、GDI/USER 句柄数与开机自启状态
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -StatusOnly

# 运行非破坏性稳定性自检（在 Antigravity 桌面版内对话时可安全运行）
powershell -ExecutionPolicy Bypass -File .\tests\verify_stability.ps1

# 在外部终端运行含“关窗冷启动左半屏零闪烁”的完整 GUI 回归测试
powershell -ExecutionPolicy Bypass -File .\tests\verify_stability.ps1 -IncludeColdStart
```
