@echo off
setlocal
rem ============================================================
rem  GainExposureSampler launcher (double-click to start)
rem  单文件 EXE，无需任何额外 DLL。
rem ============================================================
chcp 936 >nul 2>nul
cd /d "%~dp0"

if exist "GainExposureSampler.exe" (
    "GainExposureSampler.exe"
    goto :done
)
if exist "GainExposureSampler\bin\AnyCPU\Release\net48\GainExposureSampler.exe" (
    "GainExposureSampler\bin\AnyCPU\Release\net48\GainExposureSampler.exe"
    goto :done
)
if exist "GainExposureSampler\bin\AnyCPU\Debug\net48\GainExposureSampler.exe" (
    "GainExposureSampler\bin\AnyCPU\Debug\net48\GainExposureSampler.exe"
    goto :done
)

echo 未找到程序，正在编译...
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [错误] 未安装 .NET SDK，请用 Visual Studio 打开 GainExposureSampler.sln 编译。
    pause
    goto :done
)
dotnet build "GainExposureSampler\GainExposureSampler.csproj" -c Release -v q --nologo
if exist "GainExposureSampler\bin\AnyCPU\Release\net48\GainExposureSampler.exe" (
    copy /y "GainExposureSampler\bin\AnyCPU\Release\net48\GainExposureSampler.exe" "GainExposureSampler.exe" >nul
    "GainExposureSampler.exe"
) else (
    echo [错误] 编译后仍未找到 exe。
    pause
)
:done
endlocal