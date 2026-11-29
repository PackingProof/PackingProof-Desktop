# 增强面单识别（YOLO-OBB）

增强面单识别是可选的摄像头识别路径。开关打开后：
- 倾斜面单增强与二维码识别互斥：两个开关二选一，打开任意一个会自动关闭另一个；历史配置同时开启时默认二维码优先，升级后保持二维码、关闭增强识别。

YOLO-OBB 默认随应用发布：主程序依赖
`ExpressPackingMonitoring.Vision.Contracts`，ONNX Runtime、DirectML、模型加载和输出解析位于
`ExpressPackingMonitoring.Vision.Obb`。默认构建、测试和发布都包含 YOLO11n OBB 模型；
只有明确需要精简包时才排除：

```powershell
pwsh -NoProfile -File tools\Publish-CleanPackage.ps1 -VisionObb exclude
```

也可以运行 `打包脚本-增量.bat <版本> 0.0.84 novision`。显式排除时设置页隐藏相关选项，
普通 ZXing 识别、倾斜码重试、扫码枪和录像流程不受影响。注意 `org.k2fsa.sherpa.onnx`
仍可能为本地语音功能携带另一份 `onnxruntime.dll`；它与 YOLO 功能包无关。

默认包含视觉功能包的本地验证：

```powershell
pwsh -NoProfile -File tools\Test-CI.ps1
pwsh -NoProfile -File tools\Test-Release.ps1 -Configuration Release
pwsh -NoProfile -File tools\Test-Release-Automated.ps1
```

显式传 `-VisionObb exclude` 时不会编译或引用
`ExpressPackingMonitoring.Vision.Obb`，OBB 专属测试会从测试工程排除；
普通扫码、业务规则、WPF 和 Web 测试继续执行。

1. 从摄像头完整画面中按用户设置的识别区域裁出局部图像，只把这块图像送入
   双类别 YOLO-OBB 模型，同时输出 `Waybill` 和 `Barcode`
2. 模型定位面单和条码后得到旋转框，并把检测坐标加回识别区域偏移，恢复为完整画面坐标
3. `Barcode` 四个角必须全部位于至少一个 `Waybill` 旋转框内，否则不进入解码
4. 先按对角线阈值过滤，再按 `Barcode` 置信度、`Waybill` 置信度、画幅占比、条码/面单面积比和中心位置评分，**每帧只选一个最高分候选**送 ZXing，不再对 4–6 个候选逐个解码
5. 裁图前保持长边不变，并把 Barcode 短边扩大 `5%`（默认值）；旋转框离最近的 90°
   不超过 `1°` 时直接裁轴对齐外接框并快速解码，超过 `1°` 时按旋转矩形做仿射裁正
6. 裁正后的 Barcode 长边左右各补 `8%` 纯白静区，再交给 ZXing；
   不增加第二次扩框裁图或重复解码
7. OBB 裁正图已经按长边摆正，只跑水平方向解码，不再尝试 4 个方向；小角度快速解码失败后直接放弃该候选，不使用慢速扫描或整帧兜底
8. 双类别模型只解码通过面单包含校验的 Barcode，不再把整个 Waybill 当作条码候选；
   当前帧完全没有 Barcode 类检测时，回到取景框普通 ZXing 兜底
9. 只要检出过 Barcode（即使偏出面单、小于阈值或解码失败），就不再走普通 ZXing 兜底，
   避免把画面里其他包裹的码读进来
10. 把 Waybill 旋转框画在预览画面上；Barcode 不画完整框，只沿最长边绘制一条蓝色线。
    长边偏竖直时固定选择左边，偏水平时固定选择下边

开关关闭时完全不加载模型，也不执行 OBB 推理。

增强模式只处理固定识别区域，不再把整帧送入模型。它会复用原有取景框的裁剪与
旋转换算，模型输出坐标再映射回完整预览画面，避免区域外相似面单造成误识别。

识别区域本身按增强开关显示两种样式：

- 关闭增强识别：保留原来的完整虚线框
- 开启增强识别：不画完整边框，只显示四个圆角 L 角和四边中点短线
- 解锁编辑取景区域时：恢复完整可拖动框和四角把手

