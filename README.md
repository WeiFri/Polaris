# Polaris

WinUI 3 / WPF + .NET 8 实现的模块化智能电脑管理工具：系统智能优化、垃圾清理、系统控制、资源限制、
AI 诊断、云端远程管理、定时任务。支持免安装便携运行（自包含单文件 EXE）。

v1.5 起提供两个界面版本：**WinUI 3 版**（`Polaris.exe`）与 **WPF 版**（`Polaris.Wpf.exe`）。
业务代码全部在共享库 `shared/Polaris.Core`，两个版本的功能、配置格式与版本号完全同步。

> **本项目由 MiniMax 开发。** 开发者：微周WeiChow、MiniMax。
>
> 许可证：Mozilla Public License 2.0（MPL-2.0），全文见根目录 [LICENSE](LICENSE)。版权所有 © 2026 微周WeiChow。

> 命名说明：应用对外名称与文件名是 **Polaris**（EXE、窗口标题、图标、关于页）。
> 代码内部命名空间仍是 `SmartPCManager.*`——命名空间属于代码组织方式，改名要动 60+ 源文件
> 并连带影响插件契约，因此刻意保持不变。新增代码请继续使用 `SmartPCManager.*` 命名空间。

## 目录结构

```
SmartPCManager/
├── SmartPCManager.sln              解决方案（WinUI 3 版 + WPF 版 + 共享库）
├── Directory.Build.props           统一版本号与产品信息（两个界面版本与共享库共用）
├── SmartPCManager.csproj           WinUI 3 版界面工程（自包含 / 单文件）
├── app.manifest                    应用清单（asInvoker、PerMonitorV2 DPI）
├── App.xaml / App.xaml.cs          WinUI 3 版入口
├── MainWindow.xaml / .cs           WinUI 3 版主窗口（NavigationView + 主题）
│
├── shared/Polaris.Core/            共享库：业务、模块、视图模型、配置（两个界面版本共用）
│   ├── Core/                       业务模块层：模块契约与调度
│   │   ├── ModuleContracts.cs      IModule / ModuleBase / CommandResult / InlineProgress
│   │   ├── EventBus.cs             轻量事件总线
│   │   ├── ModuleManager.cs        模块发现（内置 + 插件）、生命周期、命令分发
│   │   ├── RemotePolicy.cs         远程指令授权（默认拒绝 + 参数校验 + 配置补丁白名单）
│   │   ├── AppPaths.cs             便携数据锚点（EXE 真实所在目录）
│   │   └── IUiPlatform.cs          界面平台抽象（UI 调度器、剪贴板）
│   ├── Config/                     配置管理
│   │   ├── AppConfig.cs            全部配置项（POCO）
│   │   └── ConfigManager.cs        加载/保存/导入/导出/恢复默认/增量补丁
│   ├── Native/                     系统 API 封装层（P/Invoke）
│   │   ├── NativeMethods.cs        Kernel32/User32/Advapi32/PowrProf/Ntdll/Shell32 声明
│   │   ├── NativeProcess.cs        低开销进程采样（EnumProcesses + 最小权限句柄）
│   │   ├── NativeMemory.cs         内存状态、工作集整理（带阈值/跳过谓词）、备用列表清理
│   │   ├── NativePower.cs          关机/重启/注销/睡眠/休眠/锁屏/提权
│   │   ├── NativeSystem.cs         权限、CPU 时间片、磁盘空间、磁盘繁忙度
│   │   ├── NativeVisualEffects.cs  视觉效果精简、回收站
│   │   ├── NativeJobObject.cs      作业对象：CPU 速率硬上限（JOBOBJECT_CPU_RATE_CONTROL）
│   │   ├── NativeProcessLimits.cs  进程优先级类、CPU 亲和性读写
│   │   ├── NativeQos.cs            Windows QoS 限速策略（New/Remove/Get-NetQosPolicy）
│   │   ├── TrayIcon.cs             系统托盘图标（Shell_NotifyIcon，两个界面版本共用）
│   │   └── NativeSecret.cs         DPAPI 密钥加解密与界面脱敏
│   ├── Services/                   业务模块层：共享服务
│   │   ├── AppServices.cs          宿主服务定位器
│   │   ├── LogService.cs           内存 + 文件日志
│   │   ├── ResourceMonitorService.cs   CPU/内存/磁盘/进程实时采样
│   │   ├── RuleEngine.cs           规则化智能决策引擎
│   │   ├── CleanerService.cs       垃圾扫描与清理
│   │   ├── ProcessOptimizerService.cs  进程识别与安全终止
│   │   ├── PerformanceTweakService.cs  视觉效果 / 后台服务优化
│   │   ├── AiDiagnosticService.cs  本地诊断 + 固定修复动作表
│   │   ├── LlmClient.cs            OpenAI 兼容大模型客户端（API Key 经 DPAPI 加密）
│   │   ├── DeviceIdentity.cs       设备唯一标识
│   │   ├── CloudClient.cs          WebSocket + HTTP 轮询客户端（API Key 经 DPAPI 加密）
│   │   ├── LimiterService.cs       资源限制：规则匹配、作业对象、优先级/亲和性、QoS 同步
│   │   ├── ScheduleService.cs      通用定时服务（到点执行模块命令，同一动作不并发）
│   │   └── FilePickerHelper.cs     文件选择器（unpackaged 窗口句柄绑定）
│   ├── Modules/                    业务模块层：7 个内置功能模块
│   │   ├── OptimizationModule.cs   模块1：AI 智能优化与清理
│   │   ├── SystemControlModule.cs  模块2：系统控制 + 定时关机
│   │   ├── ConfigModule.cs         模块3：配置管理
│   │   ├── CloudModule.cs          模块4：云端远程控制
│   │   ├── LimiterModule.cs        模块5：资源限制（CPU / 优先级 / 亲和性 / 出站带宽）
│   │   ├── AiModule.cs             模块6：AI 诊断与修复（本地检测 + 大模型分析）
│   │   └── SchedulerModule.cs      模块7：定时任务（资源限制 / AI 优化的定时执行）
│   └── ViewModels/                 UI 层：视图模型（两个界面版本共用）
│       ├── SchedulePanelViewModel.cs  「定时任务」卡片
│       └── …                       仪表盘 / 优化清理 / AI / 资源限制 / 系统控制 / 云端 / 插件 / 设置 / 关于
│
├── Views/                          WinUI 3 版页面（XAML + 后台逻辑）
│   ├── DashboardPage / OptimizePage / AiPage / LimiterPage
│   ├── SystemControlPage / CloudPage / PluginsPage / SettingsPage / AboutPage
│   └── Sparkline.xaml / .cs        迷你趋势曲线控件（环形缓冲 + Polyline）
├── Converters/                     WinUI 3 版值转换器
├── Platform/                       WinUI 3 版平台注入（WinUiDispatcher / WinRtClipboard）
├── Assets/                         应用图标（Polaris.ico 窗口/任务栏，Polaris.png 关于页；两个版本共用）
│
├── wpf/Polaris.Wpf/                WPF 版界面工程（与 WinUI 3 版功能、版本同步）
│   ├── Polaris.Wpf.csproj          自包含 / 单文件 / win-x64
│   ├── App.xaml / App.xaml.cs      入口
│   ├── MainWindow.xaml / .cs       主窗口（左侧列表导航 + 内容区）
│   ├── Views/                      9 个页面（UserControl）
│   ├── Controls/                   Spacing（WinUI 间距语义）、Sparkline
│   ├── Converters/                 WPF 值转换器
│   ├── Platform/                   WPF 平台注入（WpfDispatcher / WpfClipboard）
│   └── Dialogs/                    ConfirmDialog（替代 ContentDialog）
│
├── tools/                          开发辅助脚本
│   ├── make-icon.ps1               由 PNG 生成多尺寸 ICO
│   ├── uia-helper.ps1              界面自动化辅助
│   ├── cloud-test-server.js        零依赖云端测试服务端（WebSocket + 轮询 + /admin/*）
│   └── llm-test-server.js          本地 OpenAI 兼容模拟服务（联调 AI 用，不需要真实 API Key）
├── tests/Polaris.CoreTests/        核心逻辑单元测试（xunit，343 个用例）
├── plugins/                        外部插件目录（运行时自动扫描 *.dll）
└── docs/
    ├── 部署与发布说明.md
    ├── 云端通信协议.md
    ├── 模块扩展开发示例.md
    └── samples/StartupPlugin/      可直接编译的插件示例工程
```

