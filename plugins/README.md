将插件 DLL 放在此目录（EXE 同级 plugins\），程序启动时会自动扫描并加载。

- 插件需实现 SmartPCManager.Core.IModule（推荐继承 ModuleBase），且必须有无参构造函数
- **默认不加载**：需要在应用内「插件」页打开「加载 plugins 目录下的插件 DLL」开关，并重启程序后才会生效
  （也可直接把配置里 `general.enablePlugins` 改为 `true`）
- 不要放入 `Polaris.dll`（宿主程序集会被自动跳过）；`SmartPCManager.Plugin.*` 这类命名不受影响
- 插件自带的依赖 DLL 也放在这里，加载上下文会优先从本目录解析；没有 `.deps.json` 也能加载
- 插件只在本地可用：云端远程指令默认拒绝一切未知模块，插件不会被远程调用
- 「插件」页可以只读扫描本目录（不实例化任何类型），开关关闭时也能查看每个 DLL 里有哪些模块
- 示例工程见 docs\samples\StartupPlugin\
