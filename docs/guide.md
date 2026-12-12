# piece-inspection 运动与视觉检测

下载包解压后，打开 `app` 文件夹，运行 `MotionVision.exe`，默认连接模拟控制器与模拟相机。本机已具备所需 .NET 8 Windows Desktop 运行时。`source` 文件夹包含源码。

1. 设置目标 X/Y/Z 和速度，点“移动到目标”。模型与反馈位置同步。
2. 使用点动或模拟回零。软件范围为 X 0–200、Y 0–150、Z 0–50 mm，Z 增大时检测头下降。
3. 选择正常、缺孔或孔位偏移，点“拍照并检测”。手动拍照按当前 XYZ 反馈位置成像。可保持 X=100、Y=75，分别移动到 Z=0 和 Z=50 mm 后拍照，比较孔径和图像下方的倍率。画面只对视野内的完整目标孔判定。视野内无完整目标时仍显示拍摄画面，并提示未判定。
4. 点“运行当前配方”。默认配方依次前往四个预设位置，每张图检查对应的目标孔。选择缺孔或孔位偏移时，缺陷发生在 P3 对应的工件孔。停止或模拟急停会取消剩余配方，急停复位后可重新运行。
5. 图像和带拍照反馈位姿的 JSON 结果保存到 `%LOCALAPPDATA%\piece-inspection\MotionVision\captures`。记录可另存为 CSV。

三维网格由本项目的 `XYZ_Vision_Station.FCStd` 导出，保留 21 个 CAD 零件。拖动旋转，滚轮缩放。红色标记表示配方检出的缺陷，缺孔标在应有孔的位置，偏移标在实际孔中心。标记随工件载台移动，结果 JSON 中的 `WorkpieceDefects` 包含以毫米为单位的坐标。

视觉算法使用灰度阈值、四连通区域、面积/长宽比筛选以及与参考孔中心的一对一匹配。导入图像需为同一构图、已对齐的四孔板，支持等比例分辨率变化。模拟标定在 Z=25 mm 时为 4 px/mm，像素 X 朝右、Y 朝下。工件坐标换算使用曝光时反馈位置，工件 Y 与载台 Y 反向。

本版本用 WPF 的 Viewport3D 显示三维模型，用 OpenCvSharp 调用 OpenCV 的阈值分割和四连通域统计。手动拍照和四点配方按模拟控制器的反馈位姿对同一个 140 × 100 mm 虚拟孔板做平面投影。X 和 Y 改变取景位置，Z 增大时倍率增加。运动控制和标定基于仿真。

从源码运行需要 Windows x64、.NET 8 SDK 和 Visual C++ 2022 Redistributable。首次构建时，NuGet 会还原 OpenCvSharp 和 Basler pylon 的 .NET SDK 包。在仓库根目录执行以下命令。

```powershell
dotnet run --project .\src\MotionVision.csproj -c Release
```

界面标题和结果 JSON 会显示 OpenCV。运行 `MotionVision.exe --self-test` 可执行视觉及运动控制回归检查，退出码 0 表示成功。

## 用 SQL Server 保存工件检测记录

1. 在 SQL Server 2016 或更新版本上，用 SSMS 或 `sqlcmd` 执行 [src/Storage/Sql/CreateSchema.sql](../src/Storage/Sql/CreateSchema.sql)。脚本创建 `MotionVision` 数据库以及 `dbo.Workpiece`、`dbo.InspectionRun` 和 `dbo.InspectionPointResult` 三张表。运行程序的 Windows 账户需要对 `Workpiece` 的 `SELECT`、`INSERT` 权限，对 `InspectionRun` 的 `SELECT`、`INSERT`、`UPDATE` 权限，以及对 `InspectionPointResult` 的 `INSERT` 权限。
2. 参照 [src/Storage/Sql/Connection.example.ps1](../src/Storage/Sql/Connection.example.ps1)，在启动程序的 PowerShell 中设置连接字符串。把服务器名称替换成证书匹配的实际主机名。需要从桌面直接启动时，可以把同名变量配置为当前用户的环境变量，然后重新启动程序。

   ```powershell
   $env:MOTIONVISION_SQL_CONNECTION_STRING = 'Server=sqlserver.example.local;Database=MotionVision;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;Connect Timeout=5'
   dotnet run --project .\src\MotionVision.csproj -c Release
   ```