## 三层架构

```
UI 层（Views / ViewModels）
        │  只通过 ModuleManager.DispatchAsync(moduleId, command, args) 调用能力
        ▼
业务模块层（Modules / Services / Core）
        │  只通过 Native/* 调用系统能力
        ▼
系统 API 封装层（Native，P/Invoke）
```

UI 不直接引用任何模块实现类，模块之间也不互相引用（跨模块调用走 `ModuleContext.Dispatch`）。

v1.5 起 UI 层有两套实现（WinUI 3 与 WPF），都只通过 `ModuleManager.DispatchAsync` 调用能力；
业务模块层与系统 API 封装层是同一份代码（`shared/Polaris.Core`），所以两个版本的功能天然一致。

## 七个内置模块与命令

| 模块 Id | 名称 | 命令 |
| --- | --- | --- |
| `optimization` | AI 智能优化与清理 | optimize / release-memory / optimize-processes / kill-unresponsive / scan-junk / clean / set-visual-effects / set-services-optimization / set-auto-mode / get-status |
| `system-control` | 系统控制 | shutdown / restart / hibernate / sleep / logoff / lock / abort / schedule-add / schedule-remove / schedule-list / run-as-admin |
| `config` | 配置管理 | get-config / apply-patch / import / export / reset |
| `cloud` | 云端远程控制 | connect / disconnect / status / send-status-now / set-server |
| `limiter` | 资源限制 | list-rules / add-rule / remove-rule / toggle-rule / apply-now / resolve-domain / set-qos-enabled / remove-all-qos / release-all |
| `ai` | AI 诊断与修复 | diagnose / analyze / list-actions / fix / test-connection |
| `scheduler` | 定时任务 | list / catalog / add / remove / toggle / run-now |

