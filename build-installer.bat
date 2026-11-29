@echo off
setlocal
cd /d "%~dp0"

echo ============================================================
echo  Generando el instalador de LiveWall (Inno Setup)
echo ============================================================
echo.

rem 1) Compila la version autocontenida (lleva .NET 8 y mpv dentro)
call build.bat
if errorlevel 1 exit /b 1

rem 2) Busca el compilador de Inno Setup
set "ISCC="
for %%P in (
  "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
  "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
  "%ProgramFiles%\Inno Setup 6\ISCC.exe"
) do if exist %%P set "ISCC=%%~P"

if not defined ISCC (
  echo.
  echo No se encuentra Inno Setup 6. Intentando instalarlo con winget...
  winget install -e --id JRSoftware.InnoSetup --accept-source-agreements --accept-package-agreements
  for %%P in (
    "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
    "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
    "%ProgramFiles%\Inno Setup 6\ISCC.exe"
  ) do if exist %%P set "ISCC=%%~P"
)

if not defined ISCC (
  echo.
  echo No se pudo localizar Inno Setup. Instalalo desde https://jrsoftware.org/isdl.php
  echo y vuelve a ejecutar este archivo. Mientras tanto, la carpeta "publish"
  echo ya funciona en cualquier PC sin instalar nada.
  pause
  exit /b 1
)

"%ISCC%" installer.iss
if errorlevel 1 (
  echo.
  echo Fallo al generar el instalador. Copia los errores y mandamelos.
  pause
  exit /b 1
)

echo.
echo Listo: installer-output\LiveWall-Setup-1.5.0.exe
pause
