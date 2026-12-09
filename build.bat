@echo off
rem Kompilasi ulang memakai compiler C# bawaan Windows (.NET Framework 4.x), tanpa instalasi apa pun.
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /out:GambarKePdf.exe /win32icon:app.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll Core.cs Program.cs
pause
