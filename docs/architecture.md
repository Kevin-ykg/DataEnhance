# 02 · 软件架构和代码导航

## V5.0 工作区边界

- MainWindow.Workflow.cs 处理参数预设、指定试跑文件、网格和输出带入。AnnotationOptions 传递来源、类别路径、任务、角度和递归设置。DatasetFiles.ResolveLabel 优先相对路径，递归时仅允许全局唯一文件名回退至扁平标签目录。
- WorkspaceHistory 在用户目录的 config/workspace-v5.json 保存最近位置、任务与参数。位置延迟合并写入并在退出时刷新，替换文件使用同目录临时文件。清除时先停止挂起的计时器。原有模型缓存、待审候选及原始文件不属于这份配置。
- BatchResources 并行检查文件头，根据版本戳复用尺寸并计算进程预算。分块任务在后台完成路径安全检查和清单准备，试跑对照按输入索引合并。BatchLog 用单写入者按序输出完整日志，结束任务时等待队列清空。
- AnnotationCanvas 按图像位置、视口、DPI、拖动对象维护静态图层。200 个对象起，实际画布小于 840 万像素时，缓存透明位图。其他情况使用矢量绘图组。更改选择、类别、显示或形状会失效重建。拖动对象、草稿、候选及提示点单独绘制。
- TrainingSplit.Preview 与 Export 共用扫描和分组逻辑。旧的三参数构造仍使用完整分组，界面通过 Scope 指定验证集样本范围，默认 Originals。保留 OriginalsOnly 兼容旧调用，范围参与预览指纹计算。导出重新计算输入指纹并核对待复制文件。结果先写至暂存目录，全部成功后发布。Windows 本地目录改名遇到访问拒绝或共享冲突时，仅在目标仍不存在时重试，等待 30、60、120、240、480 毫秒，可中途取消。持续失败后保留异常并清理本次暂存目录。

## 分层

    WPF DataEnhance.exe
       |  参数快照、调度、状态、取消、日志
       |  UTF-8 stdout/stderr + exit code
       +-- VisionWorker.exe --> VisionCore.lib --> OpenCV
       +-- HalconWorker.exe --> VisionCore.lib --> OpenCV + HALCON
       +-- Python / Inference/yolo_worker.py --> Ultralytics --> ONNX Runtime / TensorRT

OpenCV 或 HALCON 的异常由本机处理进程隔离。批处理 worker 每次解码一张图，裁切和增强的每个清单分块分别最多 192 张和 32 张。图像标注页用 WPF 解码当前图像，在画布上编辑原图坐标，保存后通过 YOLO 文件与处理进程衔接。

## 源码定位

