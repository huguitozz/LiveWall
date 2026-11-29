@echo off
setlocal
cd /d "%~dp0"

echo ============================================================
echo  Compilando LiveWall AUTOCONTENIDO (incluye .NET 8 y mpv)
echo  El resultado funciona en cualquier Windows 10/11 de 64 bits
echo  sin instalar nada mas.
echo ============================================================
echo.

if exist publish rmdir /s /q publish

dotnet publish LiveWall.csproj -c Release -r win-x64 --self-contained true -o publish
if errorlevel 1 (
  echo.
  echo La compilacion ha fallado. Copia los errores y mandamelos.
  pause
  exit /b 1
)

echo.
echo --- Descargando mpv (portable, win-x86_64) ---

:: Descarga el JSON de la ultima release de mpv
set MPV_API=https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest
set MPV_JSON=%TEMP%\mpv_latest.json
set MPV_ZIP=%TEMP%\mpv_latest.7z

powershell -NoProfile -Command ^
  "[Net.ServicePointManager]::SecurityProtocol = 'Tls12,Tls13';" ^
  "$r = Invoke-RestMethod '%MPV_API%';" ^
  "$asset = $r.assets | Where-Object { $_.name -like 'mpv-x86_64*' -and $_.name -notlike '*debug*' -and $_.name -notlike '*dev*' -and $_.name -like '*.7z' } | Select-Object -First 1;" ^
  "if (-not $asset) { Write-Error 'No se encontro asset de mpv'; exit 1 }" ^
  "$url = $asset.browser_download_url;" ^
  "Write-Host 'Descargando: ' $url;" ^
  "Invoke-WebRequest -Uri $url -OutFile '%MPV_ZIP%' -UseBasicParsing"
if errorlevel 1 (
  echo.
  echo No se pudo descargar mpv automaticamente.
  echo Descargalo manualmente de https://mpv.io/installation/ ^(build de shinchiro, win-x86_64^)
  echo descomprimelo y copia mpv.exe en publish\mpv\mpv.exe
  pause
  exit /b 1
)

:: Busca 7-Zip para descomprimir
set SEVENZIP=
if exist "%ProgramFiles%\7-Zip\7z.exe"           set SEVENZIP=%ProgramFiles%\7-Zip\7z.exe
if exist "%ProgramFiles(x86)%\7-Zip\7z.exe"      set SEVENZIP=%ProgramFiles(x86)%\7-Zip\7z.exe

if "%SEVENZIP%"=="" (
  echo.
  echo 7-Zip no encontrado. Intentando con winget...
  winget install 7zip.7zip -e --source winget --accept-package-agreements --accept-source-agreements >nul 2>&1
  if exist "%ProgramFiles%\7-Zip\7z.exe" set SEVENZIP=%ProgramFiles%\7-Zip\7z.exe
)

if "%SEVENZIP%"=="" (
  echo No se pudo encontrar ni instalar 7-Zip. Descomprime %MPV_ZIP% manualmente
  echo y copia mpv.exe en publish\mpv\mpv.exe
  pause
  exit /b 1
)

set MPV_EXTRACT=%TEMP%\mpv_extract
if exist "%MPV_EXTRACT%" rmdir /s /q "%MPV_EXTRACT%"
mkdir "%MPV_EXTRACT%"
"%SEVENZIP%" x "%MPV_ZIP%" -o"%MPV_EXTRACT%" -y >nul
if errorlevel 1 (
  echo Error al descomprimir mpv.
  pause
  exit /b 1
)

:: Copia mpv.exe a publish\mpv\
if not exist "publish\mpv" mkdir "publish\mpv"
for /r "%MPV_EXTRACT%" %%F in (mpv.exe) do (
  copy /y "%%F" "publish\mpv\mpv.exe" >nul
  goto :mpv_copied
)
:mpv_copied

if not exist "publish\mpv\mpv.exe" (
  echo Error: no se encontro mpv.exe en el archivo descargado.
  pause
  exit /b 1
)

del "%MPV_ZIP%" >nul 2>&1
if exist "%MPV_EXTRACT%" rmdir /s /q "%MPV_EXTRACT%"

echo.
echo Listo: publish\LiveWall.exe  +  publish\mpv\mpv.exe
echo Puedes copiar la carpeta "publish" completa a cualquier PC (es portable),
echo o ejecutar build-installer.bat para generar un instalador.
pause