## 运行

- 编译与发布见 `docs/部署与发布说明.md`
- 便携使用：把发布包解压到任意可写目录，双击 `Polaris.exe`（WinUI 3 版）或 `Polaris.Wpf.exe`（WPF 版）即可；
  `Assets/` 与 `plugins/` 必须与 EXE 同级
- 两个版本共用同一个单实例互斥量，同一时间只能运行一个
- 首次运行会在 EXE 同级目录生成 `config.json`、`logs/`、`device.id`
- 需要管理员权限的能力（清理 Windows 更新缓存、停止服务、清理备用内存列表）会自动降级并在界面提示，
  可在「系统控制」页点击「以管理员身份重启本程序」

## 测试

核心逻辑（不依赖 WinUI 的部分）有 xunit 单元测试，位于 `tests/Polaris.CoreTests/`：

```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"

# 1. 示例插件（模块管理器测试会真的加载它；会连带编译共享库）
& "$env:DOTNET_ROOT\dotnet.exe" build docs\samples\StartupPlugin\StartupPlugin.csproj -c Release
# 2. 跑测试（直接引用共享库工程，不需要先编译界面工程）
& "$env:DOTNET_ROOT\dotnet.exe" test tests\Polaris.CoreTests\Polaris.CoreTests.csproj -c Release
```

| 测试文件 | 覆盖内容 |
| --- | --- |
| `RemotePolicyTests` | 远程授权：默认拒绝、四个授权开关、服务/清理项参数校验、配置补丁白名单 |
| `LlmClientTests` | 传输策略（明文 http 只许连本机）、请求格式、响应解析、超时/取消/各类异常返回 |
| `SecretProtectorTests` | DPAPI 往返、密文被篡改、界面脱敏 |
| `RepairActionsTests` | 修复动作表形状、按本机配置过滤、自动执行策略 |
| `AiDiagnosticServiceTests` | 模型输出校验（丢弃表外动作、条数/长度上限）、请求失败保留本地结论、提示词内容 |
| `ConfigManagerTests` | 默认值、原子写入、损坏恢复、取值校验、补丁合并、API Key 永不落明文、多线程并发保存不抛异常 |
| `ModuleManagerTests` | 插件只读扫描、发现与实例化、注册去重、初始化、命令分发 |
| `CloudClientTests` | 明文远程地址被拒绝且不重试、显式放行留痕、启停并发、停止不挂起 |
| `ScheduleServiceTests` | 定时服务：每日/每周/单次时间计算、过去的时间不再执行、同一动作不并发（含配置重载期间）、白名单校验、模块增删启停往返、云端不能调用或改写定时动作 |
| `LogServiceTests` | 多线程同时写日志不丢行、凭据（含 `Authorization: Bearer …`）落盘前脱敏 |
| `PerformanceTweakServiceTests` | 后台服务优化：非管理员下逐项计为失败、去重与空名忽略、不触碰受保护服务 |
| `AppPathsTests` | 便携数据锚点指向真实 EXE 目录 |

