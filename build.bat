@echo off
rem Kompilasi ulang memakai compiler C# bawaan Windows (.NET Framework 4.x), tanpa instalasi apa pun.
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set CSC=%FW%\csc.exe
set WM=%WINDIR%\System32\WinMetadata
"%CSC%" /nologo /target:winexe /optimize+ /out:GambarKePdf.exe /win32icon:app.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:"%FW%\System.Runtime.dll" /r:"%WM%\Windows.Foundation.winmd" /r:"%WM%\Windows.Storage.winmd" /r:"%WM%\Windows.Data.winmd" Core.cs Program.cs
pause
