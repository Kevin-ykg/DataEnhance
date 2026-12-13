# DataEnhance V5.0 · 数据标注增强与格式转换

统一的 Det / Seg / Obb 工业视觉数据集处理工具，采用 **C++17 + OpenCV / HALCON + C# WPF**。
主界面提供图像标注、HALCON 与 YOLO 双向转换、图像裁切、数据增强、标注可视化和划分数据集七个功能页，支持中文路径和批量容错。转换、裁切、增强和可视化各自设置任务类型。

V5.0 默认只将已标注的原图放入验证集。验证原图的裁片、增强与复制样本从本次交付中排除。「验证集样本范围」还可选原始图像和裁切图、仅裁切图或全部图像。建议先在「数据质检」检查几何和类别，再用「预览分布」确认覆盖范围。

- [七页工作流与操作指南](docs/user-guide.md)
- [V5.0 界面对照、验收结果及限制](docs/v5-acceptance.md)
- [源码结构](docs/architecture.md) · [坐标、来源分组与调度算法](docs/algorithms.md)

## 快速开始

1. 克隆仓库。安装 Visual Studio（C++ 桌面开发、.NET 桌面开发）、.NET 10 SDK、Windows SDK，以及带 C++ 库的 x64 OpenCV SDK。默认配置使用 [OpenCV 4.12.0](https://github.com/opencv/opencv/releases/tag/4.12.0) 的 `vc16` 目录布局。HALCON SDK 可选。
2. 在克隆目录打开 PowerShell，运行以下命令。将示例路径换为本机解压目录或其 `build` 子目录。

       .\setup-opencv.ps1 -OpenCvRoot "C:\SDK\opencv\build"

   脚本会核对头文件、Debug 和 Release 的 `.lib` 与 `.dll`，通过后生成 Git 忽略的 `build.local.props`。已设置 `OPENCV_ROOT` 时可省略路径。只检查可加 `-CheckOnly`。

3. 打开 [DataEnhance.sln](DataEnhance.sln)，选择 **Debug | x64** 或 **Release | x64**，将 **DataEnhance** 设为启动项目，按 F5。若配置前已打开解决方案，关闭后重新打开以加载本机配置。
4. 或在 PowerShell 中执行：

       .\build.ps1 -Configuration Debug
       .\build.ps1 -Configuration Release

Release 默认发布到 release/DataEnhance.exe；Debug 主程序在 artifacts/app/Debug/DataEnhance.exe。
本仓库不包含第三方 SDK、发布文件、测试图片和本机配置。部署请保留同一发布目录中 exe、dll、.NET 配置文件。

使用 SAM 智能标注时，从旧构建或完整发布包导入模型，再重新构建。也可用 `build.ps1 -ModelSource` 在同一条命令中导入并编译。

    .\setup-models.ps1 -SourceModels "<已有构建或发布包的 Models 目录>"

只安装了一种配置的 OpenCV 时，可用 `-Configuration Debug` 或 `-Configuration Release` 检查该配置。若出现 `VisionWorker not built`，先查看前面的原生项目错误，然后构建整个解决方案。其他版本或自定义库路径见[构建与调试](docs/build-debug.md#配置-sdk只做一次)。

## 功能

| 任务 | YOLO 格式 |
| --- | --- |
| Det | class_id cx cy w h |
| Seg | class_id x1 y1 x2 y2 ... |
| Obb | class_id x1 y1 ... x4 y4 或 class_id cx cy w h angle（rad / deg） |

- HALCON DL dataset .hdict 与 YOLO 双向转换（包含类别信息）。
- 滑动窗口裁切：直接设置水平/垂直重叠像素，自动覆盖边缘、黑边补齐、最小面积过滤。
- 旋转、透视、平移、翻转、亮度、对比度、高斯噪声、Cutout 八种增强。
- 「图像标注」支持绘制和编辑矩形框、多边形与旋转框，直接读写 YOLO 标签。见[图像标注操作](docs/user-guide.md#图像标注)。
- 可自动保存已编辑的对象，使用「标记负样本」显式写入空标签。可按任务导出 YOLO、COCO、LabelMe、Pascal VOC 或 DOTA。见[标注导出](docs/user-guide.md#导出标注)。
- 可加载训练好的 YOLO ONNX 或 TensorRT 引擎，预标注当前图像并采纳候选。SAM 2.1 和 SlimSAM 支持悬停点提示，以及用前景点和背景点逐次修正细小或粘连目标的轮廓。见[训练模型预标注](docs/user-guide.md#训练模型预标注)和[智能标注](docs/user-guide.md#智能标注)。
- YOLO 整批预标注提供进度、取消和可恢复的待审队列。逐图复核完成再写入 YOLO 标签。见[整批预标注与逐图复核](docs/user-guide.md#整批预标注与逐图复核)。
- 裁切和增强记录原图来源。从「标注可视化」之后的「划分数据集」页添加数据来源，按原图组划分训练集和验证集，设置随机种子并生成可随数据目录移动的 `data.yaml`。见[划分 YOLO 训练集与验证集](docs/user-guide.md#划分-yolo-训练集与验证集)。
- HALCON 转换使用构建时匹配的运行库，可在转换页检查 DLL 与许可证。见[HALCON 运行环境](docs/user-guide.md#halcon-运行环境)。
- 当前图像标注预览、键盘/按钮导航、单张预览和跳转。
- 裁切 1～4 个处理进程（默认2），增强 1～16 个处理进程（默认8，实际不超过可用逻辑CPU数），保留逐文件容错、停止和输出冲突保护。
- 裁切和增强可带入当前标注数据，先用最多 3 张原图试跑，并排核对图像和标签。整批、试跑和所选失败文件的重试各自生成结果子目录。
- 标注时后台预读相邻原图。加载训练模型或点提示模型时可以查看当前阶段并取消。
- 数据质检列出正常标签、空标签和实际问题，可定位图像、标签文件与行号。COCO 导出支持进度和取消。见[数据集质检](docs/user-guide.md#数据集质检)。
- 日志和个人配置默认保存在当前用户的 LocalAppData，旧版已有设置可自动迁移。
- WPF 启动自动适应显示器工作区，支持系统 DPI、滚动功能页与可折叠日志。

## 开发文档

- [构建与 Visual Studio 调试](docs/build-debug.md)
- [软件架构与源码导航](docs/architecture.md)
- [算法、坐标与数据约定](docs/algorithms.md)
- [操作指南](docs/user-guide.md)
- [测试、性能与结构审查](docs/testing-review.md)
- [原 Python 工程迁移审查](MIGRATION_REVIEW.md)

## 项目结构

    DataEnhance.sln                 # VS 统一解决方案（无需先生成 CMake）
    app/                            # WPF：MainWindow.xaml、Controls、代码-behind
    native/
      VisionCore.vcxproj            # 共享几何、图像 I/O 和标签核心
      VisionWorker.vcxproj          # 裁切、增强、预览
      HalconWorker.vcxproj          # 格式转换（无 HALCON SDK 时构建提示程序）
      NativeDependencies.props      # Debug/Release 依赖、输出目录
    docs/                           # 使用、设计、调试和测试文档
    tests/                          # 可复现的合成数据测试脚本
    build.ps1                       # VS MSBuild 一键构建
    build.local.props.example       # 本机 SDK 配置模板

## 兼容性

HALCON 转换支持已导出的 DL dataset .hdict，不直接读取 Deep Learning Tool 项目 .dltp。YOLO 多边形不能无损表达带孔 mask；边界 OBB 需要裁切后拟合并可能等比缩小。详情见算法文档。生产使用前请用真实标注库和长时间批处理进一步验收。
