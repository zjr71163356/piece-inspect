# piece-inspection · 三轴 PCB AOI 视觉检测上位机

基于 **C# / .NET 8 / WPF** 开发的三轴光学自动检测（AOI）上位机，面向 **PKU-Market-PCB 裸板缺陷检测**（覆盖**缺孔、鼠咬、开路、短路、毛刺、余铜** 6 类工业缺陷，同时兼容标准四孔板检测模式），集成三轴运动控制仿真、**OpenCV 模板配准差分 + ONNX Runtime（YOLO26s-INT8）双视觉检测引擎**、软/硬件触发与三级异步流水线、Modbus TCP PLC 握手通信、3D 工站 PCB 上下料与 OK/NG 分选仿真，以及 SQL Server / 本地文件质量追溯体系。

---

## 界面截图

### 1. 主检视界面：ONNX YOLO 深度学习检测、三维 PCB 分选与 Modbus TCP 握手

> 展示三轴工站 CAD 三维模型（实时贴图渲染真实 PCB 工件、左侧待料区、3D 缺陷反投影标记及右侧绿色 OK / 橙红色 NG 分选料框）、C# `OnnxRuntime` 检出的短路缺陷边界框与置信度（`短路 0.71 / 0.44`）、批次良率、检测记录历史回看、Modbus TCP 模拟 PLC 握手面板及底部流水线实时遥测。

![主检测与 ONNX 推理界面](assets/images/ui-main-inspection.png)

### 2. 双引擎切换（OpenCV 模板配准差分）、配方示教、硬件触发与 ONNX 权重热加载

> 展示一键切换至传统 **OpenCV 模板配准差分**引擎（实时计算相位相关配准偏移与 2D 缺陷框，单帧耗时 ~22–45 ms）、多点位示教配方编辑、Basler pylon / 硬件触发（Line1）与自定义 ONNX 权重切换面板，以及实时运行日志。

![OpenCV 模板差分与配方调试界面](assets/images/ui-recipe-trigger.png)

---

## 核心功能

- **双引擎 PCB 视觉检测（可一键切换与对比）**：
  - **传统 OpenCV 模板配准差分引擎**：采用 `Cv2.PhaseCorrelate` 汉宁窗亚像素相位相关配准、BGR 三通道最大绝对差分、形态学闭运算与八连通域分析，检出 6 类裸板 PCB 缺陷并输出边界框与配准偏移量（单帧约 `20–50 ms`，零模型依赖）。
  - **ONNX Runtime 深度学习引擎**：基于 `Microsoft.ML.OnnxRuntime` 在 C# 端本地部署 **YOLO26s-INT8（9.6 MB，MIT 协议）** 端到端 ONNX 模型，支持自动裁剪有效 PCB 视野、Letterbox 预处理、NMS-free `[1, N, 6]` 与标准 YOLOv8 `[1, 4+C, N]` 双格式解码，输出中文缺陷类别、边界框与置信度，并支持界面热更换自定义 `.onnx` 模型。
  - **兼容标准四孔板模式**：保留原有四孔板灰度阈值 + 四连通域定位检测引擎，可在界面下拉框随时切换。
- **三轴运动控制与分视野扫描**：基于 WPF MVVM 实现 XYZ 目标定位、点动、模拟回零、软限位保护（X `0–200` / Y `0–150` / Z `0–50 mm`）、急停锁存与安全复位；高分辨率 PCB 整板按 `(X, Y, Z)` 反馈位姿实时裁剪视野与缩放倍率，通过 4 点示教配方（`P1–P4`）实现全板重叠覆盖扫描，配方支持 JSON 持久化与导入导出。
- **软/硬件触发与三级异步流水线**：支持内置模拟相机与 **Basler pylon** 虚拟/工业相机、软件触发与 **硬件触发（Line1）** 待命监听及丢脉冲超时看门狗；内置三级有界 `Channel<T>` 异步流水线（采图 → 后台算法推理 → 后台 PNG 编码/落盘/写库），状态栏实时显示队列深度、算法耗时与存盘耗时。
- **三维工站数字孪生与上下料分选**：基于 WPF `Viewport3D` 加载 FreeCAD 导出的 21 个 IAI 三轴 CAD 零件，在载台工件上实时映射 PCB 真实表面纹理，同步联动三轴运动、3D 缺陷位置反投影，以及待料区上料、OK/NG 双料框分选堆叠动画。
- **Modbus TCP PLC 通信**：内置上位机 Modbus TCP（FC03 / FC16 保持寄存器）服务端与模拟 PLC 客户端，支持任务握手状态机（`IDLE / BUSY / DONE / ACK`）、批次 GUID 幂等去重、运行中断线中止、读响应超时断连恢复，以及不断线连续自动生产循环。
- **质量追溯与数据管理**：将工件信息（`dbo.Workpiece`）、检测批次（`dbo.InspectionRun`）与点位明细（`dbo.InspectionPointResult`）以图库分离方式持久化至 **SQL Server**（未配置时自动回退至本地彩色 PNG / JSON 归档）；支持按批次号、条码与仅看 NG 条件查库筛选、实时良率统计、CSV 导出，以及跨重启点击历史记录完整还原彩色原图与缺陷边界框标注。

