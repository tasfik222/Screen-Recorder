@echo off
setlocal EnableExtensions
title Sentinel Recorder - Build

echo ==========================================
echo        SENTINEL RECORDER BUILD
echo ==========================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] .NET 8 SDK was not found.
    echo Install it from https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

dotnet restore "%~dp0SentinelRecorder.csproj"
if errorlevel 1 goto :fail

dotnet publish "%~dp0SentinelRecorder.csproj" ^
  --configuration Release ^
  --runtime win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  --output "%~dp0publish"
if errorlevel 1 goto :fail

echo.
echo BUILD SUCCESSFUL
echo Output: %~dp0publish\SentinelRecorder.exe
echo FFmpeg downloads automatically on first launch if missing.
echo.
pause
exit /b 0

:fail
echo.
echo BUILD FAILED - see the errors above.
pause
exit /b 1
