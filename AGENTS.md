# AGENTS.md — AntigravitySidebar 架构约束与防回退红线

本文件供在 `<ProjectRoot>` 工作区中运行的 AI 编程助手（Antigravity / Codex 等）在动手修改前必读，防止破坏已经过多轮极限压测验证的 Win32 / DWM / Chromium / UIA 时序不变量。

---

## 1. 严禁触碰的边界红线

1. **禁止修改宿主程序**：严禁修改 `Antigravity.exe`、`resources\app.asar` 或注入任何补丁；严禁探测未公开的本地端口或内部服务。
2. **跨项目边界**：严禁修改 `<ParentDir>\` 下的其他独立项目目录。
3. **在 Antigravity 内测试时禁止强杀宿主**：在 Antigravity 对话中执行测试命令时，**不要** `Stop-Process -Name Antigravity`，也不要带 `-IncludeColdStart` 关闭当前正在承载对话的桌面主窗口（会导致当前 AI 任务中断）。默认运行 `.\tests\verify_stability.ps1`（非破坏模式）即可；需要测关窗冷启动时，请确保不会关掉当前活跃会话窗口或交由外部终端测试。
4. **守护进程启动方式（极其重要）**：在 AI 命令工具（`run_command`）中重启 `--standby` 常驻进程时，**严禁直接用 `Start-Process`**（工具命令结束销毁 Job Object 时会把子进程一并杀掉！）。必须调用 `.\scripts\build.ps1`（内部通过 `Invoke-CimMethod -ClassName Win32_Process -MethodName Create` 脱离作业对象独立拉起）。
5. **禁止自动上传 GitHub**：除非用户在当前对话中明确指示上传/推送，否则一律不执行 `git push` 或任何上传 GitHub 的操作，所有修改仅在本地编译验证交付。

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

### 3.1 `SwitchCurtainForm` 严禁设 `TopMost = true` 属性且严禁先 `Show()` 后 `UpdateLayeredWindow`
- **禁止在构造函数设 `TopMost = true`**：.NET Framework `Form.CreateHandle()` 在 `TopMost == true` 时会调用不带 `SWP_NOACTIVATE` 的 `SetWindowPos(HWND_TOPMOST)`，在 `BitBlt` 截屏前抢夺前台焦点导致背景活动窗口标题栏/阴影瞬间失焦变灰！必须仅通过 `CreateParams` 的 `WS_EX_TOPMOST | WS_EX_NOACTIVATE` 与 `FreezeRegion` 的 `SetWindowPos(..., HWND_TOPMOST, ..., SWP_SHOWWINDOW | SWP_NOACTIVATE)` 置顶。
- 切项目时 `_curtain` 会缓存白色侧栏画面；若下次冷启动在 `UpdateLayeredWindow` 之前调用 `Bounds = monRect; Show();`，Windows 内核会先把上一次残留的白色侧栏位图挪到屏幕左上角 `(0, 0)` 闪亮一帧！
- **不变量**：必须在隐藏状态下**先**调用 `UpdateLayeredWindow(..., ULW_OPAQUE)` 覆写内核位图，再 `if (!Visible) { Show(); UpdateLayeredWindow(...); }`，最后 `SetWindowPos(..., HWND_TOPMOST, ...)` + `DwmFlush()`；隐藏时通过 `_curtainOwnerGen` 代际校验移至 `(32000, 32000)` 并释放 GDI `HBITMAP`。

### 3.2 冷启动零白闪四阶段链路（`LaunchAndFindAntigravity` + `ProbeColdWindowPainted`）
1. **冷/温进程判定**：从右下角托盘 `Quit` 后后台仍可能残留无 UI 的 `Antigravity` 辅助进程，必须通过 `HasRunningElectronTrayHost()`（枚举 `Electron_NotifyIconHostWindow`）区分真正的零 UI 冷启动与托盘驻留唤醒，不可用 `Process.GetProcessesByName("Antigravity").Length == 0`。
2. **全屏幕布锁死至滑入前**：Electron 在窗口 `Vis=1` 后约 `+30ms`（后台换页后可能更晚）会异步调用一次 `ShowWindow(SW_MAXIMIZE)` 铺满 `0..3072`。全屏 `HWND_TOPMOST` `_curtain` 必须一直保持到离屏四阶段渲染完成、`OpenSidebar` 准备开始 `105ms` 滑入动画前一刻才撤除，且离屏新窗口必须设为 `HWND_NOTOPMOST`。
3. **离屏防 DWM 遮挡休眠（`paintParkX = monitorRight - pbL - 2`）**：必须扣除实测 `GetInvisibleBorders` 左隐形边框 `pbL`（200% DPI 下约 `11px`），让 `Vis.Left = monitorRight - 2` 保留 `2px` 落在屏幕内（被 `_curtain` 严密遮挡）；若 `Vis.Left >= monitorRight` 完全落出屏幕外，Chromium DirectComposition 会判定 100% 离屏遮挡而停止提交渲染帧。
4. **四阶段完备度像素探测**：
   - 阶段 1：过滤 `#000000` / `#262626` 未初始化帧及纯白 `#FFFFFF` + 右上角系统原生 `- □ ×` 空壳（工具栏扫描严格限制在**左半区 `14..195 DIP`、`<= 44% visW`**，绝对避开右上角原生 `- □ ×`！）。
   - 阶段 2/3/4：必须同时确认**左半区 React 工具栏**（`leftToolbarHits >= 6`）、**底部输入框**（`composerHits >= 4`）与**中间欢迎语/对话正文**（`bodyHits >= 4`）三者水合渲染完毕，且 `OpenSidebar(isColdLaunch: true)` 不得重复开关 `WS_EX_LAYERED`（避免重建 DirectComposition 表面）。