3. 在主窗口“检测记录”上方扫码或输入工件条码，再拍照、导入图像、运行配方或从 PLC 发起检测。条码去除首尾空白后区分大小写，长度上限为 100。首次检测时自动登记工件，同条码复检时新增检测批次。型号和生产批号是可选数据库字段，可由工件主数据补充。

设置连接字符串后，每个点位通过 SQL Server 保存判定、曝光时 XYZ、缺陷明细及本地 PNG 路径。点位的 `ResultJson` 包含 `WorkpieceDefects` 等原始检测信息。数据库时间列使用 UTC。没有设置连接字符串时，程序使用本地文件存储。

数据库写入失败时，程序停止本次检测并在日志中显示失败批次或点位。已生成的本地文件可用于核对，使用 `RunId` 和 `ResultId` 与数据库记录匹配。如果数据库在收尾时不可用，批次可能停留在 `Running`，需根据日志和本地文件核对。正常停止或急停时，数据库可用则分别记录 `Aborted` 或 `Emergency`，并保留已保存点位。

用同一条码运行两次默认配方，可以执行下面的查询查看两个批次及各批的点位数量。将 `TEST-001` 替换为实际条码。

```sql
SELECT w.SerialNumber, r.RunId, r.PlcJobId, r.RecipeName, r.StartedAtUtc,
       r.Status, r.Verdict, COUNT(p.ResultId) AS PointCount
FROM dbo.Workpiece AS w
JOIN dbo.InspectionRun AS r ON r.WorkpieceId = w.WorkpieceId
LEFT JOIN dbo.InspectionPointResult AS p ON p.RunId = r.RunId
WHERE w.SerialNumber = N'TEST-001'
GROUP BY w.SerialNumber, r.RunId, r.PlcJobId, r.RecipeName, r.StartedAtUtc, r.Status, r.Verdict
ORDER BY r.StartedAtUtc DESC;
```

## Basler pylon 虚拟相机

