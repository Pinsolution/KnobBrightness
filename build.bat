@echo off
chcp 65001 >nul
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [ERROR] 未找到 Windows 内置 .NET 4.x 编译器: %CSC%
    pause
    exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /utf8output /codepage:65001 /out:"%~dp0KnobBrightness.exe" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "%~dp0KnobBrightness.cs"
if %errorlevel% neq 0 (
    echo [ERROR] 编译失败
    pause
    exit /b 1
)
echo [OK] 编译成功: %~dp0KnobBrightness.exe