### 3.3 双层无感切项目与 Chromium 无障碍预热（`UiaProjectSwitcher`）
- **严禁调用 `Toggle Sidebar` 展开左侧栏切项目**：在窄栏下点击 `Toggle Sidebar`（`显示/隐藏边栏`）会篡改桌面版 Antigravity 全局左侧栏的展开状态。
- **后台 Chromium Web 无障碍预热**：Chromium 默认懒加载 Blink 无障碍树（直接查顶层 `Chrome_WidgetWin_1` 返回 0 个 Web 节点）；必须在待命/展开阶段通过 `EnumChildWindows` 对 `Chrome_RenderWidgetHostHWND` 子窗口异步调用 `AutomationElement.FromHandle` 预热 Web DOM 树。
- **Tier-1 零遮罩原生 SPA 直达（主力通道）**：结合 `agyhub_summaries_proto.pb` 与 `.gemini\config\projects\*.json` 绑定精确 `ProjectId` / `ConversationId` UUID（`Auto` 模式按项目去重聚合、`Manual` 模式自动 UUID 富化）；在窄栏下直接对 DOM 中保留的左侧栏 `[ControlType.Hyperlink]`（`/c/<convId>`）调用 `InvokePattern.Invoke()`，触发 React Router 内存路由无感直达（~30~65ms，0 搜索框弹出、0 遮罩冻屏、0 键盘输入、0 焦点抖动）。
- **Tier-2 按需遮罩双语搜索框兜底**：仅当目标所在项目分组被手动折叠或属未挂载的深层历史对话时，按需在 UI 线程同步冻结 `_curtain`（`ULW_OPAQUE` + `DwmFlush()`）→ UIA 查找中英双语搜索按钮（`搜索对话` / `Search Conversations`）`Invoke()` → 0 输入优先匹配 `[ListItem]`，否则定位带 `TextPattern` 的真实搜索框 `ValuePattern.SetValue` → 等待 `[ControlType.Window]` 模态框归零且 `ProbeCanvasHasContent` 非空后再 `DwmFlush()` 揭开遮罩。
- **防吞键与连点合并**：`_isSwitchingProject` 期间连点胶囊通过 `Interlocked.Exchange(ref _pendingSwitchEntry, entry)` 合并为最新目标；收到收起请求记录 `_closeRequestedAfterSwitch = true`，在切换结束回调中立即自动收起。

