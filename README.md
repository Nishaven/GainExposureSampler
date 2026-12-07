# 增益曝光采样工具（GainExposureSampler）

基于母版工程 `参考工程/SmartVisionSystem`（SVS 智能视觉系统）衍生的**全新功能软件**：
选择相机后，按可自定义的 **最大/最小增益、最大/最小曝光、增益步进、曝光步进、拍照间隔**
顺序拍摄不同增益与曝光组合的图片，并保存到**可变更的指定路径**。

- **需求① 遍历所有相机**：枚举 GigE / USB3 / CameraLink 全部在线设备，列表选择。
- **需求② 参数化顺序采样**：增益档 × 曝光档 × 每组张数 逐组合拍照落盘，附 CSV 清单。
- **需求③ 独立资料文件夹**：全部源码与运行资料位于仓库根目录新建的 `增益曝光采样工程/`。

## 快速开始

### 方式一：双击单个 EXE（最简，推荐）

在资源管理器打开本目录（`增益曝光采样工程\`），**双击 `GainExposureSampler.exe`** 即可。

该 exe 为**自包含单文件程序**（约 1.5 MB）：SunnyUI、log4net 及日志配置均已内嵌，
**无需任何额外 DLL**，可直接拷贝到任意机器单独运行（目标机需装 .NET Framework 4.8 + 海康 MVS）。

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

## 目录结构

```
增益曝光采样工程/
├── GainExposureSampler.sln
├── docs/                       设计方案、需求规格、使用手册、参数说明
├── scripts/                    编译与自检脚本
├── GainExposureSampler/        主工程（Core / UI / Logging）
└── 运行资料/                    运行期生成：配置、日志、采样图片
```

## 技术栈

| 项 | 说明 |
|---|---|
| 框架 | .NET Framework 4.8，WinForms |
| UI | SunnyUI 3.4.0（NuGet） |
| 日志 | log4net 2.0.15（文件 + 界面双通道） |
| 相机 | 海康机器人 MVS SDK 3.4.2（复用母版 MVCamera.cs 官方封装） |

**运行前置**：安装海康 MVS（客户端 + 驱动），相机与主机同网段。

## 文档

- [设计方案与10节点实施计划](docs/00-设计方案与10节点计划.md)（断点接入式节点划分与验收标准）
- [需求规格说明](docs/01-需求规格说明.md)
- [使用手册](docs/02-使用手册.md)
- [参数与文件说明](docs/03-参数与文件说明.md)
