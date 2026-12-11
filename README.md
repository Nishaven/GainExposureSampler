# 增益曝光采样工具（GainExposureSampler）

基于母版工程 `参考工程/SmartVisionSystem`（SVS 智能视觉系统）衍生的**全新功能软件**：
选择相机后，按可自定义的 **最大/最小增益、最大/最小曝光、增益步进、曝光步进、拍照间隔**
顺序拍摄不同增益与曝光组合的图片，并保存到**可变更的指定路径**。

- **需求① 遍历所有相机**：枚举 GigE / USB3 / CameraLink 全部在线设备，列表选择。
- **需求② 参数化顺序采样**：增益档 × 曝光档 × 每组张数 逐组合拍照落盘，附 CSV 清单。
- **需求③ 独立资料文件夹**：全部源码与运行资料位于仓库根目录新建的 `增益曝光采样工程/`。
- **VIDI 模型识别（2026-12-07 新增）**：选一个采样文件夹与 ViDi（Cognex Deep Learning）读码模型 → 逐张识别 → 按 VIN 规则判定是否正确 → 输出「图片识别结果清单 / 增益×曝光统计与推荐 / 本次识别汇总」三表 xlsx，推荐最佳增益/曝光组合。
- **外部图片 VIDI 批量读图（2026-12-10 新增）**：图片来源不是本软件采样输出（无采样清单、文件名不含增益/曝光）时同样可批量识别（文件夹下拉旁「浏览…」任选目录，或命令行 `--recognize <路径>`），此时结果 xlsx **仅保留表1 V码检验结果**，增益/曝光缺失以 `--` 代替。

## 快速开始

### 方式一：双击单个 EXE（最简，推荐）

在资源管理器打开本目录（`增益曝光采样工程\`），**双击 `GainExposureSampler.exe`** 即可。

该 exe 为**自包含单文件程序**（约 1.7 MB）：SunnyUI、log4net 及日志配置均已内嵌，
**无需任何额外 DLL**，可直接拷贝到任意机器单独运行（目标机需装 .NET Framework 4.8 + 海康 MVS）。
「VIDI 识别」功能另需目标机安装 Cognex VisionPro Deep Learning 2.1 运行时并插入许可加密锁；未安装时其它功能不受影响。

### 方式二：双击启动脚本

双击 `启动采样工具.bat`，效果同上；若 exe 不存在会自动编译并发布。

### 方式三：命令行

```bat
:: 编译（VS2022 或命令行）
cd 增益曝光采样工程\GainExposureSampler
dotnet build -c Release

:: 产物为单文件 bin\AnyCPU\Release\net48\GainExposureSampler.exe
:: 遍历相机自检
GainExposureSampler.exe --selftest

:: 启动界面
GainExposureSampler.exe
```

也可用一条脚本完成「编译 + 自检」：

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File 增益曝光采样工程\scripts\build.ps1 selftest
```

> 脚本兼容 Windows PowerShell 5.1 与 pwsh 7；本文件所在工程内的 `.ps1` **必须存为 UTF-8 with BOM**，否则 5.1 解码中文注释会报语法错。
> 程序是 WinExe，在 PowerShell 中用 `&` 调用不会等待、拿不到退出码；取退出码请在 `cmd /c` 中调用。

命令行批量采样示例（存图路径已固定为 `运行资料\采样图片`，`--out` 已废弃）：
```bat
GainExposureSampler.exe --capture --serial DA12345678 ^
  --min-gain 0 --max-gain 18 --gain-step 3 ^
  --min-exp 1000 --max-exp 20000 --exp-step 1000 ^
  --interval 500 --format bmp
```

命令行识别（输出 `运行资料\识别结果\识别结果_{文件夹}_{时间}.xlsx`，含 3 个 Sheet）：
```bat
GainExposureSampler.exe --recognize 采样任务_20261207_144430 --rule standard --year on
```

## 目录结构

```
增益曝光采样工程/
├── GainExposureSampler.sln
├── GainExposureSampler.exe     签名后的可直接运行程序（与 bin/Release 产物一致）
├── docs/                       设计方案、需求规格、使用手册、参数说明、VIDI 识别设计
├── scripts/                    编译与自检脚本
├── GainExposureSampler/        主工程（Core / UI / Logging；Core/Vidi 为识别模块）
└── 运行资料/                    运行期生成：配置、日志、采样图片、识别结果、VIDI模型
```

## 技术栈

| 项 | 说明 |
|---|---|
| 框架 | .NET Framework 4.8，WinForms |
| UI | SunnyUI 3.4.0（NuGet） |
| 日志 | log4net 2.0.15（文件 + 界面双通道） |
| 相机 | 海康机器人 MVS SDK 3.4.2（复用母版 MVCamera.cs 官方封装） |

**运行前置**：安装海康 MVS（客户端 + 驱动），相机与主机同网段。

VIDI 识别（可选）：Cognex VisionPro Deep Learning 2.1（ViDi .NET 运行时，仅 64 位）+ CodeMeter Runtime + 许可加密锁 + NVIDIA 显卡。ViDi 程序集在运行期从安装目录按需加载，不内嵌、不随 exe 分发。

## 文档

- [设计方案与10节点实施计划](docs/00-设计方案与10节点计划.md)（断点接入式节点划分与验收标准）
- [需求规格说明](docs/01-需求规格说明.md)
- [使用手册](docs/02-使用手册.md)
- [参数与文件说明](docs/03-参数与文件说明.md)
- [VIDI 识别功能设计与实施记录](docs/04-VIDI识别功能设计方案.md)