### 3.4 窗口样式识别与 `< 1 µs` 无锁鼠标钩子
- 主窗口判定必须经过 `IsMainAppWindowStyle`（排除 `WS_CHILD`、无 Owner、无 `WS_EX_TOOLWINDOW`、具备 `WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX`），防止误抓子控件、右下角托盘菜单或通知弹窗。
- `IsFocusInsideSidebarFamily` 必须放行侧栏区域内的同进程 Chromium `WS_POPUP` 菜单弹窗（防点菜单误收起），同时排除 `Electron_NotifyIconHostWindow`、`Shell_TrayWnd`、`NotifyIconOverflowWindow`、`XamlIsland`（保证右下角托盘右键菜单正常）。
- `MouseHookCallback`（`WH_MOUSE_LL`）严禁执行任何跨进程查询或 `Process.GetProcessById`（高负载下超时会被 Windows 静默摘除钩子！），只能读取在 `EVENT_SYSTEM_FOREGROUND` 时预计算好的 `volatile` 标志位。

### 3.5 桌面窗口冷启动零白闪 & 零窄栏轮廓 & 零残影 & 零黑闪管线（`PreStageRegion` + `HealElectronWindowStateFile` + `StartDesktopColdLaunchShield`）
- **`0.35ms` 零 UI 阻塞预上传 `ULW_OPAQUE` 幕布与前置预弹出（对抗 `165Hz + ClientAreaAnimation=False` 下 `BaseWindow(show: true)` 首帧白闪）**：
  - `Antigravity` 主程序在 `new BaseWindow(...)` 构造器中未传 `show: false`，Electron C++ 层同步执行 `CreateWindowExW` + `ShowWindow(SW_SHOWNORMAL)`（间隔 `< 0.1ms`，系统关闭动画时第 1 帧即 100% 不透明 `#FAFAFA`），随后同步阻塞主线程 `75~110ms` 创建 4 个 `WebContentsView`（`clipView/curtainView`、`hubWcv`、`catcherView`、`loadingOverlay`）再调用 `win.maximize()`。
  - **三大刚性不变量**：
    1. **严禁在 UI 线程执行 `BitBlt` 预截屏**：`WM_LBUTTONDOWN` 触发的 `43ms` `BitBlt` 若跑在 UI 线程，会在托盘热唤醒/触控板轻点期间锁死 `EVENT_OBJECT_CREATE` 消息泵长达 7 个 `165Hz` 帧！所有预置截屏**必须**通过后台工作线程 `CaptureScreenRegionOffThread`（`BitBlt` 前后双重校验 `!HasAnyVisibleMainAntigravityWindow()`）+ UI 线程 `CommitPreStagedBuffer`（`UpdateLayeredWindow` 仅 `~2.1ms`）完成；已有快照时鼠标点击延迟 `135ms` 后台静默刷新，且待命期不设 `38s` 销毁定时器（开窗或进侧栏后立即 `InstantHideAndFreeBuffer` 零内存残留）。
    2. **启动期 `PreJitColdLaunchPaths` + 首行 `< 0.35ms` 弹幕**：守护进程启动时必须 `RuntimeHelpers.PrepareMethod` 预编译热路径（消除首次开窗 `~25ms` JIT 白闪）；`OnGlobalDesktopGuardEvent` 捕获 `Chrome_WidgetWin_1` 时必须在 `HasOtherVisibleMainAntigravityWindow`（`EnumWindows`）与磁盘 `window_state.json` 读取**之前**首行调用 `TryAdoptOrPopPreStagedCurtainFast`（`~0.34ms`），且后台位置校正与 `125ms` 等待 `win.maximize()` 全程跑在工作线程，严禁在 UI 线程跨进程同步 `SetWindowPos` 阻塞消息泵。
    3. **开窗前前置预弹出（`TryPrePopCurtain` + `ParkKeepPreStaged`）**：待命期检测到新启动 `Antigravity.exe` 早期辅助窗口（`Chrome_WidgetWin_0` / `Base_PowerMessageWindow` / `Electron_NotifyIconHostWindow`）、托盘图标左键激活或托盘 `#32768` 菜单收起时，提前 `20~600ms` 升起像素一致的穿透幕布（超时未开窗则 `ParkKeepPreStaged` 无损退回 `(32000, 32000)` 保留内核位图）；所有置顶与可见性检查**必须**读取 `_curtain.IsNativeVisible`。
