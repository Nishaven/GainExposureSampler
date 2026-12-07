# ============================================================
# build.ps1 —— 增益曝光采样工具（GainExposureSampler）编译与自检脚本
#
# 用法（Windows PowerShell 5.1 与 pwsh 7 均可）：
#   powershell -ExecutionPolicy Bypass -File build.ps1                 编译 Debug / AnyCPU
#   powershell -ExecutionPolicy Bypass -File build.ps1 release         编译 Release / AnyCPU
#   powershell -ExecutionPolicy Bypass -File build.ps1 x64             编译 Debug / x64
#   powershell -ExecutionPolicy Bypass -File build.ps1 selftest        编译 Debug 后跑 --selftest
#   powershell -ExecutionPolicy Bypass -File build.ps1 releasetest     编译 Release 后跑 --selftest
#
# 退出码：dotnet 编译失败返回 1；selftest 模式透传程序退出码
#         （0 成功 / 2 参数错误 / 3 无相机 / 4 打开失败 / 5 采样有失败）。
#
# 注意：本文件必须存为「UTF-8 with BOM」——Windows PowerShell 5.1 读取无 BOM
#       的 UTF-8 脚本时会按系统 ANSI 代码页解码，中文注释会破坏语法解析。
# ============================================================
param(
    [Parameter(Position = 0)]
    [ValidateSet("debug", "release", "x64", "selftest", "releasetest")]
    [string]$Mode = "debug"
)

$ErrorActionPreference = "Stop"

# 切到工程根（scripts 的上一级），保证相对路径与日志/资料定位一致
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$proj = Join-Path $root "GainExposureSampler\GainExposureSampler.csproj"

if (-not (Test-Path -LiteralPath $proj)) { Write-Error "找不到工程文件：$proj" }

switch ($Mode) {
    "release"     { $config = "Release"; $platform = "AnyCPU"; $test = $false }
    "x64"         { $config = "Debug";   $platform = "x64";    $test = $false }
    "releasetest" { $config = "Release"; $platform = "AnyCPU"; $test = $true  }
    "selftest"    { $config = "Debug";   $platform = "AnyCPU"; $test = $true  }
    default       { $config = "Debug";   $platform = "AnyCPU"; $test = $false }
}

Write-Host "== 编译 $config|$platform ==" -ForegroundColor Cyan
& dotnet build $proj -c $config -p:Platform=$platform --nologo -v minimal
if ($LASTEXITCODE -ne 0) { Write-Host "编译失败（dotnet 退出码 $LASTEXITCODE）" -ForegroundColor Red; exit 1 }

$exeDir = Join-Path $root "GainExposureSampler\bin\$platform\$config\net48"
$exe = Join-Path $exeDir "GainExposureSampler.exe"
Write-Host "产物：$exe" -ForegroundColor DarkGray
if (-not (Test-Path -LiteralPath $exe)) { Write-Error "找不到生成的可执行文件：$exe"; exit 1 }

if ($test) {
    # 本程序是 WinExe（子系统=Windows）：PowerShell 的 & 调用不会等待它，
    # $LASTEXITCODE 会失真，故经 cmd /c 同步等待并取其退出码。
    Write-Host "== 相机自检（--selftest）==" -ForegroundColor Cyan
    & cmd /c "`"$exe`" --selftest"
    $code = $LASTEXITCODE
    switch ($code) {
        0 { Write-Host "自检通过：已枚举并逐台读取相机能力。" -ForegroundColor Green }
        3 { Write-Host "自检返回 3：本机未接相机（无相机环境下即为预期结果）。" -ForegroundColor Yellow }
        default { Write-Host "自检返回 $code（2=参数错误 4=打开失败 5=采样有失败）" -ForegroundColor Red }
    }
    exit $code
}

Write-Host "完成。" -ForegroundColor Green
