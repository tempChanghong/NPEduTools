# NPEduTools 开发指南

[文档首页](README.md) · [当前架构](ARCHITECTURE.md) · [测试与验收](TESTING.md)

## 首次构建桌面应用

NPEduTools.App 使用 [MiSans 4.009](../src/NPEduTools.App/Assets/Fonts/MiSans/SOURCE.md)。首次构建会从[小米官网](https://hyperos.mi.com/font/download)下载约 217 MiB 的简体中文字体包，校验 SHA-256 后缓存在仓库的 `.tools/misans-4.009/MiSans.zip`。使用前请阅读[许可协议](../src/NPEduTools.App/Assets/Fonts/MiSans/LICENSE.pdf)。普通用户无需下载或安装字体。

离线构建时可以预先把相同的官方压缩包放到上述路径，或给 `dotnet build` / `dotnet publish` 传入 `-p:MiSansArchive=D:\Fonts\MiSans.zip`。校验失败时，请核对来源和版本，确认压缩包与来源记录一致。只将原版 Regular 和 Semibold 作为 WPF 资源嵌入应用，发布时保留 `Assets/Fonts/MiSans/` 下的声明和协议。

## 在 Visual Studio 2026 中调试

1. 安装 Visual Studio 2026 的「.NET 桌面开发」工作负载和 [global.json](../global.json) 指定的 SDK。当前基线为 **10.0.400**，允许同系列最新补丁。
2. 以管理员身份开启 Visual Studio，打开 [NPEduTools.sln](../NPEduTools.sln)，选择 **Debug**。在启动下拉列表选 **NPEduTools · App + Host（隔离调试）**，按 **F5**。可以分别在 App 的 `OnStartup` 和 Host 的 `PipeServer` 请求入口下断点。按 **Shift+F5** 停止会话。
3. 首次启动时在调试实例完成协议确认。App、Host 和 ClassIsland 测试端点均使用专用管道，Host 数据保存在工作区 `.artifacts/visual-studio-debug/host`。Visual Studio 管理两个进程，App 跳过自动启动 Host 和登记守护任务的步骤。

| 共享配置 | 调试场景 |
| --- | --- |
| App + Host（隔离调试） | 日常页面与消息调试。使用专用的 ClassIsland 管道，默认没有课表服务。 |
| App + Host（模拟课表） | 同时启动 TestPeer、Host 和 App。模拟课表包含「预演数学」，可在课表读取和录课安排处下断点。 |
| 仅 Host（隔离调试） | 等待后台就绪后再接入前端，适合长时间停在初始化断点。 |
| 仅 App（连接已启动的隔离 Host） | 在已启动普通隔离 Host 的前提下单独调试界面。 |
| 班笺返回检查、自习抢占检查 | 使用独立 WPF 测试窗口检查关闭反馈、借用释放和展示抢占，结果在仓库的 `.artifacts/visual-studio-debug/checks`。 |

模拟课表使用单独的 `NPEduTools.Debug.VisualStudio.Schedule` 管道、后缀为 `.ClassIsland` 的模拟端点和 `.artifacts/visual-studio-debug/schedule-host` 目录。TestPeer 仅在 Debug 构建接受这一组模拟参数，最多运行两小时。**Shift+F5** 结束整组调试。若要分别调试 App 和 Host，在两个 VS 实例中先后选「仅 Host」和「仅 App」。需要调试 Recorder 时，在「调试 → 附加到进程」按 PID 选择本次启动的 Recorder。

App 项目的首个启动配置是「隔离调试 App」，需要配套 Host。用命令行启动常规实例时请显式指定 `--no-launch-profile`。自习检查无需安装班笺，实际安装版的跨进程验收仍须单独进行。

要检查正常启动、守护或安装场景，在启动项目 `NPEduTools.App` 下选 **NPEduTools.App** 启动配置。在测试配置中保存外部软件路径，按需安装插件和连接本地学校服务。软件切换、录屏和麦克风操作会产生实际效果。

App 构建会复制所需的 Host、Guard、Admin 和 Recorder 目录，不要单独移动 App EXE。开发机录制组件准备与随包源码见 [FFmpeg 构建](FFMPEG-BUNDLED-BUILD.md)；发行包的内置组件要求见[第三方材料](THIRD-PARTY-MATERIALS.md)。

调试受保护定时监测前，先使用托盘的正常停止后台与退出入口，并完成管理验证。守护现在会继续待命，换目录或维护前还需按 [守护维护说明](GUARD-MAINTENANCE.md)撤销本实例的独立启动登记。只关闭窗口会继续工作，学校自习准备／监测时段直接终止 App／Host 可能触发恢复。当前范围见 [生命周期实施卡](iterations/STUDY-GUARD-LIFECYCLE-20261011.md)。

## 本地检查

在仓库根目录执行：

```powershell
./scripts/verify.ps1
node scripts/check-doc-links.mjs
```

前者执行锁定依赖还原、Release 构建和解决方案测试；后者检查文档本地文件链接。已有 Release 构建时，可用 `./scripts/start-app.ps1` 启动，它本身不构建。

三端整体检查优先使用 [CURRENT 入口](TESTING.md#三端当前组合)。配对、考试、定时监测和交付仍保留专项入口；按改动范围选择，不把缺少浏览器、数据库或真实设备检查的结果写成完整验收。

跨仓库联调使用隔离本地服务与原生 PostgreSQL。测试报告应记录源码提交及工作区是否有改动；代码检查、合并、打包、部署和现场验收分别说明。

## 源码与参考资料

- [当前架构](ARCHITECTURE.md)：先理解进程与模块，再阅读具体服务。
- [代码库接管教程](DEVELOPER-LEARNING-GUIDE.md)：Visual Studio、C#、WPF 与源码导航；旧版本和文件位置按当前仓库核对。
- [学校互联](npep/README.md)：产品流程、跨端协议和测试入口。
- [安装器](INSTALLER.md)：Inno Setup、统一打包与隔离生命周期检查。
- [迭代索引](iterations/README.md)：按主题查设计和实施记录。
- [早期本地环境](archive/development/LOCAL-DEVELOPMENT.md)：原开发机的目录和 SDK 快照，不是新机器安装清单。
- [第三方子模块](archive/README.md#外部参考资料)：ClassIsland、ExamAware2 和 PowerPoint 资料使用固定上游提交；按需要初始化对应子模块。