测试不联网、不需要真实 API Key、不需要管理员权限（LLM 与 HTTP 相关用例使用本地 `StubLlmServer`）。
界面与端到端联调脚本（插件、AI、WebSocket、发布冒烟）在开发时用 PowerShell + UIAutomation 驱动真实应用完成，
测试服务端见 `tools/`。

## 两个界面版本（v1.5）

| | WinUI 3 版 | WPF 版 |
| --- | --- | --- |
| 工程 | `SmartPCManager.csproj` | `wpf\Polaris.Wpf\Polaris.Wpf.csproj` |
| EXE | `Polaris.exe` | `Polaris.Wpf.exe` |
| 界面 | NavigationView + WinUI 3 控件，跟随系统深浅色 | 左侧列表导航 + WPF 控件，固定浅色主题 |
| 编译依赖 | .NET 8 SDK + Windows App SDK 1.6 | 仅 .NET 8 SDK |
| 最低系统 | Windows 10 1809（10.0.17763） | 工程声明 Windows 10 1607（10.0.14393），未在旧系统实测 |

- 两个版本共用 `shared/Polaris.Core`（业务、模块、视图模型、配置），版本号只在 `Directory.Build.props` 里写一次。
- 功能、配置格式、模块命令一致；WPF 版与 WinUI 3 版的差别只在界面层：
  固定浅色主题、数字输入用普通文本框、「指定时间关机」用文本框输入日期与时间。
- 两个版本共用同一个单实例互斥量，同一时间只能运行一个；放在同一个目录里会共用 `config.json`。
  重复双击 EXE 不会弹第二个窗口，而是把已在后台运行的窗口显示出来。
- 插件契约程序集由 `Polaris.dll` 变为 `Polaris.Core.dll`（破坏性变更）：v1.4 及更早编译的插件需要重新编译，
  见 `docs/模块扩展开发示例.md`。

## 定时任务（v1.5）

「资源限制」页与「优化清理」页各新增一张「定时任务」卡片，底层是 `scheduler` 模块与通用定时服务
（`ScheduleService`）。两个界面版本用的是同一份视图模型与配置。

| 可定时动作 | 实际命令 | 需要管理员 |
| --- | --- | --- |
| 一键优化 | `optimization/optimize` | 否 |
| 扫描并清理垃圾 | `optimization/clean` | 否 |
| 释放内存 | `optimization/release-memory` | 否 |
| 优化后台进程 | `optimization/optimize-processes` | 否 |
| 重新同步限速规则 | `limiter/apply-now` | 是 |
| 解除全部限制 | `limiter/release-all` | 是 |
| 启用规则 / 停用规则 | `limiter/toggle-rule`（需指定规则） | 是 |

- 模式：**每天定点**（`HH:mm`）、**每周指定日**（勾选星期 + `HH:mm`，默认勾选今天；七天全选等同于每天）
  或**指定时间点**（只执行一次）。
- 「系统控制」页的定时任务（关机 / 重启 / 休眠 / 睡眠 / 注销 / 锁屏）同样支持**每周指定日**，
  模式为倒计时 / 每天定点 / 每周指定日 / 指定时间；同页的「定时关机（指定时间）」快捷卡片只做"某一天某个时间点关一次机"。
- 程序需要保持运行；到点时如果同一个动作上一次还没跑完，会跳过这一次并记日志
  （这层保护按动作 Id 记，配置变更重建定时器后依然有效）。
- 到点时如果电脑在休眠或程序没在运行，视为错过，不补执行（避免刚唤醒就关机或重复执行）。
- 等待按最多 1 分钟一段重新计算，系统时间被改动（夏令时、手动校时）后不会等到第二天才纠正。
- 只能定时上表里的动作：导入的旧配置同样要过白名单，不合法的动作只记日志、不计时。
- 云端不能新增、修改或触发定时动作（`scheduler` 不在远程白名单里，配置补丁也拒绝 `scheduledActions`）。
- 定时动作保存在 `config.json` 的 `ScheduledActions` 里。

## 后台运行与系统托盘

两个界面版本行为一致。托盘实现放在共享库 `shared/Polaris.Core/Native/TrayIcon.cs`，WinUI 3 版与 WPF 版共用同一份代码。