| 文件 | 职责 | 调试切入点 |
| --- | --- | --- |
| app/App.xaml / app/Themes/Workspace.xaml | 全局控件和工作区导航、卡片、操作条样式 | WorkspaceNavigation、WorkspaceGroup、WorkspaceFooter |
| app/App.xaml.cs | 应用启动 | OnStartup |
| app/MainWindow.xaml | 主窗口和七个功能页入口 | VS Designer、XAML 编辑器 |
| app/MainWindow.xaml.cs / MainWindow.Layout.cs | 窗口生命周期、页间切换和自适应尺寸 | MainWindow、UpdateWorkspaceLayout、ApplyResponsiveLayout |
| app/Controls/PathField.xaml / NumberField.xaml / LabelTaskSettings.xaml | 路径、数字以及各页独立的任务和 OBB 配置 | PathReloaded、NumberField 规则、LabelTaskSettings.Changed |
| app/MainWindow.Pages.cs | 注册 XAML 控件、页内参数与结果、同级输出目录生成 | RegisterPages、TryAutoOutputs、RefreshAction |
| app/DatasetFiles.cs | 路径边界校验、图像扫描、类别 JSON 解析 | ValidateOutputDirectories、ListImages、ParseClassInfo |
| app/MainWindow.Batch.cs | 参数快照、任务验证、执行、停止和日志 | Collect、Validate、Run、Cancel_Click |
| app/MainWindow.BatchWorkflow.cs / BatchResultsWindow.xaml.cs | 整批、试跑、重试的输出目录和结果，原图与输出对照 | RunBatch、RetryBatchFailures、Compare |
| app/MainWindow.AnnotationTypes.cs | 批处理与预览的标签类型预检 | CheckAnnotationType、CheckDatasetAnnotationTypes |
| app/MainWindow.ImageBatches.cs | 有界分块调度、逐文件状态、崩溃恢复 | RunImageBatches、Lane |
| app/MainWindow.Preview.cs | 后台解码、矢量预览、按类别筛选、原生核验及任务锁 | LoadPreview、LoadPreviewClasses、ShowPreviewCore |
| app/Annotations/AnnotationEditor.xaml / .xaml.cs | 图像标注的画布、类别、文件列表和编辑历史 | Open_Click、SetImage、SaveCurrent |
| app/Annotations/AnnotationEditor.Images.cs | 一张邻图预读、磁盘版本匹配、状态筛选 | PrefetchAdjacent、StartImageInspection |
| app/Annotations/AnnotationExporter.cs / AnnotationExporter.Coco.cs | 导出快照、逐帧解析、COCO 流式写入与取消清理 | ExportWithProgress、ReadFrame、CocoWriter |
| app/Annotations/SplitTrainingDataset.xaml / .xaml.cs | 主界面划分页，管理来源、比例、种子、进度和停止 | AddSource_Click、Export |
| app/Annotations/TrainingSplit.cs / ImageOrigin.cs | 原图溯源验证、可复现分组、训练格式和独立目录发布 | Export、BuildGroups、Assign |
| app/Annotations/DatasetAudit.cs / DatasetAuditWindow.xaml.cs | 只读质检、状态与问题汇总、文件和行定位 | Inspect、Filter_Changed、ShowSelection |
| app/UserStorage.cs | 当前用户的日志与个人配置目录，旧版文件迁移 | EnsureLogs、ReadPython、EnsureYoloConfig |
| app/Annotations/TrainedModel.cs、app/Inference/yolo_worker.py | 通过独立进程加载训练模型和生成候选对象 | Open、Predict |
| app/Annotations/BatchPrediction.cs / BatchPredictionStore.cs / AnnotationEditor.BatchPrediction.cs | 整批推理进度、按图待审缓存和复核提交 | Run、Write、LoadBatchReview、SaveBatchDecisions |
| app/Annotations/AnnotationCanvas.cs / AnnotationGeometry.cs | 鼠标交互、缩放平移与像素顶点编辑 | DrawAt、GeometryAt、CommitGeometry |
| app/Annotations/AnnotationDataset.cs / YoloAnnotationFile.cs | 图像与标签映射、类别读取、YOLO 坐标及格式转换 | Open、Read、Serialize |
| app/Annotations/PointPromptModel.cs / SmartLabel.cs | SAM 2.1 与 SlimSAM 编码缓存、悬停与多点修正、过期防护 | Encode、Predict、PredictPrompts、RunLatest |
| app/Controls/CopyableText.cs | 支持文本选择和复制的只读信息控件 | OnPreviewMouseLeftButtonUp |
| app/HalconRuntime.cs | 为转换子进程定位运行库和许可证目录 | Configure、FailureMessage |
| app/WorkerClient.cs | 进程启动、UTF-8 双管道、退出码 | RunAsync |
| native/core.hpp / core.cpp | 坐标模型、校验、几何裁切、文件读写 | readLabels、clipped、savePair |
| native/worker.cpp | 裁切、增强和可视化 | tile、warp、augment、preview |
| native/halcon_worker.cpp | HALCON 字典双向转换 | fromDict、exportYolo、sampleDict、importYolo |
| native/NativeDependencies.props | SDK 路径与构建配置 | OpenCv* / Halcon* |

## 修改入口

布局从 `MainWindow.xaml` 和 `Themes/Workspace.xaml` 修改。转换、裁切、增强和预览各持有一个 `LabelTaskSettings`。表单的 `Tag` 仍对应 worker 键。以裁切为例，`RegisterPages` 绑定本页控件，`Collect` 生成参数快照，`RunBatch` 创建运行目录，`RunImageBatches` 写清单并通过 `WorkerClient.RunAsync` 启动原生入口 `wmain`，随后逐图进入 `processFile` 和 `tile`。路径、输出冲突和类别 JSON 规则由 `DatasetFiles` 提供。

「划分并导出」从 `SplitTrainingDataset.Export` 将来源快照交给 `TrainingSplit.Export`。服务使用 `AnnotationDataset.Open` 和 `AnnotationExporter.ReadFrame` 读取标签，经 `ImageOrigin.Read` 和 `BuildGroups` 归并来源，再分配训练和验证集并发布完整结果。标注页通过回调提供已打开数据的选项，划分页也可以自行添加来源。

