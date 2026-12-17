@echo off
setlocal enabledelayedexpansion

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "MANAGED=C:\Program Files (x86)\Steam\steamapps\common\Cities_Skylines\Cities_Data\Managed"
set "OUTDIR=%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\AIBuilder"
set "OUTDLL=%OUTDIR%\AIBuilder.dll"

if not exist "%MANAGED%\Assembly-CSharp.dll" (
    echo ERROR: Cities: Skylines Managed folder not found at "%MANAGED%"
    exit /b 1
)

if not exist "%OUTDIR%" mkdir "%OUTDIR%"

set "SRCS="
for /r "%~dp0src" %%F in (*.cs) do (
    set "SRCS=!SRCS! "%%F""
)

"%CSC%" /nologo /target:library /optimize+ /nostdlib /noconfig ^
    "/out:%OUTDLL%" ^
    "/r:%MANAGED%\mscorlib.dll" ^
    "/r:%MANAGED%\System.dll" ^
    "/r:%MANAGED%\System.Core.dll" ^
    "/r:%MANAGED%\ICities.dll" ^
    "/r:%MANAGED%\ColossalManaged.dll" ^
    "/r:%MANAGED%\UnityEngine.dll" ^
    "/r:%MANAGED%\UnityEngine.UI.dll" ^
    "/r:%MANAGED%\Assembly-CSharp.dll" ^
    !SRCS!

if errorlevel 1 exit /b 1
echo Built and deployed: "%OUTDLL%"