- **关闭主窗口 = 隐藏窗口**，程序继续在后台运行：定时任务、资源限制的定时扫描照常执行。
- **只能从托盘菜单退出**：右键托盘图标 →「退出 Polaris」才会停模块、移除 QoS 限速策略并退出程序。
- 左键单击托盘图标，或右键 →「显示主窗口」，把窗口重新显示出来；窗口处于最小化时自动还原。
- **重复双击 EXE 不会弹第二个窗口**，而是把已在后台运行的窗口唤醒（单实例互斥量 + 命名事件）。
- 托盘图标取 EXE 同级 `Assets\Polaris.ico`。文件缺失或创建托盘失败时，关闭窗口仍然直接退出
  （不会把窗口藏起来却再也找不回来），日志里会记一条警告。
- Windows 注销 / 关机时正常放行窗口关闭，不会因为"关窗口只隐藏"而卡住注销。
- 所有退出路径统一走 `App.ExitApp()`（插件页的"重启本程序"也改用它），不会出现"点了退出但窗口只是隐藏"。

## 最低系统要求

| 版本 | 最低系统 | 架构 | 实测情况 |
| --- | --- | --- | --- |
| WinUI 3 版 | Windows 10 1809（10.0.17763） | x64 / x86 / ARM64 | 在 Windows 11 上实测 |
| WPF 版 | 工程声明 Windows 10 1607（10.0.14393） | x64 | 只在 Windows 11 上实测，Windows 10 未实测 |

两个版本都是自包含单文件 EXE，目标机器无需预装 .NET；Windows 11 全版本支持。
需要管理员权限的能力见「需要管理员权限的能力：失败时如实上报」。

## 自身资源占用优化（v1.1）

| 优化点 | 做法 |
| --- | --- |
| 进程采样 | 走 `EnumProcesses` + `PROCESS_QUERY_LIMITED_INFORMATION` 快路径，不再每轮创建全量 `Process` 对象 |
| 昂贵元数据 | 启动时间/窗口句柄/是否无响应按 PID 缓存，默认 30 秒刷新一次；`Responding` 只对有窗口的进程查询 |
| 磁盘枚举 | 磁盘列表缓存 30 秒，每轮只更新容量数值 |
| 无人订阅降频 | 界面未打开（无订阅者）时采样间隔自动降到 `Monitor.IdleSampleIntervalMs`（默认 2000ms） |
| 界面刷新 | 仪表盘百分比属性做量化（变化 < 0.5% 不触发 `PropertyChanged`），减少绑定刷新与布局重算 |
| 内存整理克制 | 跳过工作集 < `Optimization.MemoryTrimMinWorkingSetMb` 的小进程、白名单与系统关键进程 |
| 清理可取消 | 扫描/删除循环支持取消令牌，单项文件数上限 `Cleaner.MaxFilesPerItem`，长任务每 500 个文件上报进度 |

新增配置字段（均为默认值，向后兼容旧 `config.json`）：

```jsonc
"Monitor": {
  "IdleSampleIntervalMs": 2000,     // 无订阅者时的降频采样间隔
  "MetadataRefreshSeconds": 30,     // 进程元数据刷新周期
  "DriveRefreshSeconds": 30         // 磁盘列表刷新周期
},
"Optimization": {
  "MemoryTrimMinWorkingSetMb": 20,  // 小于该工作集的进程不整理
  "MemoryTrimSkipProtected": true,  // 整理时跳过白名单与关键进程
  "LastOptimizeTime": null          // 最近一次一键优化时间（界面展示）
},
"Cleaner": {
  "MaxFilesPerItem": 500000         // 单项文件数预算
}
```

## 资源限制（v1.2）

限制指定**程序**或**网站**的 CPU 占用、进程优先级、CPU 亲和性与出站带宽（不做内存上限）。

| 能力 | 实现方式 | 权限 | 是否写系统状态 |
| --- | --- | --- | --- |
| CPU 占用上限 | Job Object + `JOBOBJECT_CPU_RATE_CONTROL_HARD_CAP` | 普通用户 | 否 |
| 进程优先级 | `SetPriorityClass`（解除时恢复原值） | 普通用户 | 否 |
| CPU 亲和性 | `SetProcessAffinityMask`（解除时恢复原值） | 普通用户 | 否 |
| 出站带宽 | Windows QoS 策略（`New-NetQosPolicy`） | **管理员** | **是**（系统 QoS 策略存储） |

关键语义与边界：