1. 安装与 `Basler.Pylon.NET5` 12.0.0.1389 匹配的 Windows x64 pylon 运行时（pylon 26.05 系列），勾选 **Camera Emulation Support**。[安装说明](https://docs.baslerweb.com/software-installation-%28windows%29)
2. 在同一个 PowerShell 会话中设置环境变量并启动程序。

   ```powershell
   $env:PYLON_CAMEMU = '1'
   dotnet run --project .\src\MotionVision.csproj -c Release
   ```

3. 勾选 **使用 Basler pylon 虚拟相机**。手动拍照和四点配方会把当前模拟场景加载到官方虚拟相机，通过软件触发取回 Mono8 图像，再交给 OpenCV。保存的 JSON 会记录 pylon 来源与虚拟相机序列号。
4. 勾选 **模拟下一帧取图失败** 后拍照。SDK 会返回一帧失败结果，界面会显示失败并记录日志，该帧不生成 OK/NG 记录或检测文件。再次拍照可验证恢复。

默认使用内置模拟相机，可以直接离线使用。设置环境变量后，还可以运行 `MotionVision.exe --self-test-pylon`，验证四点软触发采集、P3 缺陷、失败帧处理和重试。自测会在当前目录写入 `verification-passed.txt` 或 `verification-error.txt`。[Basler 相机仿真文档](https://docs.baslerweb.com/camera-emulation)

## 示教和保存配方

1. 在左栏展开“检测配方编辑”，点“新建草稿”，填写名称。
2. 通过目标位置或点动移动工站，每到一个检测位置就点“记录当前位置”。可以更新或删除选中点。新示教的点检测该位置视野内的所有完整参考孔。
3. 设定到位等待、曝光和孔位公差，点击“保存并启用”。到位等待发生在运动结束和触发采集之间。pylon 模式将曝光写入 SDK 的相机参数，内置模拟相机用曝光值缩放亮度。孔位公差按毫米比较检测孔与参考孔中心的偏移。
4. 运行当前配方，或关闭软件后重新打开再运行。软件从 `%LOCALAPPDATA%\piece-inspection\MotionVision\recipe.json` 恢复上次启用的配方。可用“另存副本”和“导入配方”管理多份配方。

## PLC 模拟器

右下角点“连接模拟 PLC”后，上位机在 `127.0.0.1` 的动态端口启动 Modbus TCP 服务端，内置模拟 PLC 通过独立客户端连入。端口显示在界面，设备 ID 为 1，地址从 0 开始。若要使用早期的逐行文本协议，在首次连接前勾选“文本协议”。

| 保持寄存器地址 | 用途 |
| --- | --- |
| 0–7 | 请求批次 GUID 的 16 个字节，按标准 GUID 字符串的十六进制顺序排列，每字两个字节，高位在前 |
| 8 | 命令，1 为 START，2 为 ACK。使用 FC16（0x10）一次写完地址 0–8 |
| 9 | 批次状态，0 为 IDLE，1 为 BUSY，2 为 DONE |
| 10 | 批次结果，0 为无结果，1 为 OK，2 为 NG，3 为 ABORTED，4 为 FAULT |
| 11–18 | 当前批次 GUID，与地址 0–7 的字节序一致 |
| 19 | 最后一次命令结果，0 为接受或已在处理，1 为重复已确认批次，2 为未就绪，3 为 ACK 不匹配 |

使用 FC03 读取保持寄存器。连接重建后可读取 9–18 恢复批次状态，命令结果寄存器按连接重置。FC16 响应确认寄存器写入，业务是否接单以状态与命令结果寄存器为准。[Modbus 功能码规范](https://www.modbus.org/docs/Modbus_Application_Protocol_V1_1b3.pdf)

| PLC 命令 | 上位机回应 |
| --- | --- |
| `START <批次 GUID>` | 接单后返回 `BUSY <GUID>`。同 ID 在运行中或待确认时返回该批现有状态，已确认的 ID 返回 `DUPLICATE <GUID>`。已有未确认批次时拒绝新 ID。 |
| `STATUS` | 返回 `IDLE`、`BUSY <GUID>` 或 `DONE <GUID> <结果>`。结果为 `OK`、`NG`、`ABORTED` 或 `FAULT`。 |
| `ACK <批次 GUID>` | 匹配待确认的批次后返回 `IDLE`。检测结果 JSON 带有 PLC 批次 ID。 |

演示顺序为“START 新批次 → 重发 START → 等待 DONE → 读取状态 → ACK 确认”。再次重发已确认批次会返回 `DUPLICATE`。另起一批，在 BUSY 时点“模拟断线”。上位机检测到连接关闭后中止检测并保留 `DONE … ABORTED`，模拟 PLC 重连查询并确认后，可用新 ID 下发下一件。

验证响应超时时，可把速度调低、勾选“丢弃下一次读响应”，再点“START 新批次”。START 寄存器写入后，下一次状态读取不返回，客户端 3 秒超时并关闭连接。如果批次仍在运行，上位机会中止并保留结果。如果批次已完成，则保留已完成结果。重连后先查看原批次状态，再重发同一 ID 或 ACK 确认。批次状态和去重记录保存在上位机进程内，可跨 TCP 重连恢复。

运行 `MotionVision.exe --self-test-plc` 可检查 FC03 和 FC16 报文、配方保存与恢复、重复触发、断线中止，以及写入成功但后续读取超时时的重连恢复。

## 硬件触发模式（Line1 / 模拟 IO 脉冲）

1. 在右栏勾选 **硬件触发（Line1）**，或在“检测配方编辑”中将触发模式设为 **硬件触发（Line1）** 并设置触发超时（200–15000 ms）后保存启用。
2. **配方流水线运行**：点击“运行当前配方”时，相机会话保持常驻监听并通过有界异步通道（`Channel`）回调推图；运动控制器到位稳定后自动输出 Line1 上升沿脉冲并立即前往下一点，后台消费协程异步完成 OpenCV 检测与结果落盘，不再阻塞运动节奏。结果 JSON 中会记录 `TriggerKind`、`TriggerSequence` 与 `TriggerLatencyMs`。
3. **待命监听与手动模拟脉冲**：点击 **硬件触发待命** 后相机持续挂起监听，可先点动或移动三轴到任意位置，再点 **发送模拟 IO 脉冲**，观察相机被动回调出图并完成检测。
4. **超时看门狗验证**：勾选 **模拟丢脉冲（超时）** 后执行拍照或配方，系统在设定超时时间内未收到脉冲与图像时会报超时故障并安全停止；再次触发可验证恢复。
5. 对真实物理 Basler 相机，驱动按 `TriggerSource = Line1`、`TriggerActivation = RisingEdge` 与 `StreamGrabber.ImageGrabbed` 回调常驻监听配置；对无物理引脚的 `BaslerCamEmu` 虚拟相机，通过内置虚拟触发总线（`ITriggerBus`）桥接外部脉冲事件。

运行 `MotionVision.exe --self-test-trigger` 可回归验证硬件触发四点推图流水线、配方触发参数持久化、待命监听手动脉冲、丢脉冲超时看门狗、恢复以及急停中断。

## 采图—算法—存盘异步流水线

软件内置三级有界异步通道（`System.Threading.Channels.Channel<T>`）流水线，将耗时环节彻底解耦：

1. **阶段 1（运动与采图）**：软触发或硬件触发获取到图像后立即投递至有界待检队列（容量 16，背压保护），机械轴无需等待算图和写盘即可直接奔赴下一点位。
2. **阶段 2（后台 OpenCV 检测与 UI 刷新）**：独立后台工作协程完成 OpenCV 阈值分割、四连通域匹配与冻结位图生成，检测结果立刻回到 UI 线程刷新 2D 叠加层、3D 缺陷标记与结果表格，并记录单帧算法耗时（`InspectMs`）。
3. **阶段 3（后台异步落盘与 SQL Server 写入）**：独立落盘协程从有界待存队列（容量 32）取任务，在后台线程通过 OpenCV 编码 PNG 并异步写入本地文件与 SQL Server，消除 WPF UI 线程磁盘卡顿；窗口底部状态栏右侧实时显示待检/待存队列深度、算法耗时、存盘耗时与累计帧数，退出时自动排空已入队落盘任务。

运行 `MotionVision.exe --self-test-pipeline` 可验证三级流水线异步解耦、算图不等存盘、后台 PNG/JSON 落盘、批次排空及无死锁安全退出。

## 生产批次、上下料自动生产与历史追溯

1. **生产批次与上下料**：在“检测运行”页可配置生产批次号（如 `LOT-20261211-01`）与工件条码（默认 `WP-0001`）。点 **新批** 开启新批次并重置良率统计；点 **上料/换件** 自动递增条码并清空上一件 3D 缺陷标记；检测结束后点 **分选下料** 按 OK/NG 分选归类。顶部状态栏实时显示工位状态与本批良率。
2. **无缝衔接下一批与自动连续生产**：PLC 模式下，本批次执行完毕后无需断线，直接点 **ACK 确认**（若尚未读取状态会自动先经 Modbus TCP 读取 `DONE` 批次再确认）即可回到 `IDLE` 并开始下一批；点击 **自动连续生产** 可自动循环执行“上料递增条码 → PLC START / 配方检测 → 自动 ACK → OK/NG 分选下料 → 下一件”。
3. **检测追溯与历史回看**：检测记录表格包含批次号、工件条码、触发方式、点位与判定结果，支持按关键词和 **仅看 NG** 筛选，点击 **查库刷新 / 加载历史**（或在筛选框按回车）可主动按条件查询 SQL Server 或本地归档 JSON；支持点击 **存图目录** 打开本地归档、导出含完整追溯字段的 CSV；**点击任意历史记录行** 即可在右侧 2D 视图完整还原原图及绿圈/红叉缺陷标注。配置 SQL Server 后，启动时还会自动加载最近的历史记录。

运行 `MotionVision.exe --self-test-lot` 可验证不断线一键 ACK 衔接下一批、Modbus TCP 自动连续生产、批次良率与上下料、NG/关键词筛选及历史图像回看。
