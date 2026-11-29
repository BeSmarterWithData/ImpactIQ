@echo off
setlocal enableextensions
title Impact IQ
REM ======= Config =======
set "REPO_OWNER=BeSmarterWithData"
set "REPO_NAME=ImpactIQs"
set "BRANCH=main"
set "ZIP_URL=https://github.com/%REPO_OWNER%/%REPO_NAME%/archive/refs/heads/%BRANCH%.zip"
REM Install to C:\ - use absolute path
set "TARGET_DIR=C:\Power BI Backups"
REM Temp working paths
set "TMP_DIR=%TEMP%\pbi_gov_%RANDOM%%RANDOM%"
set "ZIP_FILE=%TMP_DIR%\repo.zip"
set "UNZIP_DIR=%TMP_DIR%\unzipped"
mkdir "%TMP_DIR%" >nul 2>&1

echo.
echo   IMPACT IQ
echo.
echo   Getting the latest version. This takes a few seconds.
echo.

REM ======= Create target directory =======
if not exist "%TARGET_DIR%" mkdir "%TARGET_DIR%" >nul 2>&1
if not exist "%TARGET_DIR%" (
  echo   [ERROR] Could not create "%TARGET_DIR%".
  echo   Check that you are allowed to create folders on this drive.
  goto :fail
)

REM ======= Download repo ZIP =======
set "PS1_FILE=%TARGET_DIR%\Final PS Script.ps1"
set "FINAL_TXT=%TARGET_DIR%\Final PS Script.txt"
set "PBIT_FILE=%TARGET_DIR%\Power BI Governance Model.pbit"
echo   [1/3] Downloading the latest version...
where curl >nul 2>&1
if %errorlevel%==0 (
  curl -fsL -o "%ZIP_FILE%" "%ZIP_URL%"
) else (
  powershell -NoProfile -Command "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Invoke-WebRequest -Uri '%ZIP_URL%' -OutFile '%ZIP_FILE%' -UseBasicParsing" >nul 2>&1
)
if not exist "%ZIP_FILE%" (
  set "UPDATE_ERROR=The download did not complete."
  goto :update_failed
)

REM ======= Unzip =======
echo   [2/3] Updating the files in "%TARGET_DIR%"...
powershell -NoProfile -Command "Expand-Archive -Path '%ZIP_FILE%' -DestinationPath '%UNZIP_DIR%' -Force" >nul 2>&1
set "TOPDIR=%UNZIP_DIR%\%REPO_NAME%-%BRANCH%"
REM Without this check, a missing folder would make xcopy read from the wrong place.
if not exist "%TOPDIR%\" (
  set "UPDATE_ERROR=The download did not contain the expected files."
  goto :update_failed
)

REM ======= Copy files with forced overwrite =======
xcopy "%TOPDIR%\*" "%TARGET_DIR%\" /e /i /y /q >nul
if errorlevel 1 (
  set "UPDATE_ERROR=The files in the install folder could not be updated. Close anything using that folder."
  goto :update_failed
)

REM ======= Cleanup temp =======
rmdir /s /q "%TMP_DIR%" >nul 2>&1
goto :run_script

:update_failed
rmdir /s /q "%TMP_DIR%" >nul 2>&1
REM Already installed? Keep going with the files that are there instead of stopping.
if exist "%FINAL_TXT%" (
  echo.
  echo   [WARNING] Could not get the latest version. %UPDATE_ERROR%
  echo   Continuing with the version already installed in "%TARGET_DIR%".
  echo.
  goto :run_script
)
echo.
echo   [ERROR] %UPDATE_ERROR%
goto :fail

:run_script
REM ======= Locate Final Script in repo root =======
if exist "%PS1_FILE%" (
    if exist "%FINAL_TXT%" del "%FINAL_TXT%"
    ren "%PS1_FILE%" "Final PS Script.txt"
)

REM ======= Run PowerShell script inline (no file renaming needed) =======
if exist "%FINAL_TXT%" (
  echo   [3/3] Starting Impact IQ.
  echo.
  cd /d "%TARGET_DIR%"
  
  REM Execute PowerShell script content inline (UTF-8: the script file has no byte-order mark)
  powershell -ExecutionPolicy Bypass -NoProfile -Command "& { Set-Location '%TARGET_DIR%'; $content = Get-Content '%FINAL_TXT%' -Raw -Encoding UTF8; Invoke-Expression $content }"
  
  echo.
  echo   The analysis has finished.
) else (
  echo   [ERROR] Impact IQ's main script was not found after the update.
  goto :fail
)

REM ======= Open Power BI Template =======
if exist "%PBIT_FILE%" (
  echo   Opening the Power BI template...
  start "" "%PBIT_FILE%"
) else (
  echo   [WARNING] The Power BI template was not found in "%TARGET_DIR%".
)

echo   Done. You can close this window.
exit /b 0

:fail
if defined TMP_DIR rmdir /s /q "%TMP_DIR%" >nul 2>&1
echo.
echo   Impact IQ could not start, and nothing was run.
echo.
pause
exit /b 1