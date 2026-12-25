# AGENTS.md — AntigravitySidebar 架构约束与防回退红线

本文件供在 `<ProjectRoot>` 工作区中运行的 AI 编程助手（Antigravity / Codex 等）在动手修改前必读，防止破坏已经过多轮极限压测验证的 Win32 / DWM / Chromium / UIA 时序不变量。

---

## 1. 严禁触碰的边界红线

1. **禁止修改宿主程序**：严禁修改 `Antigravity.exe`、`resources\app.asar` 或注入任何补丁；严禁探测未公开的本地端口或内部服务。
2. **跨项目边界**：严禁修改 `<ProjectsRoot>\` 下的其他独立项目目录。
3. **在 Antigravity 内测试时禁止强杀宿主**：在 Antigravity 对话中执行测试命令时，**不要** `Stop-Process -Name Antigravity`，也不要带 `-IncludeColdStart` 关闭当前正在承载对话的桌面主窗口（会导致当前 AI 任务中断）。默认运行 `.\tests\verify_stability.ps1`（非破坏模式）即可；需要测关窗冷启动时，请确保不会关掉当前活跃会话窗口或交由外部终端测试。
4. **守护进程启动方式（极其重要）**：在 AI 命令工具（`run_command`）中重启 `--standby` 常驻进程时，**严禁直接用 `Start-Process`**（工具命令结束销毁 Job Object 时会把子进程一并杀掉！）。必须调用 `.\scripts\build.ps1`（内部通过 `Invoke-CimMethod -ClassName Win32_Process -MethodName Create` 脱离作业对象独立拉起）。

---

## 2. 已定型的视觉与交互规格（请勿擅自更改）

- **路线 A 视觉合体成一个框**：
  - 右侧悬浮窄栏默认 `WidthPercent=35`（`MinWidthDip=512`, `MaxWidthDip=640`, `MarginDip=10`）。
  - 顶部 `ProjectStripBar` 采用 32 位逐像素 Alpha 分层窗口（`UpdateLayeredWindow` + `ULW_ALPHA`），`BarHeightDip=35`，`OverlapDip=9` 向下覆盖 Antigravity 顶部 `8 DIP` 圆角留白带，并将 Antigravity 窗口 `DWMWA_BORDER_COLOR` 设为同色 `#C4C7CE`（深色模式 `#3A3D45`），实现零接缝合体。
- **顶部一体化项目栏与右上角三矢量图标**：
  - **默认项目来源**：`ProjectSource=Auto`（`AutoProjectCount=5`）零依赖只读解析 `%USERPROFILE%\.gemini\antigravity\agyhub_summaries_proto.pb`，按 Running 优先 + 最近活跃实时同步靠前 5 个项目（超长名称水满自适应省略，悬停非激活 `ToolTip` 显示全名）；可在设置中切换为 `Manual` 自定义 `projects.txt`。
  - **`+` 按钮**：左键发送 `Ctrl+N` 新建对话。
  - **`⚙` 设置按钮**（及顶栏右键菜单）：打开可视化设置窗口（按键直录全局唤醒快捷键并实测 `RegisterHotKey` 冲突、配置鼠标侧键/免打扰开关/项目栏来源），保存无损写回 `config.ini` 并即时热生效；弹窗或菜单开启期间通过 `_isModalUiOpen` 屏蔽失焦自动收起，录键期间通过 `_isCapturingHotkey` 暂挂全局热键与侧键拦截。
  - **图钉按钮**：未固定为 `38°` 倾斜空心线框图钉；已固定为 `0°` 垂直蓝色实心图钉。
- **桌面版最前方免打扰（`IgnoreWhenDesktopForeground=1`）**：
  - 当桌面版 Antigravity（非 `_sidebarOpen` 且非孤立置顶窄栏）处于当前前台焦点时，所有呼出通道（鼠标前进侧键、`Ctrl+Alt+Space`、`F11`）均不触发缩窄，且鼠标侧键原样放行。

---

## 3. 核心技术不变量（防回退清单）

### 3.1 `SwitchCurtainForm.FreezeRegion` 严禁先 `Show()` 后 `UpdateLayeredWindow`
- 切项目时 `_curtain` 会缓存白色侧栏画面；若下次冷启动在 `UpdateLayeredWindow` 之前调用 `Bounds = monRect; Show();`，Windows 内核会先把上一次残留的白色侧栏位图挪到屏幕左上角 `(0, 0)` 闪亮一帧！
- **不变量**：必须在隐藏状态下**先**调用 `UpdateLayeredWindow(..., ULW_OPAQUE)` 覆写内核位图，再 `if (!Visible) { Show(); UpdateLayeredWindow(...); }`，最后 `SetWindowPos(..., HWND_TOPMOST, ...)` + `DwmFlush()`；隐藏时移至 `(32000, 32000)` 并释放 GDI `HBITMAP`。

