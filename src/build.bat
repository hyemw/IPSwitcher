@echo off
cd /d %~dp0
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /win32icon:IPSwitcher.ico /out:IPSwitcher.exe IPSwitcher.cs
if %errorlevel%==0 (echo Compile succeeded: IPSwitcher.exe) else (echo Compile FAILED)
pause