模型检测到的面单和条码仍按完整旋转框绘制。OBB 框在两次检测之间做插帧平滑移动，丢失后立即开始 300ms 渐隐并从画面移除；不做按旧速度继续外推。OBB 推理和 ZXing 解码使用独立后台 worker。实时档 OBB 不设人为频率上限，硬件能跑多快就跑到多快；标准档限制约 4 FPS，间歇档限制约 1 FPS。实际 OBB 刷新率由推理耗时决定（本机反馈 P95 约 271ms 时约 3.7 FPS），硬件跟不上时只丢旧帧，不会阻塞 ZXing。4 FPS 不是条码识别上限。

智能跟随只考虑 `Waybill`。即使当前解码命中的是 `Barcode`，也会通过包含关系映射回
对应的 `Waybill` 后再执行放大，避免把细长条码框当成放大目标。

智能放大框与默认放大框之间切换时，两个框各自直接定位到正确位置后交叉淡化：
面单丢失、回退默认框使用 `1000ms`，面单重新出现、切入智能框使用 `500ms`。
一个淡出时另一个同时淡入，不再从旧矩形平滑缩放到新矩形。面单持续存在时的位置
跟随仍保留平滑移动。

检测框使用轻量级短时轨迹跟踪：同类别内按预测位置、框重叠率和尺寸做最多
`6×6` 的一对一匹配。目标短暂遮挡后，轨迹会保留 `1.5 秒` 并按速度预测位置，
重新出现时优先接回原框，避免两个面单交换身份或突然跳成新框。

同一帧的候选框先按类别分组的旋转矩形 IoU 和包含率去重，而不是用外接轴对齐矩形估算。
跨类别不去重，因此 Waybill 不会把框内 Barcode 当作重复框压掉；同类别中两张交叉但
方向不同的面单不会被误删，同一目标的近似重复框仍会合并。

框颜色沿用摄像头识别状态：

- 蓝色：仅检测到面单位置和角度
- 灰色：检测到 Waybill，但当前帧没有任何 Barcode 完整落在该面单内
- 黄色：当前选中并识别出待确认单号的那一个框
- 蓝色：默认面单框，或 Barcode 最长边的检测线
- 绿色：最终确认单号所对应的 Waybill 框

其他同时存在的面单框保持蓝色，不会跟着一起变色。

## 多张面单的候选选择

同一帧里解出多个有效单号时，不按模型输出顺序直接取第一个，而是为每个候选计算：

| 因素 | 权重 | 归一化方式 |
| --- | ---: | --- |
| 旋转框面积 | 45% | 当前框面积 / 候选中的最大框面积 |
| 模型置信度 | 35% | `(分数 - 0.35) / (1 - 0.35)` |
| 中心接近度 | 20% | `1 - 框中心到识别框中心的距离 / 识别框中心到角的距离` |

同一订单的裸单号与包裹码先归为一组，组内选最高分；不同订单之间再按总分选择最高者。
总分相同时才用原始模型置信度兜底。

## 运行时

安装包随附 `Microsoft.ML.OnnxRuntime.DirectML` 1.23.0 和 DirectML 1.15.4：

- Windows 上优先使用 DirectML 调用 NVIDIA、AMD 或 Intel 显卡
- DirectML Session 初始化失败时自动回退 CPU
- 不要求用户安装 CUDA 或 cuDNN

发布包不包含 `DirectML.Debug.dll` 和 PDB。

## 权重

模型二进制不提交到 Desktop Git 仓库，而是由独立的 `PackingProof-Vision` 训练仓库
随其 Release 发布，并由 `tools\vision-model-baseline.json` 锁定版本、仓库地址和哈希。
Desktop 的 Release 不承载模型二进制。模型资产和运行时统一使用角色文件名
`vision-obb.onnx`，训练批次只记录在 Release 标签、锁定清单和 ONNX 元数据中。
基线清单同时锁定训练批次、文件大小、SHA256 和下载地址；
`tools\Prepare-PinnedVisionModel.ps1` 在 CI、发布和本地准备阶段下载并校验，
模型缺失或哈希不一致会直接阻断构建。工程和用户替换统一使用稳定的角色文件名，
不把训练批次编进路径。程序优先加载：

```
<安装目录>\app\models\vision-obb.onnx
```

开发环境或没有内置模型的包会回退到：

```
%LOCALAPPDATA%\ExpressPackingMonitoring\models\vision-obb.onnx
```

普通设置页不再暴露模型路径。摄像头自动识别面单启用且使用主摄像头时，程序才会在
主界面就绪后运行本机 benchmark；识别关闭或使用副摄像头时不会加载模型做基准。

