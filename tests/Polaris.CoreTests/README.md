# Polaris 核心逻辑单元测试

覆盖不依赖界面的纯逻辑：远程授权策略、LLM 客户端、DPAPI 密钥保护、AI 修复动作表与模型输出校验、
配置管理、模块管理器与插件链路、云端客户端的传输安全与生命周期、通用定时服务与定时任务模块。

## 为什么直接引用共享库工程

v1.5 起业务代码全部在共享库 `shared\Polaris.Core`（普通类库），WinUI 3 版与 WPF 版共用。
测试工程用 `ProjectReference` 直接引用它，不再像以前那样绕开 WinUI 3 工程、
也不用复制 WindowsAppRuntime 原生 DLL。

## 运行

在仓库根目录（`SmartPCManager\`）执行：

```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"

# 1. 示例插件（模块管理器测试要真的加载它；会连带编译共享库）
& "$env:DOTNET_ROOT\dotnet.exe" build docs\samples\StartupPlugin\StartupPlugin.csproj -c Release

# 2. 测试
& "$env:DOTNET_ROOT\dotnet.exe" test tests\Polaris.CoreTests\Polaris.CoreTests.csproj -c Release
```

## 约定

- 不联网：LLM 与 HTTP 相关测试全部使用 `StubLlmServer`（监听 127.0.0.1 随机端口的最小 HTTP 桩）。
- 不依赖真实 API Key：密钥一律用 `sk-test` 之类的假值。
- 不依赖管理员权限：DPAPI 用当前用户作用域；云端客户端测试只验证"连接失败/被拒绝"路径，不建立真实连接。
- 每个测试独占一个临时目录（`TempWorkspace`），结束后删除。
- 宿主工程已通过 `DefaultItemExcludes` + `Compile Remove` 排除 `tests/**`，测试代码不会被编进主程序。
