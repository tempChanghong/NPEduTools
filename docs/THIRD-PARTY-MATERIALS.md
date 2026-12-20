# NPEduTools v1.0.0 第三方材料

v1.0.0 内置自行构建的 FFmpeg 9.0.1／ffprobe 与静态 x264；精确源码归档、许可证、构建脚本及配置保存在 `third-party/ffmpeg/NPEduTools-recording-tools-source.zip`，运行文件和源码材料哈希由 `recording-bundle.lock.json` 固定。不再要求用户另行安装组件，也不再分发 Gyan 的多依赖 essentials 构建。此前不含 FFmpeg 的已发布 ZIP 仍保持其历史分离安装语义。

## 随包材料

- `third-party/inventory.json`：由实际发布的 `.deps.json` 生成的 NuGet 组件清单；各组件目录保留 NuGet 元数据与自带声明。
- `third-party/licenses/`：补齐 NuGet 未携带的上游许可证和 WPF 第三方声明。`licenses.lock.json` 记录固定提交的原文地址及 SHA-256，不修改原文。
- `.NET Runtime` 和 `WindowsDesktop Runtime` 10.0.11 的许可证、运行时第三方声明及 NuGet 元数据保留在对应目录。
- `third-party/sources/`：ClassIsland 与 ExamAware 对应提交的完整仓库源码归档、构建文件和锁文件。`sources.lock.json` 记录来源、提交、长度及哈希。这些文件同时作为 `NPEduTools-v1.0.0-third-party-sources.zip` 单独提供，程序包内已包含，不必重复下载。
- `NPEduTools-source.zip`：本项目源码、插件源码、构建脚本及依赖锁文件。程序未对下表的上游库实现作本地修改。

## 组件映射

| 发布组件 | 许可 | 材料与来源 |
| --- | --- | --- |
| 自行构建 FFmpeg 9.0.1 + x264 0.165.r3222 | 组合构建 GPL-3.0-or-later；x264 保留原许可 | FFmpeg `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`、x264 `b35605ace3ddf7c1a5d67a2eb553f034aef41d55`；对应源码、原始许可、完整配置、工具链版本和 GCC 运行时例外声明随包提供 |
| ClassIsland.Shared / Shared.IPC 2.1.0.1 | LGPL-3.0-only | NuGet repository commit `15273f82c9d2d55929df83b5fb806e68ee4547c0`；对应源码归档中的两个同名项目、Global.props、GeneratePackage.props、Protobuf 定义和各自 LICENSE.txt |
| ExamAware plugin-sdk 1.5.2 | GPL-3.0-only | npm gitHead `7979213fed918eaece7a5bf424e15f534778d7f2`；对应归档的 packages/plugin-sdk、workspace 配置及 pnpm 锁文件 |
| ExamAware core 1.1.1 / rpc 0.3.0 | GPL-3.0-only | npm gitHead 分别为 `d27cfebf7f5becbd4b08ba30b4241441328dc91a`、`ee1dee1b9e4912099d506a16547f35604e736d23`；作为 SDK 关联源码补充保留，不能将三者误写成同一发布提交 |
| CommunityToolkit.Mvvm 8.2.1、CsesSharp 1.0.0、dotnetCampus.Ipc 2.0.0-alpha410 | MIT | NuGet 元数据与组件许可；dotnetCampus 的 nuspec 未填写 license 字段，以锁定提交的 LICENSE 为准 |
| Google.Protobuf 3.27.0-rc1 | BSD-3-Clause | 上游 LICENSE |
| Grpc.Core.Api / Net.Client / Net.Common 2.71.0 | Apache-2.0 | 上游 grpc-dotnet LICENSE，三个组件共用 |
| Microsoft.Extensions 八个 8.0.0 组件 | MIT | 各 NuGet 自带 LICENSE.TXT 及第三方声明；精确名称见 inventory.json |
| NAudio.Core / Wasapi 2.2.1 | MIT | 上游 v2.2.1 对应提交 `b5d5ff83fd378f046398891fe5cd99426ce44732` 的 license.txt |
| Newtonsoft.Json 13.0.2 | MIT | NuGet LICENSE.md |
| YamlDotNet 16.3.0 | MIT | 上游 LICENSE.txt 和 LICENSE-libyaml，两者均保留 |
| .NET / WindowsDesktop Runtime 10.0.11 | MIT 及内含第三方声明 | 自包含运行时包的许可证、.NET 第三方声明、WindowsDesktop 对应源码提交的 WPF 声明 |