- 同一批空画面、单码、双码、六码、二维码、倾斜面单、假框和裸面单场景分别测量：
  - 完全不走 OBB：只执行普通引导框 ZXing
  - 开启 OBB：模型检测、旋转裁图与 ZXing 解码
- 两组都取已完成场景中的 P95 最大值，日志明确分别输出 `noObbP95` 和 `enhancedP95`
- 先进行短筛选；结果接近门槛或疑似失败时，再用更多样本确认。确认失败后立即停止
  后续场景，并标记该结果为部分场景完成
- benchmark 按每秒识别 4 次计算，每帧预算 `250ms`；保留 30% 余量后，墙钟延迟
  p95 必须不超过 `175ms`
- DirectML 路径达到延迟门槛即可自动开启；CPU 路径还必须让每帧累计 CPU 时间不超过
  `175ms`，也就是最多约占一个 CPU 核心的 70%
- 未达到自动开启条件时保持关闭，用户仍可在设置中手动开启
- 结果缓存同时绑定模型身份、策略版本、实际摄像头分辨率、识别框几何和旋转角度；
  任一输入变化都会失效并重新检测
- 录像期间不会启动 benchmark；设置变更会延后到录像结束。运行期间关闭识别会取消
  检测，相机尺寸或识别框变化会丢弃旧结果并重新排队

OBB 条码候选进入 ZXing 前同时检查绝对像素和画幅占比：

- 条码候选阈值使用完整画面对角线的 `8.5%`
- 同一比例在 1280×720 下约为 `125px`，在 1920×1080 下约为 `187px`，
  在 2560×1440 下约为 `250px`
- 该阈值来自实际标注框的 Code 128 分布，不再复用面单框的 `13.62%`
- 设置页的“识别距离”滑条默认值严格对应上述 `8.5%`；最右端按实测样本
  `1600×900 × 8.5% ≈ 156px` 在 4K 下的理论占比保守取整为 `4%`，最左端对称取整为
  `13%`；滑条按线性关系变化，不会直接暴露像素或百分比参数
- 一维条码和二维码继续保留各自的最低可解码像素要求，同时都必须达到上述画幅占比
- 百分比始终用候选框对角线除以**完整摄像头画面对角线**，不是除以取景框对角线
- 采样单独写入 `%LOCALAPPDATA%\ExpressPackingMonitoring\log\vision_obb_diagnostics.log`，
  不混入 `runtime.log`；每行记录候选对角线像素、占完整画面对角线百分比、置信度、
  是否通过阈值以及是否解码成功；诊断输出最多每 1.5 秒一次，避免框抖动时逐帧写盘

分阶段耗时单独写入
`%LOCALAPPDATA%\ExpressPackingMonitoring\log\vision_obb_timing.log`：

- OBB 检测拆成图像预处理、DirectML/CPU 推理和后处理耗时
- 每个 OBB 候选拆成直接裁图或透视校正耗时、ZXing 解码耗时与整帧总耗时
- 记录候选数量、尺寸、角度、对角线比例、阈值是否放行以及最终是否解码
- 记录 ZXing 成功方向（`0/90/180/270`）和快速/慢速阅读器，便于后续按工位调整尝试顺序
- 没有 Barcode 类检测时的取景框 ZXing 也会在成功或单次超过 `50ms` 时记录
- 日志超过 `5MB` 后轮转为 `vision_obb_timing.old.log`，诊断写入失败不影响正常识别

扫码枪、摄像头 OBB、摄像头普通 ZXing 和人工输入统一写入
`%LOCALAPPDATA%\ExpressPackingMonitoring\scan-events.db` 的 `ScanEvents` 表：

- 每次完整输入记录来源、原始代码、规范化单号、业务判定、动作、原因和最终结果
- 录像成功后记录本地录像 ID、录像会话 ID 和文件名；录像停止或失败后补充结果
- 短时间重复且动作、原因、结果相同的忽略事件按 2 秒窗口合并，保留首末时间和重复次数
- 数据库写入在独立后台任务中执行：第一条事件到达后最多等待 2 秒，攒满 20 条则立即批量写入；
  没有事件时后台不轮询，扫码和录像路径不执行同步数据库 I/O
- 需要供人工查看时再导出 CSV，不再维护单独的 OBB 业务触发日志

