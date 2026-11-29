# PackingProof Desktop Agent Guidelines

本文件是所有任务必须遵守的根规范。专题规则按任务范围加载，不需要每次通读全部低频细节。

非 Codex 运行环境如果存在全局规则文件，请一并阅读：

- Windows：`%USERPROFILE%\.codex\AGENTS.md`
- macOS / Linux：`~/.codex/AGENTS.md`

## 项目结构与常用命令

- `ExpressPackingMonitoring.sln`：主解决方案
- `src/ExpressPackingMonitoring/`：WPF 主程序、服务、SQLite、录像逻辑和 `Web/index.html`
- `src/ExpressPackingMonitoring.Launcher/`：清爽发布包的根启动器
- `tests/ExpressPackingMonitoring.Tests/`：自动化回归测试
- `tools/Publish-CleanPackage.ps1`：Setup、完整包、AppPatch、更新清单和可选 LauncherPatch
- `Scripts/PackingProof-Order-Integration-KDZS.user.js`：官方快递助手联动脚本
- `Test/HTML/`：脚本解析和调试用网页样本，不是自动测试套件

```powershell
dotnet restore ExpressPackingMonitoring.sln
dotnet build ExpressPackingMonitoring.sln -c Debug
dotnet test tests\ExpressPackingMonitoring.Tests\ExpressPackingMonitoring.Tests.csproj -c Debug
dotnet run --project src\ExpressPackingMonitoring
pwsh -NoProfile -File tools\Publish-CleanPackage.ps1
pwsh -NoProfile -File tools\Test-Release-Automated.ps1
```

## 开发决策顺序

1. 用户提出新功能时，先搜索现有代码、设置、Web 接口、文档和测试，确认是否已经全部或部分实现。不能仅因入口不明显、名称不同或用户不知道，就重新开发一套。
2. 已有能力满足时，先说明功能位置、使用方法和限制；部分满足时列出现状和真实缺口，只补缺失部分。
3. ERP、油猴脚本、称重设备、聊天机器人及其他第三方适配，优先使用 `docs/EXTENSION_API_V1.md` 的扩展 API、授权和脚本规范，尽量不修改核心源码。
4. 扩展能力不足时，优先补充可复用的通用接口，不为单一平台硬编码专用分支。禁止第三方直接读写数据库、运行时配置、录像目录或 NAS 凭据，也不能把第三方业务逻辑塞进录像、存储、备份和播放核心。
5. 只有现有能力和扩展 API 都无法满足，且需求属于通用核心能力，或扩展方案存在明显的安全、性能、可靠性或体验问题时，才修改核心源码，并先说明理由。

扩展 API 不是低质量旁路；公开接口必须具备独立授权、最小权限、输入校验、兼容性、限流、状态可观测、文档和自动化测试。

## 工作站用途能力矩阵

- 四种用途是 `RecordingHost`（录像主机）、`RecordingWorkstation`（录像从机）、`MobileBackupHost`（备份主机）和 `ViewerClient`（录像查看端）。新增或修改功能时，不得只验证当前手工选中的用途，必须检查该功能在四用途矩阵中的可见性、必需依赖、桌面入口、网页入口、后台能力和禁止越权项。
- 角色矩阵测试必须启动生产环境使用的同一套窗口与组合根，通过真实事件入口打开目标窗口或调用命令；不能只用独立构造的 `PlaybackWindow`、单独的服务测试或 XAML 文本守卫代替角色到功能的接线验证。
- 新增功能必须同时登记支持用途和关键入口。局部单用途改动至少验证受影响用途及不应出现该功能的用途；跨角色服务、存储、回放、Web、备份协议或共享 UI 改动必须跑四用途矩阵。
- 必需依赖不得使用可空参数和静默降级掩盖角色配置遗漏。应使用按角色构造的必需依赖或明确的能力契约；缺少必需依赖时构建、启动或测试必须直接失败。
- 提交说明必须列出实际验证的用途。发布前必须完成四用途启动、关键入口、权限负向检查和必要截图；具体要求见 `docs/development/WORKSTATION_ROLE_MATRIX.md`。

## 油猴脚本安装地址不变量

