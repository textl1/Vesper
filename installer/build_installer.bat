@echo off
chcp 65001 >nul
setlocal
title Сборка установщика Vesper_Setup.exe
echo ============================================================
echo   Установщик Vesper_Setup.exe  (несколько минут)
echo ============================================================
echo.
echo Запуск:  build_installer.bat            публикация и установщик
echo          build_installer.bat skipbuild  только установщик (если publish уже собран)
echo.

rem ---- пути: этот батник лежит в installer\, корень репозитория - папкой выше
set "ROOT=%~dp0.."
pushd "%ROOT%"
if errorlevel 1 goto fail

rem ---- 1. публикация self-contained (без личных settings.json)
if /i "%1"=="skipbuild" goto have_exe
echo Публикую приложение (dotnet publish, self-contained)...
dotnet publish src\Jarvis.App -c Release -r win-x64 --self-contained true -o installer\publish
if errorlevel 1 goto fail
:have_exe
if not exist "installer\publish\Jarvis.App.exe" (
  echo [ОШИБКА] Нет файла installer\publish\Jarvis.App.exe. Запустите build_installer.bat без слова skipbuild.
  goto fail
)
rem личные настройки не должны попасть в установщик
if exist "installer\publish\settings.json" del /q "installer\publish\settings.json"
if exist "installer\publish\jarvis_notes.json" del /q "installer\publish\jarvis_notes.json"
if exist "installer\publish\jarvis_notes.txt" del /q "installer\publish\jarvis_notes.txt"
if exist "installer\publish\jarvis_memory.json" del /q "installer\publish\jarvis_memory.json"
if exist "installer\publish\jarvis_extra.json" del /q "installer\publish\jarvis_extra.json"
if exist "installer\publish\jarvis-data.json" del /q "installer\publish\jarvis-data.json"
if exist "installer\publish\jarvis-reminders.json" del /q "installer\publish\jarvis-reminders.json"
if exist "installer\publish\clip_history.json" del /q "installer\publish\clip_history.json"
if exist "installer\publish\shelf.json" del /q "installer\publish\shelf.json"
if exist "installer\publish\island_notes.json" del /q "installer\publish\island_notes.json"

if not exist "src\Jarvis.App\vesper.ico" (
  echo Иконки нет, генерирую...
  python "installer\make_icon.py"
  if errorlevel 1 powershell -NoProfile -ExecutionPolicy Bypass -File "installer\make_icon.ps1"
  if errorlevel 1 goto fail
)

rem ---- 2. Inno Setup: бесплатная программа, которая делает установщики
call :findiscc
if not defined ISCC (
  echo Inno Setup не найден. Пробую поставить через winget (бесплатная программа, нужна только для сборки)...
  winget install --id JRSoftware.InnoSetup -e --silent --accept-package-agreements --accept-source-agreements
  call :findiscc
)
if not defined ISCC (
  echo.
  echo [ОШИБКА] Не удалось найти Inno Setup. Скачайте и установите его: https://jrsoftware.org/isdl.php
  echo (при установке выберите "Install for me only"), потом запустите build_installer.bat skipbuild.
  goto fail
)
echo Inno Setup: %ISCC%

rem ---- 3. версия
set "VER=1.0.1"

echo.
echo Собираю установщик...
"%ISCC%" /Qp /DAppVer=%VER% installer\VesperSetup.iss
if errorlevel 1 goto fail

popd
echo.
echo ============================================================
echo   ГОТОВО!  Файл: %~dp0Output\Vesper_Setup.exe
echo   Это и есть установщик: его можно запускать на любом компьютере с Windows 10 или 11.
echo   Windows может написать "Защитник предотвратил запуск": Подробнее, Выполнить в любом случае.
echo ============================================================
echo.
if defined VESPER_AUTOSETUP exit /b 0
if not defined VESPER_NOPAUSE explorer /select,"%~dp0Output\Vesper_Setup.exe"
pause
exit /b 0

:fail
echo.
echo [ОШИБКА] Не удалось собрать установщик. Скопируйте текст ошибки из этого окна и пришлите Claude.
popd
pause
exit /b 1

:findiscc
set "ISCC="
for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do set "ISCC=%%I"
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
exit /b 0
