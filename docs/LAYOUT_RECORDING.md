# 主动布局、习惯与回放

点击「整理桌面」后，Smart 先分析各显示器上的遮挡、标题栏可操作范围，以及共同阅读和轮换使用的证据。近期切换、两窗当前的可见程度和用户设置可以影响同一种摆法的得失。保守档搜索局部修复，平衡档搜索相关窗口的重排，积极档进一步尝试整屏布局。候选方案与现有桌面一起评分，固定遮挡、尺寸限制与受保护的内容区域参与检查。

候选生成会根据屏幕上的实际遮挡矩形寻找连续空位。例如，屏幕中间有固定窗口时，也会尝试在左侧完整走廊里分行摆放一组窗口，或把一扇被挡住的窗口移进最近的空位。跨屏窗口在两块屏幕上实际覆盖的区域都计入遮挡。连续空位搜索参考 Bell 与 Feiner 的[动态空间管理](https://hci.stanford.edu/courses/cs448b/papers/BellFeiner_uist00.pdf)。

最近搭档按两扇窗各自的切换量衡量直接来回切换的强度。常被多个任务打开的窗口以及证据接近的多个候选会降低确定性。这个判断参考 [Taskposé 的窗口切换比例](https://hci.stanford.edu/publications/2008/taskpose/taskpose-uist08.pdf)。如果设置允许主副窗交叠，评分只减免相邻侧边内的遮挡，重叠范围之外的内容和其他窗口造成的遮挡照常计算。

焦点按窗口实例在内存中记录。整理会分别看前台、停留、最近的点击或滚动，以及与当前窗口来回切换的强度。离焦通常按 12 秒半衰期降权。当新窗口已持续在前台并仍有输入时，缺乏新操作的旧窗口按 5 秒半衰期降权。首次打开独立窗口时，前一个实际使用的窗口或新窗口的所属窗口可以暂时成为返回入口。后续的停留、操作和反复切换会更新这个判断。播放和画面变化可提供局部监看线索。

标准和完整整理会在短时间内保留刚完成的手动摆放。选布局时，会先保护当前任务已有的可读内容和可用尺寸，再比较对齐和空间利用。快照与整理日志按会话内窗口编号记录每项注意力信号和手势约束，供诊断和回放。

两扇已确认的任务窗口严重重叠时，保守档也会搜索原尺寸的空位。这个候选只平移被遮挡的一扇，前面的窗口和其他任务窗口保持原位。

默认求解器使用当前工作区和 DPI 计算目标尺寸，优先保障主窗可读、参考窗能看清、返回窗口可点。它在内存中尝试平移、扩容、邻窗让位等组合，比较最终布局后再请求调整。三档强度决定每次搜索的范围和舒适尺寸。

在「摆放习惯」中开启「学习并使用我的摆放习惯」，即可积累并使用本机学习样本，无须开启长期录制。需要保留原始手动操作日志以供诊断回放时，再在「记录与导出」的「长期录制」开启记录。稳定拖动后，记录移动窗口在工作区中的相对位置、宽度、与搭档的左右关系，以及移动是否露出了搭档的一小块区域。用户手动改变高度时，也会记录该窗口占工作区的高度比例。多次独立的缩放可以形成高度偏好。新样本用录制会话和试摆编号去重，同一轮对同一轴只贡献一次选择。拖动副窗时也记录主窗的相对位置与宽度。正反向证据共用试摆编号，长期偏好至少需要三轮独立试摆。缺少编号的旧样本按操作之间的相对时间保守合并。近期样本权重较高。一次动作跟在自动整理之后只作为时间关联记录。横向移动、手动改宽、手动改高分别计票；仅移动窗的位置或挪动其搭档，不会把当时看到的大小变成首选宽度。若两种摆法互相冲突而证据相当，当前轴继续使用默认模型。旧样本仍可用于位置，旧的已导出决策保留当时的回放语义。同一显示器上有多个相同应用身份的窗口时，跨会话模型跳过无法区分的移动窗或搭档。跨会话应用键由本机密钥、进程路径和窗口类生成。窗口实例随销毁事件退役。

对于系统填满后下拖恢复的窗口，运行中按 X、Y、宽、高分别暂存连续干预的起点、最后提交值和触发来源。记录不进入长期画像。若该窗口仍在整理的诊断跟踪期内，`followup-vertical-restore` 记录起手、松手、恢复目标和高度调整的触发来源。它只说明尝试过恢复，不能当作用户手动改高或窗口已接受的证据。后续自动整理的诊断输入通过 `DetachedHeights` 保留短时免填满的窗口，旧记录缺省为空。

一次手动调整有两个位置可供分析：松手的位置和随手辅助后的实际位置。记录中 `assisted-release` 表示一次可归因于随手辅助的调整已经核实；个人摆放模型学习用户的松手位置。同一窗在松手后两秒内继续试摆时，原始手势逐条保留，学习按位置、宽度、高度分别取最后一次经核实的选择。某轴回到试摆前的位置，或手势从近期自动落点沿这一轴拖回，该轴不产生长期偏好样本。另一扇窗的操作不会取消这扇窗的样本。跨屏或系统自行改变的落点不作为摆放样本。单窗习惯与有搭档时的左右位置分开累计。

在标准或完整档启用个人习惯时，同一程序的两扇窗也可以在本次会话中各有自己的位置。独立试摆在同一轴上反复做出一致选择时可以形成短期偏好。它按 45 分钟半衰期衰减。窗口销毁后，新窗口取得新编号。暂停长期记录时，当前任务仍可使用这份内存偏好；写入跨会话样本需要开启记录。

## 导出字段

「保存快照」独立于长期记录。默认在内存中每秒采集一次窗口位置和状态，并保留最近 5 分钟内观察到的整理请求及实际落位、手势和局部表面判定。点击后继续采集约 10 秒。快照 ZIP 的 `timeline.jsonl` 中，`ElapsedMs` 以点击为零，负数表示点击前。`layout-decisions.jsonl` 同时包含点击前后捕获的决策，`summary.txt` 分别列出数量。刚启动或清空软件记录后只会导出已有的历史，关闭「快照附带最近活动记录」会立即清空缓冲区。时间线头部用 `LookbackCollectionMilliseconds` 标记实际启用追溯的时段，用 `WindowHistorySpanMilliseconds` 标记最早一帧离点击的时长，帧间采样空档可用时间戳判断。表面事件达到内存上限并丢弃了请求范围内的较早事件时，`SurfaceHistoryDroppedThroughElapsedMs` 标记最后一个被丢弃事件相对于点击的时间。旧包缺少这些字段时，覆盖范围只能从现有帧和事件推断。

| 文件 | 如何解读 |
| --- | --- |
| `workspace-*.jsonl`、`adjustments-*.jsonl` | 会话内窗口编号、显示器边界与工作区、DPI、窗口矩形、层级、前台状态和可调整尺寸。拖动包含起止和稳定后快照。可见率以整个窗口为分母，另存屏幕外比例、最大矩形碎片和行优先的 4×4 可见率。十六进制 F 表示整格可见。透明、非矩形表面和录制器没有枚举的窗口会带来误差。 |
| `activity-*.jsonl` | 每约 5 秒采样。按 `Session + GeometryTick` 找几何快照，几何变化或约一分钟写入一次完整快照。每窗保存前台或后台可见时长估计，同一采样内的窗口可计算共同可见时间。两端状态不同、桌面锁定或采样中断时，相应时段未知。锁屏判断依赖当前输入桌面。进程实例共享 CPU（核数）与工作集（字节）。 |
| 画面与媒体证据 | 可选画面变化采样每次最多读 8 个可见应用窗口（含全屏和最大化窗口）。比较位置稳定且前后完全可见的网格，输出可比较与发生变化的两个位掩码，零和未知分别记录。媒体状态归属来源应用。连续两次变化才参与活动推断；覆盖面积、前后台与进程资源提供「类似游戏交互」「后台动态」「局部动态」等弱标签。直接观察不到注视、最小化驻留或哪一个浏览器标签页在播放。 |
| `plans-*.jsonl` | 由 `Session + RequestId` 关联整理前快照、候选代价、同一评分阶段的默认选择（BasePlan）及个性化选择（ScoredPlan）、视频修正后的最终提案（Proposal）、系统接受的目标和稍后实测的结果。`AfterRequest` 把 30 秒内开始的后续手动调整关联到对应窗口上一次布局。不同的手动操作可能恰好发生在这个时段。 |
| `placement-v1.json`、`intent-reference.json` | 前者保存最多 1024 个独立摆放样本，评分采用最近 120 天的数据。后者保留原有间距和布局关系参考。新摆放样本的 Identity 和 PartnerIdentity 同时保留原始窗口身份。 |

### 使用时长、共同使用和资源归属

活动日志第 6 版每约 5 秒写一行。用 `Session + Tick` 定位采样，用 `Session + GeometryTick` 找同次或先前的完整几何帧。窗口编号只在本次会话内有意义。

| 需要分析的问题 | 字段与计算方法 |
| --- | --- |
| 一个窗口什么时候在前台？ | `Usage.Foreground` 按切换事件把时段拆成 `Id`、`OffsetMs` 和 `DurationMs`，偏移从 `Tick - ObservedMilliseconds` 起算。短暂切到别窗又回来也会拆段。每窗 `FocusEventMs` 为其本时段各段之和。编号 0 是桌面或已排除的界面。锁屏、长采样间隔或实际前台与事件不符时，`Usage` 留空。 |
| 前台停留期间是否有操作？ | `Usage.PointerActions` 按窗口统计实际鼠标按下、滚动及已完成的拖动或缩放事件。一串拖动可产生多个事件。输入监听不可用时此项为 null。结合系统 `InputIdleMilliseconds`、前台时长和后续操作判断使用强度。键盘输入内容与鼠标坐标不会写入此日志。 |
| 哪些窗口常一起用？ | `CoUse` 配对本时段的前台窗和两端都可见且位置稳定的其他窗口。时长取前台窗的事件停留时长。按会话归集重复配对，再查看双向切换、各自可见比例和手动调整。一个前台窗可与多扇副窗同时配对，各对时长不能相加成使用总时长。两端采样无法验证整段持续可见或用户注视。 |
| 内容角色及露出面积如何？ | `Windows.ApplicationRole` 给出识别的应用类别，`ActivityHint` 给出该时刻的媒体、动态或前后台线索。整理时的判定在 `plans.Signals`，包含主副关系、注意力信号、角色和受保护区域。`VisibleRatio`、`LargestFragmentRatio` 分别表示全窗可见比例、最大可见矩形占原窗比例。结合几何帧的 `Exposure.Cells` 和 `LargestFragment` 判断露出的是哪个角。 |
| 多次打开新窗口后，哪些来源在等待？ | 整理记录的 `Signals.Navigation.Hops` 按打开顺序保存各次跳转。每一跳的 `Source`、`Target` 使用本次会话的窗口编号，可与同条记录的 `Before.Windows[].Id` 对照。末跳目标是当前主窗。`SourceRole` 标示直接返回入口（`return`）、等待的祖先（`waiting`），或只观察到了跳转的来源（`source`）。`Evidence` 给出该跳所依据的输入、窗口归属或创建和前台事件。`ObservedAt` 是采集导航状态时的 UTC 时间，减去每跳的 `AgeMilliseconds` 可得到事件时间。整理导出的 `plans-*.jsonl` 和桌面快照的 `layout-decisions.jsonl` 都使用此字段。行为回放的 `NavigationSources` 列出该帧因导航关系而暂停回收的窗口编号。 |
| 视频画面本身能看到多少？ | 存在可信的视频视口检测结果时，`plans.Signals.Video` 记录会话内窗口编号、屏幕坐标下的视口矩形、内容宽高比、检测置信度，以及按视口计算的 `Exposure`。没有视口证据时此项为 null。全窗的可见比例和媒体状态不能直接代表视频画面的可见比例。 |
| 一组同进程窗口占多少内存？ | 按同一行 `Windows.Process` 关联 `Processes.Instance`。每个根进程在该行只计算一次。`OwnWorkingSetBytes` 为根进程当前驻留内存，`OwnPrivateBytes` 为根进程专用提交内存，单位均为字节。`WorkingSetBytes` 包含成功采样的后代进程，`DescendantsRead` 和 `DescendantsConsidered` 标注有界遍历覆盖情况。进程树共享页可能重复计入工作集。比较应用内存时按进程实例去重；无法直接拆出单个窗口的内存。 |

旧版导出可继续用于回放。第 5 版 `ForegroundMs` 使用相邻两次采样的端点估算，能漏掉几秒内往返的任务；只有第 6 版 `FocusEventMs` 使用时段内的前台事件。单次采样的未知字段保持未知。

所有采集和学习都在本机完成。导出的 ZIP 由用户选择是否交给云端模型。建议按会话或日期留出数据，对照默认与个人版本的主副关系、换边、缩放、局部露出、后续手动纠正和撤销。云端可据此提出规则，再通过同一组场景回放。日志滚动上限为 30 天、128 个文件、合计 128 MiB；先达到的限制生效。清空软件记录仅清原始日志、诊断缓冲及内存快照历史；清空个性化仅重置本机学习档案、会话学习记忆及相应学习规则授权。两者不互相删除，均保留导入规则、本机身份密钥、应用设置和先前导出的文件。

在完整模式中，已知副窗仅剩一条窄边时也可以与当前主窗一起参与评分。手动整理和自动档也考虑被普通窗口完全遮住的窗口。已标记需要保护的动态角落保留位置。窗口实际缩小后停在请求值之上时，先只约束此窗口。两个仍存在的同应用窗口分别出现一致下限后，才会给同类窗口采用该下限。新版整理日志同时记录强度与桌面分析范围，供回放使用。旧日志沿用平衡强度与原分析范围。

## 云端规则与本地应用

在「记录与导出」中打开数据目录即可找到 `compiled-rules.json` 模板。导出的 ZIP 包含当前生效的规则及本文，并包含部分本机学习档案，供诊断和回放使用，并非完整可恢复的个性化备份。云端可根据稳定的手动调整提出一份候选 JSON，用本地回放验证后替换同名文件。下一次整理读取新规则。编辑中的无效文件沿用进程内最后一份有效规则；移走文件恢复内置规则。

示例中的两串 24 位十六进制字符代表本机导出包中的 `AppKey`。相同显示器上每个应用键恰好匹配一扇可管理窗口时，这条配对规则才会生效。

```json
{
  "Version": 2,
  "MediaOverlap": 0.31,
  "AudioPeakThreshold": 0.02,
  "FragmentChangeThreshold": 0.08,
  "Pairs": [{
    "FirstApp": "AAAAAAAAAAAAAAAAAAAAAAAA",
    "SecondApp": "BBBBBBBBBBBBBBBBBBBBBBBB",
    "FirstSide": "left",
    "Overlap": 0
  }],
  "RolePairs": [{
    "FirstRole": "game",
    "SecondRole": "media",
    "FirstSide": "left",
    "Overlap": 0.31
  }],
  "AppSlots": [{
    "App": "CCCCCCCCCCCCCCCCCCCCCCCC",
    "Side": "right",
    "Width": 0.30
  }]
}
```

- `FirstSide` 可选 `left`、`right`、`either`。`Overlap` 的范围为 0～1，以较窄窗口的宽度为分母。个人习惯或配对规则可以在宽松桌面上支持叠放，实际露出、标题入口和移动代价仍参与评估。`MediaOverlap` 是有媒体证据时的默认候选；可靠的手动配对习惯优先。单凭媒体默认值，仅在横向空间紧张时为叠放让出空间。
- `Version` 兼容 `1`、`2` 与 `3`。除精确 `AppKey` 配对（`Pairs`）外，`RolePairs` 支持按实时行为角色（`game`、`media`、`passive`、`foreground`、`companion`、`any`）对新安装的游戏或播放器做通用主副排版；`AppSlots` 为单个应用提供缺省侧边（`left`、`right`、`center`）与相对宽度先验，并在手动整理与标准和完整自动整理中共享。
- 音频与资源采样通过进程父子快照自动向上归集浏览器或启动器子进程的音量峰值（兼容 `AUDCLNT_S_NO_SINGLE_PROCESS`）、CPU 与工作集内存。跨进程共享音频峰值单列为 `SharedAudioPeak`，系统保持显示器开启的请求记为 `DisplayRequired`，两者都不能定位某个窗口。同进程多窗有播放信号时，还需要窗口自身的画面变化才会据此判断媒体角色。暂停记录后，标准和完整档仅在内存中采样；手动 Smart 整理后最多再采样 20 秒。
- 开启画面变化采样后，如果副窗可见比例低于 25%，从最大可见矩形内取一块最多 160×160 像素的区域，在 16×16 网格上比较。`FragmentChangeThreshold` 指发生变化的网格点比例。连续两个可比较时段达到阈值后，整理保留副窗位置与这块区域。一次采样即使只有十六分之一的窗口可见也能提供证据。锁屏、中断、移动和鼠标落在采样块内会打断比较。每个时段都进入活动日志，即使几何位置不变。
- 新版 `plans` 记录包含该次的规则和决策输入，包括主副窗口、用于匹配角色的活动标签、被保护的区域、已验证的尺寸下限及应用槽位规则之前的个人偏好。缺失标签保持未知。用 `dotnet run --project tests/LayoutModel -c Release -- Recorder.zip candidate.json` 比较候选规则。旧日志缺失的行为线索保持未知；离线回放不包含原生窗口约束及后续视频尺寸修正。
- 分析时按会话留出记录，分别比较遮挡、主窗阅读尺寸、用户换边及整理后手动纠正。先用实际结果检查规则适用的窗口对，再扩大范围。偏好样本记录在本机密钥对应的安装中；清空软件记录或清空个性化均保留该身份密钥，因此已有导入规则的 AppKey 不因清理而改变。

## 验证

在仓库根目录运行 `dotnet run --project tests/LayoutModel -c Release`。追加 `-- path/to/Recorder.zip [candidate.json]` 可在本地回放手动、拖动手势及桌面变化触发的 Smart 请求，并关联 `adjustments-*.jsonl` 中的 `AfterRequest` 人工二次微调，在有对应手动修正的请求上输出候选规则与修正结果的横向中心/宽度归一化误差（`HorizontalReleaseDistance`，旧输出名 `PostArrangeRegret`）及纵向中心/高度误差（`VerticalReleaseDistance`，旧输出名 `PostArrangeVerticalError`）。有完整快照和受保护区域时，`ProtectedRegionsPreserved` 给出候选方案能否保住该区域；缺少证据的指标留空。每个请求分别按可缩放和固定尺寸两种假设输出目标位置，旧记录缺少可缩放字段时这两种结果构成敏感性检查。「保存快照」导出的 ZIP 也可以直接传给同一命令。回放使用当时记录的信号，输出的是重新计算的方案。原生窗口实际是否接受调整，可在快照的决策日志中按请求编号查看后续实测结果。

设计依据包括通过窗口切换推断任务关系的 [Taskposé](https://hci.stanford.edu/publications/2008/taskpose/taskpose-uist08.pdf)、对窗口局部进行独立观察的 [WinCuts](https://www.microsoft.com/en-us/research/publication/wincuts-manipulating-arbitrary-window-regions-for-more-effective-use-of-screen-space/)，以及记录应用级播放状态的 [Windows 媒体会话接口](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession)。评分阈值是本项目的工程选择。

## 行为学习

「摆放习惯」分别控制本机已学的摆放习惯与导入规则。「窗口切换习惯」按交接方向统计最小化、关闭、切回、共同使用、保留和未知。候选同时要求样本数、近期占比和最近结果一致。只有新学成的可靠最小化规则可选择自动启用。关闭需单独授权，旧授权沿用。证据不足时即使已勾选也暂停自动执行。详见[窗口行为学习](WINDOW_BEHAVIOR.md)。

开启「记录与导出」后的导出包附带 `SKILL.md`、`layout-guide.md`、两种规则文件和时间线。新增的 `behavior-*.jsonl` 由 `Session + Segment + Tick` 排序，事件包括应用可执行文件名、会话内窗口编号、进程启动时刻、前台、出现、关闭、隐藏、最小化与 WinWindow 发起的动作。观察到的外部变化可能来自用户、应用或系统。录制由用户控制，活动关键帧、整理请求和交互流可补全该窗口的原始身份。

行为候选文件的结构如下。示例中的应用名可以替换为日志中实际出现的名字。

```json
{
  "Version": 1,
  "Rules": [
    {
      "Id": "helper-handoff",
      "Name": "任务接手后收起辅助窗口",
      "SourceApp": "helper.exe",
      "NextApps": ["task.exe"],
      "Action": "Minimize",
      "RequireNewProcess": false,
      "DelayMilliseconds": 3500
    }
  ]
}
```

`Action` 支持 `Minimize` 和 `Close`。关闭需要指定下一项任务。`RequireNewProcess` 要求下一项任务的进程在源窗口获得前台后启动。`DelayMilliseconds` 可指定下一扇窗持续处于前台时的初始等待，范围 1500～30000 毫秒。省略时，最小化初始等待 2 秒，关闭为 4.5 秒。获得足够的本机样本后，实际等待以各条规则自己的数据为准。外部规则可以在「窗口切换习惯」上方导入和导出，摆放规则在「摆放习惯」中导入。单独导出窗口切换规则不携带原始学习资料或执行授权，详见[规则导出](WINDOW_BEHAVIOR.md#导出与重新导入规则)。

返回来源窗会重新开始一次访问，并重新计算启动与停留时间。切到无关任务会结束此前的交接。窗口仅隐藏或进入托盘时，日志保留实际观察到的状态，学习和回放将其作为动作类型未知的证据。最小化和关闭分别使用各自的窗口状态验证。

用 `dotnet run --project tests/LayoutModel -c Release -- --behavior recordings.zip behavior-rules.json [session]` 回放尚未参与拟合的会话。输出每条触发及观察到的后续结果，包括匹配的收起、迅速回到源窗口、未观察到收起和证据不完整。摆放回放也支持末尾的会话参数。

「保存快照」是独立的排查入口。它从点击时开始连续采集约 10 秒，并在桌面依次生成「第一版.zip」「第二版.zip」等文件，沿用已有文件并跳过占用的名字。时间线头部记录 智能整理和摆放学习模型的发布版本。包内摘要、时间序列和采集期间的整理决策可用于排查，窗口状态包含标题、位置、DPI、前台、层级、最小化、透明度与显示器边界。


### 手势过程、晚于 30 秒的调整与观察空档

离线分析报告的 `Evidence` 描述松手确认状态。即使端点是 `stable`，也要联查同一实例的试摆和 `PriorPlacement`，避免把回拖端点当作正向样本。仅有端点无法生成个人规则。

开启布局记录后，导出包里的 `gestures-*.jsonl` 保存逐次手势事件。用 `Session + GestureId` 关联同一次手势，用 `WindowId` 关联会话内的窗口实例。按住后原地松开、只动一两个像素、尚未通过稳定性确认的操作也会留下原始记录。窗口在松手前销毁、失去可用状态，或遇到暂停和退出时，已观察到的开始和结束原因可以保留。单有开始事件时，结束状态未知。

| 记录 | 能分析什么 |
|---|---|
| `start`、`release` 的 `Tick`、`Frame`、`WorkArea`、`Dpi` | Windows 报告的起止时刻与采集时的可见边框。结合两端工作区识别跨屏和 DPI 变化。 |
| `OuterPath`、`OmittedPathPoints` | 根据拖动中的位置事件最多每 100ms 取一个外框位置，相对手势起点记录时间。最多保留 96 点，超出后保留最新点并计数。外框可能包含不可见边距，应分别比较同一口径的坐标。 |
| `Prior`、`Change` | 同一窗口实例最近一次登记的布局请求、请求前和提交的目标框、到这次手势开始的毫秒数，以及有符号的 X、Y、宽、高变化。`ReturnedAxes` 记录哪些曾被系统改变的轴回到了原值附近（3 像素容差）。`StartedAtSubmitted` 可用来判断手动调整开始时窗口是否已经偏离目标。提交是否成功落位应查对应的 `plans.Actual`。 |
| `AutomationMarked`、`DroppedEvents` | 指示当时是否有自动操作标记，以及批次满后丢了多少原始事件。用 `adjustments` 的 `Outcome` 和 `SettledContext` 核对后续状态。 |
| `activity.FocusCoverage`、`focus-*.jsonl` | 保留时间区间、起始前台、实际观测的末端前台、带单调时刻的切换序列、各窗口的指针操作次数及漏记计数。可观察 A→B→A。首次采样、采样间断、钩子不可用、事件溢出、末端不一致等情况单独标记。暂停、退出、桌面不可用和导出时的末段写入 `focus` 文件。同一时段的导出截面可能与后续完整区间重叠，聚合时按会话和时刻去重。 |

较晚的调整可以关联到仍存活的同一实例。后续布局覆盖原请求，实例销毁、撤销、暂停、清空和桌面观察重置会结束对应关联。原来的 `AfterRequest` 保留 30 秒口径，稳定性指标继续使用已确认的手势。回放额外列出 `ObservedReleaseDetails`；新字段缺失的旧包表示未知。

点击「保存快照」时，即使日常布局记录已暂停，也会在快照的采集时段观察手势。启用快照回看后还可包含点击前最多 5 分钟的手势。窗口内有事件才生成手势文件，快照范围之外的轨迹点和早先布局关联会裁去。日常记录关闭时，这部分手势仅进入快照内存缓冲。详细的前台事件区间随日常布局记录导出。

回放还会汇总实际观察到的手动摆放次数。每轮的 `RecordedManualFollowups` 统计已确认的、同一窗口在关联请求后的手动摆放。`RecordedUndoOfThisRequest` 通过用户撤销的源请求编号关联。整段的 `WithoutLinkedRequest` 是没有关联请求的手动操作，包含开始新任务和独立摆放等情况。快照缺少手势记录时，手势总数留空。时间上相邻的手势可能另有目的；没有后续记录也不足以认定用户满意。对比新旧策略应同时观察手动介入、可读面积、可返回性和布局稳定性。


实际松手辅助若进入原生提交阶段，`plans` 与快照里的 `GestureTiming` 可用于比较预计算和临时求解。`WindowId` 是手动操作窗的会话内编号，`ReusedPreview` 表示松手校验通过、候选集参与了决策。`ReleaseToFirstGeometrySubmitMs` 从 Windows 报告移动或缩放结束的单调时刻计到第一个成功提交的几何操作，`ReleaseToGestureWindowSubmitMs` 只计算被手动操作的那一扇。未发几何请求或该窗未成功提交时，对应字段为空。屏幕实际绘制还取决于目标应用和桌面合成器。验证定时器后续采样的时间不能用来计算首帧到屏延时。

小型文字窗口在首次独立打开时取得一次摆放机会，记录会在对应窗口提示中写入 `InitialTextPlacement`。已进入阅读保护的窗口使用 `TextFocus`。候选方案中的 `attention-side-stack` 表示主窗口旁边上下排列两个参考窗口，可以查看它的评分和拒绝原因。个人收起规则遇到用户开启后台保持的窗口时，行为记录用 `dismiss-skipped` 和 `background-keep` 标记跳过软关闭。

## Smart v1.5 的请求与置信度

第 7 版布局决策在 `Signals.WorkspaceCause` 中记录调度时合并的焦点、窗口增减、几何、状态、层级或主动复查原因。`Requested` 表示程序要求复查；旧记录缺少原因时保留未知。候选中的 `InterventionWeight` 和 `GainThreshold` 描述同等可读性目标下的执行门槛，可与保持原位的成本比较。它们没有经过概率校准。

`Signals.Attention[id].Correction` 记录同一任务中有反向行为证据的 x、y、宽、高，以及每一轴的原提交值、人工松手值和反向程度。手势流的 `ReturnedAxes` 仍表示回到旧值附近的精确命中。两种证据应分别分析。`Signals.Placements[].AxisConfidence` 提供位置、宽、高的独立习惯可信度，旧回放缺少它时沿用当时的组级可信度。六秒仍可用于解释一次持续访问中的注意力变化，普通指针事件不会生成几何请求或补做上一次整理。

## Smart v1.6 的视频比例

整理请求的第 8 版可选字段 `Signals.VideoFits` 按会话内窗口编号记录沿用的内容宽高比和视口距外框的左、上、右、下像素数。`Signals.Video` 仍代表本轮可用的黑边测量。两者应分别解读。窗口被遮挡、开窗时跳过采样或成功去边后均可出现只有 `VideoFits` 的记录。旧记录不带此字段，独立重放时不能假设之前已验证去边。录入依据的页面标题不会写入这一字段。候选被现有无边比例排除时可见 `video-viewport-aspect`。外框是否兑现仍要核对实际回执。

## Smart v1.7 的首次落位与条件配对

`Signals.FirstPlacementWindow` 是本轮确认首次独立落位的会话内窗口编号。普通成员增减和焦点切换不能代替该证据。缺省时旧记录仍可用原有的 `InitialTextPlacement` 解释小文字窗。候选的可选 `CenterTieCost` 只影响已经具备独立几何收益的方案间排序；`Cost` 和 `GainThreshold` 可以单独解释是否值得调整。

在 v3 摆放规则的 `Pairs` 条目加上 `"OnlyWhenPaired": true`，只在已经观察到这两扇窗参与当前工作配对时采用左右偏好。后台共存、第三扇窗接手任务、应用内导航不会启动配对。旧规则和省略这个字段的规则仍可主动建议搭档。导入个人规则前分别留出完整会话核对；没有后续人工修正时，对实际减少的摆放次数保留未知。

## v4 个人规则、v9 决策与表面事件

通过「导入摆放规则」载入 Version 4 的 compiled-rules.json。原有 v1–v3 文件继续可用。导出包内的 SKILL.md 列出 Scenes、SurfaceRules、作用顺序与完整示例。随包的 analyze_recording.py 使用 Python 标准库，提供 analyze 与 compare 子命令。它能合并重叠的滚动导出，按会话处理整晚活动，以及逐请求对照两份引擎回放输出。

- Scenes 中首条匹配的规则生效，作用于前台显示器。触发值为 workspace、gesture、explicit。可选 ForegroundApps、ReferenceApp、MinWindows、MaxWindows 和 MinVisible 指定何时使用。ReferenceApp 须唯一、在前台后方且已有可见区域。MinWindows 与 MaxWindows 统计合格窗口数。Weights 中 Information、Switching、Continuity、Reflow、Personal 在 0–8 倍内调整对应成本；Intervention 在 0.125–8 倍内调整动作门槛。AllowResize 和 ReconsiderSettled 可覆盖默认规则。关闭导入可回到通用默认。
- MaxVisibleLoss 为原窗面积的比例。合格候选可以在预算内覆盖原来已露出的区域。SceneEffects 给出规则、参照窗编号、BeforeVisible、AfterVisible、LostVisible 和 MaxLoss。三个面积量都按原窗面积归一。新增露出不会抵消另一处刚丢失的内容。ActualSceneEffects 只在有可对账的后置帧时给值。旧版本、用户接手或身份丢失时保留缺测。应用启用前可回放检验，几何预测仍须与后续手动调整分开解读。
- SurfaceRules 项为 Id、HostApp、可选 ChildApp、MaxAreaRatio、Action。比例相对宿主窗面积，动作 local 或 task。先匹配宿主和邻近/归属关系，同类键需要额外的原生工具窗、点击或表面证据。独立通话仍可参与排布。长期记录以及短时快照里的 surfaces 事件分别记录 suppress、release 和可观测的 task 判定。窗口、宿主可能在开始录制前已存在，因此编号和键允许缺失。工作区帧的 LocalSurface 用于防止辅助窗口污染位置学习，旧帧缺失该字段时无法据此反推历史语义。
- 评价应分别报告匹配次数、有效几何变化、原可见区域损失、无关窗口变化、可归因的后续人工调整。一个快照多次导出、同一手势的多帧、持续驻留都不能充作独立用户偏好。长期记录无须增加键入内容或联系人姓名来支持这些指标。

离线模型也可用 --validate compiled-rules.json 核对导入格式。比较默认和个人方案时，可在会话参数后传入同一份观察规则文件。两次回放都只用这份文件选择观察对象，输出 EvaluationEffects，评分仍各自使用原方案。用 "*" 表示所有会话。随包 compare 工具提供共同样本数及原有可见像素的损失率和总损失；无共同样本时保持未知。

Smart v2.1 的请求可在 `Signals.Attention` 的各窗口读到 `ManualSide`（−1 左，1 右）。它来自一次明显的实际横拖，缺失表示没有记录到有效侧别。候选说明的 `existing-occupied-side-stack` 表示对侧有独立工作面、当前前台已足够可读。

## v2.2 的注意力与后台回放

`Signals.OriginSide` 来自同屏前一工作面的外框。值 -1、1 分别代表左、右，缺失表示没有记录到明确侧别。它不能测量眼睛注视的位置。`SceneEffects` 的 `attention-origin-left/right` 表示求解使用了继承证据，此证据也可能来自本次交接的同屏来源。`attention-side-transfer` 标记因违背工作侧而被拒绝的候选。`Attention` 中的 `RepeatedReversal` 按轴记录重复推翻的目标与松手值，候选的对应拒绝理由是 `repeated-manual-reversal`。对旧记录分别比较带时间顺序的操作和当时实际可用的字段。

v5 规则在 `Pairs` 中增加可选 `FirstWidth` 和 `SecondWidth`，数值是对应窗口占显示器工作区的宽度比例（0.18 至 0.88）。例如下列规则只描述 A 与 B 交接或共同使用时 A 的宽度。仅同屏共存、同应用多实例无法消歧，或正在逐层导航时，宽度保持未绑定。

```json
{"Version":5,"Pairs":[{"FirstApp":"AAAAAAAAAAAAAAAAAAAAAAAA","SecondApp":"BBBBBBBBBBBBBBBBBBBBBBBB","OnlyWhenPaired":true,"FirstWidth":0.66}]}
```

`ShadowReplay` 记录最近后台比较的结论，`Signals.ShadowRules` 记录此次决策实际使用的轴和候选策略。比较结果可能随多个请求重复出现，应回到原始回拖看是否有独立证据。旧导出没有这些字段。离线回放使用当时已下发的建议；历史文件无法验证新后台学习是否让真实用户少摆了窗口。

调整记录 v5 的 `TrialFirstGestureId` 指向同实例这轮试摆的第一个手势，`EligiblePlacementAxes` 逐项列出复核后可用于长期习惯的 position、width 或 height。空数组表示这次没有可用的轴，旧记录缺少字段表示未知。原始端点和系统提交位置继续分别保存。

## 按动手前的用途学习摆放

本地摆放样本沿用安装内应用标识、同屏搭档和工作区形状，可另存 `Usage`。同一对窗口在反复切换、后台搭档正在播放、前台正在播放和前台有原生文本插入点时，可以分别积累样本。播放优先于焦点切换，已确认的共同使用优先于文本焦点。原生插入点表示此时可接续文本操作，无法确定正在创作还是阅读。游戏、没有原生插入点的编辑器、无法归属的媒体会话以及只有窗口共存的情况仍可能没有用途证据。

调整记录 v6 中的可选 `StartUsage` 保存动手前采样的会话内前台 ID、已验证反复切换的搭档 ID、原生文本焦点和可归属到单一窗口的系统媒体播放 ID。只接受八秒内身份和前后台状态仍相符的活动采样。窗口几何、松手后位置、辅助吸附和后续切换不提供用途标签。开始画面需要有对应窗口，且搭档从开始到验证端点保持不动。使用过期、归属不明或缺失的样本会使此用途保持未知。可选的 `EligiblePlacementRegion` 记录本次可用的搭档区域格。求解请求中的 `Signals.Placement[].Usage` 表示本次采纳的匹配用途。

同一用途的样本按原有的独立时段和一致性门槛投票。同一轴缺少足够的对应样本时，旧的通用记录继续作为后备。宽度和高度仅从实际改过的相应轴学习，露出区域只统计可归因到本次编辑的揭露证据，能在左右位置不一致时独立生效。搭档相对顺序和重叠随位置票一起选择。旧缓存和旧录制未记录用途，继续提供通用证据。当前用途未知时只使用通用样本。

Smart v2.4 的普通候选可在 `Breakdown.Interruption` 查看已经计入总分的打断成本，以及 `Goal.DemandCost` 中的连续任务缺额。每窗的 `Signals.Attention` 可带 `RecentSystemPlacement`，表示观察时仍匹配上一笔提交框的近期程度。旧录制缺省为零。权重是经验估计，不能用来断定用户是否注意到了某次移动。导入场景的 `Weights.Interruption` 支持 0 至 8，缺省为 1；打字和权重衰减都不会排入新的自动整理请求。

第 10 版整理请求记录在 `Signals.BrowserBars` 保存候选窗口的会话 ID、估计宽高比、暗带几何置信度和检测结果。`unconfirmed-picture` 表示暗带缺少局部画面运动的佐证，`settled-fit` 表示已处理过当前尺寸，`confirmed-picture` 表示此次测量具备拟合资格。最终是否移动和是否达到目标，分别查看 Targets 和 Actual。快照不包含用于判断运动的像素。旧录制只有暗带数据时，新模型回放标作 `legacy-bars-only`，真实页面的运动情况仍然未知。

`Signals.VerifiedTaskRepeat` 为真表示本次观察仍符合之前已验证的工作布局，普通几何调整沿用原位。新确认的视频比例仍能单独进入浏览器拟合。旧档缺少这一标记，逐请求回放无法推断之前执行了新版方案会留下什么状态。


## 交互、触发和本地求解（Smart v2.6／摆放学习 v2.4）

五分钟快照的 `interactions-snapshot.jsonl` 每行一个事件。长期记录的 `interactions-*.jsonl` 按批写入，使用 `Session + Sequence` 关联和去重，`Tick` 是单调毫秒，DeliveredTick 和 DeliveredAt 记录回调处理时的单调时刻及 UTC 时间。点击位置是屏幕坐标；滚轮有符号增量保留方向，`Hit` 是命中控件，`Handle` 是目标根窗。滚动路由到前台时两者可以不同。系统报告的菜单和窗口显隐独立于全桌面采样，几何变化按窗口最多每 100ms 记一次，静止时不增加采样。插入点矩形是控件客户区坐标，仅表示可观察的位置变化。

整理请求第 11 版的 `Signals.ObservedChangeEvents` 引用调度器实际考虑的窗口集合、焦点、几何、状态或排序差异。一次请求最多引用最近 128 条差异，OmittedChanges 给出遗漏条数。原生通知和此前的输入属于上下文。独立开窗另有 confirmed-opening；手势沿用松手记录。局部卡片被识别时，`ContextPressEvent` 指向命中原窗口的右键按下，ContextReleaseEvent 在可用时关联松开。松开时指针可能已经位于新菜单上。只出现原生 show/hide 且没有分类证据时，菜单性质未知。没有后续几何提交的 keep 请求也可以查询。丢失的原生通知、回到快照起点之前的事件无法补齐。快照头部列出溢出边界，长期批次记录丢弃数，coverage 记录钩子可用性。

窗口记录原样携带可查询的应用名、可执行路径、启动时刻、PID、HWND、类名、标题和窗口样式位，进程和媒体记录保留原始来源标识。安装内的 AppKey 继续匹配已有规则。标题随窗口变化，不能单独证明是同一任务。销毁后无法验证的字段留空。长期记录只在开启后写盘，高频交互日志单独保留至多 30 天／128 MiB，防止挤占历史摆放样本。用户主动导出时带原值。旧数据缺失的原始字段不能还原。

本地求解从逐窗滚动和前台插入点连续移动估计搬动的打断成本。近期后台滚动还可以作为同屏参考窗的使用证据。个人模型只在原有手动摆放样本通过核实时用这些数据区分 ScrollReading 与 BackgroundReading 场景。候选成本可以回放；输入事件不能单独授权移动或训练几何偏好。

### 按下左键前，鼠标正靠近哪扇窗

标准档和完整档根据近期的鼠标移动，短时预测同屏一扇已露出的普通后台窗。自动整理若会移动该窗或遮住预计落点，会在提交前复核。移动鼠标本身不会发起整理。预测以窗为单位，命中只说明点中了同一扇窗，无法判断具体按钮、用户是否打算切换任务，或短暂保留原位是否帮到了用户。

在快照的 `interactions-snapshot.jsonl` 或长期记录的 `interactions-*.jsonl` 中筛选 `Kind = "pointer-prediction"`。每条对应一次被观测的物理鼠标左键按下。外层 `Tick`、`Point`、`Handle`、`ProcessId` 来自按下事件。窗口身份取当时命中控件所属的根窗。内层 `PointerPrediction` 仅使用按下之前已发布且仍有效的预测。长期记录暂停时，已开启的快照追溯和正在采集的快照仍可保留事件。

外层 `Frame` 是消息派发时读取的原始命中窗外框。长期录制的 `pointer-stream-*.jsonl` 保存完整的 `pointer-click` 和 `pointer-settled` 片段，独立保留至多 30 天、512 MiB。关闭自动整理和使用仅松手整理时，已启用的录制照常收集。点击通过 `PointerMotion.ClickSequence` 关联普通交互流中的 `pointer-prediction`。

`PointerMotion.Samples` 保留从开始移动到点击前或停稳的实际采样时刻和坐标。长段保留起点与最新尾段，并标记中段抽稀。`TravelPixels` 是采样累计路程。近 160 毫秒才进入实时推断，采样断档会使该段速度未知。源窗有独立的原始句柄、PID 和 DPI。停稳未点表示在观察窗内未收到左键按下，仍保存实际命中窗。它可能是悬停或较迟的点击。

`PointerMotion.Geometry` 保存工作区观测中的可见外框、DPI、工作区和上层遮挡。稳定桌面的几何可以长时间复用。窗口变化后、命中不一致或无法确定时，该字段留空。分析输出的 `PointerApproach` 按会话汇总轨迹、几何覆盖、命中率和提前量。`MotionSampleGapMs` 衡量相邻移动点的实际间隔，定时器请求间隔为 16 毫秒。

提交前因落点冲突而推迟布局时，另记一条 `pointer-layout-deferred`，保留决定时刻、预测窗口的句柄和 PID 及预计落点。可按会话、时刻和窗口身份与后续按下对照。这条记录只证明整理曾推迟，点击覆盖率和准确率均以实际按下为准。

| `Outcome` | 含义 |
|---|---|
| `hit` | 预测的根窗句柄和 PID 均与实际命中相同。 |
| `miss` | 有有效预测和实际标签，两者指向不同窗口。 |
| `abstained` | 实际根窗和 PID 已知，按下前没有有效预测。点击前台窗口也可能落入这一项。 |
| `unlabeled` | 实际根窗或 PID 未知，单列计数。 |

快照 `summary.txt` 的 `Covered/labeled` 为 (hit + miss) / (hit + miss + abstained)。分母包括记录到的前台及其他已知根窗上的左键按下，因此它衡量的是所有已标注按下中的预测覆盖率。`Correct/guessed` 为 hit / (hit + miss)。两项均排除 unlabeled，分母为零表示没有可评估的样本。

有预测时，`PredictedHandle` 和 `PredictedProcessId` 标识预测窗口，`PredictedPoint` 是当时估计的屏幕落点。`SampleTick` 为最近一次贡献轨迹的移动采样时刻。`FirstIssuedTick` 为同一段轨迹首次实际发布该目标预测的时刻。`LeadMs` 等于按下的 `Tick` 减去 `FirstIssuedTick`，连续更新同一目标不会重算起点。摘要给出命中样本的提前量中位数。复验时一起报告覆盖率、准确率和样本数，并查看快照的交互丢弃计数。旧录制和未捕获时段不提供这组指标。

### 拟合与回放个人鼠标习惯

```text
python analyze_recording.py fit-mouse Discovery.zip Validation.zip -o compiled-rules.json --report mouse-fit.json
dotnet run --project tests/LayoutModel -c Release -- --validate compiled-rules.json
dotnet run --project tests/LayoutModel -c Release -- --mouse-policy legacy Validation.zip > legacy.txt
dotnet run --project tests/LayoutModel -c Release -- --mouse-policy shared Validation.zip > shared.txt
dotnet run --project tests/LayoutModel -c Release -- --mouse-policy personal Validation.zip compiled-rules.json > personal.txt
python analyze_recording.py compare shared.txt personal.txt -o mouse-comparison.json
```

`fit-mouse` 保留首份导出中的其他规则。可用 `--base-rules` 指定起始规则。多个会话时留出最后一个会话，只有一个会话时按完整运动段顺序留出后段。工具按实际露出比例校准顶栏、左缘、右缘和正文四区的落点分布，从已观测的鼠标跨窗距离估计舒适和上限分位，并对制动比与三态线性模型做留出对照。分类和热区参数需在留出数据上通过对照。切换距离需要有足够的留出跨窗点击，并核对两个分位数的覆盖。距离上限只参与软计价。日志无法测出用户何时选择键盘切窗。

整理输入中的 `MouseFeatures`、`MousePhase`、`MousePoint` 和 `MouseProfile` 保存求解当时实际读到的证据。`Decision.Mouse` 和 `UnadjustedWaitMs` 记录调度器采用的概率及原等待。应用的 `--replay --mouse-policy` 和布局模型程序的 `--mouse-policy` 共用一个入口。三个策略选择使用同一请求的几何和已有非鼠标规则。回放比较候选结果，Windows 的实际提交时延和误点率仍由现场录制测量。

## 第 12 版整理请求

每组的 AxisCoverage 按 Ids 中从零起的 WindowIndex 保存 X、Y、Width、Height 候选值。Generated 是实际试过的值，Feasible 是至少有一个通过约束及反馈检查的方案含有该值。四个轴分别出现，不保证其组合是可行方案。缺字段表示当时没有完整观测。对保留原边界的候选，Held.Axes 表示试着恢复的坐标和尺寸，GainFromMoving 为保留原边界的成本减去对照方案成本。正值表示多动这些边界有模型收益，遇到约束则给出拒绝原因。接缝的评分单位是像素。

DividerRelease 保存完整模式参与求解的原始缩放起止框和工作区，实例由 GestureAnchor 关联。分析工具的 InterventionAssessment 同时列出提交、回执及可关联的人工补调；MissedAssistance 继续列出无提交或无请求的人工摆放。按相同会话、实例、坐标轴核对证据，旧包缺少候选信息时保留未知。几何上更接近一次手工松手，不能换算成实际节省了一次拖动。

v13 请求的 `Signals.InstanceUses` 用会话窗口编号记录求解前识别到的实例用途。v6 个人规则可在 `AppSlots` 用 `Use`，在 `Pairs` 用 `FirstUse` 和 `SecondUse`，可选值为 `reading`、`editing`、`playback`。两个端点可用相同应用键和不同用途。每个端点须在其显示器上唯一命中；旧规则仍按原有唯一应用键匹配。旧快照没有这一项，回放保留未知。用途来自当时可得的滚动、编辑或播放观测，单个应用可以随任务转换用途。

### v14 摆放偏好和历史松手距离

`Signals.Placements[].Bands` 保存有独立手动样本支持的横向中心、宽度和高度范围，单位为工作区比例。对应的单值是请求时从当前几何到区间的最近目标。旧请求只有单值，回放沿用当时的信息。原始手势轨迹、尺寸和每次松手仍完整保留。

分析报告 v2 的 `HorizontalReleaseDistanceDelta` 和 `VerticalReleaseDistanceDelta` 表示候选与基线到历史松手的距离差。负值代表更接近那次松手。`ObservedOnRecordedDesktop` 按会话内请求去重，统计记录到的人工补调和已确认撤销。没有补调计数时为 null。每个回放方案的参考区损失另见 `ReferenceEvaluation`，只在相同决策输入、观察基础和参考窗口上比较。判断是否真正减少手调，需要新版本使用后的记录。

### v15 任务意图及逐窗代价

有求解记录时，查看每个组的 `Task.Relations[].Purpose`、`Source` 和 `Task.Objectives`。关系的 `First`、`Second` 是 `Ids` 数组的从零开始的下标。目标数组与 `Ids` 同序。并读、交替、兼看分别记作 `read-together`、`alternate`、`keep-in-view`；证据不足时可以没有用途。未进入求解组的后台参照仍可在 `SceneEffects` 看到原有区域的损失和上限。旧记录或提前结束的路径可以没有目标数组。

`ReadableContent`、`PeerExposure`、`Ambiguity`、`BackgroundDrift` 和 `Motion` 是整理前冻结的代价参数，候选的实际分项成本见 `Candidates[].Breakdown`。与 `Selected`、提交记录和用户后续动作对照，才能分清场景是否命中、方案是否被采用以及用户是否再次调整。离线回放展示待测版本对相同输入的解释，保留历史记录自身的解释用于比较。

## v16 完整候选和算法信誉

每个参与搜索的组可含 `Portfolio`。`Rectangles` 是本组像素外框表，每行依次为 X、Y、宽、高。`Ballots[].Frames[i]` 指向组内第 i 扇窗的矩形，窗口身份对应同组 `Ids[i]`。`Order` 按前到后保存组内下标。整组几何与顺序相同的提案在 `Sources` 下合并。`Feasible` 表示通过求解约束，`Eligible` 还要求达到主动出手门槛。`Rank` 为加入算法信誉前的排序成本。`Representatives` 按来源给出代表提案下标，`WithoutReputation` 与 `Selected` 便于逐次核对信誉有没有改变选择。`Hypotheses` 给出双窗歧义的解释权重。绕过搜索的请求和旧版本可能缺少该组信息。

`Signals.SolverRatings` 保存决策前实际使用的信誉。决策后的证据单列于导出的 `solver-feedback-v1.json`，用 `RequestId` 连接，`GroupIndex` 指向原请求的组。`Edits` 记录用户改变的组内窗口、轴、起止值和容差，`Votes` 是各算法在这些轴上相对接近松手位置的程度。`Kept` 表示系统在该组没有提交几何或层级变化。长期记录最多保留最近 1024 次可归因纠正。暂停时的新样本仅在本次运行中参与学习，主动导出的当前快照可以包含追溯期内的样本。导出可能只覆盖反馈和请求中的一方。旧记录缺少反馈属于未知，不能解释为满意。

## v17 工作尺寸与可见面积

组内参与工作尺寸比较的窗口可在 `Task.Objectives[].WorkingSurface` 找到 `Width`、`Height`、`Value`、`Simultaneous`。宽高是本轮 DPI 下的工作目标像素；总量允许超过工作区。`Value` 记录该窗的使用权重，`Simultaneous` 表示下层对同时阅读成本采用的系数。结合候选外框、当时的窗口层级及工作区裁切，可比较各窗实际露出的面积与切回后的尺寸。已标注区域另见原有的区域指标。

`layered-workspace` 的完整坐标可从 `Portfolio` 解出。它可以和其他算法提出相同布局。中缝手势的 `divider-error-pixels` 是松手后尚未被搭档吸收的像素数，非零也可能代表可执行的部分联动。旧快照、单窗和连续导航等路径可以没有工作尺寸字段，离线回放仍可用旧现场重新求解。

## v18 双窗后续可达性

`Portfolio.Continuation` 记录组内主窗和搭档下标 `MainIndex`、`PeerIndex`，以及仅即时求解的 `Immediate` 和最后选择的 `Selected`。两个值均索引 `Ballots`。`RankBudget` 是相对即时评分允许的让步。`Reachability` 以求解时参与评估的候选下标为键。`Alternation` 表示两窗切到前台后均有模型所需的连续阅读区域。`CompareFromMain` 和 `CompareFromPeer` 保存可达的并读候选下标。指向自身表示无需移动，指向另一候选表示可保持前台外框、只平移一次后台，空值表示在模型及有限候选中未找到见证。

旧录制默认继续使用旧的单次决策。可对同一份记录执行以下配对重算。输出保持相同的 `RequestId` 和 `InputFingerprint`，可按 `CandidateGroups[].Portfolio.Continuation` 追踪状态和见证。现场执行和用户动作继续看实际回执、补摆与撤销。反事实终点未提交到系统。

```powershell
dotnet run --project tests/LayoutModel -c Release -- --without-continuation recording.zip
dotnet run --project tests/LayoutModel -c Release -- --with-continuation recording.zip
```

### 离线搜索与连续阅读区域

用 `dotnet run --project tests/LayoutModel -c Release -- --search-translations recording.zip` 对照同一份录制的正常结果与扩大搜索后的结果。工具对完整的手动或工作区快照额外尝试后台平移，沿用实时求解器的授权、目标和评分；每组最多尝试 192 次。配对行包含相同输入指纹、候选数量、两组坐标、层级及当前层级下的最大连续阅读区。两边分别报告参与后续可达性评估的组数，便于识别扩充候选触及原有预算的情况。保留没有变化的请求。坐标变化仅供研究，用户是否减少补摆仍需后续操作证据。额外搜索只编入回放工具。

新快照的 `LargestFragment` 表示所有可见像素中最大的连续轴对齐矩形；它能跨越切割算法的人为分界，也能跨越相接的显示器，不能穿过屏幕间隙或上层窗口。旧快照仍保存当时测得的碎片。后台切到前台后的可读性仍由两种层级分别检查。

Smart v3.7 的决策可在 `Signals.StandardWorkspace` 核对标准档的可动范围。回放仍以求解前的露出区域筛选可移动窗，并把其余窗口保留为遮挡物。未记录该字段的旧开窗决策沿用旧的单窗授权。

## v19 松手时的原始意图证据

有松手授权时，任务信号中的 `Release` 保存起止外框、工作区、手势类型和末端速度。`GestureAnchor` 关联本会话中的窗口。两扇窗的尺寸来自最终确认搭档后绑定的偏好，各轴可有不同的来源。窗口提示可附带按 DIP 给出的用途尺寸。`SingleWindowRelease` 标记仅可调整手下窗口的旧版权限。

离线回放可以在相同落点替换布局模型，重新比较原位、调整一扇窗和共同调整。旧档的 `GestureTarget` 只说明当时选过的几何终点。缺少原始移动证据时，新模型无法重建那一次手势。既有分栏的旧缩放记录仍可通过 `DividerRelease` 回放。

## 调度周期、求解输入与执行结果

长期导出的 `layout-lifecycle-*.jsonl` 和当前快照的 `layout-lifecycle.jsonl` 使用同一事件格式。按 `Session + LayoutId + Attempt` 关联 `plans-*.jsonl` 或 `layout-decisions.jsonl`。同一轮的指针重试沿用 `LayoutId`，尝试编号递增。空 `RequestId` 的生命周期事件仍可用于分析取消、等待或在求解前退出的情况。调度事件的 `Started`、`Tick`、`Due` 使用同一单调毫秒时钟。计划的 `RequestId` 继续作为本次布局、验证、撤销和手势反馈的关联键。

- `Timing` 分别保存调度等待、最后一次取样、证据准备、求解、提交与部分诊断构造耗时。原生提交内另记核验、层级和几何耗时。诊断对照求解发生在后台，只有跑过时才有 `BaselineMs`。松手预览记录计算排队、工作耗时、替换帧数和使用结果。时间字段为空表示该段未测或未执行。目标应用与桌面合成器的实际绘制时间仍未知。
- `Input` 包括生效参数、参考文档、构建、模型、工作区窗口、参与集合及对应的可见面积、求解上下文。完整窗口列表用于重建遮挡，`WindowIds` 与原始句柄并存。浏览器证据附来源、年龄和视口匹配，输入是决策时的观测。无规则覆盖的回放优先采用这个载荷，旧包仍可用历史回放路径。指定替换规则时保留旧回放的规则绑定逻辑，使用记录里的参数和参考文档。快照没有覆盖整个原生提交环境，回放目标是求解决策。
- `Execution` 每扇窗分别记录几何和层级。原生提交成功可能仍待验证。实测坐标和目标不同只说明差异，另有窗口已经离开观察范围、用户接手、验证队列溢出或关闭的结果。原位计划没有提交目标。候选组的 `Portfolio.Search` 保存去重规模、打分次数、生成轮数、淘汰原因和续局计算是否触及预算。
- `followup-*` 关联观测区间、原始窗口、能关联的点击或滚动、切回、松手和撤销。下一次有动作的提交、退出任务、切换录制或程序关闭会结束当前区间。区间上限为 30 秒。完整观察且没看到补摆、记录缺段和只能依据时间相关性的后续动作要分别解读。
- `timing-sample` 保存调度先验、个性化权重、真实续接间隔及删失。新版预测还记录 `RemainingRisk`（计划等待结束时尚未覆盖的续接概率）和 `RiskTolerance`（当前触发接受的概率）。分析工具按同一观测比较旧等待、通用等待和个人等待，属于离线时标对照。用户在改用其他调度策略后的真实行为需由安装后记录检验。
- 后台影子回放保存批次、来源请求和松手、排队和求解耗时、基线和替代目标以及发布的规则。规则被采用时可通过求解输入中的批次编号关联。行为学习事件补记规则的状态转移和等待参数变化。长期导出含行为拟合状态及本地时间模型。
- `layout-coverage.json` 保存实际打包的流、未能复制的轮换段、本进程轮换计数和诊断队列丢弃或写入失败。快照时间线头部保存诊断事件容量计数。分析脚本先汇总分会话、分流覆盖和计划、生命周期、实际验证的关联缺口，再报告时长分位数。

### 从应用执行离线回放

已安装运行时的标准版和自包含版均可从终端启动回放。PowerShell 可用 `Start-Process` 等待退出并保存原样输出。

```powershell
Start-Process .\WinWindow-win-x64.exe -ArgumentList '--replay', 'Recorder.zip' -Wait -NoNewWindow -RedirectStandardOutput replay.jsonl -RedirectStandardError replay-error.txt
```

追加 `--session-rollout` 到 `--replay` 与 ZIP 路径之间可连续回放。系统会在实际历史外框连续时传播反事实坐标，手动拖动、窗口消失或工作区变化时以新观测为准。焦点、输入和层序来自原记录，模拟不验证窗口是否接受原生提交。请求与原规则的逐步对照仍可使用原有命令。新增记录中的 `Signals.InteractionCells` 和 `Input.Context.InteractionCells` 保存有效的 4×4 交互分布。

## 个人规则 v8 与合成验证

v8 同时支持 `Mouse` 和 `AppSlots` 中的 `CenterBand`、`WidthBand`、`HeightBand` 及 4×4 `CellWeights`。两类参数可在同一份文件导入。先用 `propose` 得到经过回放的摆放规则，再将它作为 `fit-mouse --base-rules` 的起始文件，可以保留已有摆放规则。同应用的多个窗口可以按宽度明显分离或本次确认的打开关系区分。场景可用 `ReferenceApps` 指定多扇可唯一匹配的后台参照窗。已有 v1–v7 文件继续可导入。新录制的 `ClientClick` 来自 Windows 客户区边界。旧录制缺少这个字段时，点击不会用于学习热区。

```powershell
python .\export\analyze_recording.py propose Recorder.zip --replay-command .\WinWindow.exe --replay-command=--replay --rules-output compiled-rules.json -o evidence.json
```

按时间分开的发现集和留出集默认占约 70% 和 30%。报告保留每个候选的样本数和反例。只有实际移动或缩放过的轴才能为对应字段投票。同一次试摆在时间切分前合并。提供引擎时，先用 `--validate` 校验规则，再用同一批留出请求和参照测量比较默认和候选的结果。报告状态为 `passed` 时只写出留出回放中命中且有对应测量的规则。证据缺口记录在 `ReplayValidation.PendingRules`，移除这些规则后重新验证可导入的组合。多窗保护的候选需要在重复的主任务中观测到每个参照窗的实际操作，并在独立的留出段观察到同类共同工作。单纯同时可见的窗只为几何提供背景。省略引擎时，报告带有待评审候选，`ReplayValidation.Status` 为 `not-run`，`--rules-output` 需要引擎验证通过才产生文件。

静态和连续回放中的 `RecordedLayerReturns` 仅统计按会话与请求 ID 关联的历史切回，可用来查看用户在实际布局上做过的后续动作。

## Smart v3.13 的原位回执与分宽

- 同一 RequestId 的首条记录表示请求。存在 Actual 时使用完整回执及其最终 Outcome。kept-original 仍表示没有提交移动，不能计作移动成功。只有可读的原位任务在实际回读之后才可能复用。回放到下一步时，晚于该步的回执尚未生效。
- 连续回放只在模拟落点不同于历史命令时传播假设坐标。与实际提交不同的候选没有相应的原生回执，不能凭模拟坐标登记为已验证。旧记录缺失回读或发生截断时也保留这种不确定性。SettledSkip 只统计规划器确认跳过搜索的请求，重新比较后仍保留原位不计入。
- 在 Portfolio.Ballots 的 Sources 查看 horizontal-reading-pair 和 horizontal-reading-pair-fixed-peer。后者保持一扇窗的外框不变，改另一扇的横向位置或宽度。几何去重时多个来源可以指向同一个方案。
- 候选的 GainThreshold 仍用于和原位比较。删减候选出现 simplification-loses-benefit 表示主窗可读性、返回入口、手势或横向空间的缺额超过删减前的方案。该项有评分可供核对，但本次删减不能采用。

## Smart v3.14 与个人规则 v9

沿用上方的 `propose` 命令。可以一次传入多个 ZIP。脚本优先留出完整的后续会话，单次会话按时间切分。相同请求及重复导出的同一手势只计一次。旧版规则 v1–v8 仍可导入。没有新字段的候选仍用 v8，后续追加鼠标偏好会保留 v9。

| 规则 | 训练依据 | 生效边界 |
| --- | --- | --- |
| `Scenes[].WorkspaceEvent` | 只用请求时的开窗、新成员及工作区变化信号，区分 `opening` 和 `ongoing` | 仅限 `workspace`，跳过主动整理、松手锚点、交接和导航。具体的参照窗保护排在前面 |
| `Weights.Intervention` | 单窗落位后 30 秒内完整拖回会降低介入倾向。经核实保持原位后手动移到当时可行的对应轴会提高介入倾向 | 需要原始手势、可比工作区、回执和明确因果关联。未生成、被否决或未执行搜索的候选不投票 |
| `Weights.Continuity`、`Reflow`、`Interruption` | 部分回拉提高成本，同向推远降低成本。分别评估位移、缩放和两者一致的整体动作偏好 | 只用用户确实调整且系统刚改变过的轴。单次试摆链、自动化输入、层序变化和多窗提交不支持推断整体动作成本 |
| `RolePairs[].OnlyWhenPaired` | 以动手前的共同使用和角色为条件。以手动横移后的左右次序、重叠占较窄窗宽的比例为目标。辅助松手取辅助前的落点 | 已确认往返、角色唯一、非置顶且没有所属窗口。支持 `editing`、`reading`、`media`、`game` 等角色。角色规则不含应用选择器 |

在 `PersonalEvidence` 检查发现和留出会话、可归因的请求及人工落点。默认至少需要三次独立发现样本。角色验证要求发现阶段有不同的应用组合，留出阶段有新应用。检查 `AcceptedCandidates` 和 `RejectedCandidates` 的支持度与反例。导入前以 `ReplayValidation.ValidatedRules` 为准。

回放以同一会话、请求、输入指纹及缩放假设配对。对每条新规则再关闭该条重算，核对 `RuleBindings` 或 `SceneEffects`。在 `RuleCoverage[].HeldRequests` 查看相对两组对照中较优者的误差变化 `WorstDelta`。负值表示更接近手动落点。两种缩放假设取较差值，只算一次。角色换边或深度不符在 `RoleConflicts` 中列出。没有改善或测量不足的条目进入 `PendingRules`，剩余组合重新回放。实际减少的拖动次数仍需使用后续真实记录核对。

## Smart v3.15 的事件和会话指标

`Signals.WorkspaceCause` 保留旧标记，增记 `Added`、`Removed`、`ForegroundAdded` 和 `Restored`。新增的 `Signals.DecisionKind` 表示提交前的判断。只有 `Opening` 和 `Switch` 分别进入个人定价的 `opening` 和 `ongoing`。另有 `Departure`、`Restore`、`Navigation`、`Release`、`Explicit`、`Structural`、`Unknown`。旧记录缺少方向时保留未知，独立的首次落位或开窗来源仍可采用。混合变化不推定是谁打开或关闭了窗口。

`Groups[].Candidates[].Breakdown.AffectedWindows` 按组内位置、尺寸或层序改变的窗口去重，`AdditionalDisruption` 是纳入总分的额外代价。两项为零时省略。这里记录候选预计影响，实际结果还需核对回执。

分析报告每个会话的 `ProductMetrics` 只统计有前后桌面可核对的自动工作区或开窗请求，几何动作与层序、最小化分开分析。

| 想核对的问题 | 字段和分母 | 解释边界 |
| --- | --- | --- |
| 哪些动作被拒绝 | `ReversedRequests`、`ObservedReversalPercent`，分母为 `VerifiedGeometryRequests` | 已确认撤销或可归因的单窗完整拖回，同一请求只算一次。用户没动不表示满意 |
| 原位后哪些任务仍需帮助 | `FeasibleMissRequests`、`ObservedFeasibleMissPercent`，分母为 `SearchedKeeps` | 只计主窗实际保持且有搜索覆盖的请求。手动补摆至少有一轴可行而未选，无法保证整套落点都可行 |
| 补摆多少次 | `ManualCorrectionTrials` | 手势首尾可核实且有 30 秒内因果链接。按请求和试摆链去重 |
| 有没有动到任务之外 | `OutsideTaskWindowMoves`，覆盖 `TaskScopedRequests` | 实际坐标变化且不属于主窗、搭档、手势窗或导航路径的目标数。可能包含确实需要避让的窗口 |
| 是否反复重排 | `RepeatedRequests` | 同一组窗口连续两次已验证移动相隔不超过 30 秒，之间无已记录手摆。主副互换仍视为同一组 |
| 什么时候读到了最后一次落位 | `RequestToReceiptMs`、`FirstRequestToLastReceiptMs` | 分别按请求和连续操作统计 P50 与 P95。含回读等待，无法直接测出用户感知的稳定时间 |

结合 `GestureStreamsPresent`、`FullFollowupRequests`、`StreamCoverage` 查看覆盖。缺失分母或缺少手势流时百分比可能为 null。只有已核实撤销时仍可列出观察到的下限。按请求去重，不能把两种尺寸假设当两次真实使用。

## Smart v3.16 · 连续手动调整

- 同一窗口仍在手摆落点时，`Attention[].LastEdit` 保存相对快照的 `AgeMs` 和本次起手是否接在近期已确认落点上的 `Regrabbed`。简化信号的 `Release.DurationMilliseconds` 与完整手势时长一致，可还原上次松手到本次起手的间隔。旧记录缺项时不补造连续操作。
- `manual-resize` 和 `continued-adjustment` 表示主动保留松手结果。`manual-reveal` 表示只比较原位和无损平移。`manual-peer` 表示分栏另一侧刚由人摆好。接手本身不能证明用户想恢复哪一个轴。
- 复盘时先核对松手前的输入及外框，再查提交时刻和实际回读。逐条回放沿用现场起点。若上一笔误动被取消，下一步的起点可能不同，需另外按相同拖动距离或相同终点复验。

## Smart v3.16 · 从手势结束到窗口提交

`Timing.Release` 按一次真实手势传递。调度生命周期的 `queued` 事件也带有 `Detail.ReleaseTiming`。即使等待输入释放后重采快照，以下前五项仍描述第一次入队前的过程。

| 字段 | 区间 |
| --- | --- |
| EventToCallbackMs | 系统移动或缩放结束事件的时间戳到本进程接收回调。系统计时精度有限，未证明鼠标物理松开的时刻 |
| CallbackToMessageMs | 回调入口到整理线程处理对应的结束消息。事件身份无法对应时留空 |
| MessageToCaptureMs | 结束消息处理开始到准备抓取松手桌面 |
| CaptureMs | 松手时首次抓取桌面。立即派发时可能和 SnapshotMs 是同一次采集 |
| AfterCaptureMs | 首次采集后到送往调度器，含接手、纠正和学习证据处理 |
| QueuedToDispatchMs | 请求入队到本次派发，含必要的指针保护等待 |

`Timing.EvidenceParts` 将 `EvidenceMs` 分为工作区和可见性（WorkspaceMs）、窗口身份与当前任务（IdentityMs）、搭档与个人偏好（PreferencesMs）、构建求解输入（ContextMs）。这些分段不能和总项重复求和。`ScheduleWaitMs` 以原始触发时刻为起点，包含入队前的耗时。`Preview.Outcome` 的 previous 表示命中上一预计算位置，different-position 表示近似而非精确落点。以 Reused 判断是否真的复用。

分析报告的 `LayoutCoverage.TimingByTriggerMs` 按触发来源分开列出样本数、中位数、P95、P99 和最大值。只计算有值的记录。同一请求的提案和验证只计一次。旧版记录有生命周期时，利用同一 LayoutId 和首次 Attempt 的 queued 与 dispatch 还原 Release.EventToQueueMs 和 Release.QueuedToDispatchMs，缺失的中间耗时不补零。松手到首次几何提交仍看 ReleaseToFirstGeometrySubmitMs，开窗看 OpeningToFirstGeometrySubmitMs。提交不等于屏幕已经显示变化。

## Smart v3.17 · 本机参数画像和回放对照

开窗与普通切换各分单窗、双窗、三至四窗，共六组。依据求解前的主窗、搭档、近期操作、共同使用和监看证据确定名单，最多四扇。应用画像和反馈使用同一份名单。无关后台窗不占名额，显式导入场景优先。

只有完整回执通过核验，才保留这一轮。联合分宽、搭档单独横移也可以参加。提交前后要核对整组实例、目标、实际落点、工作区、缩放、层序和未动的窗口。用户在 30 秒内接手其中一扇被移动的窗，或对原位保留的方案补摆，最终稳定才比较。允许把搭档带到前台，其他独立窗口的相对层序和位置仍须稳定。已动窗口须能关联到原始请求、起点和提交落点。每轮只消费一次。

只用实际改动的轴对比。拉左边框改变宽度时不把连带的横坐标变化重复计票。只改搭档宽度，另一窗的几何和本窗未改的高度都不表示赞同或反对。原方案仍按整组代价比较，不能把不同候选的局部优点拼成一个无法执行的方案。

| 参数变化 | 检查的取舍 |
| --- | --- |
| 介入权重乘 1.2 或除以 1.2 | 介入门槛随之降低或提高，是否应保留原位 |
| 连续性代价乘 1.2 或除以 1.2 | 是否值得多移动 |
| 内容重排代价乘 1.2 或除以 1.2 | 是否值得改变尺寸 |
| 信息损失乘 1.15，切换代价乘 1.1 | 是否值得多保留共同阅读区域 |
| 切换代价乘 1.2，连续性代价乘 1.1 | 是否应少打乱已有的切换关系 |

中性参数是对照。改动名单外窗口或层序的候选不参加。超过 256 个可行方案、导入场景生效、救援或按当前参数复算无法重现实际选择时，放弃该轮。两组都给出同一个结果、用户没调整，或手摆与两组都对不上，都不投票。最近八次有辨别力的结果中至少四次胜出、胜率达到八成且最后一次仍支持，才可启用。按净胜次数选择一组，平票按预设顺序，最新反例立即让对应组退让。不叠乘，不以用户沉默确认。

本机学习开启时，Recorder 目录下的 `parameter-fit.json` 按六组各自滚动保存最多 32 条记录，合计不超过 192 条。第二版字段仅含事件类别、协作规模、UTC 日期编号、优于和劣于中性组的位标记和文件版本。旧版试验数据缺少协作规模，不参与新版拟合。读入或增加证据时排除超过 30 天的记录。关闭本机学习会停用；清空个性化会删除。角色方向和短时入口记忆不写入这个文件。开启诊断录制后，完整求解输入可含点击位置、手摆外框和行为提示，导出前应检查隐私。

「记录与导出」中，清空软件记录只删除本机原始 JSONL 及相关内存快照历史，保留本机学习档案；清空个性化重置本机学习的参数、样本及自动学习规则，保留原始记录、用户导入的规则、本机身份密钥和设置。两者都不会删除之前导出的 ZIP 文件，也不会改动当前是否录制的开关。

「摆放习惯」的本次统计仅在内存保留。先数能关联当前请求的自动开窗与切换，再数通过现场核验的请求、接手后的手动纠正和有效投票。纠正未投票分为现场或候选不符合条件、改动轴上没有差别、两种落点都不匹配。没有动作不计入纠正。重新打开该页可刷新，不需要开启诊断录制。

完整现场按每扇窗实际能力求解一次，旧式重建分别按可缩放和固定尺寸两种假设求解。比较时完整现场只与完整现场配对，重建不能缺少任一假设。替换规则和会话推演按原始句柄与会话编号的一一映射复用行为及入口证据。缺失、重复或相应窗口已经离场时不猜映射。

分析工具的 `ByTrigger` 分开列出普通自动整理、开窗和松手。查看 `FullFollowupRequests`、`CompleteFollowupReversals` 和 `CompleteFollowupCorrections` 时使用同一组完整观察请求。留意截断、采样中断和缺少手势流的会话。回放反映几何差异，无法替用户确认接受程度。