- **QoS 默认关闭**，必须在「资源限制」页手动开启；开启后策略写入系统 QoS 策略存储，默认退出时自动移除（`Limiter.RemoveQosOnExit`）。
- **默认存储被系统拒绝时自动改用临时存储**：部分机器上 `New-NetQosPolicy` 写默认（持久）存储会返回"拒绝访问"，程序会自动改写 ActiveStore——立即生效，但重启后消失，程序下次运行时会自动重建；规则状态会标注"临时存储，重启后需重新同步"。查询与删除始终覆盖两个存储；任一存储读不出来时，移除策略会如实报失败（"可能仍有策略残留"），不会当成"已解除"。
- **只限制出站流量**，入站带宽 Windows 原生无法按进程限制。
- **限速只对新建连接生效**：策略创建前就已建立的长连接（例如正在进行的下载）需要重连后才会被限制。
- **网站规则按域名解析出的 IPv4 地址限速**（最多 16 个），对使用 CDN 的大型站点不可靠；网站规则只能限带宽，不能设 CPU/优先级/亲和性。
- `New-NetQosPolicy` 的远端地址参数（`-IPDstPrefixMatchCondition`）只接受单个地址，因此**网站规则会为每个解析出的 IP 各建一条策略**（`Polaris_<规则Id>_<序号>`）；域名每 10 分钟重新解析一次，地址集合变化时自动重建策略。
- **只限速具体的主机地址**：远端地址一律显式写成 `地址/32`（IPv6 为 `/128`）；解析到未指定地址（`0.0.0.0` / `::`）、回环、链路本地、组播地址时直接跳过（被代理 / DNS 拦截的域名常返回 `0.0.0.0`，被 hosts 屏蔽的域名返回 `127.0.0.1`），全部不可用时不创建任何策略，规则状态里会写明原因；**同时按规则 ID 把这条规则在系统里的遗留策略全部清掉**，清不掉也会写进状态。
- **解除限制按策略名清理，不只看内存记录**（v1.5.2）：
  - 「解除全部限制」「移除全部 QoS 策略」「关闭 QoS 开关」按 `Polaris_` / `SmartPC_` 前缀清掉两个存储里本程序（含旧版本）的全部策略；
  - 规则停用、删除或当前用不了（域名解析不出可用地址、进程没在跑）时，按规则 ID 清掉这条规则的策略（`前缀_规则ID`、`前缀_规则ID_序号`），旧版本或上一次运行留下的策略不在内存记录里，也能被清掉；
  - 程序启动时再清一次"规则已不在配置里、策略却还在"的遗留策略；
  - 没有管理员权限时读不了也删不了系统策略，回执会写明"限速可能仍在生效，请以管理员身份重启本程序"，不会报"已解除"。
- **按域名限速要求系统 DNS 能解析出真实地址**：hosts 屏蔽、代理或 DNS 拦截会让域名解析到 `127.0.0.1` / `0.0.0.0`，这时规则用不了（浏览器若走 DoH / 代理仍能访问，程序也限不到）。
- **每条策略创建后立刻读回系统实际建出的条件并与请求比对**，不符（被放宽成网段 / 任意地址 / 多个地址 / 地址不同）就删除该策略并报失败，不会让"只打算限制一个网站、实际限速整机出站流量"的策略留在后台。
- **创建时提示「系统建出的策略条件与请求不符（远端 无，应用 无）」**：系统 QoS 组件没有把条件与限速值存进策略（个别机器的 QoS 组件异常），程序已自动删除该策略，不会留下任何限速；这种机器上限速暂时无法生效，重启电脑或修复系统 QoS 组件后再试。
- **按 IP 限速的固有局限**：限的是域名解析出来的 IP。与其它网站共用同一个 CDN 节点时，那些网站会被连带限速；带宽设得很低时，同一节点上的站点可能一起打不开——这不是程序把整机网络限了。
- 创建策略失败后 60 秒内不再重试同一条规则（避免每 5 秒为同一条失败规则启动一次 PowerShell）；手动点「立即应用」或修改规则后立刻重试。
- 策略统一使用 `-NetworkProfile All`，保证在域/专用/公用网络下都生效。
- **CPU 上限是规则内所有进程共享的总额度**，不是每个进程各享一份。
- **CPU 上限百分比按"整机总 CPU"计算**，不是按单个核心（Windows 作业对象的原生语义，与任务管理器「进程」页的百分比一致）：4 逻辑核机器上 25% ≈ 1 个核、100% = 全部核心，单线程程序设 26% 以上基本等于不限制。输入框下方会显示对应的核数（用上下箭头或离开输入框后刷新）。
- 进程加入作业对象后**无法移出**，只能清除速率控制；因此规则被停用/删除时只清除限制，不迁移进程。
- 匹配进程时自动跳过本程序自身、PID ≤ 4 的系统进程与受保护进程（白名单）；支持进程名、`xxx.exe` 或完整路径。
- 模块停止、程序退出时自动解除全部限制；`Limiter.RemoveQosOnExit` 为 true 时按名字前缀移除本程序（含旧版本）的全部 QoS 策略，避免"隐形残留"。
- 云端远程调用 `limiter` 模块默认**禁用**，需本机把 `Cloud.AllowRemoteLimiter` 设为 `true`。

