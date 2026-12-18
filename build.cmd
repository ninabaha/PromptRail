@echo off
setlocal
cd /d "%~dp0"
set "framework=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%framework%\csc.exe" (
    echo Microsoft .NET Framework 4.x compiler not found.
    exit /b 1
)
if not exist bin mkdir bin
"%framework%\csc.exe" /nologo /optimize+ /codepage:65001 /target:winexe /out:bin\PromptRail.exe /lib:"%framework%\WPF" /r:UIAutomationClient.dll,UIAutomationTypes.dll,WindowsBase.dll PromptRail.cs
if errorlevel 1 exit /b 1
echo Built bin\PromptRail.exe
