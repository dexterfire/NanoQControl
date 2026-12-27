@echo off
setlocal
rem Build Nano-Q Control Android APK without Gradle (Android SDK aapt2 + javac + d8 + apksigner).
set DIR=%~dp0
set SDKDIR=%LOCALAPPDATA%\Android\Sdk
set BT=%SDKDIR%\build-tools\37.0.0
set PLATFORM=%SDKDIR%\platforms\android-36\android.jar
set OUT=%DIR%build
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%\res" "%OUT%\gen" "%OUT%\classes" "%OUT%\dex"

echo [1/7] aapt2 compile resources
"%BT%\aapt2.exe" compile --dir "%DIR%res" -o "%OUT%\res.zip"
if errorlevel 1 goto fail

echo [2/7] aapt2 link
"%BT%\aapt2.exe" link -I "%PLATFORM%" --manifest "%DIR%AndroidManifest.xml" --java "%OUT%\gen" -o "%OUT%\app-unaligned.apk" "%OUT%\res.zip" --min-sdk-version 24 --target-sdk-version 34 --auto-add-overlay
if errorlevel 1 goto fail

echo [3/7] javac
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -Path '%DIR%src','%OUT%\gen' -Recurse -Filter *.java | ForEach-Object { $_.FullName -replace '\\\\','/' } | Set-Content -Encoding ASCII '%OUT%\srcs.txt'"
javac -source 17 -target 17 -classpath "%PLATFORM%" -d "%OUT%\classes" @"%OUT%\srcs.txt"
if errorlevel 1 goto fail

echo [4/7] jar + d8
jar cf "%OUT%\classes.jar" -C "%OUT%\classes" .
if errorlevel 1 goto fail
"%BT%\d8.bat" --min-api 24 --lib "%PLATFORM%" --output "%OUT%\dex" "%OUT%\classes.jar"
if errorlevel 1 goto fail

echo [5/7] add classes.dex to apk
pushd "%OUT%\dex"
"%BT%\aapt.exe" add "%OUT%\app-unaligned.apk" classes.dex
popd
if errorlevel 1 goto fail

echo [6/7] zipalign
"%BT%\zipalign.exe" -f 4 "%OUT%\app-unaligned.apk" "%OUT%\app-aligned.apk"
if errorlevel 1 goto fail

echo [7/7] sign
if not exist "%DIR%debug.keystore" (
  keytool -genkeypair -keystore "%DIR%debug.keystore" -storepass android -keypass android -alias nanoq -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=NanoQ Control" >nul
)
"%BT%\apksigner.bat" sign --ks "%DIR%debug.keystore" --ks-pass pass:android --key-pass pass:android --ks-key-alias nanoq --out "%DIR%NanoQControl.apk" "%OUT%\app-aligned.apk"
if errorlevel 1 goto fail

echo BUILD_OK: %DIR%NanoQControl.apk
goto end
:fail
echo BUILD_FAILED
exit /b 1
:end
endlocal