新增配置节（向后兼容，旧 `config.json` 缺失时使用默认值）：

```jsonc
"Limiter": {
  "QosEnabled": false,          // 是否启用 QoS 带宽限速（默认关闭）
  "RemoveQosOnExit": true,      // 退出时移除本程序创建的 QoS 策略
  "ScanIntervalSeconds": 5,     // 扫描新进程并套用规则的间隔
  "Rules": [
    {
      "Id": "a1b2c3...",
      "Name": "限制浏览器",
      "Enabled": true,
      "TargetType": "process",          // process | website
      "ProcessName": "chrome",          // 进程名 / xxx.exe / 完整路径
      "Domain": "",                     // 网站规则填写域名
      "CpuLimitPercent": 50,            // 规则内所有进程共享的 CPU 硬上限
      "Priority": 1,                    // 0=正常 1=低于正常 2=空闲；null=不调整
      "AffinityMask": 15,               // 十进制掩码；null=不限制
      "BandwidthKbps": 2048             // 出站带宽上限；null=不限制
    }
  ]
}
```

## 安全设计（v1.3）

远程控制是本项目风险最高的部分，v1.3 把授权模型从"默认放行"改成**默认拒绝**，并补齐了本地侧的防护。

### 远程指令：白名单 + 参数校验

| 防护 | 说明 |
| --- | --- |
| 模块/命令白名单 | 只有 `cloud`、`optimization`、`system-control`、`config`、`limiter` 五个内置模块中显式列出的命令可被远程调用；**未知模块与第三方插件一律拒绝** |
| 永远拒绝的命令 | `config/import`、`config/export`（任意路径读写本地文件）、`system-control/run-as-admin`（远程提权）、`cloud/set-server`（防劫持连接） |
| 参数校验 | 远程只能启停本机配置里已列出的服务、只能清理本机已启用的清理项；不能点名停用 Defender、防火墙等安全服务 |
| 配置补丁白名单 | 远程只能改 `monitor` / `optimization` 阈值 / `cleaner` 数值 / `limiter`（需授权）；`cloud`、`processWhitelist`、`customCleanItems`、`scheduledTasks`、`general` 一律拒绝 |
| 频率限制 | 每分钟最多 30 条远程指令，超出直接拒绝 |
| 凭据不外泄 | `config/get-config` 返回的配置里，云端与大模型的凭据字段已清空；日志对 apiKey/token/secret/password 自动打码 |

### 传输与凭据

- 云端与大模型的 API Key 都用 **DPAPI 加密**后写入 `config.json`（绑定当前 Windows 用户与当前机器），文件里不存明文；旧版本遗留的明文云端 Key 会在升级后第一次启动时自动迁移。
- 非本机服务端**必须使用 https/wss**，否则拒绝连接并在界面提示（`Cloud.AllowInsecureTransport` 可放宽，默认关闭）。
- 单条云端消息上限 1 MB，`module`/`command`/`id` 长度上限 128，防止异常服务端打爆内存或注入超长字段。
- `Cloud.DeviceIdOverride` 只接受 8–64 位字母、数字、`-`、`_`，避免拼进 URL 造成路径穿越。

### 本地侧防护

| 防护 | 说明 |
| --- | --- |
| 插件默认不加载 | `General.EnablePlugins` 默认关闭：加载插件等同于以本程序权限执行任意代码，便携目录又常常可写 |
| 清理路径校验 | 自定义清理项必须是绝对路径、不含 `..`、不是磁盘根目录、不能是系统/程序目录或用户资料目录，且至少两级目录；不合规项直接忽略并记录 |
| 不跟随符号链接 | 扫描与删除都不进入 junction / 符号链接目录，避免删除范围越界 |
| 受保护服务 | Defender、防火墙、事件日志、RPC、更新等 30 多个服务永远不允许启停 |
| 进程终止复核 | 终止前复核进程名与启动时间，防止 PID 复用导致误杀 |
| 单实例 | 启动时用命名互斥量保证只有一个实例，避免争抢配置、重复下发限速策略；重复启动时唤醒已有窗口 |
| 配置文件上限 | 读取配置/导入配置时限制 8 MB |