主窗口的运行状态在 WPF Dispatcher 上更新。WorkerClient 的逐行回调沿用调用端 Dispatcher，同一任务的计数和控件更新顺序执行。修改原生协议时，同步核对退出码以及单图和分块两种入口。

## 批处理状态机

空闲 → 检查参数与输入 → 生成日志和取消标记路径 → 运行 → 显示结果。裁切和增强每轮使用固定参数快照，并在两个输出根下新建同名的运行目录。试跑根据文件相对路径顺序选取最多三张，用子目录记录每个输入对应的输出。重试使用最近一次任务的失败清单和原参数快照，并将所选文件的结果写入新的目录。HALCON 转换完成后仍以路径重选重置开始按钮。
自动并行还受图像估算内存限制，手动并行受页面设置和逻辑 CPU 数共同限制。小批次均分，增强复用同一源图的图像与变换、噪声缓冲区。native worker 逐图捕获普通错误并发出 `FILE_RESULT`，随后继续处理本分块。进程崩溃时，调度器用 `FILE_BEGIN` 定位可能已有部分输出的文件并标记失败，再重启处理尚未开始的文件。
HALCON 转换每次传递字典给一个 worker，样本级 C++/HALCON 异常隔离；进程级致命故障结束此次字典转换但不会带崩 WPF。

## 协议

参数为交替的 key value（Unicode），通过 ProcessStartInfo.ArgumentList 传入，不经过 shell。
stdout 使用 UTF-8，每行一个事件。常用事件：

- OK n：本文件成功产生的输出数量；PARTIAL n：失败前已提交的输出数量。
- FILE_BEGIN index / FILE_RESULT index OK|ERROR|CANCEL n [message]：分块图像级状态；BATCH_DONE 表示清单遍历完。
- FILE_OK / FILE_ERROR：HALCON 单样本状态。
- PROGRESS i n：当前样本进度。
- OBJECTS n：预览发现的对象数；CLASS_ID id：当前图像实际标注的不同ID，用于界面类别表。
- ERROR / WARN：错误或告警。
- DEBUG：Debug worker 的 PID/等待信息。

分块进程退出码 0 表示清单遍历结束，单文件失败看 FILE_RESULT；单图 CLI 使用原退出码语义。非0可能表示进程异常或取消；stderr 逐行读取并标记。WPF 调度器的状态和计数在 dispatcher 上串行更新。用户取消写入同一 marker，各 worker 在安全检查点检查，不强杀正在写文件的进程。

## 所有权与资源

cv::Mat、vector、fstream、HALCON HTuple/HObject 均由作用域管理；ROI 引用只在源图生命周期内使用。批处理以最终图像作为样本的发布标志。磁盘写入与回滚的顺序见下文。
普通浏览由后台 WIC 解码并冻结，主线程用 WPF 图层叠加标注，仅显示最后一次连续切图请求。原生核验和试跑对照仍通过 PreviewRenderer 读取临时 PNG 并在完成后清理。窗口的最近日志缓冲为 180 行，完整日志写盘。

标注页从「打开数据…」进入 AnnotationDataset.Open，再由 AnnotationEditor.ReadImage 在后台读取原图和 TXT。跨图导航最多并行预读一张邻图，按估算的 64 MiB 像素预算控制预读。预算余量达 12 MiB 且长边大于 2560 像素时，可附带一张长边 1664 像素的显示图，缩放超过该图分辨率即返回原图。进入目标时核对图像的长度、修改与创建时间，标签始终重新读取。连续导航只呈现最后一次请求的结果。画布使用原图像素边界坐标，标签保存时按原图宽高归一化。AnnotationFileSnapshot.Save 使用同目录临时文件，在核对磁盘版本后替换目标。

导出使用已采纳的当前图像快照，其余图像按对应文件逐帧读回。COCO 将图像数组写入结果流，将对象数组写入同目录暂存流，两段完成后按块合并并追加类别数组。两段暂存流关闭后才发布结果目录。取消检查覆盖图像扫描、标签行、对象写入和流复制。COCO、VOC、LabelMe 和 DOTA 使用原图像素坐标，YOLO 文本使用归一化坐标。

