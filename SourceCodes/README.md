# Sentinel Recorder

C# .NET 8 Windows Forms screen recorder for Windows 10/11.

## Features
- Full desktop capture to MP4
- 30 FPS / 60 FPS
- Start / Stop and elapsed-time display
- Select output path
- Automatically downloads FFmpeg Essentials from gyan.dev on first launch if `ffmpeg.exe` is missing
- Extracts only `ffmpeg.exe` into the application folder; temporary archive is deleted

## Build
1. Install .NET 8 SDK and Visual Studio 2022 with .NET desktop development.
2. Run `build.bat`, or open `SentinelRecorder.csproj` and build Release.
3. Output: `publish\SentinelRecorder.exe`.

Internet access is required on first launch if FFmpeg is not already beside the app. The app uses:
https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip

FFmpeg is a separate third-party component. Review its licensing and the distributor's terms before redistributing it with your application.

This version captures video only; microphone and system audio are not included.
