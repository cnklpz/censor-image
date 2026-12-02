@echo off
chcp 65001 >nul
rem 只用 Windows 自带的 .NET Framework 4 编译器和 PowerShell，无需安装任何东西
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set M=%WINDIR%\System32\WinMetadata
if not exist out mkdir out
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\pack-lexicon.ps1 || exit /b 1
"%F%\csc.exe" -nologo -optimize+ -target:winexe -codepage:65001 -out:out\违禁词打码.exe ^
  -resource:build\lexicon.gz,lexicon.gz ^
  -r:System.Drawing.dll -r:System.Windows.Forms.dll -r:System.Core.dll ^
  -r:"%F%\System.Runtime.dll" -r:"%F%\System.Runtime.WindowsRuntime.dll" ^
  -r:"%M%\Windows.Foundation.winmd" -r:"%M%\Windows.Media.winmd" -r:"%M%\Windows.Graphics.winmd" ^
  -r:"%M%\Windows.Storage.winmd" -r:"%M%\Windows.Globalization.winmd" ^
  src\CensorImage.cs || exit /b 1
echo 已生成 out\违禁词打码.exe
