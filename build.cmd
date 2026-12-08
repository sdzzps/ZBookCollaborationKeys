@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "FRAMEWORK=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
set "WINMD=%ProgramFiles(x86)%\Windows Kits\10\UnionMetadata\10.0.19041.0\Windows.winmd"
set "FACADES=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.5\Facades"
if not exist "build\" mkdir "build"
"%FRAMEWORK%\csc.exe" /nologo /warnaserror /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:build\ZBookCollaborationKeys.exe /win32icon:assets\ZBookCollaborationKeys.ico /resource:assets\ZBookCollaborationKeys.ico,ZBookCollaborationKeys.Tray.ico /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/reference:%FRAMEWORK%\System.Runtime.WindowsRuntime.dll" "/reference:%WINMD%" "/reference:%FACADES%\System.Runtime.dll" "/reference:%FACADES%\System.Runtime.InteropServices.WindowsRuntime.dll" "/reference:%FRAMEWORK%\WPF\WindowsBase.dll" "/reference:%FRAMEWORK%\WPF\UIAutomationClient.dll" "/reference:%FRAMEWORK%\WPF\UIAutomationTypes.dll" src\*.cs
set "BUILD_RESULT=%ERRORLEVEL%"
popd
exit /b %BUILD_RESULT%
