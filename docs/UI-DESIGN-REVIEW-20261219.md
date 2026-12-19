# NPEduTools 界面设计审查

2026-12-19 · 基线 `da8d816` · 分支 `codex/tools-ui-20261218`

**建议下一轮先处理录课和通知。** 教师在屏边点一次「今天不再自动录制」，可能立即结束正在录的课。点一次默认的「预览通知」，会调起置顶通知并给所有显示器加遮罩。这两个动作的实际影响都超过了按钮给人的预期。

## 审查口径

- 盘点正式 WPF 应用下 Git 跟踪的 42 个 XAML 文件，统计到 441 处 Button、RadioButton 和 ToggleButton 声明，包含模板。沿高频入口追到事件处理、状态回执及必要的 Host 分支。数量指静态声明，不代表 441 个独立操作都经过实机测试。
- 与 agy CLI 共同复核优先级、触控、焦点和单窗口边界。对照已有 Windows 10 来宾渲染图，包括主窗首页、学校自习、报告详情和座位表。另参考早前的屏边面板、录课和设置截图。结论以本次基线代码为准。
- **已确认**表示代码路径、文案或几何计算可以直接核实。**待实测**表示找到了风险条件，实际焦点、朗读、截断或系统配色仍需复现。本轮未运行新测试，未操作课堂设备。上一轮 127 项通过只覆盖当时的四组自习测试。
- P1 优先解决课堂中断、操作结果看不到或难以撤销的问题。P2 影响日常操作和阅读。P3 改善一致性和辅助功能。下文的验收条件均为建议，尚未执行。

| 优先级 | 问题 | 最短触发路径 | 证据 |
| --- | --- | --- | --- |
| P1 | 01 当天停录也会结束本场 | 屏边 → 自动录课与计划 → 今天不再自动录制 | 已确认 |
| P1 | 02 失败信息写到了被隐藏的首页 | 同一操作遇到后台拒绝或超时 | 已确认 |
| P1 | 03 本地预览占用所有显示器 | 学校通知 → 本地样式预览 → 普通 | 已确认 |
| P2 | 04 本场停止的保护随入口变化 | 屏边、立即录制、自动安排分别停止 | 已确认 |
| P2 | 05 录制状态行挤掉截止时间和错因 | 屏边查看自动录课或失败结果 | 截断程度待实测 |
| P2 | 06 隐藏侧边栏后标题栏仍承诺收起到屏边 | 设置 → 隐藏侧边栏 → 收起到屏边 | 已确认 |
| P2 | 07 密度缩小后部分按钮难点 | 紧凑模式 → 左侧导航、声级计、校准 | 尺寸计算已确认 |
| P2 | 08 设置页提示偏淡，部分高对比度配色混用 | 常规 → 启动，课堂工具 → 触摸翻页 | 默认配色已确认，高对比度待实测 |
| P2 | 09 快捷编辑长按 Esc 反复切换确认 | 修改快捷项后按住 Esc | 已确认 |
| P2 | 10 声级计验证后缺少明确的焦点落点 | 验证口令并查找仪表 → 查到设备 | 待实测 |
| P2 | 11 跨午夜分钟读数缺少日期关系 | 自习报告 → 选中跨零点的分钟 | 已确认 |
| P3 | 12 首次协议页缺少当前文档标记 | 首次启动 → 切换协议 | 已确认 |
| P3 | 13 设备错误和分钟详情可能没有被完整朗读 | 设备保存失败、按方向键查看分钟 | 待实测 |

## 先修会打断课堂的操作

### 01 · 当天停录的范围和恢复入口不清楚

屏边「今天不再自动录制」直接发出 `skip-day`。后台按学校时间写入当天跳过日期，并调用 `StopAutomaticAsync` 结束正在进行的**自动**录课。手动录课不在这个停止范围内。计划页将结束本场的说明放在悬停提示里。已跳过当天时，计划页能恢复余下安排，屏边按钮仍只会请求跳过。