本项目许可证为 GPL-3.0。ClassIsland 契约库保持独立 DLL，本包不禁止用户为修改、调试这些库进行替换或重新构建；注意保持接口兼容。插件使用宿主已有的组件，不将 ClassIsland 或 ExamAware2 本体打入包中。

ExamAware 插件内的 `dist/bundle-inputs.json` 记录 esbuild 实际输入。当前两个产物的第三方直接输入均为 plugin-sdk/dist/index.mjs；npm 安装时的 CLI、打包工具及可选 Electron/Vue 不因此被视为随插件分发。SDK 自身的上游实现与构建依赖由完整源码归档保留。

## 构建与替换

本项目：Windows 上安装 `global.json` 指定的 .NET SDK 10.0.400 和 Node.js；执行 `scripts/dotnet.ps1 restore NPEduTools.sln --locked-mode`。维护者先按 `FFMPEG-BUNDLED-BUILD.md` 构建录制组件，再执行 `scripts/package-npedutools.ps1 -ReleaseVersion <新版本号> -ReleaseNotesPath docs/releases/<新版本号>.md`；只接纳经锁文件核对且附完整对应材料的专用构建。完整自包含发布所用锁文件另见 `build-locks/`；如要复现历史不含组件的包，应使用其对应的历史打包脚本和文档。

ClassIsland：解开 ClassIsland 源码归档，在其根目录安装上游 global.json 所要求的 SDK，然后执行 `dotnet build ClassIsland.Shared.IPC/ClassIsland.Shared.IPC.csproj -c Release -f net8.0`，会同时构建 Shared。项目保留包版本及代码生成设置，所需 NuGet 包按项目声明恢复。仓库内 EdgeTtsSharp 子模块属于宿主语音功能，这两个契约项目不引用它；本包不包含它的二进制。替换时退出 NPEduTools，在引用这些库的应用/Host 目录备份并替换同名 DLL，或者修改本项目引用后整体重建。

ExamAware SDK：解开 plugin-sdk 对应完整仓库，按根 package.json 的 packageManager 使用 pnpm，执行 `pnpm install --frozen-lockfile`，再执行 `pnpm --filter @dsz-examaware/plugin-sdk build`。保留 packages/core、packages/rpc 和工作区构建文件；另外两个归档对应 npm 已发布依赖的各自版本。NPEduTools 插件在其项目目录执行 `npm ci --ignore-scripts`、`npm run build`；脚本 `scripts/build-examaware-bridge.ps1` 完成回归和 .ea2x 打包。可将修改后的 SDK 构建产物用于本地依赖后重新生成插件。

源码归档保留上游构建方法；本次不声称可将上游 NuGet/npm 制品逐字节复现。已验证的范围是固定版本/提交映射、源码与构建输入存在、哈希完整性以及本项目的构建与回归。

## 获取与维护

[本版本发布页](https://github.com/tempChanghong/NPEduTools/releases/tag/v1.0.0) 提供项目源码和第三方源码附件，公开时必须和二进制同时提供。程序 ZIP 也直接携带这两类材料。维护者可运行 `scripts/collect-third-party-sources.ps1 -OutputDirectory <目录>` 重新收集并核验；不得以 GitHub 自动生成的本项目 Source code ZIP 替代第三方源码。

升级依赖后须重新核对 actual deps、bundle inputs、许可证和源码锁定信息。历史缺少 Gyan 完整对应材料的候选仍不应重新分发；本次专用构建与其是不同制品，不能只把旧 Gyan EXE 塞进新包来替代。

## 后续开发版的界面字体（2026-12-20）

以下仅适用于包含字体重构的开发版。上面的 v1.0.0 清单保持原样。

- [Inter 4.1](../src/NPEduTools.App/Assets/Fonts/Inter/SOURCE.md) 的 Regular、Medium、SemiBold 和 Bold 静态字体内嵌于应用。发布目录 `Assets/Fonts/Inter/` 包含来源记录和 [SIL Open Font License 1.1 原文](../src/NPEduTools.App/Assets/Fonts/Inter/LICENSE.txt)。
- 大号计时和自习报告主读数沿用 [TCloudNumber Bold](../src/NPEduTools.App/Assets/Study/Fonts/SOURCE.md)。Microsoft YaHei UI 和 Windows 图标字体由系统提供。
- [MiSans 4.009](../src/NPEduTools.App/Assets/Fonts/MiSans/SOURCE.md) 的 Regular、Semibold 两个原版字重内嵌于应用。小米的[许可协议](../src/NPEduTools.App/Assets/Fonts/MiSans/LICENSE.pdf)和版权声明位于发布目录 `Assets/Fonts/MiSans/`。源码仓库只提供构建规则、协议和来源记录。
