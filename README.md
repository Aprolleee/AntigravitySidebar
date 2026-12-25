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
- **桌面/任务栏/右下角托盘恢复保护**：非侧边栏快捷键唤醒（如点桌面快捷方式、任务栏图标、右下角系统托盘打开）时，`StandbyDesktopGuard` 自动将其恢复为全屏桌面模式（`3072×1856`），绝不卡在窄条尺寸。
- **失焦自动滑回**：未固定时点击外部窗口自动平滑向右收起；侧边栏内部打开菜单/模型下拉框不会误收起；点击右下角系统托盘右键菜单互不干扰。

### 顶部一体化项目栏
- **默认实时同步靠前 5 个项目**（`ProjectSource=Auto`，`AutoProjectCount=5`）：直接以零依赖只读方式解析 Antigravity 摘要状态，按「Running 运行中优先、其次最近活跃」实时同步靠前的 5 个项目；名称较长时自动弹性分配宽度并优雅省略，确保同屏完整展示，鼠标悬停显示完整项目名。可在设置中随时切换回自定义 `projects.txt`。
- **左键点项目胶囊**：基于 UIAutomation + `ULW_OPAQUE` 硬件同步遮罩幕后秒切对话/项目，**零搜索框外露**，支持快速连点合并（Latest-Click-Wins）与切换途中按侧键排队收起。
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