实际训练版本写在 ONNX 的 `metadata_props` 中，由训练脚本自动维护：

- `packingproof.model`：模型名称、任务和基础模型
- `packingproof.training`：训练批次、轮次和关键参数
- `packingproof.dataset`：训练数据包名、数据指纹和样本统计
- `packingproof.evaluation_summary`：当前模型在独立测试和留出集上的对比指标
- `packingproof.independent_evaluation`：旧版单模型独立测试元数据，保持向后兼容

“导出诊断日志”同时兼容新旧评估元数据，在 `feedback-info.txt` 中显示实际模型名、
训练批次、数据指纹和独立测试指标。用户自行替换的模型如果没有 PackingProof 元数据，
会明确标记，不会把旧版本信息误当成当前模型。

模型要求：

- 默认随包权重为双类别 `Waybill`、`Barcode`
- `Waybill` 类别 ID 为 `0`，`Barcode` 类别 ID 为 `1`
- 输入 `1×3×640×640`
- 输出 `1×7×8400`
- 每通道依次为 `cx, cy, w, h, WaybillScore, BarcodeScore, angle`
- letterbox 填充值 `114`，缩放使用最近邻

实验模型可通过 ONNX 元数据 `packingproof.output_layout=yolox_obb` 声明 YOLOX-OBB 契约：

- 输出 `1×8400×7`
- 每行依次为 `cx, cy, w, h, angle, objectness, classScore`
- 最终置信度为 `objectness × classScore`
- `angle` 转换到 C# 图像坐标的旋转方向后再用于预览、裁图和旋转 NMS
- 预处理按 YOLOX 训练参数使用左上角对齐、双线性缩放、`114` 填充和 `0–255` 像素值
- 可选 `packingproof.score_threshold`、`packingproof.nms_threshold` 覆盖运行时默认阈值

未声明该元数据时继续使用上面的 Ultralytics 默认契约，现有基线模型行为不变。
扩边比例可通过 ONNX 元数据 `packingproof.crop_short_edge_expansion` 覆盖，
取值范围为 `0–0.25`；未声明时使用 `0.05`。该值只调整短边，不改变长边和静区比例。

RTMDet-R 的旋转头可通过 `packingproof.output_layout=rtmdet_obb` 接入：

- 导出时将 `bboxes` 与 `scores` 合并为 `1×8400×6`
- 每行依次为 `cx, cy, w, h, angle, score`
- 预处理使用左上角对齐、双线性缩放、`114` 填充，
  并按 BGR 通道执行 RTMDet 的均值/标准差归一化
- 未内置的 mmdeploy 自定义 NMS 不进入 ONNX，由运行时统一执行旋转框去重

解析层保存每个检测的类别 ID，不把类别固定成 `Waybill`。替换成多类别模型时，至少要保持
上述输入输出张量契约；当前面单链路是第一个消费方，以后商品识别可以直接复用同一份 OBB
检测结果。

模型缺失或加载失败时只记录日志，并回退到引导框的普通 ZXing 识别，不再执行轮廓或透视兜底。
显式使用 `-VisionObb include` 时，正式 Setup、Store MSIX 和 AppPatch 都会校验
`models\vision-obb.onnx`、`onnxruntime.dll` 与 `DirectML.dll` 是否进入实际应用负载；
默认的无功能包构建则要求这些文件不存在。
GitHub 发布工作流默认不下载模型；只有手动触发并勾选 `vision_obb` 时才按同一规则包含功能包。

## 训练来源

训练代码、数据准备、评估和权重发布由独立的 `PackingProof-Vision` 仓库维护。当前训练
底座从 Ultralytics YOLO11n-OBB 基础权重开始迭代，支持 AnyLabeling JSON 与 YOLO TXT
标注、按来源录像分组切分、可选负样本比例限制，以及训练和评估元数据写入模型。
Desktop 只下载并校验锁定后的 Release 资产，不包含训练流程或样本数据。
Ultralytics 工具链采用 AGPL-3.0，模型正式分发前仍需按发布方式复核许可证义务。

## 后续扩展边界

- 自定义模型：替换 `models\vision-obb.onnx`，不需要改检测器和坐标转换代码，但必须保持
  相同的输入输出张量契约
- 商品识别：建立独立模型配置，读取同一套带类别 ID 的旋转框结果
- 装箱核对：订单期望商品与识别结果做独立匹配，不把映射规则塞进相机识别服务