### 远程授权开关（云端控制页可直接勾选，保存后生效）

| 配置项 | 默认 | 作用 |
| --- | --- | --- |
| `Cloud.AllowRemoteOptimize` | true | 远程一键优化与清理 |
| `Cloud.AllowRemoteShutdown` | **false** | 远程关机 / 重启 / 定时任务（唯一会造成整机中断的能力，默认关闭） |
| `Cloud.AllowRemoteConfigWrite` | true | 远程修改配置（仅限白名单字段） |
| `Cloud.AllowRemoteLimiter` | false | 远程管理资源限制规则 |
| `Cloud.AllowInsecureTransport` | false | 允许明文连接非本机服务端 |

### 仍然存在的风险（务必知悉）

- **API Key 以 DPAPI 密文保存在 `config.json`**（绑定当前 Windows 用户与当前机器）。它防的是"配置文件被拷走或泄露"，防不了"本机已被入侵"：同一用户下的任何进程都能解密。把便携目录换到另一台机器或另一个用户后，密钥无法解密，需要在对应页面重新填写。仍建议使用权限受限的专用 Key，不要与其它系统共用。
- **持有 API Key 的人可以执行被授权的远程能力**。如果服务端被攻破，攻击者至少能做到"远程优化 / 清理"；把 `AllowRemoteShutdown` 保持关闭可以避免最严重的整机中断。
- **插件机制一旦开启即等同任意代码执行**，只加载你自己编译或可信来源的 DLL。
- 程序以管理员身份运行时，上述所有防护都作用在更高权限上——建议日常使用非管理员身份，只在需要清理系统目录、启停服务、配置 QoS 时提权。

## 说明与边界

- 「AI 智能优化」实现为**规则化决策引擎**（阈值 + 持续时间 + 冷却），可审计、可调参，不含机器学习模型；
  新增决策逻辑实现 `IOptimizationRule` 并注册到 `RuleEngine` 即可。
- 视觉效果精简通过 `SystemParametersInfo` 实现，**只广播不写 INI/注册表**，当前会话生效，重启后恢复系统默认。
- 后台服务优化只改变运行状态（停止/启动），不修改服务启动类型。
- 内存释放的本质是把闲置页面交还系统（`EmptyWorkingSet` + 备用列表清理），不减少进程的实际内存需求。

### 需要管理员权限的能力：失败时如实上报（v1.4.1）

停服务、清理系统目录、QoS 限速、清理备用内存列表都依赖管理员权限。v1.4.1 起，这些能力"没做成"时会直接报失败并说明原因，不再出现"什么都没做却显示成功"：

| 场景 | 旧行为 | v1.4.1 行为 |
| --- | --- | --- |
| 标准用户下停止后台服务 | 报"成功 0 项，跳过 0 项" | 报"成功 0 项，失败 N 项：需要管理员权限才能启停服务" |
| 标准用户下清理系统目录 | 报"成功"，实则 0 个文件被删 | 报"失败 …（可能是权限不足，系统目录需要以管理员身份运行）" |
| 已是管理员，但文件正被占用导致一条都没删掉 | 报"成功" | 报"失败 …（文件可能正被其他程序占用）" |
| QoS 策略写不进系统策略存储 | 规则回执只说"已添加规则" | 规则回执追加"带宽限制未生效：<系统返回的原因>" |
| 已是管理员，但系统拒绝授予 `SeIncreaseQuotaPrivilege` | 提示"需要管理员权限" | 提示"系统拒绝了请求，状态码 0x…" |

说明：备用内存列表清理与 QoS 策略写入依赖系统授予的特权与策略存储权限；在受限的令牌环境（如部分沙箱、组策略限制）里即使是管理员也可能被拒绝，此时界面与远程回执都会如实标注"未生效"。QoS 侧会先试默认存储、再试 ActiveStore 临时存储，两个存储都被拒绝才报"未生效"。

## 许可证

本项目以 **Mozilla Public License 2.0（MPL-2.0）** 开源，全文见根目录 [LICENSE](LICENSE)。版权所有 © 2026 微周WeiChow。

- 可以自由使用、修改、再分发，也可以把本项目与闭源代码组合成更大的作品。
- 修改了本项目已有源文件的部分，这些文件必须继续以 MPL-2.0 公开。
- 再分发时保留版权声明与许可证文本；软件按"现状"提供，不附带任何担保。
