# 多孔板件三轴视觉检测上位机（MotionVision）

基于 **C# / .NET 8 / WPF** 开发的三轴光学视觉检测上位机，面向多孔板类工件的**缺孔**与**孔位偏移**缺陷检测场景，集成三轴运动控制仿真、OpenCV 视觉算法、软/硬件触发与三级异步流水线、Modbus TCP PLC 握手通信、3D 工站上下料与 OK/NG 分选仿真，以及 SQL Server / 本地文件质量追溯体系。

---

## 界面截图

### 1. 主检视界面：三维工站分选、缺陷检测、Modbus TCP 与追溯表格

> 展示三轴工站 CAD 三维模型（含左侧待料区、中间检视载台及红色 3D 缺陷反投影标记、右侧绿色 OK / 橙红色 NG 分选料框）、2D 缺孔异常标注与历史回看、批次良率统计、Modbus TCP PLC 握手面板及底部流水线实时遥测。

![主检测与三维分选界面](assets/images/ui-main-inspection.png)

### 2. 配方示教、硬件触发调试与运行日志

> 展示多点位示教配方参数（到位等待、孔位公差、曝光、触发超时）、Basler pylon / 硬件触发（Line1）调试面板、OK 孔位检测叠加标注以及实时运行日志。

![配方示教与触发调试界面](assets/images/ui-recipe-trigger.png)

---

## 核心功能

- **三轴运动控制与示教配方**：基于 WPF MVVM 实现 XYZ 目标定位、点动、模拟回零、软限位保护（X `0–200` / Y `0–150` / Z `0–50 mm`）、急停锁存与安全复位；支持多点位示教编辑与 JSON 配方持久化、导入及导出。
- **视觉检测与异步流水线**：采用 OpenCV（`OpenCvSharp4`）灰度阈值分割、四连通域统计与参考孔中心一对一匹配，检出缺孔与孔位偏移并换算至工件毫米坐标；支持内置模拟相机与 **Basler pylon** 虚拟/工业相机、软件触发与 **硬件触发（Line1）** 待命/超时看门狗，并通过三级有界 `Channel<T>` 流水线（采图 → 算法 → 后台落盘/写库）避免阻塞运动与 UI。
- **三维工站与上下料分选仿真**：基于 WPF `Viewport3D` 加载由 FreeCAD 导出的 21 个 IAI 三轴 CAD 零件，实现三轴位姿同步联动、缺陷 3D 反投影标记、待料区上料动画及 OK/NG 双料框分选堆叠动画。
- **Modbus TCP PLC 通信**：内置上位机 Modbus TCP（FC03 / FC16 保持寄存器）服务端与模拟 PLC 客户端，支持任务握手状态机（`IDLE / BUSY / DONE / ACK`）、批次 GUID 幂等去重、运行中断线中止、读响应超时断连恢复，以及无需断线的连续自动生产循环。
- **质量追溯与数据管理**：支持将工件信息（`dbo.Workpiece`）、检测批次（`dbo.InspectionRun`）与点位明细（`dbo.InspectionPointResult`）以图库分离方式持久化至 **SQL Server**（未配置时自动回退至本地 PNG/JSON 归档）；支持按批次号、条码与仅看 NG 条件查库筛选、实时批次良率统计、CSV 导出，以及跨重启点击历史记录完整还原原图与 2D 缺陷标注。

---

## 环境依赖

### 必选运行与开发环境

| 组件 | 要求 / 版本 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows 10 / 11（x64） | WPF 桌面应用（`net8.0-windows`，`x64`） |
| .NET SDK / Runtime | [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或 .NET 8 Windows Desktop Runtime） | 编译与运行核心依赖 |
| C++ 运行库 | Visual C++ 2015–2022 Redistributable（x64） | `OpenCvSharp4` 原生库运行依赖 |

### NuGet 包依赖（构建时自动还原）

| 包名 | 版本 | 用途 |
| --- | --- | --- |
| `OpenCvSharp4` | `4.13.0.20261107` | 图像处理、连通域分析与后台 PNG 编码 |
| `OpenCvSharp4.runtime.win.slim` | `4.13.0.20261107` | Windows x64 OpenCV 原生运行时 |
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
│   ├── Views/                       # MainWindow 界面与 3D 视口渲染/动画
│   ├── ViewModels/                  # StationViewModel 状态编排与命令绑定
│   ├── Motion/                      # 三轴运动仿真、软限位与虚拟触发脉冲总线
│   ├── Vision/                      # OpenCV 缺陷算法、配方管理、相机会话与三级异步流水线
│   ├── Plc/                         # Modbus TCP 服务端/模拟器与协议状态机
│   ├── Storage/                     # SQL Server 仓储、本地 JSON 解析及建表脚本
│   │   └── Sql/                     # CreateSchema.sql / Connection.example.ps1
│   ├── Testing/                     # 自动化回归与自测套件
│   └── Assets/                      # CAD 导出的三轴工站 3D 网格（machine.json）
├── assets/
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

默认启用模拟运动控制器与模拟相机，可直接体验三轴控制、四点配方检测、随机缺陷模拟、Modbus TCP 模拟 PLC 握手、3D 上下料分选及本地历史回看（默认存图目录：`%LOCALAPPDATA%\CAX\MotionVision\captures`）。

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

构建后可通过命令行参数执行各项模块回归检查（退出码 `0` 表示通过，结果写入 `verification-passed.txt`）：

```powershell
$exe = ".\src\bin\Release\net8.0-windows\MotionVision.exe"
& $exe --self-test            # 视觉算法、运动控制、急停/限位与配方回归
& $exe --self-test-plc        # Modbus TCP (FC03/FC16) 握手、幂等去重、断线中止与超时恢复
& $exe --self-test-trigger    # 硬件触发 (Line1) 推图、待命监听与丢脉冲超时看门狗
& $exe --self-test-pipeline   # 采图—算法—存盘三级有界异步流水线解耦与排空
& $exe --self-test-lot        # 生产批次、上下料自动生产、历史查询与缺陷标注回看
```

更多详细操作说明、Modbus 寄存器映射表与 SQL 查询示例可查阅 [docs/guide.md](docs/guide.md)。
