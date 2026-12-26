# NPEduTools 十轮重构后 UI 复审

2026-12-20 · `codex/tools-ui-20261218` · 基线 `bf44f63` · Codex 与 agy CLI（Gemini Helium High）

**建议先修三个会让老师拿不准下一次点按结果的地方。** 自动安排里「停止并保存」可能停下手动录课，点名页检查完成后原位置可能变成打开软件，主页「展示作业」只在已有全屏可恢复时可用。三处都能沿用现有页面和确认流程。没有发现需要推翻主窗布局的证据。

复审时共列出 11 条建议。[第十一轮](#round11)落实 01–04，[第十二轮](#round12)落实 05–11 及四处文案。09 受列表字段限制，打开通知前只显示同名项在本页的位置。下文的问题描述和原始行号保留复审时的场景。前两项有误操作风险，但录课已有二次确认，点名页的「打开」也不会直接抽人。没有证据表明已经丢失视频或误抽学生。

## 文案策略卡

教室里的老师在投影、触摸或使用键盘时，需要分清当前任务、下一次安排和操作结果。根据使用路径推断，老师熟悉课表和班级名称，未必知道什么是接口、回执或通知范围。这是设计假设，尚未做教师访谈。

| 场景 | 首先回答 | 让哪些信息靠后 |
| --- | --- | --- |
| 上课时反复使用 | 这一点会操作谁？用「停止本场手动录课」「恢复作业全屏」说明对象 | 路径、协议字段和检查记录放入详情 |
| 准备设备或更换软件 | 哪个设置正在生效？区分「已保存」「尚未保存」「待核对」 | 保存成功不等于设备可用。错误就近显示一次，说明下一步 |
| 初次使用或课后查找 | 跳过哪一步、去哪继续、能搜哪些记录？ | 按钮写动作，状态由该行文字表达，无需重复解释整个流程 |

## P1　建议先做

### 01　自动安排里的停止按钮要指明录课来源

**场景**　手动录课正在运行，自动录课关闭。切到「自动安排」会看到「开启自动录课」和「停止并保存」并排。后者操作正在录制的手动场次。只有自动场次会显示停止范围，手动场次要点进去才看到对象。[测试场景](../tests/NPEduTools.Onboarding.UiTests/RecordingWorkspaceUiChecks.cs#L331)对应第十轮截图 `automatic-day-override.png` 和 [按钮显示条件](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L114)。

**改法**　手动场次在独立一行显示「手动录课中」和「停止并保存本场」，也可直接写「停止并保存手动录课」。总开关留在计划区。自动场次继续标明「只结束本场」。保留[现有确认与场次校验](../src/NPEduTools.App/AutomaticRecordingReview.cs#L20)，「跳过下一节」仍作为高频主操作。

**验收**　在 760 × 520 和 840 × 600 下，手动录制、暂停、自动录制和后台状态未知分别验证。点按前可辨认对象，取消不改变计划。确认期间若切换场次，旧请求不能发出。

### 02　点名页检查成功后，按钮不换位置

**代码可证**　[点名页](../src/NPEduTools.App/SecRandomWindow.xaml.cs#L228)在连接就绪后互换「检查接口」和「打开点名页」的列号与 Tab 顺序。检查后再点同一位置，可能打开 SecRandom。尚未实测连续点按。

**改法**　固定「检查连接」「打开点名页」「更改位置」的相对位置。检查成功只改变状态、可用性和主次色。结果待核实时继续隐藏不允许的动作，保留核实入口。同步检查读屏顺序。

**验收**　让连接从未检查变为已就绪，再模拟断开。用触屏和 Tab 检查位置及焦点稳定，重复检查不能启动软件或发出闪抽请求。

### 03　主页「展示作业」实际执行的是恢复全屏

**场景**　`home-idle.png` 中按钮灰显。当前说明只在[悬停提示](../src/NPEduTools.App/MainWindow.xaml#L469)里。实际要求[作业已就绪](../src/NPEduTools.App/MainWindow.Home.cs#L92)、[已有临时收起的自习展示且状态仍有效](../src/NPEduTools.App/StudyDisplayReturn.cs#L12)。没有自习的老师无法从此处直接展示作业。

**改法**　可用时写「恢复作业全屏」。不可用时将入口留在原位，显示简短条件「自习全屏收起后可恢复」。若学校有投影优先权或状态过期，按已知原因显示状态，避免把所有禁用原因都解释成没有作业。

**验收**　检查无自习、有自习但无作业、临时收起、学校投影优先、状态过期五种情况。点按只能恢复对应场次，不新建自习，不打开采集设备。

## P2　把状态和下一步放在一起

| 编号与场景 | 当前表现和证据 | 建议与验收 |
| --- | --- | --- |
| 04　屏边快捷项打不开 | 第十轮 Win10 强制 470 × 600 物理像素、200% 缩放，标题只剩「我…」，底部只有文件名开头。原因与两个按钮挤在[固定 56 高的区域](../src/NPEduTools.App/QuickAccessWindow.xaml#L538)，[完整信息放在悬停提示](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L949)。这是压力尺寸，未证明常规教室也会遇到。 | 窄时标题缩为「快捷」，失败行先说「文件找不到或无法读取」，再给「编辑此项」。管理入口换行或移至标题区。预留反馈高度，保留触摸位置。复测长文件名、同名首尾项、拖动和无鼠标修复。 |
| 05　设置里测试的是哪个 ClassIsland 路径 | 输入框已有新路径，摘要仍可显示「文件可访问」。[检查针对已保存路径](../src/NPEduTools.App/MainWindow.BridgeInspection.cs#L75)，[重新读取会保留草稿](../src/NPEduTools.App/MainWindow.xaml.cs#L403)。历史图 `classisland-offline-with-path-draft-840-600.png` 体现了两者并存。 | 摘要写「已保存的位置可用」，输入框旁实时标出「新位置尚未保存」。保存成功后再更新摘要。用有效旧路径、无效新路径、重新读取及后台更新交叉测试，草稿保留且不误报。 |
| 06　自习设备更换未确认 | [断连时会同时改写多处状态](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L247)，[更换失败还会追加提示](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L405)。旧图 `receipt-unconfirmed-narrow.png` 中同一块出现待重新读取、待确认、待刷新核对。 | 保留「上次保存」「本次选择」两个设备名，合并为一个结果「更换结果待确认」和就近的「刷新核对」。设备锁、校准状态保留。断连后不能重复提交，重连时分清已保存、未生效和仍未知。 |
| 07　首次设置的跳过和退出 | [两个按钮](../src/NPEduTools.App/OnboardingWindow.xaml#L212)分别[前进一项和退出引导](../src/NPEduTools.App/OnboardingWindow.xaml.cs#L305)。[核对页](../src/NPEduTools.App/OnboardingWindow.xaml#L194)每项都写「去处理」，已查看项目也像待办。 | 全局用「退出设置」并保留进度，局部保留「跳过此项」。已查看项用「修改」或「查看」，跳过项用「继续设置」，等待学校批准时用「查看申请」。验证返回原步骤、保留配对申请、跳过后核对和键盘焦点。 |
| 08　录制记录的搜索范围 | [最近一次录课](../src/NPEduTools.App/AutoRecordingWindow.xaml#L342)与下方自动记录同页，搜索提示未说明范围。[搜索只遍历自动记录](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L54)，同时还受筛选条件约束。图 `recording-workspace-records.png` 显示刚保存的视频下方有「共 0 条」。 | 搜索框写「搜索自动录课记录」，保留最近视频独立卡片。筛选后无结果时提供「清除筛选」。用上方手动视频文件名搜索，不得暗示视频不存在。完整手动历史需另行确认数据来源。 |
| 09　同名学校通知不易分辨 | [列表](../src/NPEduTools.App/MainWindow.xaml#L1166)给出等级、状态和标题。[来源与发布时间](../src/NPEduTools.App/MainWindow.NotificationReader.cs#L221)在正文里才出现，且[列表契约](../src/NPEduTools.Contracts/NpepNotifications.cs#L5)没有这两个字段。风险待同名样例验证。 | 先验证同标题、不同日期的两条通知。能取得经过确认的摘要信息时，再在列表放短日期和来源。不得逐条预读正文、改变未查看统计或把同步时间当发布时间。若涉及协议变更，单独排期。 |

## P3　视觉与阅读细节

**10　强化未选中的控件边界。** 依据[默认色值](../src/NPEduTools.App/Resources/TeacherControls.xaml#L53)按 sRGB 相对亮度计算，白底正文为 14.94∶1，辅助文为 6.38∶1，品牌绿为 6.43∶1。无需整体加黑。[引导复选框](../src/NPEduTools.App/Resources/RecordingControls.xaml#L88)空框边线 `#AFBDB5` 与白底为 1.95∶1，[普通下拉框](../src/NPEduTools.App/Resources/RecordingControls.xaml#L36)边线 `#DCE3DE` 为 1.31∶1。建议先让依赖轮廓识别的空框达到 3∶1 的项目试验目标，再看下拉箭头是否足够清楚。保留普通卡片浅分隔线和系统高对比色。上述为静态颜色计算，未测投影亮度。

**11　把作业布局命名改成可预期的结果。** [「一页布局／合适布局／每项布局」](../src/NPEduTools.App/StudySurface.xaml#L293)可试用「全部放一页／自动分页／逐项看」。[默认已选择合适布局](../src/NPEduTools.App/StudySurface.Reading.cs#L23)，只在手动选一页且内容过密时提供「切换到自动分页」。保留滚动位置和分页逻辑，用长作业、短作业及返回后重新展开验证。

## 建议统一的文案（第十二轮已处理）

| 位置 | 现有文字 | 建议 | 原因 |
| --- | --- | --- | --- |
| [录课入口](../src/NPEduTools.App/MainWindow.xaml#L259) | 立即录制 | 录课控制 | [该页还管理正在进行的自动录课](../src/NPEduTools.App/RecordingWindow.xaml.cs#L468)，点页签不会开始录制。开始按钮再用动作词。 |
| [初始设置的点名检查](../src/NPEduTools.App/OnboardingWindow.Preparation.cs#L91) | 接口：{Connection} | 已连接到 SecRandom／暂时无法连接／尚未检查连接 | 映射 Ready、Unavailable、Unchecked，未知值用「连接状态待确认」。不把路径可访问当成能抽人。 |
| [自动录课状态](../src/NPEduTools.App/HomeRecordingPresentation.cs#L73) | 今天已暂停自动录课 | 今天余下的自动录课已跳过 | 与「跳过今天」一致。保留「学校已暂停自动录课」指学校控制的状态。 |
| [通知失效](../src/NPEduTools.App/MainWindow.NotificationInboxPresentation.cs#L121) | 通知所属范围已变化，请从列表重新选择。 | 通知列表已更新，请重新选择。 | 不显示内部范围概念，也不猜测是学校切换还是通知撤回。 |

## 已核实并保留

- [自动录课启用后](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L296)，总开关会变为普通按钮。「跳过下一节」保持主操作。屏边主按钮单击收放和拖动规则继续保留。
- [屏边闪抽](../src/NPEduTools.App/QuickAccessWindow.DrawReceipt.cs#L180)已有待核实文字和查看结果入口。[课堂模式](../src/NPEduTools.App/ClassroomModeWindow.Presentation.cs#L72)也已按是否即时切换更新按钮及提示。
- [通知翻页](../src/NPEduTools.App/MainWindow.NotificationInboxPresentation.cs#L178)会先恢复可用的原按钮焦点。通知行区分待处理、阅读中、已关闭和查看状态。未将局部代码推断的误报列入待办。
- 不新增常规独立窗口。首次协议在主窗及后台启动前完成，保留现有顺序。红底警告十种语言原文、异常恢复静默、学校授权、考试暂停解除条件和录课确认逻辑均不改。

## 证据范围与验收安排

- 解析主应用全部 44 份 XAML，含 20 个 Window 根、12 个 UserControl、11 个资源字典及 App。另查独立 PPT 辅助程序 2 份 XAML。Window 声明数不等于实际打开的新窗口数。按上述路径追踪 C#，并抽看第六至十轮及此前的场景截图。历史图只辅助判断，已变化的文案不作为当前缺陷。
- agy CLI 的 Helium 对带行号源码摘录做了三次只读复核。逐项回查完整实现，以实际条件为准。设计参考 apple-design 的 `layout.md › Visual hierarchy`、`feedback.md › Best practices`、`typography.md › Ensuring legibility` 和 `writing.md › Getting started`，以及 ux-writer 的文案策略和减法审查。按 Windows WPF 桌面和触屏需求判断。
- 初审阶段未运行新 UI 测试。系统提示临时启动器发布者未知后取消启动，已移除启动器。未变更 Windows 安全设置。既有截图不证明真实教室投影、触控、双屏或读屏验收通过。
- 建议先验证 01–03，再用同一趟教室测试覆盖 04、10、11。测试设备至少包含一台实际触屏大屏。检查手指连续点按、投影后排识别、小窗口键盘导航和读屏播报。09 的摘要字段是否值得扩展，等确认同名通知的实际频率后再决定。

<a id="round11"></a>

## 第十一轮 · 让老师在点按前看清操作对象

2026-12-20 · Codex 与 agy CLI（Gemini Helium High）复核。沿用主窗口和原有操作确认，未新增窗体。

| 编号 | 已实施 | 回归重点 |
| --- | --- | --- |
| 01 | [自动安排](../src/NPEduTools.App/AutoRecordingWindow.xaml#L94)的停止按钮上行标明手动或自动录课，暂停时附加「已暂停」。分隔线区分停止操作和总开关。来源或场次未确认时不可停止。 | [手动录课取消停止](../tests/NPEduTools.Onboarding.UiTests/RecordingWorkspaceUiChecks.cs#L250)、[暂停来源与过期确认](../tests/NPEduTools.Onboarding.UiTests/AutomaticRecordingUiChecks.cs#L64)。下一节跳过仍用主按钮。 |
| 02 | [点名页](../src/NPEduTools.App/SecRandomWindow.xaml#L45)从左到右为检查连接、打开点名页、更改位置。连接成功只更新文案和强调色。检查反馈放到操作区下方，待核实时为隐藏的操作保留位置。 | [连接前后与断开时的实际矩形、Tab 顺序和请求](../tests/NPEduTools.Onboarding.UiTests/SecRandomLayoutUiChecks.cs#L119)。 |
| 03 | [恢复作业全屏](../src/NPEduTools.App/MainWindow.Home.cs#L95)下方显示可恢复的场次或不可用原因。使用原有 3.5 秒有效期和原有学校优先规则，点击时重新校验显示的目标，不增加后台请求。 | [状态过期、投影优先与学校及手动恢复](../tests/NPEduTools.Onboarding.UiTests/HomeWorkspaceUiChecks.cs#L174)。 |
| 04 | [屏边快捷面板](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L959)按内容宽度切换标题和反馈区域。窄屏给失败原因留出整行，文件名放在原因之后，过长时省略尾部。编辑与管理按钮并排，单列卡片减少内边距。 | [235 × 300 DIP、内容密度 80%](../tests/NPEduTools.Onboarding.UiTests/QuickWorkspaceUiChecks.cs#L341)下显示前三张卡片，错误提示出现前后列表不跳，操作区可见。保留原生触摸接收窗口和收放逻辑。 |

**验证边界**　Release 构建及本地发布通过，610 项相关单元测试和 9 组共 98 项界面检查通过。使用本机独立桌面、隔离配置、模拟后台与 WPF 实际控件。235 × 300 DIP 用于复现 470 × 600 物理像素在 200% 下的可用空间，未更改系统缩放。本轮未复测 Windows 10 来宾、实体触屏或教室投影。

<a id="round12"></a>

## 第十二轮 · 设置、核对和查找

2026-12-20 · 基线 `a572c46` · Codex 与 agy CLI（Gemini Helium High）先核对场景，再按实际补丁复核。保留现有主窗口、学校设备权限、自动录课规则及通知协议。

| 编号 | 页面与操作 | 回归重点 |
| --- | --- | --- |
| 05 | [ClassIsland 程序位置](../src/NPEduTools.App/MainWindow.BridgeInspection.cs#L150)只报告已保存位置的可用性。[输入框](../src/NPEduTools.App/MainWindow.xaml.cs#L410)就近标出「新位置尚未保存」。 | [重新检查](../tests/NPEduTools.Onboarding.UiTests/ConnectionWorkspaceUiChecks.cs)保留草稿。改回原位置后标记消失。后台版本变化时保留草稿原版本。[保存与重新读取](../tests/NPEduTools.Onboarding.UiTests/LaunchConfigurationUiChecks.cs)覆盖旧请求晚到、丢失回复和恢复查询。 |
| 06 | [设备更换](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L268)未收到结果时，对照「上次保存」「本次选择」，只显示一个结果和就近的「刷新核对」。保留设备锁与校准信息。 | [两支同名麦克风](../tests/NPEduTools.Onboarding.UiTests/StudyDeviceWorkspaceUiChecks.cs)通过短编号区分。读取失败仍可核对，不能重提同一操作。重新读取能区分已保存、仍保存原设备和结果未知。 |
| 07 | [首次设置](../src/NPEduTools.App/OnboardingWindow.Presentation.cs#L63)中「退出设置」保留进度，「跳过此项」只跳过当前步骤。核对页按状态显示「查看」「修改」「继续设置」「查看申请」。 | [从核对页返回](../tests/NPEduTools.Onboarding.UiTests/OnboardingTaskFlowUiChecks.cs)后焦点回到原按钮。等待学校批准时保留申请，配置写入失败时停留原页。 |
| 08 | [录制记录](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L53)只搜索自动录课。手动视频保留在最近一次录课卡片中。无匹配时「清除筛选」同时重置关键词和分类。 | [用手动视频文件名搜索](../tests/NPEduTools.Onboarding.UiTests/RecordingHistoryDiagnosticsUiChecks.cs)，上方仍显示视频。无自动记录时隐藏计数和清除按钮。 |
| 09 | [学校通知](../src/NPEduTools.App/MainWindow.NotificationInboxPresentation.cs#L49)只给同页同标题的行加本页序号。主动打开并核实后，在该行显示本地时间和来源，供本次窗口内回看。 | [两条同题通知](../tests/NPEduTools.Onboarding.UiTests/NotificationReaderUiChecks.cs)使用不同来源和日期。各自按学校、发布标识及版本隔离，换版不沿用旧信息。没有逐条请求正文，不改变未查看统计规则。 |
| 10 | [普通下拉框与空复选框](../src/NPEduTools.App/Resources/RecordingControls.xaml#L36)采用独立边线色 `#75877E`。白底对比度 3.80∶1，浅绿底 `#EDF3EF` 为 3.38∶1。普通分隔线不变，高对比主题沿用系统控件文字色。 | [读取实际控件画刷](../tests/NPEduTools.Onboarding.UiTests/InputControlUiChecks.cs)，分别核对背景及浅绿底达到 3∶1。静态对比度无法代替实际投影检查。 |
| 11 | [作业阅读](../src/NPEduTools.App/StudySurface.xaml#L293)采用「全部放一页」「自动分页」「逐项看」。默认仍为自动分页。手动单页过密时出现「切换到自动分页」，更新或离线提示优先。 | [手动和学校定时自习](../tests/NPEduTools.Onboarding.UiTests/StudyHomeworkReaderUiChecks.cs)均检查长短作业、切换后保留选中项、返回并重新展开以及键盘导航。 |

**文案策略补充**　老师先判断正在操作的对象、哪些状态已经确认、下一步能做什么。正常状态用短句，未确认时只给一次提示和一个核对动作。页签用「录课控制」，开始按钮保留动作含义。老师主动跳过今天余下的录课与学校暂停分开表达。点名检查将连接状态转为中文，通知失效时提示重新选择。

**通知的限制**　列表摘要没有发布时间和来源。首次查看前的序号仅表示本页位置，刷新排序后可能变化。若要首次加载就显示日期和来源，需要另行扩展摘要协议。未用同步时间推测发布日期。

**本轮验证**　Release 构建和本地发布通过，657 项相关单元测试、15 组共 303 项 WPF 界面检查通过。通知测试另行核对了学校切换后旧标题、正文和来源不再显示。通过已安装的 .NET 在本机独立桌面运行，使用隔离配置和模拟设备或后台。未在本轮复测 Windows 10 来宾、教室投影、实体触屏及读屏软件。

[前十轮设计记录](UI-DESIGN-REVIEW-20261219.md) · [此前文案审查](UX-WRITING-REVIEW-20261219.md)
