# NPEduTools 界面文案审查

2026-12-19 · `codex/tools-ui-20261218` · 源码基线 `f5853c5` · 与 [界面设计审查](UI-DESIGN-REVIEW-20261219.md) 配套

**优先改会使老师做错决定的字。** 例如正在自动录课时，点「今天不再录制」也会发出停止本场的请求。「统计收尾中」有时表示部分数据无法确认，继续等也未必能补全。前者要在操作前说明影响，后者要在看报告时说明哪些数据可信。

下表保留审查时的原文和建议稿。源码链接行号以审查基线为准。共 **76** 条，P1 **11** 条、P2 **51** 条、P3 **14** 条。

| 查阅目的 | 入口 |
| --- | --- |
| 先处理可能中断课堂、影响授权或误读结果的问题 | [P1](#p1) |
| 逐页改用词、反馈和操作指引 | [P2](#p2) |
| 删除重复信息、统一风格 | [P3](#p3) |
| 改动前检查依赖和验收要求 | [实施与复核](#checks) |

## 第二轮实施记录 · 2026-12-19

本轮从 `1e63bd3` 继续。按下表合并两轮记录后，P2 的 B01–B51 和 P3 的 C01–C14 均已有对应改动。编号表示审查项，现场验收另列。agy CLI 在同一工作树独立核对了 11 处容易误导操作的表述，重点复查采样时长、停止录制、暂停互联和解除考试暂停的实际影响。

| 范围 | 本轮修改与补齐 | 首轮已处理，本轮沿用 |
| --- | --- | --- |
| 协议、主窗与快捷入口 | B03、B06、C02–C05 | B01–B02、B07–B09、C01 |
| 录课与录课记录 | B10–B13、B31、B35 | B04–B05、B14、C13 |
| 自习、座位表和报告 | B20–B21、B24、B33–B34 | B15–B19、B22–B23、C07–C08 |
| 校准、设备与口令 | B40、B42–B43、C09 | B28–B29、B36–B39、B41 |
| 学校互联、通知与课堂操作 | B30、B44–B46、C14 | B25–B27、B32、C06、C11–C12 |
| 课堂模式、考试和触摸翻页 | B47–B51、C10 | — |

### 采用的表述与条件

- 协议页标出正在阅读的文档。查阅 GPL 不计入三份协议的确认。主窗收起按钮、悬停说明及读屏名称根据屏边入口和托盘是否可用更新。失去所有找回入口时，保留主窗。
- 录课和预约保留按钮动作，等待文字放到状态区。停止请求未获确认时，只有同一场次的最新状态才能显示「仍在录制」或「已暂停」。检查保存位置、导出分享副本和从可用片段另存视频分别说明。
- 已上传座位表与本机已下载新图分别提示。宽屏显示切换目标版本，窄屏显示「切换新版」，读屏名称包含两个版本号。提醒触发次数不代表播放成功。中线与高线时长不可相加。
- 现场校准两段各 30 秒，含预热约 70 秒。严格模式保留至少 6 dB 的间隔要求。USB 与麦克风使用本机时间同期统计，不承诺硬件精确同步。口令按本班和本机区分。
- 学校收到设备状态不代表报告或照片已上传。配对码指向 NPClassworks 网页端的「课堂工具」，学校报告指向 NPEduConsole 的「学校自习」。未确认实际部署的上传详情入口，提示向学校管理员核对。
- 仅应用考试设置时说明自启动和录课影响。解除学校本次暂停不保证录课开始。插件清除本地配对前说明需重新导入，桌面端撤销配对仍是单独操作。PowerPoint 独立辅助和主程序分别给出重新打开程序、重新开启辅助的指引。
- 没有增加窗口或更改操作权限、采集规则、录课计划及协议正文。保留红底警告的十种语言原文，异常中断恢复仍保持静默。

### 验证记录

- 主应用、后台、独立 PowerPoint 辅助和相关测试项目均通过 Release 构建。80 个相关单元用例用临时运行器直接调用通过。考试桥接插件构建通过，临时 Node 22 环境下 26 个测试通过。系统 Node 24 下的后台管道测试曾超时。
- 本机独立桌面使用临时数据目录，按模式去重后 29 组 WPF 检查通过。覆盖协议标记、收起入口、停止录课、预约、录课记录、报告、座位表、声级计、互联、课堂模式及远程考试。测试副本对本地应用数据路径做了重定向。
- 两组依赖交互桌面的检查未通过。`quick-sidebar-visibility` 无法让 PowerPoint 放映成为前台窗口，`touch-status` 无法读取系统光标位置。已另测入口隐藏与恢复时标题栏的变化，尚需在交互桌面复核放映与指针操作。本轮未做 VMware、真实教室设备或校方部署验收。

## 首轮实施记录 · 2026-12-19

与 agy CLI 一起复核了 A01–A11。以下记录实际改动范围，便于继续按编号追踪。审查表中的拟稿保留作对照。

| 场景 | 涉及条目 | 已处理的内容 |
| --- | --- | --- |
| 自动录课 | A01–A02、B10–B11、B14、B31、C13 | 进行中或暂停的自动录课会先确认，明确停止本场、尝试保存和后续计划。手动录课不会因此停止。区分停止结果未知、检查保存位置和单日安排。 |
| 通知 | A03–A04、B32、C06 | 随预览等级说明遮屏范围。次要通知也会暂时收起自习展示。样例不含调课指令，关闭失败可重试。 |
| 自习与照片 | A05–A06、B15–B20、C07–C08 | 大屏直接说明拍照状态，首次设置分开说明查看权限和保留期限。区分时间进度、上次同步的作业和下次轮换才显示的新作业。 |
| 自习报告与座位表 | A07–A08、B22–B23 | 按统计完整性显示结果，选中跨午夜的分钟标明「次日」。上传结果未知时沿用原申请，替换前核对班级和版本。 |
| 点名、换机与退出 | A09–A11、B25、B43 | 区分查结果与解除限制，换机前提示旧机断开，进入限时验证前说明拍照可能性及取消限制。 |
| 进入应用和日常操作 | B01–B02、B04–B05、B07–B09、B26–B27、B49、C01、C05、C10–C12 | 修订安装、修复、ClassIsland、启动偏好、样式保存、搜索、课堂模式与考试配对提示。 |
| 校准和设备 | B28–B29、B36–B39、B41 | 区分保存和应用，明确阈值方向、采样中断、设备刷新和单次读数用途。 |

### 屏边确认的验收要点

- 在「课堂工具」内，用确认卡临时替换 PPT 辅助和工具列表，保留顶部标签。标题单行，取消与确认并排，默认聚焦「取消」。高度不足时只滚动确认区域。
- 取消或按 Esc 返回工具列表。切换标签、收起面板、失去连接或更换场次时，旧确认失效。提交期间不重复发出命令。失败留在原面板，收到已跳过的状态后清除旧错误。
- 应用与录课后台一起更新。后台在修改计划前核对确认时的自动录课场次。旧后台拒绝带场次的请求时，应用提示更新，不自动改用无场次的请求。

### 首轮遗留与现场验收

- 首轮的局部改动 B11、B31、C05、C10 等已在第二轮跨入口核对，结果见上表。
- A06 部署验收时需确认备份保留期限、首张照片上传结果和查看权限。A07 保留现有统计口径与数据缺失说明，未根据「统计未完成」推断具体缺失时段。
- 通知预览沿用现有展示方式。未新增窗口，未改动红底警告十种语言的原文，异常中断恢复仍不提示。

## 文案策略卡

根据现有流程和课堂触屏场景归纳。教师熟悉度、阅读距离及术语偏好仍需现场验证。

| 问题 | 写作选择 |
| --- | --- |
| 谁在用 | 教师在上课间隙快速操作，学生从远处看展示，管理员负责配置和排障。三类人需要看到的细节不同。 |
| 他们熟悉什么 | 用课表、上课、录课、点名、作业等日常用语。端口、协议、诊断编号放到管理详情。保留能帮助找到外部软件的产品名。 |
| 什么时候看 | 讲台触屏上不能依赖鼠标悬停。影响全班、停止采集、改动绑定或替换内容的后果，在操作前直接可见。 |
| 多久用一次 | 首次设置说明前提、权限与如何跳过。每天使用的入口只放当前任务。故障时显示上次可信结果和可执行的下一步。 |
| 语气与格式 | 先写结果，再写下一步。短标签不加句号。时间跨日标明「次日」。动态数字保留单位、范围与时钟来源。 |
| 交互约束 | 确认放在当前工作区或屏边面板内。不要为说明另开窗口。红底警告的十种语言原文全部保留，异常中断恢复继续静默。 |

### 统一词表（建议）

| 对象 | 推荐用词 | 不可合并的含义 |
| --- | --- | --- |
| 导航 | 左侧导航、屏边入口、快捷面板 | 「折叠导航」只改主窗左列。「收起面板」保留入口。「隐藏侧边栏」移除入口。「退出后台」会影响任务。 |
| 快捷启动 | 快捷启动、添加快捷项、移除快捷项 | 移除条目保留原文件。撤销须有真实可用的撤销操作。 |
| 录课 | 手动录课、自动录课、录制设置、停止并保存 | 「暂停录制」只暂停本场。「跳过下一节」「跳过今天」「关闭自动录课」范围各异。试运行不生成视频。 |
| 自习 | 手动自习、学校定时自习、采集、展示 | 预约、开始展示、收到有效采样是不同事件。收起展示不代表停止采集。 |
| 声音 | 原始电平 dBFS、估算声级 dB(A)、有效采样、提醒触发次数 | 两种单位不能互换。触发、播放成功分别表达。缺失时段不能当安静或零值。 |
| 学校互联 | 申请连接、确认连接、暂停互联、解除绑定、确认换机 | 本机保存、学校批准、现场确认、状态上报和文件上传各有独立结果。 |
| 验证 | 本机管理口令、本班管理口令、教师 U 盘 | 只在确属同一学校下发给本班的凭据时统一。学校 PIN、Windows 密码和网页配对码单独命名。 |
| 课堂工具 | ClassIsland、考试看板（ExamAware2）、课堂点名（SecRandom）、PowerPoint 触摸翻页 | 「设置已保存」「软件已启动」「已连接」「已开始放映」逐项呈现。保留上游菜单原名。 |

### 操作结果怎么写

| 已知事实 | 教师看到的示例 | 下一步 |
| --- | --- | --- |
| 提交前被拦截 | 录制设备已变更，未提交录课请求。 | 核对设备后再开始 |
| 已受理，执行仍在进行 | 已收到停止请求，正在确认采集状态。 | 等待结果，当前入口禁用重复提交 |
| 已发出，回传中断 | 暂时无法确认闪抽结果。 | 先查 SecRandom 抽取历史，不引导重抽 |
| 明确失败 | 文件未保存。请检查保存位置。 | 仅在已知可重试时提供重试 |
| 结果已核实 | 本场录课已保存 | 有可用路径时给出「打开视频」 |
| 仅有旧数据 | 显示上次同步的作业 | 有时间戳时附上时间，避免把旧数据标成今天的新结果 |

## 逐屏取舍

| 页面或流程 | 用户要做的事 | 直接保留 | 合并、移走或删除 |
| --- | --- | --- | --- |
| 安装、启动、更新 | 进入可用的应用 | 阻断原因、实际退出入口、更新后未恢复的功能 | 诊断目录和系统错误号给维护人员，普通提示不要求重新构建 |
| 协议与初始设置 | 了解授权并准备常用功能 | 三份独立确认、跳过的后果、授权范围、未配置项 | 去掉泛泛的「先完成主要操作」。协议原文不在改写范围 |
| 主页、左侧导航、设置 | 判断当前任务并找到入口 | 当前任务、下一项、操作后的去向 | 启动与连接诊断移到对应设置，主页只留异常和处理入口 |
| 屏边面板、快捷启动 | 不离开课堂完成一次操作 | 真实动作、重试风险和就地结果 | 合并空态与添加说明，拖动提示仅在需要时出现 |
| 录课中心、计划、记录 | 决定录哪一场和保存在哪里 | 当前来源、学校时间、范围、截止、原片和副本 | 规则例外放到对应规则附近，试运行单独标明，不复述整套流程 |
| 手动与定时自习、设备 | 确认开始时间和正在工作的设备 | 学校优先、时钟、锁定、麦克风、拍照和停止范围 | 一次说明收起后仍采集，将采样判定实现移出主状态 |
| 自习展示、作业、班笺 | 看本场内容或进入编辑 | 当前内容、缓存状态、轮换、读写权限和草稿结果 | 操作提示随当前布局切换。只读时去掉编辑暗示 |
| 座位表查看与上传 | 认准班级、版本和图片 | 本班名称、当前版本、是否覆盖、是否收到保存确认 | 文件规格按需展开，版本切换与上传分开命名 |
| 本机报告、分钟趋势 | 看懂有效时段和异常 | 数据完整性、单位、覆盖、空白含义、估算限制和统计用途 | 汇总与详情分层，重复警告只说一次，单位跟随读数 |
| 快速校准、声级计参考、USB 联机 | 确认输入、采样、复核与生效 | 设备、有效段、门槛、重采后果、当前是否应用 | HID、往返时间等留在诊断。不要把一次读数当同期参考 |
| 学校互联、换机、验证 | 核实归属和授权 | 学校、班级、大屏、旧机影响、口令来源、不可取消条件 | 编号、服务地址及凭据细节按需展开，紧要后果紧邻操作 |
| 通知、通知预览 | 阅读真实通知或验证样式 | 来源、有效性、预览标记、遮罩范围 | 去掉像真实调课的样例，离线列表和正文分开说明 |
| 课堂模式、远程考试、看板 | 判断切换影响和实际执行进度 | 目标模式、当前软件、自启动、录课暂停、放映、最新核实时间 | 历史记录只说明当时结果，技术回执折叠 |
| 点名、触摸翻页、插件 | 执行一次课堂动作 | 是否真实抽取、已暂停或停止、兼容鼠标的影响 | 内部异常名放进诊断，不让教师推断执行结果 |
| 关于、许可与维护 | 找版本、协议和反馈方式 | 版本、维护方、许可、隐私保护提示 | 合并功能介绍，开发进度放发布记录 |

<a id="p1"></a>

## P1 · 课堂中断、授权与结果误判

| 编号与位置 | 原文节选 | 问题 | 建议 | 要保留的事实与条件 |
| --- | --- | --- | --- | --- |
| **A01** 录课 · 当天<br>[源码](../src/NPEduTools.App/QuickAccessWindow.xaml#L416) · [2](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L269) · [3](../src/NPEduTools.App/MainWindow.Recording.cs#L105) · [4](../src/NPEduTools.Host/RecordingService.cs#L345) · [5](../src/NPEduTools.Host/RecordingService.cs#L898) | 今天不再自动录制／今天不再录制 | 只提未来，后台还会请求停止当前自动录课。手动录课不受该停止指令影响。 | 正在自动录课时，原位问「结束本场并跳过今天余下的自动录课？」按钮「返回」「结束并跳过」。没有正在进行的自动录课时「跳过今天的自动录课」。 | 按学校日期判断，恢复只作用于余下安排。屏边当前只发跳过指令，已跳过时别再给同一动作。失败结果留在操作处。 |
| **A02** 录课 · 总开关<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L265) · [2](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L323) · [3](../src/NPEduTools.Host/RecordingService.cs#L335) | 关闭自动录课 | 也会请求停止进行中的自动录课，且作用期超过今天。 | 有自动录课时「结束本场并关闭自动录课？」补充「计划保留，重新开启后才会按计划录课。」 | 与「仅结束本场」「跳过今天」并列核对。不要向手动录课用户预告停录。 |
| **A03** 通知 · 预览<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L1168) · [2](../src/NPEduTools.App/MainWindow.xaml#L1172) · [3](../src/NPEduTools.App/MainWindow.Notifications.cs#L60) · [4](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L21) · [5](../src/NPEduTools.App/SchoolNotificationWindow.Attention.cs#L105) | 预览仅在本机显示。 | 默认普通等级会在所有显示器上加遮罩，投影也会受影响。 | 普通及以上按钮「全屏预览」，旁注「仅在本机预览，会暂时遮住所有屏幕。」次要等级用「预览通知」。 | 若改为页内预览，只有真实触发全屏的入口保留该提示。选择等级时同步改变提示。 |
| **A04** 通知 · 样例<br>[源码](../src/NPEduTools.App/SchoolNotification.cs#L18) · [2](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L30) | 下节课调整至实验楼 203 | 学生从远处先看到调课指令，可能没读到预览标记。 | 标题「学校通知样式预览」，正文「这是一条示例通知，无需行动。」 | 保留等级、来源和预览标记。真实通知正文不改。 |
| **A05** 自习 · 照片<br>[源码](../src/NPEduTools.App/StudySurface.xaml#L191) · [2](../src/NPEduTools.App/StudySurface.xaml.cs#L21) · [3](../src/NPEduTools.App/StudySurface.xaml.cs#L39) | 单张取图策略已启用 · 不连续录制 | 常规状态主要通过图标提示和读屏名称提供，大屏上无法直接知道拍照范围。 | 就地短标签「已启用按规则拍照」，旁注「只拍单张照片，不连续录像」。拍摄处理中另写「正在处理照片」。 | 标明等待许可、故障和待上传张数，不把启用写成正在拍摄。对师生的告知内容另行复核。 |
| **A06** 首次设置 · 照片说明<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml#L165) · [2](../src/NPEduTools.App/OnboardingWindow.xaml#L170) | 学校照片只有 OWNER 与第二管理员可查看…备份期限待运营者确认。首次执行及照片上传需要在目标设备验收。 | 查看权限、保留期限和内部验收任务混在一起。 | 拆成「谁能查看」「照片保留多久」「备份保留多久」。验收任务移交部署清单。 | 保留单张拍摄触发条件、原角色名与原有期限信息。由隐私负责人核实角色中文名、30 天默认值、180 天上限和备份期限，确认前不作新承诺。 |
| **A07** 报告 · 完整性<br>[源码](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L38) · [2](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L67) · [3](../src/NPEduTools.App/StudyWorkspaceReport.cs#L35) · [4](../src/NPEduTools.Host/StudyReportService.cs#L228) · [5](../src/NPEduTools.Host/StudyReportService.cs#L233) | 统计收尾中 · 暂存数据／会话不完整 | 后台可能有无法确认的尾段，不能承诺等一会就能补齐。 | 统一为「本机报告 · 统计未完成」，有缺段证据时补「部分时段的数据无法确认」。完成分支用「本机报告 · 统计完成」。 | 不重复显示「统计未完成」。完整标记与覆盖率独立，采样覆盖不足仍要提示。 |
| **A08** 座位表 · 未知结果<br>[源码](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L101) · [2](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L369) · [3](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L376) · [4](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L450) | 重试确认／等待确认 | 不了解这是沿用同一次上传，容易另传一份。 | 「尚未确认学校是否已保存这张图。」按钮「重试本次上传」，旁注「沿用原申请，请勿另建上传。」 | 沿用同一命令，不称为纯查询。目标或版本变更必须重新核对，不能默许覆盖。 |
| **A09** 点名 · 结果未知<br>[源码](../src/NPEduTools.App/QuickAccessWindow.DrawReceipt.cs#L200) · [2](../src/NPEduTools.App/SecRandomWindow.xaml#L164) · [3](../src/NPEduTools.App/SecRandomWindow.xaml#L171) · [4](../src/NPEduTools.App/SecRandomWindow.xaml.cs#L268) | 核实／已核实，解除待核实状态 | 查原结果、人工解除限制、重新抽人是三个动作。 | 「查询本次结果」「已查过历史，解除限制」。确认区「解除后可再次闪抽，不会自动重抽。」 | 未核实前继续隐藏重试。保留「先查看 SecRandom 抽取历史」，不要把上次结果显示为本次。 |
| **A10** 换机 · 现场确认<br>[源码](../src/NPEduTools.App/NpepConnectionSession.cs#L139) · [2](../src/NPEduTools.App/NpepConnectionPresentation.cs#L122) · [3](../src/NPEduTools.App/NpepConnectionControl.xaml#L200) | 确认交接并启用本机 | 旧机同时停用学校连接的后果在别处，容易只读按钮。 | 归属旁写「确认后，本机接管这块大屏，旧机将断开学校连接。」按钮「确认换机」。 | 仅限换机。普通配对维持「确认连接」。保留学校、班级、大屏和权限核对，不能省略勾选。 |
| **A11** 退出 · 限时验证<br>[源码](../src/NPEduTools.App/MainWindow.WorkspaceActions.cs#L158) · [2](../src/NPEduTools.App/MainWindow.ExitVerification.cs#L45) · [3](../src/NPEduTools.App/MainWindow.ExitVerification.cs#L46) | 继续退出 | 进入限时流程后无法取消，可能拍照，口令输错一次或超时会触发大屏提醒。 | 确认前「下一步核对退出权限，学校可能按设置拍照。限时验证开始后无法取消。」按钮「继续验证」或「继续退出」。 | 按真实策略选择。仅在口令分支说明输错一次，其他分支保留超时后果。不改红底原文。 |

<a id="p2"></a>

## P2 · 操作指引、状态与数据口径

### 启动、日常操作和自习

| 编号与位置 | 原文节选 | 问题 | 建议 | 要保留的事实与条件 |
| --- | --- | --- | --- | --- |
| **B01** 安装与提权<br>[源码](../installer/NPEduTools.iss#L151) · [2](../src/NPEduTools.App/StartupElevation.cs#L59) · [3](../src/NPEduTools.App/MainWindow.xaml.cs#L158) | 停止后台并退出 | 两处指引都找不到同名托盘菜单。 | 「先结束并保存录课，再从系统托盘选择『退出后台…』。只关闭主窗口，后台仍在运行。」 | 保留停止监测及可能需要管理验证的提示。安装器与启动失败页同步更新。 |
| **B02** 启动失败<br>[源码](../src/NPEduTools.App/MainWindow.xaml.cs#L118) | 后台程序缺失，请重新构建或补齐应用目录。 | 教室用户不能重新构建。 | 「缺少后台程序。请联系管理员，用完整安装包修复。」 | 开发环境另留构建提示。不要把连接失败一并归为程序缺失。 |
| **B03** 协议页<br>[源码](../src/NPEduTools.App/AgreementsWindow.xaml#L13) · [2](../src/NPEduTools.App/AgreementsWindow.xaml#L20) · [3](../src/NPEduTools.App/AgreementsWindow.xaml#L37) | 请阅读并分别确认三份协议。 | 可切换四份文档，老师需要分清哪些要求确认。 | 「请分别确认三份协议。开源许可证可直接查阅。」当前文档显示选中标记。 | 保留原协议名称、三项独立确认、不自动启用采集和不同意退出的选项。提示由协议负责人复核。 |
| **B04** 初始设置 · 试录<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml#L117) · [2](../src/NPEduTools.App/RecordingWindow.xaml#L290) · [3](../src/NPEduTools.App/RecordingWindow.xaml.cs#L504) | 点击“保存设置” | 实际按钮叫「保存录制设置」，录制中还可能改变。 | 「选择屏幕、画质、声音和保存位置，保存录制设置后返回检查。」 | 录制中若涉及「保存下一场设置」，独立交代生效时间。保留检测不会开始录制。 |
| **B05** 初始设置 · 校时<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml.cs#L252) · [2](../src/NPEduTools.App/OnboardingWindow.xaml.cs#L337) | 请等待本体、桥接和课表检查通过… | 首次使用不清楚本体指哪款程序。 | 「请先检查 ClassIsland、时间桥接插件和课表，再核对学校日期与铃声。」 | 并列保留跳过选项。未校时不能暗示改用本机时间。 |
| **B06** 标题栏 · 收起<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L226) · [2](../src/NPEduTools.App/MainWindow.xaml#L250) · [3](../src/NPEduTools.App/MainWindow.xaml.cs#L247) · [4](../src/NPEduTools.App/MainWindow.xaml.cs#L256) | 收起到屏边／关闭窗口，保留侧边栏 | 用户隐藏入口后不一定能从屏边找回。 | 入口可用「收起到屏边」。仅托盘可用「收起到托盘」。关闭提示统一说明「后台继续运行」。 | 无找回入口维持主窗可见。按钮名、悬停、读屏、退出页指引一起改。 |
| **B07** 主窗 · 启动偏好<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml.cs#L229) · [2](../src/NPEduTools.App/MainWindow.xaml#L842) · [3](../src/NPEduTools.App/MainWindow.xaml#L851) | 登录后…仅显示侧栏 | 显示偏好容易读成已开启登录启动。 | 「随登录启动时，仅显示屏边入口」。登录启动开关单列。 | 开关仍受学校策略和 Windows 授权约束，不许只凭偏好显示已启用。 |
| **B08** 屏边 · 形态<br>[源码](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L698) · [2](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L718) · [3](../src/NPEduTools.App/QuickAccessWindow.xaml.cs#L873) | 形态未保存／已保留原形态，请重试。 | 「形态」缺少对象，容易误以为位置也丢失。 | 「侧边栏样式未保存，仍用原样式。」 | 拖动失败另写「位置未保存，已回到原位」。轻点展开与收起提示按实际状态切换。 |
| **B09** 快捷启动 · 搜索<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L675) · [2](../src/NPEduTools.App/MainWindow.xaml#L679) · [3](../src/NPEduTools.App/MainWindow.Shortcuts.cs#L91) · [4](../src/NPEduTools.App/MainWindow.Shortcuts.cs#L141) | 按名称、类型、路径或网址搜索／搜索名称、类型或路径 | 可见提示漏了网址，搜索后的排序限制容易忽略。 | 统一「搜索名称、类型、路径或网址」。筛选中显示「清除搜索后可排序」。 | 保留独立搜索标签及清除操作。未筛选时去掉通用操作旁白。 |
| **B10** 录课 · 停止结果<br>[源码](../src/NPEduTools.App/QuickAccessWindow.Recording.cs#L176) · [2](../src/NPEduTools.App/QuickAccessWindow.Recording.cs#L198) · [3](../src/NPEduTools.App/RecordingWindow.xaml.cs#L483) | 停止结果待核实 · 本场未结束 | 停止请求的结果和当前任务状态挤在一起。「本场」需要确认场次相同。 | 「暂时无法确认录课是否已停止」。若有新的同场运行证据，按实际阶段另写「本场仍在录制」或「本场已暂停」。 | 不能将指令已发送、正在保存、已保存合并。仅在确实重连时显示「正在重新连接」。 |
| **B11** 录课 · 操作范围<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.xaml#L81) · [2](../src/NPEduTools.App/RecordingWindow.xaml#L296) · [3](../src/NPEduTools.App/QuickAccessWindow.Recording.cs#L132) | 停止当前录制／停止并保存／结束本场？ | 相同目的在不同入口对保存、后续计划交代不同。 | 统一「停止并保存」。来源为自动录课时原位补「只结束本场，后续安排不变。」 | 这是操作请求，仍按实际回传显示保存结果。跨入口确认策略见界面设计审查。 |
| **B12** 录课 · 状态按钮<br>[源码](../src/NPEduTools.App/RecordingWindow.xaml.cs#L503) · [2](../src/NPEduTools.App/RecordingWindow.xaml.cs#L504) | 正在核对录制…／等待后台确认… | 按钮被状态替代，原动作消失。 | 保留「开始录制」或「保存下一场设置」，旁边显示「正在确认录制状态」。 | 等待期间禁用对应操作，读屏同样能获知处理进度。 |
| **B13** 录课 · 课前课后<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.xaml#L92) · [2](../src/NPEduTools.App/AutoRecordingWindow.xaml#L200) · [3](../src/NPEduTools.App/AutoRecordingWindow.xaml#L202) | 录制余量／只保存录制余量 | 容易理解成磁盘容量。 | 「课前与课后时长」「仅保存时长」。字段用「提前录制」「课后最多续录」。 | 保留相邻课程优先和固定时段例外，明确其他草稿尚未保存。 |
| **B14** 录课 · 单日安排<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.xaml#L156) · [2](../src/NPEduTools.App/AutoRecordingWindow.xaml#L241) | 某天手动选择“这天录制”，可以覆盖此名单。 | 与真实按钮名称不匹配。 | 「选择『当天录制这节课』可覆盖排除名单。」 | 仅覆盖选定课程，不能暗示会开启自动录课。 |
| **B15** 手动自习 · 时长<br>[源码](../src/NPEduTools.App/NoiseWindow.xaml#L86) · [2](../src/NPEduTools.App/NoiseWindow.xaml#L89) · [3](../src/NPEduTools.App/StudySurface.xaml.cs#L154) | 手动结束最长 3 小时，学校定时自习优先。 | 「手动结束最长」无法判断限制的是哪段时间。 | 「即使选择手动结束，最多也只采集 3 小时。学校定时自习优先。」 | 区分提前展示和实际采集，预约保留 Windows 时间。 |
| **B16** 手动自习 · 断线<br>[源码](../src/NPEduTools.App/NoiseWindow.xaml.cs#L120) · [2](../src/NPEduTools.App/NoiseWindow.xaml.cs#L257) · [3](../src/NPEduTools.App/NoiseWindow.xaml.cs#L261) | 尚未取得新鲜状态，暂不展示旧统计… | 多行反复解释系统行为，没先说能不能重开。 | 「连接中断，暂时无法确认监测是否仍在进行。请勿重复启动。」 | 只在连接中断时用该句。读取慢时显示「正在更新监测状态」，恢复后可核对再停止。 |
| **B17** 定时自习 · 展示<br>[源码](../src/NPEduTools.App/StudyMonitoringWindow.xaml.cs#L299) · [2](../src/NPEduTools.App/StudyMonitoringWindow.xaml.cs#L302) | 满足展示条件 · 可见性待回执确认 | 教师在意是否已经上屏。 | 「已满足展示条件，尚未确认是否已显示。」 | 考试放映优先、已收起倒计时各用自己的状态，不混入采集状态。 |
| **B18** 大屏 · 时间进度<br>[源码](../src/NPEduTools.App/StudySurface.xaml.cs#L241) · [2](../src/NPEduTools.App/StudySurface.xaml.cs#L247) | 已完成／进度暂停 | 会被当成作业完成率或自习暂停，实际是时段进度冻结。 | 「时间进度」「时间待同步」。旧值旁标「上次进度」。 | 保留没有计划结束时间时隐藏进度条的行为。 |
| **B19** 作业 · 切换<br>[源码](../src/NPEduTools.App/StudySurface.Homework.cs#L140) · [2](../src/NPEduTools.App/StudySurface.Homework.cs#L144) · [3](../src/NPEduTools.App/StudySurface.Homework.cs#L147) · [4](../src/NPEduTools.App/StudySurface.Reading.cs#L179) | 作业已更新 · 本页读完后切换 | 按轮换条件切页，无法检测是否读完。 | 「有新作业，下次轮换时更新」。离线显示「正在显示上次同步的作业」。 | 阅读模式按真实延后条件另写，不能承诺固定秒数。保留未启用、无作业和同步失败的区别。 |
| **B20** 班笺 · 只读<br>[源码](../src/NPEduTools.App/StudySurface.Banjian.cs#L19) · [2](../src/NPEduTools.App/StudySurface.Banjian.cs#L22) · [3](../src/NPEduTools.App/StudyWindow.Banjian.cs#L345) | 打开班笺 | 只读信息在补充说明，学生可能以为能编辑。 | 有编辑权限「编辑作业」，只读「查看班笺」。 | 权限失效收起时，只有确认保存才写「草稿已保存在本机」。 |
| **B21** 座位表 · 切版<br>[源码](../src/NPEduTools.App/StudySurface.Seating.cs#L63) · [2](../src/NPEduTools.App/StudySurface.Seating.cs#L142) · [3](../src/NPEduTools.App/StudySurface.Seating.cs#L178) · [4](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L443) | 查看新版／新图就绪 · 关闭后切换 | 可立即切换，也可下次打开再看。「查看」像临时预览。 | 「切换到版本 {版本号}」，窄屏「切换新版」。旁注「下次打开会显示新图」。 | 新图片下载完成后才提示可切换。上传成功只表示学校已保存。 |
| **B22** 座位表 · 覆盖<br>[源码](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L101) · [2](../src/NPEduTools.App/StudySeatingUploadWindow.xaml.cs#L274) · [3](../src/NPEduTools.App/StudySeatingUploadWindow.xaml#L87) | 确认覆盖版本… | 只读版本号容易漏看实际班级。 | 确认区「将替换{班级}的座位表（当前版本 {版本号}）」和「确认替换」。 | 首次上传仍叫「确认上传」。只用已核实班级，切换绑定必须重核。 |
| **B23** 报告 · 趋势<br>[源码](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L72) · [2](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L192) · [3](../src/NPEduTools.App/StudyReportTrend.xaml.cs#L197) | HH:mm:ss…HH:mm:ss | 横轴有跨日提示，选中分钟的文字读数缺日期关系。 | 跨界示例「23:59:30–次日 00:00:30」。整段在次日时在起点标「次日」。 | 按场次起始日判断。读屏带上时间、单位和「本分钟无有效采样」。 |
| **B24** 报告 · 统计用途<br>[源码](../src/NPEduTools.App/StudyReportWindow.xaml#L173) · [2](../src/NPEduTools.App/StudyReportWindow.xaml#L212) · [3](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L55) | 本机统计 · 上传状态以后台回执为准 · 提醒次数不代表播放成功 · 不用于班级评分或排名 | 四种含义塞在页脚，关键限定离数字太远。 | 次数旁「提醒触发次数」「触发不代表已播放」。标题旁「本机报告，上传结果请另行核对」。页脚保留「不用于班级评分或排名」。 | 未取得采样不写安静。无上传状态来源时不写「未上传」或「已上传」。 |

### 跨页指引与关键操作

| 编号与位置 | 原文节选 | 问题 | 建议 | 要保留的事实与条件 |
| --- | --- | --- | --- | --- |
| **B25** 初始设置 · 点名<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml#L103) · [2](../src/NPEduTools.App/OnboardingWindow.xaml#L104) · [3](../src/NPEduTools.App/OnboardingWindow.Preparation.cs#L91) · [4](../src/NPEduTools.App/SecRandomWindow.xaml#L90) · [5](../src/NPEduTools.App/QuickAccessWindow.DrawReceipt.cs#L182) | 从 URL 登记查找／侧栏“抽” | 两个名称均与当前控件不一致，且涉及真实抽取。 | 「选择『查找已登记的程序』，或浏览选择 SecRandomLauncher.exe 或 SecRandom.Desktop.exe 后保存。」另写「屏边『闪抽』会实际抽取并记入历史。」 | 保留准备阶段不试抽、结果不明先查历史。查找来源可放进技术说明。 |
| **B26** 初始设置 · 偏好<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml#L93) · [2](../src/NPEduTools.App/OnboardingWindow.xaml#L97) · [3](../src/NPEduTools.App/MainWindow.Onboarding.cs#L58) · [4](../src/NPEduTools.App/MainWindow.xaml#L157) · [5](../src/NPEduTools.App/MainWindow.xaml#L786) | 打开使用偏好／在概览或侧边栏点击“开启辅助” | 引导内的步骤名和主窗目的地不同。 | 「打开常规设置」。说明「在『设备与连接』的『常规』中设置」。触摸翻页指向「主页」或「屏边快捷面板」。 | 引导步骤名「使用偏好」可保留。登录 Windows 与开机不能混称。 |
| **B27** 课堂模式 · 前置条件<br>[源码](../src/NPEduTools.App/ClassroomActionAccess.cs#L61) · [2](../src/NPEduTools.App/ClassroomActionAccess.cs#L64) · [3](../src/NPEduTools.App/MainWindow.xaml#L304) · [4](../src/NPEduTools.App/StudyMonitoringWindow.xaml#L92) · [5](../src/NPEduTools.App/SoundMeterWindow.xaml#L59) | 请先到“自习监测”按本场停止权限办理／自习 → 联机校准 | 前者是功能称呼，后者跳过了中间页。 | 「请到『自习』的『学校定时自习』查看能否停止本场。」口令分支「在未进行定时监测时，打开『学校定时自习』，进入『联机校准』设置管理口令。」 | 仅在允许现场停止时提示路径。联机校准确有口令入口，无须另建页面。更名后同步改路径。 |
| **B28** 校准 · 负数方向<br>[源码](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L247) · [2](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L253) · [3](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L269) · [4](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L270) | 第二阈值 · 视觉提醒／第一阈值 · 纪律提醒 | 左二右一，信号强弱解释只写在悬停提示里。 | 主标签「视觉提醒阈值」「纪律提醒阈值」。输入旁常驻「dBFS 越接近 0，信号越强。纪律阈值至少高 1 dB。」 | 保持字段与实际上下限对应。保留「仅保存本机 dBFS，不生成 dB(A)」。读屏名称同步说明。 |
| **B29** 设备 · 断线<br>[源码](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L156) | 旧列表不能用于保存。 | 实现细节代替了恢复条件。 | 「暂时无法读取设备状态。请检查后台连接，刷新后再保存。」 | 保留当前选择不等于已保存。列表恢复前不能提交。 |
| **B30** 学校管理 · 去向<br>[源码](../src/NPEduTools.App/NoiseWindow.xaml#L157) · [2](../src/NPEduTools.App/MainWindow.xaml#L341) · [3](../src/NPEduTools.App/NpepConnectionControl.xaml#L414) · [4](../src/NPEduTools.App/NpepConnectionPresentation.cs#L170) | NPClassworks 后台／NPEduConsole／Console | 管理者和班级用户可能去错入口。 | 班级配对码「NPClassworks 网页端 · 课堂工具」。学校报告「学校管理后台（NPEduConsole）· 学校自习」。 | 上传结果入口须按实际部署核实。未核实前不把两个系统的页面名互相替换。 |
| **B31** 录课记录 · 文件<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.xaml#L439) · [2](../src/NPEduTools.App/AutoRecordingWindow.xaml#L443) · [3](../src/NPEduTools.App/AutoRecordingWindow.xaml#L446) | 重新核对 | 要核对什么、是否会重录，主要写在悬停说明。 | 「检查保存位置」。分享操作旁标「另存副本，原片保留，最大 500 MB」。 | 检查位置不重录，另存不代表已发送给别人。与「恢复片段」分开。 |
| **B32** 通知 · 关闭失败<br>[源码](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L219) · [2](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L223) · [3](../src/NPEduTools.App/SchoolNotificationWindow.xaml.cs#L225) | 暂时无法保存关闭回执。请重试关闭。 | 回执像给学校答复，重试说明与按钮重复。 | 「未能保存关闭记录，通知仍在显示。」保留「重试关闭」。 | 不能暗示已读、已成功上报或已关闭。 |
| **B33** 手动自习 · 等待<br>[源码](../src/NPEduTools.App/NoiseWindow.xaml.cs#L165) · [2](../src/NPEduTools.App/NoiseWindow.xaml.cs#L167) · [3](../src/NPEduTools.App/NoiseWindow.xaml.cs#L172) | 正在保存预约…／正在取消预约… | 操作名称被进度取代，保存预约容易当成已开始。 | 保留「保存预约」「取消预约」，进度另写「正在提交预约」或「正在取消预约」。 | 保留禁用及防重复提交。回传前不说已预约或已取消。 |
| **B34** 报告 · 高线与中线<br>[源码](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L130) · [2](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L131) · [3](../src/NPEduTools.Host/StudyReportService.cs#L229) | 高线以上时长／中线以上包含高线以上 | 老师可能相加得到错误的总超限时长。 | 保留指标，旁注「中线以上时长已包含高线以上时长，请勿相加。」 | 用采样当时的阈值。无判定时显示「无有效判定数据」，不能写零。 |
| **B35** 录课 · 片段恢复<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L122) · [2](../src/NPEduTools.App/AutoRecordingWindow.Execution.cs#L147) | 确认恢复 | 未区分另存视频和修复原文件。 | 「另存恢复视频」。确认区保留「只使用可读取的片段，视频可能不完整。」 | 结果保留跳过段数和路径。此处是手动恢复视频，不涉及自习异常恢复。 |

### 设备、互联和课堂工具

| 编号与位置 | 原文节选 | 问题 | 建议 | 要保留的事实与条件 |
| --- | --- | --- | --- | --- |
| **B36** 校准 · 应用状态<br>[源码](../src/NPEduTools.App/NoiseCalibrationWindow.xaml.cs#L190) · [2](../src/NPEduTools.App/NoiseCalibrationPresentation.cs#L41) | 已快速校准 · 结果已保存…暂不应用 | 标题先报成功，下文又说未应用。 | 「校准结果已保存，尚未应用」。原因放在下一行。 | 区分明确失效、尚待输入匹配和已生效，不承诺下一次一定恢复。 |
| **B37** 校准 · 阈值<br>[源码](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L247) · [2](../src/NPEduTools.App/NoiseCalibrationWindow.xaml#L253) · [3](../src/NPEduTools.App/NoiseCalibrationWindow.xaml.cs#L380) | 请输入 -120 至 0 的有限值… | 主要按提醒类型识别，错误却用序号和程序术语。 | 「请输入 −120 至 0 dBFS 的数值。纪律提醒阈值须比视觉提醒阈值至少高 1 dB。」 | 保留范围和方向。第一、第二阈值若是管理端固定术语，可作为次标签。 |
| **B38** 校准 · 采样中断<br>[源码](../src/NPEduTools.App/NoiseCalibrationWindow.xaml.cs#L247) · [2](../src/NPEduTools.App/NoiseReferenceWindow.xaml.cs#L315) | 采样状态待确认，请刷新核对；未宣称后台采样已停止。 | 「未宣称」是给审查者的解释。 | 「暂时无法确认采样是否停止。请刷新状态。」 | 两种校准复用同一表达，保留重连后不重复采样的保障。 |
| **B39** 联机校准 · 单次读数<br>[源码](../src/NPEduTools.App/SoundMeterWindow.xaml#L82) · [2](../src/NPEduTools.App/SoundMeterWindow.xaml.cs#L86) · [3](../src/NPEduTools.App/SoundMeterWindow.xaml.cs#L151) | 读数已过期，请显式重新读取。 | 没说这是诊断值，容易当成自动失效的校准值。 | 「本次诊断读数已隐藏。需要时可重新读取。」 | 三秒撤下仅影响显示。保留「诊断读数不用于校准」。 |
| **B40** 联机校准 · 现场采样<br>[源码](../src/NPEduTools.App/NoiseReferenceWindow.xaml.cs#L82) · [2](../src/NPEduTools.App/NoiseReferenceWindow.xaml.cs#L252) · [3](../src/NPEduTools.App/NoiseReferenceWindow.UsbWorkspace.cs#L109) | 与麦克风在同一 Host 时钟下同期统计 | 操作前更需要耗时和摆放要求。 | 「声级计和麦克风同步采样。两段各 30 秒，含预热约 70 秒。请保持设备位置和设置不变。」 | 只用于现场模式。严格模式另保留两段读数至少相差 6 dB、复核差及不通过条件。 |
| **B41** 设备 · 选择<br>[源码](../src/NPEduTools.App/StudyDevicePicker.xaml#L152) · [2](../src/NPEduTools.App/StudyDevicePicker.xaml.cs#L314) | 仅枚举与保存固定设备…拔掉后不自动改用他机 | 「他机」像另一台电脑。 | 「这里只保存设备选择，不会启动采集或打开摄像头。设备断开后不会自动换用其他设备。」 | 保留照片触发范围和学校锁定说明，不把已保存等同可用。 |
| **B42** 管理口令 · 来源<br>[源码](../src/NPEduTools.App/CalibrationAccess.cs#L13) · [2](../src/NPEduTools.App/CalibrationAccess.cs#L18) · [3](../src/NPEduTools.App/WorkspaceVerification.xaml#L58) · [4](../src/NPEduTools.App/NoiseManagementDialog.cs#L74) | 学校管理口令／本班管理口令／Host 只保存加盐摘要 | 凭据来源混在技术说明里，易输错口令。 | 「本班管理口令」下写「由学校为本班设置，原本机口令已停用。」本机分支写「本机管理口令」。 | 确认同一凭据后统一。首次保留与学校 PIN、Windows 密码的区别，存储说明放详情。 |
| **B43** 管理口令 · 限制<br>[源码](../src/NPEduTools.App/CalibrationAccess.cs#L28) · [2](../src/NPEduTools.App/WorkspaceVerification.xaml.cs#L144) · [3](../src/NPEduTools.App/WorkspaceManagement.xaml.cs#L163) | 正确口令也不能跳过限流／8 至 128 位 | 「限流」是技术词，「位」易让人以为只接受数字。 | 「尝试次数过多，请等 1 分钟再试。」校验规则统一为「8–128 个字符，不含控制字符」。 | 一分钟仅用于已有这项限制的分支，不改变验证规则或对其他入口承诺时限。 |
| **B44** 互联 · 暂停<br>[源码](../src/NPEduTools.App/StudyConnectionPresentation.cs#L23) · [2](../src/NPEduTools.App/NpepConnectionPresentation.cs#L103) · [3](../src/NPEduTools.App/NpepConnectionControl.xaml#L449) · [4](../src/NPEduTools.App/NpepConnectionSession.cs#L360) | 互联被主动暂停…／更换服务提供商需要先解除当前绑定… | 暂停、恢复、换服务的后果挤在一起。 | 「互联已暂停，仍保留配对。需要时可手动恢复。」按钮「恢复互联」。 | 解绑另列停止通知、远程操作、上报和删除本机凭据的影响，远端撤销结果独立呈现。 |
| **B45** 互联 · 离线<br>[源码](../src/NPEduTools.App/NpepConnectionPresentation.cs#L58) · [2](../src/NPEduTools.App/NpepConnectionPresentation.cs#L109) · [3](../src/NPEduTools.App/NpepConnectionPresentation.cs#L135) · [4](../src/NPEduTools.App/StudyConnectionPresentation.cs#L38) | 等待学校新回执／学校互联正常 | 设备状态的上报结果易被理解为所有数据都已上传。 | 「等待学校确认设备状态」或「学校已收到设备状态」。自动重试时写「正在重连，无需重新配对」。 | 按真实连接状态选择。已停止、被停用、主动暂停不写自动重连。自习报告与照片单独核实。 |
| **B46** 互联 · 解绑<br>[源码](../src/NPEduTools.App/NpepConnectionPresentation.cs#L169) · [2](../src/NPEduTools.App/NpepConnectionControl.Management.cs#L32) | 本机已解绑，但尚未确认学校端撤销。 | 结论准确，下一步应当跟结果直接展示。 | 「本机已解绑。请学校管理员核实原设备登记是否已撤销。」 | 不将本机清除写成学校已撤销。不要重复展示长版技术原因。 |
| **B47** 课堂模式 · 仅应用<br>[源码](../src/NPEduTools.App/ClassroomModeWindow.Presentation.cs#L76) · [2](../src/NPEduTools.App/ClassroomModeWindow.Review.cs#L48) · [3](../src/NPEduTools.App/ClassroomModeWindow.Review.cs#L51) · [4](../src/NPEduTools.App/ClassroomModeWindow.xaml#L195) | 只更新设置，当前软件不会自动退出。核实登记时可能打开考试看板。 | 「只」让人低估影响，进入考试设置还涉及自动录课。 | 考试分支「将修改登录自启动并暂停自动录课，原计划保留。不会自动退出当前软件，检查时可能打开考试看板。」 | 实际启停软件列表随目标模式展示。即时切换前保留保存工作、关闭编辑器和结束放映的要求。 |
| **B48** 远程考试 · 解除暂停<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L812) · [2](../src/NPEduTools.App/MainWindow.RemoteExam.cs#L78) · [3](../src/NPEduTools.App/RemoteExamPresentation.cs#L80) | 解除本次远程录课暂停 | 可能读成开始录制或退出考试。 | 「解除本次自动录课暂停」。紧邻显示「仅解除学校本次暂停。是否录课仍取决于开关、计划和课堂模式。」 | 保留先返回日常、检查当前状态的前提，不承诺切换软件或启动录课。 |
| **B49** 考试看板 · 配对<br>[源码](../src/NPEduTools.App/ExamAwareWindow.Connection.cs#L47) · [2](../src/NPEduTools.App/ExamAwareWindow.Connection.cs#L12) · [3](../src/NPEduTools.App/ExamAwareWindow.xaml#L184) | 待在本体导入 | 目标不明，导出后不等于配对成功。 | 「等待在 ExamAware2 导入」。操作说明「在 ExamAware2 主页选择『连接 NPEduTools』，导入配对文件。」 | 仅在还需导入时显示，导入、认证、取得放映权限分别核对。 |
| **B50** 考试看板 · 插件<br>[源码](../plugins/npedutools-examaware-bridge/src/renderer.ts#L24) · [2](../plugins/npedutools-examaware-bridge/src/renderer.ts#L25) · [3](../src/NPEduTools.App/ExamAwareWindow.xaml#L223) | 断开 NPEduTools | 实际会清空插件保存的配对信息，不只是临时断线。 | 「清除本插件的配对信息」。清除前就地说明「重新连接需要再次导入配对文件」。 | 不要承诺另一端也已撤销。与桌面端的「撤销当前配对」区分开。 |
| **B51** PowerPoint 辅助<br>[源码](../src/NPEduTools.PowerPoint.Assist/MainWindow.xaml.cs#L38) · [2](../src/NPEduTools.App/MainWindow.xaml#L927) | 辅助已停止：{error.GetType().Name} | 异常类名无法指导恢复，独立辅助界面和主窗应分开处理。 | 独立辅助异常停止时「触摸翻页已停止。请重新打开辅助程序。」技术异常留给诊断。 | 保留兼容模式也响应鼠标的提示。暂停可继续，退出后仅重开才可使用。 |

<a id="p3"></a>

## P3 · 简化与一致性

| 编号与位置 | 原文节选 | 问题 | 建议 | 要保留的事实与条件 |
| --- | --- | --- | --- | --- |
| **C01** 首次引导 · 通用提示<br>[源码](../src/NPEduTools.App/OnboardingWindow.xaml.cs#L180) | 先完成本页的主要操作，其他说明可按需查看。 | 各页都能说，没提供当前操作。 | 删除。 | 需要前置条件的步骤，直接点名缺少哪项配置。 |
| **C02** 关于 · 版本<br>[源码](../src/NPEduTools.App/AboutPage.xaml.cs#L21) · [2](../src/NPEduTools.App/AboutPage.xaml#L98) | 本地源码与安装包可能处于不同进度 | 开发者进度说明干扰查版本。 | 只展示「当前版本 {版本号}」，保留「复制版本信息」「版本与下载」。 | 保留授权、作者署名和不要公开配对码等信息。 |
| **C03** 关于 · 功能介绍<br>[源码](../src/NPEduTools.App/AboutPage.xaml#L29) · [2](../src/NPEduTools.App/AboutPage.xaml#L47) · [3](../src/NPEduTools.App/AboutPage.xaml#L61) | 从真实校园场景出发，把想法做成能长期使用的工具。 | 概述后又展开功能和理念，挤占反馈入口。 | 保留一句定位，删除重复功能清单和泛化说明。 | 已确定的品牌标语及许可声明不动。 |
| **C04** 导航 · 屏边称呼<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L215) · [2](../src/NPEduTools.App/MainWindow.xaml#L851) · [3](../src/NPEduTools.App/MainWindow.SidebarVisibility.cs#L32) · [4](../src/NPEduTools.App/QuickAccessWindow.xaml#L295) | 贴边入口／侧边栏／屏边入口 | 与主窗内的导航混淆。 | 主窗「折叠左侧导航」，桌面「隐藏屏边入口」，展开后「收起快捷面板」。 | 区分收起和隐藏，保留重新显示的路径。 |
| **C05** 快捷启动 · 空态<br>[源码](../src/NPEduTools.App/MainWindow.Shortcuts.cs#L100) · [2](../src/NPEduTools.App/MainWindow.Shortcuts.cs#L102) · [3](../src/NPEduTools.App/MainWindow.xaml#L685) | 添加第一个快捷项／点「添加快捷」，把常用软件、课件或网址放在这里。 | 按钮、标题和正文重复。 | 保留「添加快捷项」。若需要说明，只写「应用、文件或网址」。 | 无搜索结果、配置损坏要保留不同的恢复动作。 |
| **C06** 通知 · 核对<br>[源码](../src/NPEduTools.App/MainWindow.NotificationReader.cs#L98) · [2](../src/NPEduTools.App/MainWindow.NotificationReader.cs#L122) · [3](../src/NPEduTools.App/MainWindow.NotificationInboxPresentation.cs#L37) | 正在在线核对通知…／正在重新读取首页… | 叠词，且「首页」容易误解为主窗口主页。 | 「正在核对通知…」「正在加载通知第一页…」 | 无法核对时仍说明正文已隐藏、如何返回列表。 |
| **C07** 自习 · 采样<br>[源码](../src/NPEduTools.App/StudyMonitoringWindow.xaml.cs#L291) · [2](../src/NPEduTools.App/StudyMonitoringWindow.xaml.cs#L301) · [3](../src/NPEduTools.App/MainWindow.StudyWorkspace.cs#L50) | 正在采集 · 已收到新鲜采样 | 重复解释判定算法。 | 「正在采集」。 | 仅对时钟、场次、执行状态和采样均确认的原分支做减法。尚无有效采样保留等待提示。 |
| **C08** 自习 · 备用展示<br>[源码](../src/NPEduTools.App/ScheduledNoiseWindow.xaml#L4) · [2](../src/NPEduTools.App/ScheduledNoiseWindow.xaml#L41) | NPEduTools 原生备用展示 | 将实现方式投给了全班。 | 「定时自习监测」。下方「收起后监测继续。声音只上传统计，不保存或上传原音频。」 | 范围仅限声音，不覆盖学校照片策略。 |
| **C09** 声级计 · 入口<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L346) · [2](../src/NPEduTools.App/StudyMonitoringWindow.xaml#L94) · [3](../src/NPEduTools.App/NoiseReferenceWindow.xaml#L5) · [4](../src/NPEduTools.App/SoundMeterWindow.xaml#L35) | 联机校准 (Beta) →／外部声级计参考 | 联机容易被误解为连接学校网络。 | 「快速校准」「手动输入声级计读数」「USB 声级计校准（Beta）」。 | 保留设备型号 DLY-2202 和试用标识。窄屏标签、返回项和错误指引一起复核。 |
| **C10** 考试 · 技术词<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L830) · [2](../src/NPEduTools.App/MainWindow.RemoteExam.cs#L44) · [3](../src/NPEduTools.App/RemoteExamHistoryView.xaml#L5) | 正在读取 N3 通道状态…／历史回执 | 内部编号和回执用词在操作前出现。 | 「正在检查远程考试权限…」「历史操作结果」。 | 保留当时记录不代表现在状态的说明。N3 和请求编号只放技术详情。 |
| **C11** 设置 · 程序位置<br>[源码](../src/NPEduTools.App/MainWindow.xaml#L989) · [2](../src/NPEduTools.App/MainWindow.BridgeInspection.cs#L159) | 程序路径（选择可执行文件后，点击保存） | 字段标题重复控件动作，和分组标题用词不同。 | 「ClassIsland 程序位置」。 | 保留对未保存输入、文件不存在、已保存但未连接的分别提示。 |
| **C12** 课堂模式 · 验证<br>[源码](../src/NPEduTools.App/ClassroomActionAccess.cs#L45) · [2](../src/NPEduTools.App/ClassroomActionAccess.cs#L49) | 学校允许现场办理，无需验证。 | 「现场办理」像办手续。 | 「学校允许在本机直接操作。」 | 有验证要求时明确口令和教师 U 盘是任选还是同时需要。 |
| **C13** 自动录课 · 试运行<br>[源码](../src/NPEduTools.App/AutoRecordingWindow.xaml#L264) · [2](../src/NPEduTools.App/AutoRecordingWindow.xaml#L265) · [3](../src/NPEduTools.App/AutoRecordingWindow.xaml.cs#L223) | 用于检查计划到点后会怎样执行。 | 与试运行标题重复。 | 「按 ClassIsland 当前时间模拟，不会加速，不生成视频。这里的操作不影响实际录课。」 | 保留实际录课总开关位置与试运行的明确区分。 |
| **C14** 学校互联 · 服务<br>[源码](../src/NPEduTools.App/NpepConnectionControl.xaml#L449) · [2](../src/NPEduTools.App/NpepConnectionSession.cs#L103) | 更换服务提供商 | 容易理解成更换网络运营商。 | 「更换学校服务」。 | 已绑定提示先解绑，申请中提示先取消申请。仍需确认新地址。 |

<a id="checks"></a>

## 实施与复核

### 先排除会随改字失效的逻辑

1. **自习报告按中文关键词显示警告。** [报告窗口](../src/NPEduTools.App/StudyReportWindow.xaml.cs#L65)会查找「参考已失效」「采集覆盖不足」，[报告生成端](../src/NPEduTools.Host/StudyReportService.cs#L221)在说明文字里提供这些词。先让结构化状态决定警告，保留旧数据兼容路径，再改文案。至少覆盖参考失效、覆盖不足、两项同时存在和均不存在。
2. **试运行在界面层替换整句。** [试运行记录和状态](../src/NPEduTools.App/AutoRecordingWindow.xaml.cs#L219)依赖「预演」等旧措辞。若只改上游，可能重新出现「下方自动录制开关」和「新鲜日程」。建议用状态值生成文案，并覆盖已启动、停止、无课表和今天跳过。
3. **侧边栏文本有自动化依赖。** [导航检查](../tests/NPEduTools.Onboarding.UiTests/WorkspaceSidebarUiChecks.cs#L48)明确查找「收起到屏边」。按实际去向分别断言，保留控件标识。动态按钮、读屏名称、提示和快捷键说明要一起检查。
4. **别批量替换品牌与系统名。** [班笺窗口识别](../src/NPEduTools.App/StudyWindow.Banjian.cs#L548)会检查标题前缀。操作按钮可写「查看班笺」，窗口识别、外部菜单名、协议标题以及学校下发内容都应维持原义。

### 分批验收清单

| 顺序 | 操作场景 | 验收条件 |
| --- | --- | --- |
| 1 · 影响课堂的动作 | 手动录课、自动录课、空闲下分别结束本场、跳过今天、关总开关，再模拟请求超时 | 点前能说出本场和后续安排受何影响。结果未知不显示成功，不自动重复操作，反馈留在原入口 |
| 1 · 大屏与授权 | 普通与次要通知分别预览，换机和限时退出走到确认前 | 仅凭触屏能看到所有屏幕受影响的条件、旧机去向、倒计时和拍照后果。红底十种语言逐字不变，异常恢复无新提示 |
| 1 · 上报与保存 | 座位表断线再确认、闪抽丢失响应、校准保存后失联 | 确认同一次上传、查询原抽取结果、重新核对设置三者明确区分。没有「再抽一次」式误导 |
| 2 · 首次使用 | 从安装器、初始设置进入程序位置、点名、录课、常规设置 | 按提示逐字能找到按钮，退出、收起和最小化不混用。隐藏屏边入口后能找到恢复路径 |
| 2 · 自习与统计 | 预约、提前展示、无采样、跨午夜、参考失效、报告缺段、上报未确认 | 采集和展示各自准确。区分单位、无数据和零值。时间关系可读，不把本机完成写成学校已收到 |
| 2 · 校准与考试 | 负数阈值、只读一次、USB 两段、口令或 U 盘、仅更新设置及即时切换 | 看得懂阈值方向、采样和生效条件。能判断切换是否要退出其他软件、是否调整自启动 |
| 3 · 空间与可达性 | 在 1280 × 720、缩放显示、紧凑面板及高对比度下，用触屏、键盘和读屏复读 | 关键后果无需悬停，长班名和版本号不挤掉动作。读屏能区分最新、缓存、等待和错误 |

### 待核实的用词与边界

- **隐私与权限。** 核实 OWNER 的正式中文角色名、第二管理员的可见范围、照片与备份的各自保留期。审查仅涉及呈现方式，协议、权限和实际数据策略均未变更。
- **学校端入口。** 用实际部署核实报告、上传结果和设备撤销分别由哪个角色、在哪个系统查看。未经核实，不在教师端编造菜单路径。
- **现场试读。** 请教师分别解释「收起」「停止本场」「跳过今天」「关闭自动录课」，再用只读班笺、设备断开和次日读数检查理解。词表与候选句尚未经过现场试读。

## 范围与方法

- Codex 与 NPEP 项目中的 agy CLI 使用 [ux-writer 2.3](https://github.com/BadbotAI/BadGoods/tree/main/skills/ux-writer)。agy 独立给出 21 条意见，涉及初始设置、课堂工具、校准、权限及术语。合并重复意见后按实际源码校正，未照搬其行号、严重度或未确认的角色译名。
- 静态盘点 Git 跟踪的主应用 **42 个 XAML、148 个 C# 文件**。按含汉字的源码行初筛，分别为 1,224 行和 2,151 行，含注释、模板、异常、辅助功能文本及动态覆盖前的默认值。另查 PowerPoint 辅助的 2 个 XAML、2 个 C# 文件、安装脚本及两个桥接插件的源码。按风险追到后台停止录课、报告生成等路径。
- 主应用中「待核实／待确认／待核对」合计命中 148 行、48 个文件，「回执」命中 50 行、19 个文件。按每行匹配任一个词计一次，不跨组去重。它们用于定位密集区域，不能当作缺陷数。表中摘录可省略上下文，花括号表示运行时内容。建议按问题合并，同一条可能关联多个入口。
- 原始审查仅阅读源码。后续修改与验证记录见文首。未逐一验证所有动态分支、外部系统自己的页面、校方下发正文、录音文件、命令行及诊断日志。现场验收仍需按上面的清单逐项核实。
