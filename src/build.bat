@echo off
chcp 65001 >nul
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /optimize+ /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /win32icon:blokac.ico /out:..\BlokAc.exe BlokAc.cs
if errorlevel 1 (echo Xeta: yigilmadi & pause & exit /b 1)
echo Hazirdir: %~dp0..\BlokAc.exe