质检和标注页共用图像到标签的映射及 YOLO 解析规则。质检继续扫描存在同名冲突的输入，逐行记录标注异常，另为通过检查的非空标签和已有空 TXT 生成信息记录。报告保留实际标签目录与类别表状态，筛选在结果集合视图中完成。颜色和位深来自 WIC 图像头，点击预览时读取原图像素。整个扫描为只读。

VisionWorker 裁切或增强时沿用输入的 `.origin.tsv` 原图摘要和路径，首次处理原图时从解码使用的原始文件字节计算 SHA-256。每个输出的来源记录包含版本、原图摘要、原图路径、直接输入路径及操作。图像在标签和来源记录提交后发布。复制保留的背景图也有来源记录。

原图、标签和输入来源文件各使用一次打开操作读取长度及内容。编码后的图像在同目录暂存，使用已打开的 Windows 文件句柄执行无覆盖重命名。标签和来源文件以独占创建方式直接写入，并保持写入句柄直到图像发布。普通写入或命名冲突时按本次持有的句柄回收已创建的文件。WPF 每个工作分块复用已验证的目录链，逐一检查图像与标签自身的文件属性。

训练集划分先读取多个来源的已保存标签和溯源信息，再用原图摘要、原图路径及输入图像的字节摘要合并关联分量。以种子和分量 ID 的 SHA-256 排序，按组数分配训练和验证集合。标签检查和导出复用标注解析器，按源类别 ID 生成连续映射，并将 Obb 转成归一化四点。导出中的 `data.yaml` 使用相对路径，来源明细随图和 JSONL 清单一起保留。

点提示将 RGB 按模型配置归一化为 1×3×1024×1024 float32。SAM 2.1 缩放为方形并缓存三组图像特征，SlimSAM 等比缩放并在右侧与底部补零。提示点按实际输入宽高映射到模型坐标，解码器接收点坐标张量 `[1,1,N,2]` 和类别张量 `[1,1,N]`，其中 1 表示前景、0 表示背景。多点修正要求 ONNX 接受可变点数。满足点约束的候选再按模型 IoU 评分和首个前景点所在连通域筛选，评分相近时优先较小实例。

小目标细化先在不超过 256×256 原图像素的窗口验证两档颜色容差下的连通域是否紧凑、闭合且稳定。通过验证并满足点约束时用源像素生成轮廓，其余情况对子图编码并推理。多点修正用首个前景点确定初始窗口，新点越界时扩展窗口。同一窗口加点或撤回时复用编码。VisionWorker 的 `maskShape` 接收临时 RGB 字节或 float32 小端掩码，在保留首个前景点的连通域后校验所有提示，再生成 Det、Seg 或 Obb 几何。Seg 近似使用原图像素作为误差单位。SmartLabel 将坐标平移回原图并验证几何，未设置偏移的 Seg 候选还会核对简化后的轮廓和原图提示点。加点、撤回、切图或换模型时丢弃过期结果。采纳后将候选写入编辑历史。

小目标轮廓偏移在二值区域上按原图像素计算欧氏距离。工作区允许向提示窗口外扩展，最远到原图边界。内缩导致区域消失时，worker 返回 `OFFSET_EMPTY`，编辑器提示调小半径。

训练模型在持久 Python 子进程中复用推理上下文。加载阶段通过标准输出的 JSON `stage` 字段报告，取消等待时结束本次新建的进程。点提示模型在编码器、解码器和接口验证的阶段边界检查取消并释放新建会话。标准输入按行传递图像路径和置信度，标准输出返回 JSON 像素坐标、类别和评分。WPF 核对图像尺寸，验证候选几何，并在切图后丢弃过期结果。采纳与拒绝进入当前图像的编辑历史，同轮次可以撤销候选决定。

整批预标注沿同一逐图协议串行复用当前 YOLO 子进程。Python 解码图像和返回原图尺寸，批处理阶段省去 WPF 原图解码和候选渲染。停止请求在图像之间检查。待审缓存位于用户目录的 `preannotations-v1` 下，按数据集与图像定位。每图文件的首行存状态、模型及图像版本和候选数量，其余内容为候选坐标。通过同目录临时文件原子替换，打开数据不创建缓存存储对象。主动恢复时读取首行并核对图像版本，单图推理不读历史。整批只复用会话内有对应版本的记录。清除操作持有数据集写锁并逐个删除范围内的缓存文件。图像进入画布后校验版本、尺寸和轮廓，再应用已有标签去重。复核完成后沿用标签快照的并发修改检查，再提交待审状态。提前离开只有拒绝决定的图像时可保留剩余队列。