---

## 双引擎实测基准（PKU-Market-PCB）

基于本项目的 C# 双检测引擎，在 **PKU-Market-PCB** 5 种不同板型共 **35 块真实 PCB**（5 块无缺陷模板 + 30 块覆盖 6 类缺陷的不良板，共 **120 个官方 XML 标注缺陷**，按四点配方 `P1–P4` 扫描、每引擎 140 帧、重叠视野 5.5 mm 空间去重）上的实测指标如下：

| 评估指标 | OpenCV 模板配准差分 | ONNX Runtime（YOLO26s-INT8） |
| --- | --- | --- |
| 板级准确率（Board Accuracy） | **100.0%**（35/35） | **97.1%**（34/35） |
| 过杀率（False Kill Rate） | **0.0%**（0/5） | **0.0%**（0/5） |
| 漏检率（Escape Rate） | **0.0%**（0/30） | **3.3%**（1/30） |
| 实例精确率 / 召回率 / F1 | **99.2% / 99.2% / 99.2%**（TP=119, FP=1, FN=1） | **93.5% / 84.2% / 88.6%**（TP=101, FP=7, FN=19） |
| 6 类语义分类准确率（命中缺陷） | 启发式粗分类（无监督差分） | **100.0%**（101/101） |
| 平均单帧推理耗时（CPU） | **21.2 ms/帧** | **205.5 ms/帧** |

> 说明：传统模板配准差分在具备同源标准模板时速度极快、召回率极高；ONNX Runtime 引擎不依赖模板图且具备 6 类精确语义识别能力，两者在无模板检测与高节拍复判场景中形成工程互补。

---

## 环境依赖

### 必选运行与开发环境

