@echo off
rem Builds LiteWall.exe using the C# compiler that ships with Windows (.NET Framework 4.x).
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Could not find csc.exe. Turn on ".NET Framework 4.8" in "Turn Windows features on or off".
  pause
  exit /b 1
)

for %%I in ("%CSC%") do set "FW=%%~dpI"
set "MD=%WINDIR%\System32\WinMetadata"
set "WINRT=/define:WINRT /r:"%MD%\Windows.Foundation.winmd" /r:"%MD%\Windows.Media.winmd" /r:"%MD%\Windows.Storage.winmd" /r:"%FW%System.Runtime.dll" /r:"%FW%System.Threading.Tasks.dll" /r:"%FW%System.Runtime.WindowsRuntime.dll" /r:"%FW%System.Runtime.InteropServices.WindowsRuntime.dll""
if not exist "%MD%\Windows.Media.winmd" set "WINRT="

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 /win32icon:LiteWall.ico /out:LiteWall.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll %WINRT% ^
  LiteWall.cs

if errorlevel 1 (
  echo.
  echo Build failed - see the errors above.
  pause
  exit /b 1
)

echo.
echo Built LiteWall.exe
pause
