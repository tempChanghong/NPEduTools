# 依赖说明

版本由项目文件和各项目的 `packages.lock.json` 固定，验证时使用 `--locked-mode`。升级需同时更新锁文件并运行实际 IPC 回归测试。

| 依赖 | 固定版本 | 用途 |
| --- | --- | --- |
| .NET SDK | 10.0.400 | 编译、运行和测试 |
| [MiSans](../src/NPEduTools.App/Assets/Fonts/MiSans/SOURCE.md) | 4.009 | 中文正文与标题。构建时从小米原始压缩包提取两个字重，见[开发指南](DEVELOPMENT.md) |
| [Inter](../src/NPEduTools.App/Assets/Fonts/Inter/SOURCE.md) | 4.1 | 英文与普通数字，内嵌四个字重 |
| ClassIsland.Shared.IPC | 2.1.0.1 | 官方远程课程服务契约及客户端 |
| ClassIsland.PluginSdk | 2.1.0.1 | P0 桥接插件编译与打包，目标 net8.0；LGPL-3.0-only |
| YamlDotNet | 18.1.2 | 在 ClassIsland 相关项目中覆盖 CsesSharp 的传递依赖。桥接插件沿用宿主运行库，升级 NPEduTools 不会替换 ClassIsland 自带的版本。 |
| dotnetCampus.Ipc | 2.0.0-alpha410 | 与 ClassIsland 保持一致的通信库及代理生成器 |
| Microsoft.NET.Test.Sdk | 17.14.1 | 测试运行器 |
| xunit | 2.9.3 | 测试框架 |
| xunit.runner.visualstudio | 3.1.4 | 测试适配器，仅用于测试 |
| NAudio.Wasapi / NAudio.Core | 2.2.1 | WASAPI 音源采集、缓冲和采样率转换，MIT |
| FFmpeg / ffprobe（NPEduTools 专用构建） | 9.0.1 + x264 0.165.r3222 | v1.0.0 随包内置；GDI、x264、AAC、MKV/MP4 与成片验证，组合构建 GPL-3.0-or-later，精确对应源码与构建材料随包提供 |

ClassIsland.Shared.IPC 的 NuGet 包元数据声明 `LGPL-3.0-only`，并依赖同版本 `ClassIsland.Shared`。dotnetCampus.Ipc 使用带 alpha 后缀的固定版本，这是目标 ClassIsland 发布使用的依赖；并非声称所有依赖均为无预览后缀版本。

通过 NuGet 引用程序集，没有修改上游实现源码。本版实际发布清单、许可证、对应源码归档和构建说明见 `THIRD-PARTY-MATERIALS.md` 与程序包 `third-party/`。参考文档的许可独立于项目根目录许可证。

桥接插件复用 ClassIsland 宿主的 Core、Avalonia、dotnetCampus.Ipc 和 Newtonsoft.Json 运行时，避免插件加载上下文产生另一套服务类型。插件 SDK 与契约依赖均固定并提交锁文件。单独的 `NPEduTools.Bridge.TestFixture` 只在隔离联调时引用本地 ClassIsland.dll，不加入常规解决方案，也不进入插件包。

源码与包来源：

- [NAudio 源码及 MIT 许可证](https://github.com/naudio/NAudio)，使用 NuGet 锁定 2.2.1。
- v1.0.0 随包录制组件从 [FFmpeg 固定提交](https://github.com/FFmpeg/FFmpeg/commit/bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa) 与 x264 固定提交自行构建，见 `FFMPEG-BUNDLED-BUILD.md`、`scripts/recording-sources.lock.json` 和 `scripts/recording-bundle.lock.json`。历史无组件 ZIP 与 `bootstrap-recorder.ps1` 仍使用 Gyan 9.0.1；不将那套多依赖构建冒充当前专用制品。

- [ClassIsland 2.1.0.1 发布](https://github.com/ClassIsland/ClassIsland/releases/tag/2.1.0.1)
- [ClassIsland.Shared.IPC 2.1.0.1](https://www.nuget.org/packages/ClassIsland.Shared.IPC/2.1.0.1)
- [YamlDotNet 18.1.2](https://www.nuget.org/packages/YamlDotNet/18.1.2)，修复 [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h)。
- [dotnetCampus.Ipc 2.0.0-alpha410](https://www.nuget.org/packages/dotnetCampus.Ipc/2.0.0-alpha410)
- [微软 .NET 10 发布元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)