| 组件 | 要求 / 版本 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows 10 / 11（x64） | WPF 桌面应用（`net8.0-windows`，`x64`） |
| .NET SDK / Runtime | [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或 .NET 8 Windows Desktop Runtime） | 编译与运行核心依赖 |
| C++ 运行库 | Visual C++ 2015–2022 Redistributable（x64） | `OpenCvSharp4` 与 `OnnxRuntime` 原生库依赖 |

### NuGet 包依赖（构建时自动还原）

| 包名 | 版本 | 用途 |
| --- | --- | --- |
| `OpenCvSharp4` | `4.13.0.20261107` | 相位相关配准、模板差分、连通域分析与后台彩色 PNG 编码 |
| `OpenCvSharp4.runtime.win.slim` | `4.13.0.20261107` | Windows x64 OpenCV 原生运行时 |
| `Microsoft.ML.OnnxRuntime` | `1.20.1` | C# 本地 ONNX 深度学习推理引擎（CPU 多线程执行） |
| `Microsoft.Data.SqlClient` | `6.1.8` | SQL Server 参数化查询与事务写入 |
| `Basler.Pylon.NET5` | `12.0.0.1389` | Basler 工业/虚拟相机采集驱动 |

### 可选扩展依赖

- **SQL Server 2016 及以上**（如 SQL Server Express / Developer）：用于持久化工件、批次与点位追溯记录；未配置连接字符串时程序可完全离线运行并使用本地文件存储。
- **Basler pylon Runtime（26.05 系列，Windows x64）**：仅在使用 Basler pylon 虚拟相机（需勾选 `Camera Emulation Support`）或接入真实 Basler 相机时需要；默认内置模拟相机可直接离线运行。

---

## 目录结构

```text
├── README.md                        # 项目总览与快速开始
├── MotionVision.sln                 # Visual Studio / dotnet 解决方案
├── src/                             # 上位机核心源码（MotionVision.csproj）
│   ├── Views/                       # MainWindow 界面、2D 缺陷框叠加与 3D 视口渲染/动画
│   ├── ViewModels/                  # StationViewModel 状态编排、双引擎切换与命令绑定
│   ├── Motion/                      # 三轴运动仿真、软限位与虚拟触发脉冲总线
│   ├── Vision/                      # 双视觉引擎（OpenCV 差分 / ONNX YOLO）、PCB 数据集、配方与异步流水线
│   ├── Plc/                         # Modbus TCP 服务端/模拟器与协议状态机
│   ├── Storage/                     # SQL Server 仓储、本地 JSON 解析及建表脚本
│   │   └── Sql/                     # CreateSchema.sql / Connection.example.ps1
│   ├── Testing/                     # 自动化回归与自测套件（6 项端到端自测）
│   └── Assets/                      # CAD 导出的三轴工站 3D 网格（machine.json）
├── assets/
│   ├── datasets/pcb/                # 精选 PKU-Market-PCB 裸板模板与 6 类缺陷样本（含来源说明）
│   ├── models/                      # 轻量级 MIT 协议 INT8 ONNX 模型（pcb_yolo26s_int8.onnx）
│   ├── images/                      # README 界面截图
│   └── cad/                         # 机械三维源文件
│       ├── xyz_assembly/            # FreeCAD 总装配体、STEP 与导出宏
│       └── modules/                 # X / Y / Z 轴原始模组 CAD 压缩包
└── docs/
    └── guide.md                     # 详细操作手册、Modbus 寄存器表与 SQL 查询说明
```

---

## 快速开始

### 1. 构建并运行（离线开箱即用）

在仓库根目录执行：

```powershell
dotnet build .\MotionVision.sln -c Release
dotnet run --project .\src\MotionVision.csproj -c Release
```

启动后默认进入 **PCB AOI 模式**（已内置精选 PKU-Market-PCB 样本与 `pcb_yolo26s_int8.onnx` 权重），可在右侧面板直接切换 **OpenCV 模板配准差分** 与 **ONNX (YOLO26s-INT8)** 双引擎，体验三轴分视野扫描、3D PCB 上下料分选、Modbus TCP 模拟 PLC 握手及历史回看（默认存图目录：`%LOCALAPPDATA%\piece-inspection\MotionVision\captures`）。

### 2. 启用 SQL Server 数据库追溯（可选）

1. 在 SQL Server 中执行 [src/Storage/Sql/CreateSchema.sql](src/Storage/Sql/CreateSchema.sql) 创建 `MotionVision` 数据库与三张表。
2. 参照 [src/Storage/Sql/Connection.example.ps1](src/Storage/Sql/Connection.example.ps1) 设置环境变量后启动程序：

```powershell
$env:MOTIONVISION_SQL_CONNECTION_STRING = 'Server=localhost;Database=MotionVision;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
dotnet run --project .\src\MotionVision.csproj -c Release
```

### 3. 启用 Basler pylon 虚拟相机（可选）

安装对应版本 pylon Runtime 并勾选 **Camera Emulation Support** 后，在同一 PowerShell 会话中设置环境变量启动：

```powershell
$env:PYLON_CAMEMU = '1'
dotnet run --project .\src\MotionVision.csproj -c Release
```

### 4. 运行内置自动化回归自测

构建后可通过命令行参数执行全部 6 项模块回归检查（退出码 `0` 表示通过，结果写入 `verification-passed.txt`）：

```powershell
$exe = ".\src\bin\Release\net8.0-windows\MotionVision.exe"
& $exe --self-test-pcb        # PKU-Market-PCB 双引擎（OpenCV 模板差分 6 类全检 + ONNX YOLO 语义识别 + 0 误报 + 历史回看）
& $exe --self-test            # 四孔板视觉算法、运动控制、急停/限位与配方回归
& $exe --self-test-plc        # Modbus TCP (FC03/FC16) 握手、幂等去重、断线中止与超时恢复
& $exe --self-test-trigger    # 硬件触发 (Line1) 推图、待命监听与丢脉冲超时看门狗
& $exe --self-test-pipeline   # 采图—算法—存盘三级有界异步流水线解耦与排空
& $exe --self-test-lot        # 生产批次、上下料自动生产、历史查询与缺陷标注回看
```

更多详细操作说明、Modbus 寄存器映射表与 SQL 查询示例可查阅 [docs/guide.md](docs/guide.md)；数据集与模型来源见 [assets/datasets/pcb/ATTRIBUTION.md](assets/datasets/pcb/ATTRIBUTION.md)。