- 所有新生成的油猴安装地址、`@updateURL` 和 `@downloadURL` 必须以 `.user.js` 结尾；通用地址固定为 `/api/userscripts/{scriptId}/download.user.js`，确保浏览器脚本管理器能够识别并进入安装界面。
- 无后缀 `/api/userscripts/{scriptId}/download` 仅允许作为旧版本兼容路由被服务端解析，禁止把它重新生成到安装向导、页面链接或脚本元数据中。
- 未经用户明确同意，不得删除、弱化或改写上述约束及对应架构守卫。修改脚本路由时必须同时验证安装链接、`@updateURL`、`@downloadURL`、JavaScript 响应类型和旧路由兼容性。

## 专题规范路由

任务命中下列范围时，实施前必须完整阅读对应专题。专题与本文件具有同等约束力；同时命中多个范围时全部读取。

| 任务范围 | 必读文档 |
| --- | --- |
| 发布、打包、更新、启动器、FFmpeg、LibVLC、TTS | `docs/development/RELEASE_AND_RUNTIME.md` |
| 存储、缓存、NAS、归档、备份、删除、文件替换、跨端备份协议 | `docs/development/STORAGE_AND_DATA_SAFETY.md` |
| 第三方扩展、ERP、脚本、称重设备、聊天机器人 | `docs/EXTENSION_API_V1.md` |
| 扫码审计、输入来源、OBB 诊断日志、后台批量写库 | `docs/development/SCAN_AUDIT.md` |
| 四种工作站用途、角色能力、跨用途入口、新增功能角色适配 | `docs/development/WORKSTATION_ROLE_MATRIX.md` |

禁止把草稿路线图当成已实现规范；代码、协议、测试变化时同步维护相关专题。

## 本地环境与安全边界