### 3.2 冷启动零白闪四阶段链路（`LaunchAndFindAntigravity` + `ProbeColdWindowPainted`）
1. **冷/温进程判定**：从右下角托盘 `Quit` 后后台仍可能残留无 UI 的 `Antigravity` 辅助进程，必须通过 `HasRunningElectronTrayHost()`（枚举 `Electron_NotifyIconHostWindow`）区分真正的零 UI 冷启动与托盘驻留唤醒，不可用 `Process.GetProcessesByName("Antigravity").Length == 0`。
2. **全屏幕布锁死至滑入前**：Electron 在窗口 `Vis=1` 后约 `+30ms`（后台换页后可能更晚）会异步调用一次 `ShowWindow(SW_MAXIMIZE)` 铺满 `0..3072`。全屏 `HWND_TOPMOST` `_curtain` 必须一直保持到离屏四阶段渲染完成、`OpenSidebar` 准备开始 `105ms` 滑入动画前一刻才撤除，且离屏新窗口必须设为 `HWND_NOTOPMOST`。
3. **离屏防 DWM 遮挡休眠（`paintParkX = monitorRight - pbL - 2`）**：必须扣除实测 `GetInvisibleBorders` 左隐形边框 `pbL`（200% DPI 下约 `11px`），让 `Vis.Left = monitorRight - 2` 保留 `2px` 落在屏幕内（被 `_curtain` 严密遮挡）；若 `Vis.Left >= monitorRight` 完全落出屏幕外，Chromium DirectComposition 会判定 100% 离屏遮挡而停止提交渲染帧。
4. **四阶段完备度像素探测**：
   - 阶段 1：过滤 `#000000` / `#262626` 未初始化帧及纯白 `#FFFFFF` + 右上角系统原生 `- □ ×` 空壳（工具栏扫描严格限制在**左半区 `14..195 DIP`、`<= 44% visW`**，绝对避开右上角原生 `- □ ×`！）。
   - 阶段 2/3/4：必须同时确认**左半区 React 工具栏**（`leftToolbarHits >= 6`）、**底部输入框**（`composerHits >= 4`）与**中间欢迎语/对话正文**（`bodyHits >= 4`）三者水合渲染完毕，且 `OpenSidebar(isColdLaunch: true)` 不得重复开关 `WS_EX_LAYERED`（避免重建 DirectComposition 表面）。

### 3.3 UIA 零输入无痕切项目（`UiaProjectSwitcher`）
- **严禁调用 `Toggle Sidebar` 展开左侧栏切项目**：在窄栏下点击 `Toggle Sidebar` 会篡改桌面版 Antigravity 全局左侧栏的展开状态。
- **正确做法**：冻结侧栏画布 `_curtain` → UIA 实时查找 `[Button] Name='Search Conversations'` 并 `Invoke()` → 若目标已在预填列表直接对 `[ListItem]` 调用 `Invoke()`（0 字符输入）；否则通过 `ValuePattern.SetValue` 填入关键词再 `Invoke()` → 必须等待 `[ControlType.Window]` 模态框节点数归零 **且** `ProbeCanvasHasContent` 确认正文非空后再 `DwmFlush()` 揭开遮罩。
- **防吞键**：`_isSwitchingProject` 期间收到收起请求必须记录 `_closeRequestedAfterSwitch = true`，在切换结束回调中立即自动收起。

### 3.4 窗口样式识别与 `< 1 µs` 无锁鼠标钩子
- 主窗口判定必须经过 `IsMainAppWindowStyle`（无 Owner、无 `WS_EX_TOOLWINDOW`、具备 `WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX`），防止误抓右下角托盘菜单或通知弹窗。
- `IsFocusInsideSidebarFamily` 必须放行侧栏区域内的同进程 Chromium `WS_POPUP` 菜单弹窗（防点菜单误收起），同时排除 `Electron_NotifyIconHostWindow`、`Shell_TrayWnd`、`NotifyIconOverflowWindow`、`XamlIsland`（保证右下角托盘右键菜单正常）。
- `MouseHookCallback`（`WH_MOUSE_LL`）严禁执行任何跨进程查询或 `Process.GetProcessById`（高负载下超时会被 Windows 静默摘除钩子！），只能读取在 `EVENT_SYSTEM_FOREGROUND` 时预计算好的 `volatile` 标志位。

---

## 4. 标准开发验证流程

每次修改 `AntigravitySidebar.cs` 后，按顺序执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
powershell -ExecutionPolicy Bypass -File .\tests\verify_stability.ps1
```

确保输出 `0 warnings` 且 `ALL VERIFICATION CHECKS PASSED` 后再交付。
