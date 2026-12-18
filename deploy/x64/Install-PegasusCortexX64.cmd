@echo off
setlocal
if "%~1"=="" (
    echo Pegasus Cortex V2 installation requires explicit package roots and release identity.
    echo.
    echo Usage: Install-PegasusCortexX64.cmd -PublishRoot ^<path^> -LauncherRoot ^<path^> -ReleaseVersion ^<version^> [-PlanOnly]
    exit /b 2
)

pwsh.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-PegasusCortexV2X64.ps1" %*
exit /b %ERRORLEVEL%