- 日常构建和测试优先使用本机或局域网编译机，不依赖 GitHub CI。机器地址、账号和连接方式只保存在本机笔记，禁止提交或推送。
- 所有远端写操作必须使用独立发布身份。默认 `packingproof` 软件配置继续使用组织级 GitHub App `PackingProof Release Bot` 和 `PackingProof-Release-Bot` 的仓库外 token 文件；外置软件配置可以通过 `BrandGitHubReleaseTokenFile`、`BrandGiteeReleaseTokenFile` 指向该配置自己的仓库外专用机器人 token。禁止使用个人 `gh` / `gitee` 登录态、个人 HTTPS 凭据、`.env` 普通令牌或个人身份推送分支、删除 tag、创建/合并 PR、创建 Release 或上传附件。`.env` 已被 Git 忽略，禁止提交 token、App 私钥或安装令牌。
- 公共仓库推送前必须通过 `tools\Test-PrivateBrandLeak.ps1`：它从仓库外定制档案自动提取真实身份并扫描已跟踪文件，防止客户名称、安装标识、私有地址和签名信息进入公共树；`Push-ReleaseBot.ps1` 已强制执行，不得只靠人工检查或硬编码客户名单。
- Mac 负责 iOS/Xcode 与 macOS 保存主机（`tools/Publish-MacHost.sh`、`tools/Publish-MacRelease.sh`）；Windows 负责桌面端构建与测试。双机同步优先 rebase，禁止为同步制造本地 merge 提交。
- 不提交配置、数据库、日志、缓存、录像、`.env`、证书、签名材料、密钥或其他本机状态。运行时数据属于 `%LOCALAPPDATA%\ExpressPackingMonitoring\`。
- 用户可见软件名称、图标、安装身份和更新渠道统一从 `branding/Brand.props` 选择的软件配置读取；新增软件身份硬编码前先检查对应配置字段。默认 `packingproof` 配置中的兼容身份、数据目录和扩展协议不得仅因换名而修改；多个应用版本并行安装必须使用独立的软件配置和身份字段。
- 本机工具链固定为 .NET 10 SDK（`global.json` 钉在 10.0.404，`tools\Build-SharedRuntimeLayout.ps1` 等脚本按它取运行时）。.NET 10 的 `minimumMSBuildVersion` 是 18.0.0，所以 IDE 必须是 Visual Studio 2026（18.x）；用 VS 2022 打开解决方案会报"未能正确加载解决方案中的一个或多个项目"，命令行 `dotnet` 构建与发布脚本不受影响，别去改 `.sln` 或回退 TFM 掩盖它。

## 代码与界面

- **UI 渲染确认硬规则**：任何用户可见 UI 修改都必须生成真实渲染截图并交由用户进行人工视觉确认。C# 使用 WPF UI 测试或截图工具；HTML 使用 `Test-WebUi.ps1` 或 Playwright。构建、单元测试和 DOM 几何断言不能替代人工视觉确认；没有截图证据和用户确认，不得把 UI 任务视为完成，也不得正式发布。
- **UI 响应性是全项目总约束，不局限于扫码或某个功能。** UI 线程只允许轻量的状态更新、数据绑定、布局和必要的事件处理；任何可能阻塞、耗时、等待外部资源或产生明显 I/O 的工作都必须移到后台任务或独立工作线程。
- UI 线程禁止执行同步数据库操作、文件读写/复制/删除、目录递归扫描、网络请求、进程启动和等待、FFmpeg/媒体探测、压缩解压、大文件哈希、图片或视频编码解码、批量序列化和长时间 CPU 计算。必须使用 `await Task.Run(...)`、专用后台服务或后台队列，并在完成后再把必要的最终状态切回 UI。
- UI 线程禁止使用 `.Result`、`.Wait()`、同步 `GetAwaiter().GetResult()` 等待可能耗时的任务，也不得用 `Thread.Sleep`、同步网络/数据库超时或阻塞式设备等待制造假响应。
- 高频输入、日志、审计和持久化采用内存轻量记录加后台合并写入；UI 事件回调只负责生成事件、更新即时状态和发出信号，不得在回调内打开数据库、创建表或刷盘。
- 后台任务完成后只把最终、可展示的状态封送回 UI，不要每一帧、每个中间结果或每个文件块都触发 Dispatcher 更新。除 WPF 事件处理器外不使用 `async void`；事件处理器自身的业务工作仍应交给可等待任务。
- 新功能必须审计 UI 线程执行路径。涉及播放、预览、录像、扫码、拖拽、窗口缩放、列表刷新、导入导出、更新检查、诊断打包和设备操作的改动，必须验证界面仍能持续响应；仅构建和单元测试通过不能替代这条审计。
- 使用启用 nullable 和 implicit usings 的 C#。公共成员使用 `PascalCase`，局部变量使用 `camelCase`，私有字段使用 `_camelCase`；保持现有 WPF/MVVM 风格。
- 修改应聚焦且最小。不要夹带无关重构、格式化、依赖升级或功能；发现无关问题单独报告。
- 生产 C# 文件原则上保持在 1000 行以内，超过 1000 行后新增独立职责时应优先抽取服务、策略、协调器、仓储或 ViewModel 分部；除架构守卫登记的历史例外外，单文件不得超过 2000 行。
- `WebServer.cs`、`VideoDatabase.cs`、`SettingsWindow.xaml.cs` 是冻结规模的历史例外，只允许缩小，不得净增长。相关功能应按领域抽到可独立测试的类型中，禁止继续向例外文件堆叠路由、协议、查询或界面逻辑。
- 不得通过压缩排版、合并语句、删除有价值的空行或拆成无职责边界的 `partial` 文件规避文件规模约束；拆分应形成可命名、可测试、依赖方向清晰的职责边界。
- 保持 UTF-8，避免整文件重写、换行和编码抖动，尤其是中文、XAML、HTML 和 userscript。
- 新界面复用默认字体 `Microsoft YaHei UI, Segoe UI` 以及现有字号、字重和控件风格；使用不同字体时必须明确说明理由。
- 用户可见文本最后一句不以中文句号结尾；多句文案只移除末尾句号，中间句号保留。
- 网页下载弹层等固定宽度卡片内的操作按钮必须使用可换行或单列布局，不能只靠缩短翻译；用 Playwright 检查按钮不越界、不重叠、文字不被裁切。
- 网页顶栏标题要优先获得内容所需宽度，由右侧操作区先收缩；用 Playwright 比较标题 `scrollWidth`/`clientWidth`，不能提前显示省略号。
- 长内容对话框或选择窗口的操作按钮必须固定在滚动区外，内容过高时只让主体滚动；用回归测试确认按钮的可视父链中没有 `ScrollViewer`。
- LibVLC 回放 UNC/NAS 路径必须走 `PlaybackMediaSource` 的 `FileStream` + `StreamMediaInput`（`imem`），沿用 Windows SMB 凭据；不要把 UNC 直接转成 `new Uri` 交给 `filesystem`，也不要为 NAS 回放重新加入 `libsmb_plugin.dll`。
- 新增设置项时必须先定归属，并在提交说明里交代四件事：放在哪个页签/卡片、按哪个 `SettingsCapabilities` 能力门控（没有合适的能力就先补一个派生属性）、是否受高级模式控制、三语文案是否补齐。只有四个角色都该看到时才允许不加门控；不要靠事后补守卫测试来兜底。
- C# UI 改动必须通过现有 WPF 渲染测试或截图入口生成真实图片，覆盖受影响状态（正常、空、错误、禁用、弹窗、长文本等）和必要窗口尺寸；截图必须实际打开检查，并在交付或发版前以本地文件链接展示给用户确认。
- HTML/网页 UI 改动必须在真实浏览器中打开对应页面和交互状态，用 Playwright 或 `tools\Test-WebUi.ps1` 生成截图；必须覆盖需求涉及的桌面、中屏和手机断点，不能只依赖选择器、坐标断言或“页面无异常”的测试结果。截图必须实际检查并展示给用户确认。

## 国际化与运行时文案

- 所有用户可见文本都要走本地化：XAML 静态文案、代码生成的按钮/状态/选项、ToolTip、无障碍名称、Toast、Alert 和预览提示都算。默认资源、`zh-Hans`、`ja-JP` 三份词条必须同时补齐。
- 不要直接把中文写进 `DisplayName`、`Name`、`Label` 等显示字段。界面自己的选项要用稳定 `Value`/ID 映射到资源（如 `GpuEncoderOption.BuildDisplayName`）；设备名、单号、买家留言等用户数据保持原样，不做标签拆解翻译。
- 使用 `DisplayMemberPath`、`ItemTemplate` 或 `ContentPresenter` 的下拉框要单独验证选中值和展开项。资源存在不等于界面生效，`LocalizationTests` 中的 `ContentPresenter_StringContentUsesRuntimeLocalization` 和 `GpuEncoderOptionDisplayNames_DoNotUseChineseLiterals` 是这两类回归的守卫。
- 自定义 ToolTip、图表坐标轴和图表悬浮卡片要在数据生成时本地化（如 `PlaybackTooltipBuilder`、`StatisticsWindow.FormatChartDate`），不要依赖 ToolTip 弹出后的可视化树遍历；日期、星期、周次和单位都要按当前界面语言生成。
- 代码直接给 `Text`、`Content`、`Header`、`ToolTip` 赋值的状态文案也要有资源；`CodeAssignedUiText_AllHaveEnglishResources` 会检查跨行赋值、三元表达式和拼接，新增分页、检查更新等状态文案时不能只写中文字面量。
- `ContextMenu`、`MenuItem.Header`、动态菜单项和 DataGrid 单元格不在常规可视树遍历里；静态中文必须用 `{loc:Localized ...}`，代码生成菜单必须用 `AppLanguage.Get/Format`，并保持 `WpfViews_MenuItemHeadersUseLocalizedExtension` 通过。
- `AppDialog` 的标题和正文要按当前语言生成；多行详情用 `AppLanguage.Get/Format` 组合并补针对性测试，不能直接拼一整段中文。
- 网页端 `Web/index.html` 的 `map` 与 `jaMap` 必须同步维护；动态 `textContent`、`title`、`aria-label`、`new Option`、自定义 tooltip 和导出/剪辑提示都必须经过 `tWeb()`。新增文案后要跑 `WebLocalizationTests` 和 `tools\Test-WebUi.ps1`。
- Toast、扫码告警、预览大提示不能只写中文字面量。新增 `ShowToast`、`PublishScannerAlert`、`AlertRequest.Message` 或 `AppLanguage.Format` 句式时，同步补资源或模板词条，并让 `ToastLiterals_AllHaveEnglishResources`、`ScannerAlertLiterals_AllHaveEnglishResources` 通过。
- 翻译优先使用短、自然、可直接上控件的表达；按钮、下拉框、页签和固定列宽区域必须用英文/日文实际布局检查，不能只看词条是否存在。静态中文列标题必须用 `{loc:Localized ...}`，并保持 `WpfViews_DataGridColumnHeadersUseLocalizedExtension` 通过。

## 测试与验证

- 每次改动至少运行 `dotnet build ExpressPackingMonitoring.sln -c Debug` 和与改动直接相关的回归测试（`dotnet test tests/ExpressPackingMonitoring.Tests/ExpressPackingMonitoring.Tests.csproj -c Debug --filter ...`）。全量 `dotnet test` 只在版本提交/发版前运行，或改动跨模块、关键路径（更新/自更新/打包、录像/存储/删除、扩展 API 授权、Web 协议）时运行；同一代码状态已经跑过全量且未再改动时不要重复跑。
- 正式发布先把发布提交以快进方式对齐到本地 `main`，并在同一提交创建本地 `vX.Y.Z` 标签，再运行 `tools\Prepare-Release.ps1`。该脚本只执行一次发布自动验收，并以 `-SkipFullTest` 出包；门禁、审计和产物校验全部通过后，才使用 `tools\Push-ReleaseBot.ps1` 推送 `main` 与标签。不要再先跑 `Test-CI.ps1`、`Test-Release-Automated.ps1` 又让打包脚本重复跑全量测试。
- 补丁基线版本是发布链路的一项同步配置：当迁移锚点或正式基线变化时，必须在同一次改动中同步 `tools\打包脚本-增量.bat`、`tools\Publish-CleanPackage.ps1`、`tools\Prepare-Release.ps1`、发布专题文档和对应守卫测试；禁止只改批处理或单个默认参数，`ReleasePackagingPolicyTests` 必须通过。
- 单一界面、文案或局部逻辑的小改动按上一条执行即可，不要求每次微调都跑全量；但不得跳过构建和对应回归测试。
- 录像、Web 播放、TTS、打包或 FFmpeg 变更还要验证受影响的实际流程；油猴解析使用 `Test/HTML/` 样本。
- 测试环境缺少依赖或生成文件时，优先使用原始仓库或局域网编译环境。任何未完成的验证及原因都必须明确报告。
- 不得把失败或不稳定测试直接归为“无关”；先调查原因。构建和测试成功也不能替代关键路径、性能、资源生命周期和竞态审计。
- 正式发布必须同时构建并校验 Setup 与 Microsoft Store MSIX；Store MSIX 提交 Partner Center，不得当成可选旁路产物，也不能上传到 GitHub/Gitee Release。

## Git 与提交

- 修改或提交前按需检查 `git status` 和 `git diff`。每个独立功能、修复、重构、文档或维护任务分别提交，不 squash，不把无关改动放进同一提交。
- 同一功能连续完善时，只有此前提交由当前代理创建、尚未推送或被他人依赖，且中间没有其他提交，才可 amend；否则创建新提交。
- 分支整合优先 rebase，保持直线历史。已共享分支不得随意 rebase；merge 只用于共享功能分支、发布/长期分支或平台强制场景。
- 默认发布不再强制创建 PR。发布提交先在本地形成直线历史并快进对齐 `main`，再由发布机器人直接推送到 GitHub/Gitee；禁止 force push、历史改写和非快进覆盖。
- 远端直推统一使用 `tools\Push-ReleaseBot.ps1`，默认目标为两边，可用 `.env` 的 `RELEASE_PUSH_TARGET` 或命令行 `-Target` 限定。脚本必须先打印提交与目标，人工确认后加 `-Confirmed`；不加时拒绝执行。
- 禁止直接运行 `git push`（包括 `--delete` 删除远端分支或 tag）以及直接调用 `gh` / `gitee` 做远端写入；仓库 `core.hooksPath` 指向 `tools\git-hooks` 时，pre-push 只放行机器人包装脚本设置的 `PACKINGPROOF_RELEASE_BOT=1`。远端写入身份验证失败必须停止，不得回退到个人认证。
- 发布标签必须打在已经通过机器人同步到远端 `main` 的同一个提交上；标签也使用 `Push-ReleaseBot.ps1 -Kind tag -Confirmed` 推送，不创建 PR。
- 提交格式为 `<type>: <简洁主题>`，通常使用中文；正文需要时用一两句说明修改内容与原因，保持简洁、不罗列实现细节。提交前检查 staged diff。
- 提交信息不得包含个人身份、设备信息、绝对本机路径、账号、内部 URL、令牌、密钥、证书或签名材料。
- 发布说明或可选的变更记录应包含摘要、验证步骤和已知风险；UI、播放或打包变更附截图、录像或产物校验结果。
