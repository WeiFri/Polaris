# Polaris 核心逻辑单元测试

覆盖不依赖 WinUI 的纯逻辑：远程授权策略、LLM 客户端、DPAPI 密钥保护、AI 修复动作表与模型输出校验、
配置管理、模块管理器与插件链路、云端客户端的传输安全与生命周期。

## 为什么引用宿主程序集文件而不是宿主工程

宿主是 WinUI 3 工程，直接 `ProjectReference` 会把 PriGen、WindowsAppSDK 打包目标一起拉进来，测试工程编不过。
因此本工程用 `<Reference>` 指向 `bin\Release\...\win-x64\Polaris.dll`，并在 `CheckPolarisHost` 目标里给出缺失时的明确报错。

## 运行

在仓库根目录（`SmartPCManager\`）执行：

```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"

# 1. 宿主（测试引用的就是它的编译产物）
& "$env:DOTNET_ROOT\dotnet.exe" build SmartPCManager.csproj -c Release

# 2. 示例插件（模块管理器测试要真的加载它）
& "$env:DOTNET_ROOT\dotnet.exe" build docs\samples\StartupPlugin\StartupPlugin.csproj -c Release

# 3. 测试
& "$env:DOTNET_ROOT\dotnet.exe" test tests\Polaris.CoreTests\Polaris.CoreTests.csproj -c Release
```

## 约定

- 不联网：LLM 与 HTTP 相关测试全部使用 `StubLlmServer`（监听 127.0.0.1 随机端口的最小 HTTP 桩）。
- 不依赖真实 API Key：密钥一律用 `sk-test` 之类的假值。
- 不依赖管理员权限：DPAPI 用当前用户作用域；云端客户端测试只验证"连接失败/被拒绝"路径，不建立真实连接。
- 每个测试独占一个临时目录（`TempWorkspace`），结束后删除。
- 宿主工程已通过 `DefaultItemExcludes` + `Compile Remove` 排除 `tests/**`，测试代码不会被编进主程序。
