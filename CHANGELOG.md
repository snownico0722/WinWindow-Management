# 更新日志 (Changelog)

本文记录 WinWindow Management 的正式发行版、尚未发布的主线改动，以及内置 Smart 桌面整理引擎、摆放学习模型和个人规则格式的演进。应用发行版本、Smart 引擎版本、摆放学习版本和规则格式版本各自独立，不应混为一谈。

按实际合入和发行标签归类；已退役的功能只作为历史记录。历史 v0.1.0 与 v0.1.1 的标签目前不可用，根据当时的发布提交、README 和 PR 重建；日期以仓库记录为准（UTC）。未合并的实验、单纯测试结果及未验证的性能收益不计为已发布功能。

## Unreleased

[与最新正式版比较](https://github.com/snownico0722/WinWindow-Management/compare/v3.6.0...main)

## v3.6.0 · 2027-01-01

[正式发行说明](https://github.com/snownico0722/WinWindow-Management/releases/tag/v3.6.0) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.5.0...v3.6.0)

- 将设置重新分为七页，默认 600×500 DIP、最小 600×380 DIP；已有较窄设置自动调整，悬浮胶囊不变。按选项依赖和学习/执行、记录/文件/清理分组。
- 窗口快捷工具栏默认开启，可在设置中全局关闭。右键提供关闭当前浮条、永久关闭、移出管理；单窗临时关闭可从管理列表右键恢复。修复置顶且非激活的浮条遗漏 WPF 右键事件时的原生菜单入口。
- 移除批量还原已管理窗口的全局快捷键，原菜单操作保留；新增撤销上次整理的快捷键，默认未绑定，不继承旧还原键。
- 保留原有窗口管理、自动整理权限、Smart v3.17 与学习引擎、个性化及规则授权逻辑。

## v3.5.0 · 2027-01-01

[历史发行说明](docs/releases/v3.5.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.4.0...v3.5.0)

- 简化主界面、设置、操作反馈及习惯学习的中英文名称和说明，不改变整理引擎及执行权限。
- 「记录与导出」分别清空软件记录与个性化，保留另一类数据、明确导入的规则及应用设置。
- 「窗口切换习惯」分开学习设置和规则执行。支持导出已导入及可靠的本机规则；文件不携带执行授权，重新导入新规则仍需逐条启用。

## v3.4.0 · 2027-01-01

[历史发行说明](docs/releases/v3.4.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.3.0...v3.4.0)

### Smart v3.17

- 系统填满高度后，点击和横移不再恢复尺寸。明确下拖时只恢复高度，保留当前宽度与位置，并短暂防止再次自动填满。连续调整分别记住各轴起点，手动接管的轴立即失效。异步改高被应用拒绝时不会误报已恢复或丢掉下次下拖许可；允许全高落位的像素级偏差。

- 主窗和辅助窗合计最多四扇优先分配阅读空间。保留更多后台窗的遮挡关系和找回入口。三至四窗接近平局时复核常用搭档切回后的阅读区。
- 移除「尺寸与间距」及其本机配置入口。原尺寸横移、局部出屏、内部重叠和缩放按实际内容收益比较。修正碎片可见区与固定中间窗两侧的宽度分配。单块正文按实际可见宽高评估阅读需求，避免较矮的连续可见区因固定高度阈值被判为不可读。
- 开窗和切窗各自区分单窗、双窗和三至四窗。支持联合分宽、搭档横移后的局部纠正。摆放习惯页显示本次学习和跳过原因。
- 按实际交接学习共同使用、切回、退出和等待时间。临时工具重开后能复用让位经验，恢复的位置只取本轮原位，保护在场的其他窗口。自动启用范围收窄至可靠的新最小化规则。
- 区分完整现场与旧录制的重建假设。回放对照补齐实例映射、分触发统计及完整后续观察的指标。

## v3.3.0 · 2026-12-29

[历史发行说明](docs/releases/v3.3.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.2.0...v3.3.0)

### Smart v3.16

- 手动拉边或连续调整窗口时保留松手结果。拖开两扇窗后，旧的叠放习惯和尺寸偏好不能把刚腾出的空间占回去。仍可联动调整已确认的分栏中缝。
- 两扇正在一起使用的窗口互相遮挡时，优先利用外侧空位横向挪开。能只动一扇就保留另一扇的位置，空位不足时也允许只减少部分遮挡。
- 横向拥挤时可以让后台窗部分出屏，比较两种前后顺序下的正文、入口和可见面积。边缘保护优先，保持可用的落点不会仅因出屏立即被拉回。
- 位置和尺寸偏好分开参与判断。改宽高时计入手动恢复的代价，继续支持有实际需求的分宽。取消总宽目标和铺满奖励。
- 已决定横移的单窗可在接近贴边时停在屏内几像素处，不为此预留宽度或额外整理。
- 启用自动整理后在后台预热求解引擎与摆放历史，拖动期间提前计算最近两个落点，松手时核对实际窗口。组内相同布局复用试算分数，保持原位或仅需平移时跳过整桌分区。
- 输入批次和学习档案在后台写入。分析报告可分开查看事件投递、消息处理、调度与实际提交延迟。[#63](https://github.com/snownico0722/WinWindow-Management/pull/63)

## v3.2.0 · 2026-12-27

[历史发行说明](docs/releases/v3.2.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.1.0...v3.2.0)

本版包含 Smart v3.13 至 v3.15 和个人规则格式 v9。旧版个人规则仍可读取。

### 自动整理与摆放习惯

- **减少额外移动**。普通切窗时，整理会比较单窗与多窗方案，并计算实际受影响的窗口数。需要并读时仍可调整两扇窗的宽度。鼠标输入改由独立线程接收，减少整理计算对输入处理的影响。
- **保留已经可用的布局**。系统区分开窗、离开、恢复和焦点切换。确认从最小化恢复时只允许调整恢复窗。关闭一扇窗后，余下窗口的位置和可读性仍符合之前核实的结果时，尽量保持原位。
- **本机学习**。开启后，系统从已核实的手动纠正中分别学习开窗和切窗的介入程度、位移与缩放幅度。不同窗口组合也可根据编辑、阅读和播放等实际用途沿用左右关系与叠放深度。当前手势和最近的回拖优先。这些新增建议仅在本次运行生效，无需开启诊断录制。
- **个人规则与分析**。如需跨次使用，可通过随录制提供的工具回放验证再导入。分析报告按会话列出完整回拖、可行补摆、额外移动、重复重排和回执耗时等指标。[#62](https://github.com/snownico0722/WinWindow-Management/pull/62)

### 智能桌面整理与交互

- **双窗横向铺开与主动分宽**：有并读依据的两扇工作窗会比较横向铺开、主动分宽及有限边缘重叠。两窗总宽通常以工作区宽度的 100%–130% 为比较范围，并允许原生最小尺寸等约束下更宽的叠放；重叠部分只计一次实际覆盖。已有可读双栏且同侧窗口只是轮用时，保留原尺寸和位置。旧窗口隔久切回，只有真实创建或显示事件等证据才按新开窗处理。[#59](https://github.com/snownico0722/WinWindow-Management/pull/59)
- **自适应整理时机**：根据续接风险决定等待时间，兼容旧习惯数据；连续开窗的等待以实际导航访问锚定，不因几何采样或鼠标停稳不断延长。覆盖连续打开内容、短时操作和真正独立任务间的调度边界。[#60](https://github.com/snownico0722/WinWindow-Management/pull/60)
- **缩短松手整理路径**：同次桌面枚举复用工作区及进程查询，纯几何提交跳过层级准备；仅在确有可归因回拖时构建学习比较视图，原生提交后再复制影子回放输入。保留松手现场及提交前校验。尚无同环境实测耗时的前后对照，不承诺具体提速幅度。[#58](https://github.com/snownico0722/WinWindow-Management/pull/58)

### 可靠性与系统集成

- **修复设置保存冲突**：文件已有读取句柄时，采用支持共享删除的原子替换；旧读取者能读完原版本，新读取者立即获得新版本。串行化读改写，使用独立临时文件，失败时保留磁盘配置并明确反馈，而不是假报保存成功。加入真实 Windows 持有读取句柄及多次替换的回归。[#57](https://github.com/snownico0722/WinWindow-Management/pull/57) [#60](https://github.com/snownico0722/WinWindow-Management/pull/60)
- **原生托盘与去除 WinForms**：通知区图标和右键菜单改用 Windows 原生接口，保留勾选、动态子菜单、通知及 Explorer 重建后的重新注册；屏幕查询、像素复制和图标提取改用 Win32，移除 WinForms 框架引用。整理沿用独立 STA 线程和 WPF Dispatcher 消息循环，退出时有序清理钩子、定时器与录制缓冲。实际托盘外观、管理员模式点击和 Explorer 重启仍有实机验收项。[#56](https://github.com/snownico0722/WinWindow-Management/pull/56)
- **共享 Win32 声明**：通过 CsWin32 生成 16 个共享声明，统一错误码处理等公共原生调用；更新 checkout、setup-dotnet 和 github-script 至 Node 24 兼容版本。[#58](https://github.com/snownico0722/WinWindow-Management/pull/58)

### 发布、验证与文档

- 新增按发行标签验收已发布 EXE 的工作流：下载实际发行附件，验证 GitHub 记录的 SHA-256，复用成品桌面自检。正式版验收标准及自包含版本，预发布版验收已上传版本。沿用现行发布与统一许可流程，不改写已有正式发行资产。[#60](https://github.com/snownico0722/WinWindow-Management/pull/60) [`44d45c9a`](https://github.com/snownico0722/WinWindow-Management/commit/44d45c9a)
- 增加窗口使用演示 GIF（[`d221e22e`](https://github.com/snownico0722/WinWindow-Management/commit/d221e22e)），重整 README 并将历史变更移入本日志。

## v3.1.0 · 2026-12-02

[历史发行说明](docs/releases/v3.1.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v3.0.0...v3.1.0)

### 桌面整理与行为学习

- **统一智能整理入口**：手动「整理桌面」统一采用 Smart，移除旧 Smart 求解器、经典吸附、独立全平铺及旧松手分档；旧两个松手档迁移为标准档，沿用现有布局记录路径编号。关闭、标准、完整是自动整理的权限；保守、平衡、积极是独立的整理幅度。[#55](https://github.com/snownico0722/WinWindow-Management/pull/55)
- **按规则独立学习等待时间**：从重复任务交接学习最小化或关闭的时机。窗口反复被重开会影响相应规则的等待；新增自动启用以后学成的本机规则开关，默认关闭，不追溯启用原有规则。仅在完整模式自动执行。[#55](https://github.com/snownico0722/WinWindow-Management/pull/55)
- **快速手势修复**：拖拽置顶核对松手位移，整理用匹配的鼠标按下外框补足快速移动的起点，避免快速拖放偶发漏判。[#55](https://github.com/snownico0722/WinWindow-Management/pull/55)

### 工作台与数据

- 设置分类重新命名，集中展示摆放习惯与窗口行为学习，统一整理选项的单选状态和保存。[#55](https://github.com/snownico0722/WinWindow-Management/pull/55) [`c1a36464`](https://github.com/snownico0722/WinWindow-Management/commit/c1a36464)
- 胶囊加宽到 216×36 DIP；拖动胶囊后展开以当前位置为起点，在工作区约束下保留原工作台尺寸。[#55](https://github.com/snownico0722/WinWindow-Management/pull/55)
- 开始处理布局设置在被读取时的原子保存；更完整的共享句柄兼容和真实回归在发版后的 PR #57、#60 完善。[`9af0344a`](https://github.com/snownico0722/WinWindow-Management/commit/9af0344a)
- 第三方许可集中至 [THIRD_PARTY_NOTICES.md](docs/THIRD_PARTY_NOTICES.md)，正式发行说明链接该文档。[`2146433a`](https://github.com/snownico0722/WinWindow-Management/commit/2146433a)

## v3.0.0 · 2026-12-02

[历史发行说明](docs/releases/v3.0.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v2.0.0...v3.0.0)

核心场景明确为单屏 16:9。本版覆盖 Smart v3.7–v3.12、摆放学习 v2.9–v2.10 和个人规则 v8。正式版在初次发布后重新构建并替换标准版发行附件。

### 智能桌面整理

- **标准档与零缝隙布局（Smart v3.7）**：轻度改为标准，松手和独立任务开窗时可整理焦点窗及充分露出的同屏窗口；完整档额外响应工作区变化。两档共用松手规则和三档幅度。缩放松手优先补正刚拖动的边，保留对边；相邻窗采用零缝隙，拥挤时比较保留尺寸的叠放，而不是强制缩为双栏。[#48](https://github.com/snownico0722/WinWindow-Management/pull/48)
- **常用搭档与用途分离（Smart v3.8 / 摆放学习 v2.9）**：位置习惯可用来识别常用搭档，但不能直接证明正在并读。用途不确定时同时比较并排阅读与保持原宽轮流使用。位置、宽度、高度的本次会话习惯与长期习惯可按轴合并。[#49](https://github.com/snownico0722/WinWindow-Management/pull/49)
- **松手后的任务求解（Smart v3.9）**：拖动期间预计算遮挡，松手从用户选定位置出发，比较保留原位、只调单窗和联动搭档；按真实共同使用、任务证据和尺寸下限决定，不用几何关系代替用途证明。明确手动拉宽时保留刚选宽度。[#51](https://github.com/snownico0722/WinWindow-Management/pull/51)
- **尺寸习惯和叠放深度（Smart v3.10 / 摆放学习 v2.10）**：存在个人尺寸习惯或真实阅读、搭档证据时比较松手缩放；空间足够并排也可保留反复选择的叠放深度，按独立试摆会话去重。[#51](https://github.com/snownico0722/WinWindow-Management/pull/51)
- **后台点击保护**：预测光标即将进入的可见后台窗，提交前检查搬动、缩放、层级变化是否破坏点击落点，冲突时暂缓整组并按新现场至多复查一次；首次开窗延期后重新核验资格。普通鼠标移动只更新证据，不自行触发整理。[#50](https://github.com/snownico0722/WinWindow-Management/pull/50)
- **自适应鼠标三态与计价**：按采样间隔、末段方向、制动等证据估计 Hold、InFlight、Intervene，用于限幅调整已有自动整理请求的等待、介入门槛和搬窗成本。个人规则可表达切窗半径、制动比和点击部位偏好；保留显式整理及拖放松手各自的快速入口。[#52](https://github.com/snownico0722/WinWindow-Management/pull/52) [#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- **单边退让与交互热区（Smart v3.11）**：参照窗露出不足时尝试仅退让一条边；使用客户区点击、滚轮、原生插入点等建立 4×4 窗内交互分布，优先保留常操作区域。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- **虚拟桌面、连续输入和协作证据（Smart v3.12）**：按 Windows 虚拟桌面保存整理和行为基线，切回未变化桌面保留原布局；没有原生插入点的应用也可通过连续非指针输入得到短期保护。剪贴板序号变化后的跨窗点击及客户区跨窗拖动作为弱协作线索，只参与已有布局评分，不读取剪贴板正文或把观察直接当成整理授权。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)

### 个性化、记录与回放

- **个人规则 v8**：新增尺寸容忍带、窗内热区、多扇参照窗、鼠标落点及切换距离偏好；按有效用途与已归因的编辑轴应用规则，拒绝歧义旧键，兼容旧记录。[#52](https://github.com/snownico0722/WinWindow-Management/pull/52) [#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- **离线回放**：应用可用 `--replay` 直接回放导出的录制包；`propose` 按时间划分证据与留出集，用实际回放比较旧策略、通用策略与候选规则，记录实际生效的规则轴，证据不足时不宣称改善。连续回放计入真实历史切回。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- **鼠标训练与独立录制**：录制可独立于自动整理运行，完整运动段进入独立的有界记录流，保留命中、遮挡和停稳未点证据；`fit-mouse` 支持会话或完整运动段留出验证，保留非鼠标规则，模型工具可以比较旧默认、通用及个人鼠标策略。[#52](https://github.com/snownico0722/WinWindow-Management/pull/52)
- 调度诊断记录从工作区事件、求解到原生提交和验证的过程，离线重用实际求解输入；改进前台切换、打开探测时效和回拖归因。[#50](https://github.com/snownico0722/WinWindow-Management/pull/50) [#51](https://github.com/snownico0722/WinWindow-Management/pull/51)

### 窗口管理、系统可靠性

- 改进图钉点击、受管浮条重绘及取消置顶后的普通层序，仅校正实际点击的窗口，不随意搬动或抬升其他窗口。[#51](https://github.com/snownico0722/WinWindow-Management/pull/51)
- 规范化 Scoop、Winget、MSIX、JetBrains Toolbox、Squirrel 等常见自动更新安装目录，保留窗口规则和摆放历史的应用身份；处理同应用跨版本启动、恢复日志损坏或暂不可读、开发版浏览器桥来源选择等。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- 视频采样加入实际 Z 序遮挡、黑场与 HDR 暗带防护；HDR/DRM 的测试证据包含合成帧，不代表所有实际播放环境均已验证。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- 监听默认音频终端变化和新会话通知，目标应用重建音频会话后继续同步已有静音设置。[#53](https://github.com/snownico0722/WinWindow-Management/pull/53)
- 管理员启动和随 Windows 启动同时开启时，成功授权后迁移到仅当前账户登录时运行的计划任务；取消管理员启动回归普通自启。处理计划任务不存在等错误，自包含单文件包启用压缩。[`d40bdf47`](https://github.com/snownico0722/WinWindow-Management/commit/d40bdf47) [`21d159e6`](https://github.com/snownico0722/WinWindow-Management/commit/21d159e6) [#51](https://github.com/snownico0722/WinWindow-Management/pull/51)

### 发行体积与验证

- **标准版定向压缩 Windows SDK**：Costura 按需加载压缩后的 `Microsoft.Windows.SDK.NET.dll`，标准版 EXE（含原生组件）由 27,891,855 字节降至 10,360,920 字节，约减少 62.9%；发行自测包含 Windows 媒体会话 API 加载检查。该改动已经包含于重建后的 v3.0.0，不是 v3.1.0 新增功能。[#54](https://github.com/snownico0722/WinWindow-Management/pull/54) [`2b5c4755`](https://github.com/snownico0722/WinWindow-Management/commit/2b5c4755)
- 发行说明、布局模型回归、原生组件及成品 EXE 检查沿用正式发布流程。实机 UAC 登录迁移及个性化收益仍需实际环境验证。

## v2.0.0 · 2026-11-26

[正式发行说明](docs/releases/v2.0.0.md) · [版本差异](https://github.com/snownico0722/WinWindow-Management/compare/v1.0.0...v2.0.0)

覆盖 Smart v3.4–v3.6，并整合受管窗口顶栏、应用启动和窗口恢复能力。

### 窗口管理与顶栏浮条

- **受管窗口三枚快捷按钮**：新增收起为带描边的桌面置顶图标、切换置顶、一键半透明（默认 50%，可配置）。再次点击恢复此前不透明度，临时透明度不改写保存规则。浮条非激活，拖拽选窗、全屏或穿透等不适用状态下避让。
- **浮条横拖与事件跟随**：横移约 4 DIP 起拖，保持用户调整后的横向偏移；随目标位置及所在屏幕 DPI 更新，前台变化单独修正层序，减少无用重绘和抖动。
- **图标化收起与安全展开**：多个恢复图标避让，拖动后按图标所在屏幕定位；直接点击保留原布局，不可达时回屏。隐藏状态下先计算落点，再一起提交位置和显示状态，支持最大化恢复、Win11 DWM 圆角及 GDI 回退。确认目标可操作后才清除恢复入口。
- **一键启动与匹配**：已保存程序未运行时显示播放按钮，由 Explorer 按当前用户权限启动；只接管路径、类名等能唯一确认的新窗口，保存规则识别 WPF 类名中的实例 GUID，实时句柄保护仍使用完整身份。
- 上述能力经 ZIP 版直接整合及后续修订合入主线。[`fe07bc8f`](https://github.com/snownico0722/WinWindow-Management/commit/fe07bc8f) [#44](https://github.com/snownico0722/WinWindow-Management/pull/44) [#45](https://github.com/snownico0722/WinWindow-Management/pull/45)

### 智能桌面整理

- **逐窗评价与任务接力（Smart v3.4）**：在同一次候选比较中分别计算各窗口当前可见内容、切回后的工作尺寸和移动打断；导航来源、工作侧、参照与视频证据同时参与，不让单一任务角色覆盖其他有效证据。[#35](https://github.com/snownico0722/WinWindow-Management/pull/35)
- **视频视口与统一分类（Smart v3.4）**：遮挡与逐窗评分共用实际视频画面投影，允许覆盖黑边但保护有效画面；无效测量退回普通窗口处理，继续保护显式区域及已确认比例。统一浏览器、截图工具、工作窗分类，改进 Arc、Opera GX 和辅助进程识别。[#37](https://github.com/snownico0722/WinWindow-Management/pull/37)
- **减少后台无收益移动（Smart v3.5）**：后台窗口改宽计入正文重排成本；已露出足够可点区域的返回窗口通常保持原位，完全遮挡仍优先露出入口；进入系统托盘溢出界面时暂缓整理并保留工作区成员基线。[#38](https://github.com/snownico0722/WinWindow-Management/pull/38)
- **近最大化保护（Smart v3.6）**：四边已经近似填满工作区的普通前台窗口保持原尺寸与位置。普通窗口改动越大，所需净收益越高；保留显式整理、回屏及实际有益的小幅校正。[#39](https://github.com/snownico0722/WinWindow-Management/pull/39)
- **从属表面与层序搜索**：书签、聊天图片、文件对话框、截图浮层等按宿主关系处理，保住宿主位置，同时将真实菜单遮挡计入邻窗；只开关菜单不发起整理。减少可读单窗微调，后台搭档须有实际输入和遮挡证据；修复四窗交叠链的层序漏解，扩充有预算的可见层序搜索。快速切回后台窗仅作为观测，不直接投票学习。[#40](https://github.com/snownico0722/WinWindow-Management/pull/40)

### 修复与发布

- 取消置顶后尽量保留焦点和普通窗口顺序；辅助浮窗点击不参与任务归因，恢复工作台时恢复启动检测；临时透明度保存和 Esc 草稿撤回保持各自语义。[#45](https://github.com/snownico0722/WinWindow-Management/pull/45)
- 迟到的隐藏请求保留恢复记录；窗口已被外部唤回时退出不跳回旧坐标；图标拖动丢失鼠标捕获时完成落位。补足延迟隐藏、排队透明度保存的确定性回归。[#45](https://github.com/snownico0722/WinWindow-Management/pull/45) [#46](https://github.com/snownico0722/WinWindow-Management/pull/46)
- 修复双窗并排拖动右窗左边框时的联动分类，分数 DPI（如 150%）贴边时避免 1px 取整越界误拒。[#47](https://github.com/snownico0722/WinWindow-Management/pull/47)
- 配置、摆放历史和求解器反馈暂时无法读取时保留旧文件，不用默认值或空记录覆盖；解锁后重新读取。浏览器中继遇到单次可恢复 UDP 错误后继续接收。[#47](https://github.com/snownico0722/WinWindow-Management/pull/47)
- 手动补附件按实际 Release 选择版本；主线刷新使用当前项目版本，不再隐式覆盖固定旧版本。预发布默认仅提供标准 EXE，非主线推送及 PR 不发布正式资产。[#47](https://github.com/snownico0722/WinWindow-Management/pull/47)

## v1.0.0 · 2026-11-23

[正式发行说明](docs/releases/v1.0.0.md) · 发布标签指向 [`605301f4`](https://github.com/snownico0722/WinWindow-Management/commit/605301f4)

1.0 之前已有 0.1.x 正式版；本版在此前窗口管理、游戏后台保持等能力上，完成从早期 Smart 到 v3.3、摆放学习 v2.8 的大幅演进，以下重点记录相对于 0.1.1 的变化。

### 行为学习、设置与快照

- 新增通用窗口行为学习，从重复的任务交接、关闭、最小化中发现候选规则，逐条启用；重新打开窗口影响后续动作，本机与导入规则使用同一格式。独立配置摆放学习与行为学习。[#14](https://github.com/snownico0722/WinWindow-Management/pull/14)
- 「当前快照」连续记录点击后约 10 秒的窗口时间线和整理决策，在桌面生成 ZIP；默认开启的追溯独立于长期录制，先支持点击前 60 秒，后扩充到最多 5 分钟。关闭追溯立即清空内存。ZIP 附离线分析、规则导入与回放说明。[#14](https://github.com/snownico0722/WinWindow-Management/pull/14) [#16](https://github.com/snownico0722/WinWindow-Management/pull/16) [`3c8db77e`](https://github.com/snownico0722/WinWindow-Management/commit/3c8db77e)
- 设置新增高级空间与观看校准，显示整理模型及学习模型版本；快照按第一版、第二版等命名不覆盖旧文件，精简胶囊和语言选择。[#14](https://github.com/snownico0722/WinWindow-Management/pull/14) [#20](https://github.com/snownico0722/WinWindow-Management/pull/20)
- 启动默认请求管理员权限；拒绝 UAC 后仍可以普通权限运行，设置可选择下次不请求。提权交接保留参数、配置目录、托盘启动和单实例唤醒。[#18](https://github.com/snownico0722/WinWindow-Management/pull/18)

### 早期 Smart：任务与注意力（v1.1–v1.7）

- **注意力与任务识别**：按窗口实例记录前台停留、点击、滚轮和直接切换，确认实际共同任务；继续操作新窗时降低旧窗权重。保守档也可将确属同一任务的严重重叠双窗原尺寸分开。平衡和积极档在明确并排共用时比较合理放大，焦点窗优先利用空余空间。[#15](https://github.com/snownico0722/WinWindow-Management/pull/15) [#17](https://github.com/snownico0722/WinWindow-Management/pull/17)
- **联合移动、缩放与回收**：连续打开内容保留返回路径，反复对照分配实际可读面积，空间不足可内缘重叠；对长期闲置窗按实际清出面积评估可撤销最小化。拖动时后台预计算，松手后按真实前台、PID、工作区和邻窗核验，一次手势只授权一次辅助。桌面或文件拖放可中止排队请求。[#19](https://github.com/snownico0722/WinWindow-Management/pull/19)
- **读写保护与首访辅助**：QQ、微信、Word、Excel、PowerPoint、WPS 各类编辑界面和未知应用的活动插入点参与识别；保护前台正文的位置、大小和可见区域。明确半屏手势可带上唯一可读的对侧窗口；小型文字窗首访可参考初始光标落点，提交前核对输入，WPS 探测使用有界并发。[#19](https://github.com/snownico0722/WinWindow-Management/pull/19) [#20](https://github.com/snownico0722/WinWindow-Management/pull/20)
- **Smart v1.1–v1.3**：恢复或唤起独立窗时保留原工作窗所在侧，碰撞时提前采样。修复跨遮挡分割线的连续阅读宽度测量；工作区已可读时不随焦点或输入反复位移，工作台、桌面等非任务前台暂停后台整理。居中叠放与真实新开窗分开处理，已有左右或上下分布保留顺序。[#21](https://github.com/snownico0722/WinWindow-Management/pull/21) [`fa60e667`](https://github.com/snownico0722/WinWindow-Management/commit/fa60e667)
- **Smart v1.4–v1.7**：根据视频实际可见画面计算尺寸；空间事件决定是否整理，学习用户分轴手动意图；后续开窗或分栏继续保护已确认的视频视口比例；单个可读窗口保持工作位置，按当前任务应用个人左右偏好。[`0f57fa86`](https://github.com/snownico0722/WinWindow-Management/commit/0f57fa86) [`74751757`](https://github.com/snownico0722/WinWindow-Management/commit/74751757) [`ccde3dc1`](https://github.com/snownico0722/WinWindow-Management/commit/ccde3dc1) [`50bd88b6`](https://github.com/snownico0722/WinWindow-Management/commit/50bd88b6)

### Smart v2.0–v2.9：情境、稳定性和个性化

- **Smart v2.0 / 个人模型 v2.0**：按前台、参照、触发及工作区规模导入场景规则，影响评分、尺寸许可、可见预算与复算条件。区别应用内临时表面与独立任务，比较整组实际可见区域，避免重复计入遮挡；旧规则与录制兼容。[#22](https://github.com/snownico0722/WinWindow-Management/pull/22) [`07d2a3ef`](https://github.com/snownico0722/WinWindow-Management/commit/07d2a3ef)
- **Smart v2.1–v2.3 / 摆放学习 v2.1–v2.2**：同侧连续开窗继承原工作位置；已最小化窗口恢复时优先参考此前的摆位。手动回拖按轴形成反证，连续两次拒绝后避开相应方向；开启习惯时后台约每十分钟影子回放近期回拖，结果用于之后真实整理，不能自行触发搬窗。[`3c8db77e`](https://github.com/snownico0722/WinWindow-Management/commit/3c8db77e) [`891816b5`](https://github.com/snownico0722/WinWindow-Management/commit/891816b5) [`89703d38`](https://github.com/snownico0722/WinWindow-Management/commit/89703d38)
- **Smart v2.4 / 摆放学习 v2.3**：将可读空间收益与改宽导致的文字换行、移动打断、短时间重复摆动共同计价。手摆松手和首访顺势辅助，读写期间更克制。按阅读、编辑、播放等用途分别学习；离线报告区分真正漏帮、无请求、任务变化及证据不足。[#23](https://github.com/snownico0722/WinWindow-Management/pull/23)
- **Smart v2.5**：核实已可用的工作布局，后续焦点或层序变化只更新现场；真正新遮挡、开窗、手势或主动整理再求解。视频去黑边需结合暗带边界、画面内部运动与屏幕归属，避免将深色网页侧栏、文字滚动和局部加载动画误认为黑边；首次静止画面更保守，记录失败或已到尺寸下限的尝试。[#24](https://github.com/snownico0722/WinWindow-Management/pull/24)
- **Smart v2.6 / 摆放学习 v2.4**：鼠标、滚轮、窗口显隐、几何及插入点移动按会话和事件序号关联原始快照。使用右键落点与宿主关系区别临时菜单，在后台参照滚动、前台读写时提高搬动成本；分别学习前台阅读和后台参考的摆放。[#25](https://github.com/snownico0722/WinWindow-Management/pull/25)
- **Smart v2.7 / 摆放学习 v2.5**：完整模式中拖动已有双栏内边缘可联动邻窗，保留外边；普通整理逐轴比较额外移动是否值得。按不同用途保存同应用实例经验，远处无关窗口变化不使局部回拖经验失效。[#26](https://github.com/snownico0722/WinWindow-Management/pull/26)
- **Smart v2.8 / 摆放学习 v2.6**：改善 WPS 控件识别、异步跨进程标题命中和纵向拉满后的还原；个人规则 v6 按现场用途匹配同应用多个实例。双窗有共同阅读证据时比较单窗单轴让位，超屏窗口可只收回越界边。[#27](https://github.com/snownico0722/WinWindow-Management/pull/27)
- **Smart v2.9 / 摆放学习 v2.7**：从独立手势一致簇提取按轴的可接受位置与尺寸范围，不把已在惯用范围内的窗口强推向单一历史坐标；校正回放的补调、遮挡损失和历史几何距离口径。[#28](https://github.com/snownico0722/WinWindow-Management/pull/28)

### Smart v3.0–v3.3：双窗协同与后续可达性

- **Smart v3.0 / 个人规则 v7**：区分双窗并读、交替查看与保留参照等意图；并读可只横向让位并保留高度与阅读行位置，规则按当次前后台用途表达意图，不强行绑定歧义参照。[#29](https://github.com/snownico0722/WinWindow-Management/pull/29)
- **Smart v3.1 / 摆放学习 v2.8**：意图不明确时比较完整的并读与轮用提案，多窗按原左右顺序让位；按后续实际人工补摆逐轴学习各算法提案的有界信誉，只改变已经值得执行且接近的方案排序，不让学习更新本身触发整理。[#29](https://github.com/snownico0722/WinWindow-Management/pull/29)
- **Smart v3.2**：分别评价后台当前露出的内容和切回后的可用尺寸；双宽窗可边缘共享、沿单轴缩放或仅移动后台窗，明确并读仍可消除重叠；双栏中缝联动达到邻窗下限后，可比较有限重叠。[#30](https://github.com/snownico0722/WinWindow-Management/pull/30)
- **Smart v3.3**：对确实来回使用的双窗，在当前净收益相近时逆查之后可行的并读和切回路线。仅重排已过即时门槛的候选，不提前执行反事实计划，也不额外移动已经受到保护的前台。回放可核对候选路径和可达性。[#31](https://github.com/snownico0722/WinWindow-Management/pull/31)
- **连续可读区域诊断**：按真实层级计算露出像素和连续阅读矩形；离线 `--search-translations` 可在同输入上比较扩大的后台位置搜索。扩展搜索只在回放工具内，不是正式实时整理功能。[#33](https://github.com/snownico0722/WinWindow-Management/pull/33)

### Chromium 浏览器布局辅助

- 免扩展时使用 Chromium 无障碍文档提供页面身份、可见文本区域和编辑焦点；同标题不同 URL 的页面可刷新相关证据。
- 可选 Chrome / Edge 扩展识别标签身份、声音状态；经逐站点授权提供正文列、播放器范围及后台静音播放。桌面端确认需要采样时才进行测量，空闲、退出或过期数据不继续当成现场事实。网页内部操作只更新证据，不独立授权整理。[#32](https://github.com/snownico0722/WinWindow-Management/pull/32)
- 使用真实 Chrome / Edge 本机页面的回归核对页面就绪、同标题跳转、正文区域和编辑焦点。[#34](https://github.com/snownico0722/WinWindow-Management/pull/34)

### 发行验收

- 正式包回归隔离双窗测试，先建立实际并读任务再验证整理，显式交接测试前台权限。[`08b343ce`](https://github.com/snownico0722/WinWindow-Management/commit/08b343ce) [`e436757d`](https://github.com/snownico0722/WinWindow-Management/commit/e436757d) [`b80f9ac0`](https://github.com/snownico0722/WinWindow-Management/commit/b80f9ac0) [`605301f4`](https://github.com/snownico0722/WinWindow-Management/commit/605301f4)

## v0.1.1 · 2026-11-20

[历史发行说明](docs/releases/v0.1.1.md) · [`aaf96be7`](https://github.com/snownico0722/WinWindow-Management/commit/aaf96be7)

- **重构 Smart 初期整理器**：手动与自动共同分析互相遮挡的普通窗口，包括完全被其他普通窗口盖住者。比较阅读、轮换和标题栏操作区；保守局部改善，平衡相关组，积极整屏。围绕固定窗口搜索连续空位，按实际相交区域计算跨屏障碍。[#13](https://github.com/snownico0722/WinWindow-Management/pull/13)
- **关系与叠放评分**：利用近期双向切换比例选择搭档，证据不足时允许不配对。仅给相邻侧边内可接受的重叠减免，包含式遮挡、上下遮挡和第三者遮挡继续计入损失。区分微小抖动与持续移动，避免自动整理反复推迟。[#13](https://github.com/snownico0722/WinWindow-Management/pull/13)
- **EXE 单文件发行**：此前的 v0.1.0 附件也曾刷新为直接运行的 EXE。此后标准版和自包含版不再用 ZIP，发行资产包含原生组件许可；成品自检直接运行 EXE，手动发布可指定现有发行标签。[#12](https://github.com/snownico0722/WinWindow-Management/pull/12) [`443d047b`](https://github.com/snownico0722/WinWindow-Management/commit/443d047b)

## v0.1.0 · 2026-11-20

早期首个正式版（当时 README 已明确标记；当前标签与 Release 不再可查）。[`a25268e8`](https://github.com/snownico0722/WinWindow-Management/commit/a25268e8)。以下按截至该发布记录的已合入内容整理。

### 独立 WPF 工作台与窗口管理

- **独立产品**：C# / WPF / .NET 10 重写，采用暖灰石界面及统一设置，替换两栏检查器为逐窗口直接操作。主工作台调整为默认 580×500 DIP、最小 500×380，可缩放及最大化；支持浅色与深色主题。[#1](https://github.com/snownico0722/WinWindow-Management/pull/1) [#3](https://github.com/snownico0722/WinWindow-Management/pull/3)
- **窗口操作**：行内置顶、0–100% 不透明度、鼠标穿透、强制最小化／恢复；低于 15% 提供穿透捷径。点击标题唤回而不破坏最大化状态；取消置顶不移出，移出不关闭目标，恢复原样与删除规则分离。滚轮只在滑块获得焦点时调整，百分比支持输入，连续请求合并，防止旧结果覆盖未提交文字。[#1](https://github.com/snownico0722/WinWindow-Management/pull/1) [#3](https://github.com/snownico0722/WinWindow-Management/pull/3)
- **添加、筛选与视觉反馈**：选择器与拖拽置顶分开，重复添加不取消置顶或重复建行；拖拽目标实时描边，完成后短暂闪示，Esc 可取消。卡片支持窗口图标与搜索；悬停约 350ms 预览目标描边，使用不激活、鼠标穿透的独立浮层。[#1](https://github.com/snownico0722/WinWindow-Management/pull/1) [#3](https://github.com/snownico0722/WinWindow-Management/pull/3) [#11](https://github.com/snownico0722/WinWindow-Management/pull/11)
- **悬浮胶囊、托盘和快捷键**：品牌点击折叠/展开，同一窗口保留原工作台尺寸与状态；胶囊包含整理与拖拽置顶。托盘支持显示主界面、添加、逐窗口置顶和全部取消置顶。快捷键集中编辑、交换、撤销当前输入及批量保存。统一应用图标，置顶/取消置顶使用独立合成短提示音，可关闭声音或通知。[#3](https://github.com/snownico0722/WinWindow-Management/pull/3) [#4](https://github.com/snownico0722/WinWindow-Management/pull/4) [#6](https://github.com/snownico0722/WinWindow-Management/pull/6) [#7](https://github.com/snownico0722/WinWindow-Management/pull/7)
- **记忆规则与本地化**：自动记忆置顶、透明度、静音、穿透等规则，显式取消记忆后尊重选择；同名同类窗口按保存顺序一对一恢复。窗口自身图标优先，同应用也可有不同图标。跟随系统、简体中文、English 即时作用于工作台、托盘、卡片及整理反馈。[#6](https://github.com/snownico0722/WinWindow-Management/pull/6)

### 游戏后台保持与音频

- **温和后台保持**：行内逐窗口启用，不注入，补发应用激活通知，真实键盘焦点仍由前台使用。[#2](https://github.com/snownico0722/WinWindow-Management/pull/2)
- **增强注入**：从仓库内 NoFocusLoss、MinHook 源码构建 x86/x64 原生组件，按目标架构加载；统一增强开关，支持失焦光标坐标锁定及焦点、锁鼠和后台输入查询处理。恢复、移出、关闭或切回温和模式时卸载相应增强。[#9](https://github.com/snownico0722/WinWindow-Management/pull/9)
- **WASAPI 静音**：同一进程的窗口同步静音状态，保留原音频会话混音并在恢复、移出、退出或异常恢复时还原。修正外部混音器编辑、存活会话恢复和模式切换失败的处理；移除不可靠的启发式反作弊识别，不承诺增强模式对网游安全。[#9](https://github.com/snownico0722/WinWindow-Management/pull/9) [`5cbfaa1f`](https://github.com/snownico0722/WinWindow-Management/commit/5cbfaa1f) [`7fd58bca`](https://github.com/snownico0722/WinWindow-Management/commit/7fd58bca)

### 桌面整理基础与早期学习

- **集成 NeatWin**：主界面、胶囊、托盘、快捷键提供整理及撤销；早期同时保留 Smart 与经典方式。底栏曾提供手动、轻度、完整、自动四档，设置统一管理算法和空间观看偏好，沿用原数据目录，长期录制默认暂停。[#2](https://github.com/snownico0722/WinWindow-Management/pull/2) [#4](https://github.com/snownico0722/WinWindow-Management/pull/4)
- **严重遮挡与回屏**：手动 Smart 将完全遮住的普通窗口纳入候选，严重重叠尝试并排，大窗可分行；屏外救回与局部解除重叠可同时发生。已有固定置顶、尺寸限制和标题栏访问保护仍生效。[#5](https://github.com/snownico0722/WinWindow-Management/pull/5) [#6](https://github.com/snownico0722/WinWindow-Management/pull/6)
- **主副窗与媒体**：利用最近切换、真实可见关系比较左右布局、保持高度的横向调整和参照露出；空间不足可部分叠放，后台有持续画面变化的小角或实际媒体内容尽量得到保护。[#8](https://github.com/snownico0722/WinWindow-Management/pull/8) [#10](https://github.com/snownico0722/WinWindow-Management/pull/10)
- **初期习惯学习**：从稳定手动调整学习位置、宽度、搭档与局部露出，半小时内重复试摆去重；手动调整副窗也记录静止主窗。拒绝一次缩放不直接认定应用最小尺寸，独立样本才能推广。[#8](https://github.com/snownico0722/WinWindow-Management/pull/8) [#10](https://github.com/snownico0722/WinWindow-Management/pull/10)
- **记录与回放基础**：可选本地记录保存可见网格、前后台时段、进程资源、媒体与可选画面变化证据、默认及个人提案、实际摆放；离线复用同一配对逻辑并报告手动纠正误差。[#8](https://github.com/snownico0722/WinWindow-Management/pull/8) [#10](https://github.com/snownico0722/WinWindow-Management/pull/10)

### 原生可靠性与交付

- 外部窗口操作移出 WPF UI 线程，同一目标串行，阻塞目标不占住其他窗口或主界面；强制最小化为有限流程并验证状态，必要时隐藏，不持续压后台。危险修改前先持久化恢复记录并检查真实窗口身份。
- 自身置顶通过统一原生路径，失焦让位，主动唤醒临时抬层即时收尾；托盘启动避免显示/隐藏竞争，跨权限单实例仅放行无参数 Show 消息并检查投递结果。
- 真正退出最多等待 900ms 恢复，未完成记录留在 `recovery.json` 供下次启动继续处理，不因目标卡住拒绝退出。规则与恢复记录分离。[#1](https://github.com/snownico0722/WinWindow-Management/pull/1)
- 日常开发标准包依赖 .NET 10 Desktop Runtime x64，正式版另提供内置运行时的自包含包；当时以 ZIP 分发，后由 #12 改为独立 EXE。Windows CI 使用真实窗口、原生组件和打包成品回归；新增 NeatWin 自动回归项目、悬停预览检查及打包日志。[#2](https://github.com/snownico0722/WinWindow-Management/pull/2) [#4](https://github.com/snownico0722/WinWindow-Management/pull/4) [#11](https://github.com/snownico0722/WinWindow-Management/pull/11)

---

维护与技术背景：[产品与实现决定](docs/DECISIONS.md) · [布局案例](docs/LAYOUT_CASES.md) · [录制和回放](docs/LAYOUT_RECORDING.md) · [维护规则](AGENTS.md)。自动测试、合成对照和历史回放不等于所有实机环境已经验收。