- **磁盘状态污染与伪最大化自愈（`HealElectronWindowStateFile` + `IsPseudoMaximizedWorkAreaRect`）**：侧边栏窄化后 Electron 会把窄栏 DIP 坐标（如 `width=537`）写入 `%APPDATA%\Antigravity\window_state.json`，且冷启动工作区占位尺寸（`>= 98% rcWork` 的伪最大化未最大化框，如 `1536×928, isMaximized:false`）也会污染 `NormalRect`。守护进程通过顶层深度感知 JSON 解析器（免疫嵌套 `displayBounds`）、多显示器负坐标/混合 DPI 匹配、`MidpointRounding.AwayFromZero` 零漂移换算及 `MoveFileEx` 原子替换，在启动、侧栏收起、关窗销毁/托盘隐藏（`EVENT_OBJECT_DESTROY` / `EVENT_OBJECT_HIDE`）及退出时，自动以无 BOM UTF-8 修复窄栏与伪最大化污染（同时完整保留 `1280+ DIP` 显示器上的 `Win+Right` 半屏贴靠与跨显示器自定义非最大化窗口偏好）。
- **`< 36 µs` 零分配进程校验与 `uDWM.dll` 动画快照驱逐（`IsAntigravityProcessFast` + `StartDesktopColdLaunchShield`）**：
  - 待命守护钩子必须覆盖 `EVENT_OBJECT_CREATE..EVENT_OBJECT_HIDE`（`0x8000..0x8003`），首行通过无分配 `IsMainAppWindowStyle` + `"Chrome_WidgetWin_1"` 过滤保持 0% CPU；进程名校验**严禁**调用耗时 `25~90ms` 的 `Process.GetProcessById / GetProcessesByName`（`NtQuerySystemInformation` 全局枚举会导致拦截晚于 `ShowWindow`！），必须使用 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageName`（`< 36 µs`），且在 `EVENT_OBJECT_CREATE` 上每次直查以免疫 Windows PID 复用。
  - 捕获 `Chrome_WidgetWin_1` 时：优先走 `0.8ms` `TryShowPreStaged` 快路径（同屏免挂 `WS_EX_LAYERED`，跨显示器若 `alreadyVis` 则同步 `SWP_HIDEWINDOW` 移至 `(32000, 32000)`）；若无预置快照（如 `38s` 过期后无点击直接命令启动），`Vis==0` 时先在自身进程零跨进程阻塞冻幕再由后台线程挂 `WS_EX_LAYERED` + `LWA_ALPHA=0`，`Vis==1` 时先 `SWP_HIDEWINDOW` 至 `(32000, 32000)` + `DwmFlush()` 销毁 Win11 `uDWM.dll` 离体最大化动画层再冻幕，揭幕前在幕布遮挡下提前完成 `ForceFocus` 置前激活以实现零闪烁单帧切换。
  - 冷启动 `+36ms` `prepGate` 校正窗口位置时，必须结合 `TryReadElectronWindowStateSummary` 与 `SavedState` 锁定 `wantMaximized`，**严禁**因冷启动早期 Electron 尚未异步调用 `SW_MAXIMIZE`（`curZoomed == false`）而误将 `wantMaximized` 降级为 `false`。
  - 幕布下剥离 `WS_EX_LAYERED` 后，经复用型 `DIBSection` 的 `ProbeDesktopColdWindowPainted`（独立采样左/右顶栏 3 点中位数背景、远右/底部黑槽检测、双列防分割线伪造工具栏检测、**严格排除 `0..270 DIP` 左侧会话栏并要求右侧主画布双列正文/中心欢迎语水合完毕**）确认渲染完成后单帧揭幕；从侧边栏最小化/隐藏后热恢复桌面时由 `StartDesktopWarmRestoreShield`（`isWarmResize: true`）前置驱逐遮蔽交换链扩容黑帧。

---

## 4. 标准开发验证流程

每次修改 `AntigravitySidebar.cs` 后，按顺序执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
powershell -ExecutionPolicy Bypass -File .\tests\verify_stability.ps1
```

确保输出 `0 warnings` 且 `ALL VERIFICATION CHECKS PASSED` 后再交付。