**建议**　在原卡片中列出本场和今天余下安排各自的影响。正在自动录制时，明确写「结束本场并跳过今天余下录课」，默认选中「继续录制」。已经跳过时提供「恢复今日余下安排」或直接定位到计划页。只用已确认的学校日期判断今天。

**验收**　分别检查自动录制中、手动录制中、空闲、已跳过、学校时间不可用及确认期间跨日。取消零写入，确认一次只发一个请求。恢复余下安排不会补录已经结束的一场。

[屏边按钮](../src/NPEduTools.App/QuickAccessWindow.xaml#L416) · [屏边状态](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L799-L805) · [计划页恢复逻辑](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L268-L270) · [当天跳过](../src/NPEduTools.Host/RecordingService.cs#L334-L346) · [实际停止范围](../src/NPEduTools.Host/RecordingService.cs#L896-L904)

### 02 · 操作失败后，具体原因和用户被送往不同页面

学校时间不可用时，后台可拒绝当天跳过。屏边命令捕获异常后，先将异常消息写进 `HomeMessage`，随后打开计划页、折叠屏边面板并隐藏首页。计划页可能另有状态提示，但这次操作的具体失败原因没有直接交给可见页面。切回首页还可能看到已经过时的错误。

**建议**　由发起操作的卡片显示反馈。确需转到计划页时，把本次操作结果交给该页现有的反馈区，保留用户当前选择。明确区分「未执行」和「结果待核实」，后者只刷新状态，不自动重发。

**验收**　模拟学校时间不可用、后台拒绝、写入成功但响应丢失。当前可见区域都有可理解的结果，首页不残留跨页消息，超时不会产生第二次写入。

[异常处理](../src/NPEduTools.App/MainWindow.Recording.cs#L103-L106) · [页面切换](../src/NPEduTools.App/MainWindow.Recording.cs#L25-L32) · [首页消息位置](../src/NPEduTools.App/MainWindow.xaml#L417-L430) · [已有计划页反馈](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L297-L319) · [回执处理](../src/NPEduTools.App/RecordingClient.cs#L306-L320)

### 03 · 「本地样式预览」沿用了正式通知的展示方式

页面仅说明「预览仅在本机显示」。默认选中普通通知。预览调用展示流程，隐藏已打开的自习展示和报告，预览存在期间也阻止恢复展示。普通及以上等级会激活通知窗，并逐屏建立遮罩。次要等级也会开窗，但不会走这条多屏遮罩分支。该路径影响画面，未发现它直接停止采集。

**建议**　默认在通知页内按实际样式渲染示例，明确标记「预览」。如需检查真实投影效果，再单列「在所有屏幕演示」，操作前写明会临时覆盖哪些画面。正式通知的优先级、回执和关闭规则保持不变。

**验收**　用双屏分别预览四个等级，页内预览不创建额外顶层窗口、不隐藏自习或报告、不拦截另一屏输入。关闭后焦点回到预览入口。正式通知在预览中到达仍能按原规则展示。

[默认等级](../src/NPEduTools.App/MainWindow.xaml#L1165-L1182) · [预览调用](../src/NPEduTools.App/MainWindow.Notifications.cs#L11-L60) · [展示避让](../src/NPEduTools.App/MainWindow.NoiseDisplay.cs#L75-L81) · [等级判断](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L21) · [多屏遮罩](../src/NPEduTools.App/SchoolNotificationWindow.Attention.cs#L97-L116)

## 录课、导航与屏边面板

### 04 · 同一个「停止并保存」在不同入口有不同后果

屏边首次点按只进入确认，并核对待停止的录制对象。立即录制页和自动安排页直接调用 `SendAsync("stop")`。同一个老师换入口后，习惯性的第一次点击就可能提前结束本场。这里讨论交互一致性，客户端仍有状态及会话校验。

**建议与验收**　复用屏边的页内确认方式，标明手动或自动、本场时长、后续计划是否受影响。默认焦点给取消。三处首次点击均不发送停止，第二次明确确认才发送。确认时若已换场，撤销旧确认并刷新。

[屏边确认](../src/NPEduTools.App/QuickAccessWindow.Recording.cs#L121-L141) · [立即录制](../src/NPEduTools.App/RecordingWindow.xaml.cs#L448-L449) · [自动安排](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L253) · [客户端校验](../src/NPEduTools.App/RecordingClient.cs#L211-L245)

### 05 · 屏边录课状态的末尾承担了太多信息

来源、已录时长、后台消息和自动录课剩余时间顺次拼在同一行，空间不足时从尾部省略。停止被拒或失败时，额外的 `state.Error` 仅拼进悬停提示。触屏用户很难发现这部分内容。实际截断点取决于字体、后台消息和可用宽度。

**建议与验收**　保留第一行的阶段和已录时间，第二行保留自动截止信息。失败时显示一句原因和「查看处理方式」，完整诊断放在原面板展开。用长错误、短屏、自动录课临近截止三种样本检查，不用鼠标悬停也能判断有没有停止、还剩多久及下一步去哪看。

[单行省略](../src/NPEduTools.App/QuickAccessWindow.xaml#L377-L391) · [时长拼接](../src/NPEduTools.App/HomeRecordingPresentation.cs#L28-L35) · [停止结果与悬停提示](../src/NPEduTools.App/QuickAccessWindow.Recording.cs#L188-L206)

### 06 · 标题栏描述的找回方式可能不存在

手动隐藏侧边栏或临时避让时，标题栏仍写「收起到屏边」，关闭按钮仍提示「保留侧边栏」。只要托盘或重新启动可以找回，主窗口就允许隐藏，但 `ShowEntry` 仅在入口可见条件成立时执行。已有托盘提示能部分补救，且只在首次收起时出现。

**建议与验收**　标题、提示和无障碍名称共用同一个状态判断。入口可见时保持「收起到屏边」，否则写「隐藏主窗口」，说明通过托盘或重新打开程序恢复。分别测试常驻、手动隐藏、暂时避让和无可用找回入口。保留现在的防丢失判断，不擅自重新打开用户隐藏的侧栏。

[标题栏](../src/NPEduTools.App/MainWindow.xaml#L226-L250) · [收起条件](../src/NPEduTools.App/MainWindow.xaml.cs#L243-L259) · [显示入口](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L796) · [设置状态](../src/NPEduTools.App/MainWindow.SidebarVisibility.cs#L29-L43)

### 07 · 主窗口和屏边面板对缩放后的触控尺寸处理不同

屏边部分控件按应用密度反向补偿，主窗内容整体缩放，标题栏单独补偿。按 80% 应用密度计算，首页主按钮的 56 DIP 最小高度折合约 44.8 DIP，导航的 44 折合 35.2，声级计「重新验证口令」的 32 折合 25.6。这里算的是布局声明下限，实际命中区还取决于模板、文字和内边距，不能直接当作物理像素。

**建议与验收**　先让高频操作接近本项目屏边采用的 44 DIP 有效触控目标。优先处理侧栏入口、声级计和快速校准，空间不够时换行或滚动。测试 80%、90%、100% 和自动密度下的最终可点击矩形及相邻间距，保留单点切换和拖动防误触。

[密度算法](../src/NPEduTools.App/DesktopDensity.cs#L8-L13) · [主窗缩放](../src/NPEduTools.App/MainWindow.Density.cs#L38-L49) · [左侧导航](../src/NPEduTools.App/MainWindow.xaml#L42-L43) · [声级计](../src/NPEduTools.App/SoundMeterWindow.xaml#L50-L67) · [快速校准](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L119-L122) · [屏边补偿](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L272-L286)

## 设置、输入与反馈

### 08 · 设置页的说明和错误文字偏淡，深色高对比度下还有混色风险

启动项和触摸翻页说明使用 12 DIP 的 `#7B8991`，所在卡片使用固定白底。按 sRGB 相对亮度计算，对比度约 **3.60∶1**。同一白底使用现有 `TeacherMutedBrush` 默认色 `#52635A` 可达 **6.38∶1**。登录启动项读取失败等消息也用这块文字。托管启动详情又在固定白底上使用跟随系统的文字色，系统高对比度若选白字，存在白底白字风险。

**建议与验收**　成对替换卡片底色和前景色，状态失败时增加明确的错误语义。检查启动失败、后台托管、兼容鼠标开关说明，在深浅高对比度方案切换后都能读清。不要仅替换前景色。

[白色卡片](../src/NPEduTools.App/MainWindow.xaml#L116-L119) · [启动设置](../src/NPEduTools.App/MainWindow.xaml#L838-L852) · [错误文本](../src/NPEduTools.App/MainWindow.Startup.cs#L159-L167) · [触摸说明](../src/NPEduTools.App/MainWindow.xaml#L920-L927) · [系统文字色](../src/NPEduTools.App/Resources/TeacherControls.HighContrast.xaml#L16-L19)

### 09 · 长按 Esc 会来回切换「放弃修改」和编辑状态

快捷项草稿已修改时，第一次 Esc 打开行内确认，第二次回到编辑框。两种状态都在同一控件内接收键盘事件，处理器没有过滤按键自动重复。长按可能出现来回切换，不代表会自动删除草稿。

**建议与验收**　先消费事件，再忽略 `IsRepeat`。保留下拉框先关闭的行为。按住 Esc 两秒只打开一次确认，松开再按才继续编辑，名称和路径保持不变。

[按键入口](../src/NPEduTools.App/ShortcutEditorView.xaml#L5) · [状态切换](../src/NPEduTools.App/ShortcutEditorView.xaml.cs#L104-L141) · [已有防重复处理](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L196-L202)

### 10 · 声级计查找成功后，下一步的键盘焦点需要实测

查询时禁用触发按钮和设备选择器。找到仪表后收起口令区，重新启用设备选择器，但成功路径没有明确把焦点交给它。WPF 可能自行选择其他落点，静态检查无法确定最终位置。

**建议与验收**　用键盘完成查询，分别记录零台、一台、同名多台和验证失败后的焦点。若焦点仍属于原表单，成功后让 Tab 顺序从仪表选择继续，失败时回到可修复字段。等待期间已切走页面或主动移焦时，不抢回焦点。

[口令区](../src/NPEduTools.App/SoundMeterWindow.xaml#L54-L72) · [查找及收起](../src/NPEduTools.App/SoundMeterWindow.xaml.cs#L103-L143) · [控件恢复](../src/NPEduTools.App/SoundMeterWindow.xaml.cs#L156-L161)

## 报告、初始设置与辅助功能

### 11 · 趋势图终点写了「次日」，选中分钟却丢失了日期

现有用例从 23:59:15 持续到次日 00:00:30。横轴终点正确标出「次日」，但选中第一段会读作「23:59:15–00:00:15」，末段只显示「00:00:15–00:00:30」。中间刻度也只有时分。主窗口和全屏报告复用此图表。统计时长本身未见计算错误。

**建议与验收**　选中跨日段时显示「23:59:15–次日 00:00:15」，完全落在第二天的段落显示「次日 00:00:15–00:00:30」。窄图不必给每个刻度加长文字。同步调整当前固定旧格式的断言，保留末段 15 秒、缺采样留空和切换单位不丢选择的检查。

[终点格式](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L70-L72) · [刻度](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L145-L159) · [逐分钟读数](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L178-L197) · [跨日用例](../tests/NPEduTools.Onboarding.UiTests/StudyReportUiChecks.cs#L260-L269)

### 12 · 首次启动的协议阅读器没有沿用只读页的选中标记

初次确认和主窗口内查看共用阅读器。只有设置了返回回调后，目录按钮才会切换选中样式。首次启动切换协议时正文更新，目录缺少持续的当前文档标记。三份协议加一份许可证共用目录，阅读较长正文后更难确认当前位置。

**建议与验收**　将选中态与返回方式分开。首次启动和只读页都标明正在阅读的文档，阅读标记与同意勾选严格区分。逐项切换、滚动和键盘访问均不改变同意状态。

[首次入口](../src/NPEduTools.App/App.xaml.cs#L75) · [目录](../src/NPEduTools.App/AgreementsWindow.xaml#L15-L24) · [选中逻辑](../src/NPEduTools.App/AgreementsWindow.xaml.cs#L46-L83) · [主窗只读入口](../src/NPEduTools.App/MainWindow.Onboarding.cs#L115-L124)

### 13 · 异步设备错误和分钟详情缺少完整的读屏反馈

设备更换失败会写入消息文本。相关设备消息和声级计反馈没有明确的实时播报设置。趋势图将时间和单位放在带 `LiveSetting` 的读数行，均值、峰值或缺采样原因放在另一行。是否完整朗读取决于控件实现和读屏软件，不能只凭属性断言。

**建议与验收**　用 Windows 讲述人验证口令错误、仪表断线、设备保存未确认，以及逐分钟浏览实测点和缺口。让一次用户操作收到一条完整反馈，必要时显式发出更新事件。不要把倒计时和后台轮询的每次刷新都读出来。

[设备消息](../src/NPEduTools.App/StudyDevicePicker.xaml#L126-L151) · [设备错误分支](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L385-L403) · [声级计消息](../src/NPEduTools.App/SoundMeterWindow.xaml#L72) · [读数与详情](../src/NPEduTools.App/StudyReportTrend.xaml#L89-L92) · [已有事件示例](../src/NPEduTools.App/MainWindow.SidebarVisibility.cs#L16-L26)

## 建议实施顺序

| 轮次 | 范围 | 回归重点 |
| --- | --- | --- |
| 第一轮 | 01、02、04、05，统一录课操作和回执 | 屏边与录课中心共用本场信息，覆盖拒绝、迟到回执、切换场次、跨日和重复点击 |
| 第二轮 | 03、06，明确预览与主窗口去向 | 双屏投影、正式通知抢占、侧栏隐藏和托盘恢复 |
| 第三轮 | 07、08、09、10、12、13，统一控件与键盘体验 | Win10 200% 缩放叠加各档应用密度，键盘、触控、讲述人及高对比度 |
| 可独立合入 | 11，跨日报告文案与断言 | 主窗口和全屏各检查零点前、横跨零点、零点后三段 |

第一轮可从[屏边自动操作可用性测试](../tests/NPEduTools.Onboarding.UiTests/ManualRecordingUiChecks.cs#L111-L115)和[并发录制命令测试](../tests/NPEduTools.Onboarding.UiTests/RecordingMutationSerializationUiChecks.cs#L40-L48)扩展。前者检查按钮是否可用，后者检查命令顺序。还需要从用户点击开始，断言确认前没有写入、切页后不会提交过期目标、出现异常时消息位于当前可见页面。

## 已排除的误报与保留项

- **主窗内嵌**　录制设置、自动安排、联机校准和只读协议使用窗口类作为控制器，再由 [WorkspacePanel](../src/NPEduTools.App/WorkspacePanel.cs#L14-L49) 承载。仅凭类名不能判为弹窗。首次协议确认、系统文件选择器、正式课堂投影及受保护警告单独看待。
- **单击收放**　[屏边主按钮](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L593-L608) 按常驻及紧凑状态切换，和[主窗左侧导航](../src/NPEduTools.App/MainWindow.WorkspaceSidebar.cs#L84-L91)是两套入口。保留现有单击与拖动区分。此前对主窗左栏的检查不能替代实体屏边触摸验证。
- **焦点恢复**　退出验证局部代码关闭遮罩后没有直接移焦，但[外层退出流程](../src/NPEduTools.App/MainWindow.xaml.cs#L720-L725)已在当前页且主窗活跃时恢复焦点。屏边布局页也已[隐藏原内容并聚焦返回按钮](../src/NPEduTools.App/QuickAccessWindow.Layout.cs#L128-L142)。没有单凭缺少循环导航属性认定键盘逃逸。
- **既有决定**　保留座位表独立底栏、报告固定单位切换、红底警告十种语言原文和异常恢复静默行为。此次没有提出改写这些文案或恢复提示的建议。
