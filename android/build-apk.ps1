$ErrorActionPreference = 'Stop'
# 路径全部可由环境变量覆盖，方便在别的机器 / CI 上构建：
#   ANDROID_HOME / ANDROID_SDK_ROOT : Android SDK 根目录（默认 C:\Android\Sdk）
#   JAVA_HOME                       : JDK 根目录（默认本机安装的 21）
# 需要的 SDK 组件：build-tools;34.0.0（aapt2）、build-tools;35.0.0（d8/zipalign/apksigner）、
# platforms;android-34。Linux/macOS 上同样能跑（自动去掉 .exe/.bat 后缀）。
$SDK  = if ($env:ANDROID_HOME) { $env:ANDROID_HOME }
        elseif ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT }
        else { 'C:\Android\Sdk' }
$JDK  = if ($env:JAVA_HOME) { $env:JAVA_HOME } else { 'C:\Program Files\Java\jdk-21.0.12' }
$IsWin = ($env:OS -eq 'Windows_NT')          # Windows PowerShell 5.1 没有 $IsWindows
$Exe  = if ($IsWin) { '.exe' } else { '' }

$BT   = Join-Path $SDK 'build-tools\34.0.0'
$BT35 = Join-Path $SDK 'build-tools\35.0.0'
$PLAT = Join-Path $SDK 'platforms\android-34\android.jar'
$Aapt2     = Join-Path $BT  ("aapt2$Exe")
$D8        = if ($IsWin) { Join-Path $BT35 'd8.bat' } else { Join-Path $BT35 'd8' }
$ZipAlign  = Join-Path $BT35 ("zipalign$Exe")
$ApkSigner = if ($IsWin) { Join-Path $BT35 'apksigner.bat' } else { Join-Path $BT35 'apksigner' }
$Javac     = if ($IsWin) { Join-Path $JDK 'bin\javac.exe' } else { Join-Path $JDK 'bin\javac' }
$Keytool   = if ($IsWin) { Join-Path $JDK 'bin\keytool.exe' } else { Join-Path $JDK 'bin\keytool' }

# cd 到脚本所在目录，用相对路径干活（aapt2 对含中文的绝对路径会报 failed to open directory）
Set-Location $PSScriptRoot

Write-Output "[1/8] clean"
if (Test-Path '.\build') { Remove-Item '.\build' -Recurse -Force }
New-Item -ItemType Directory -Force -Path '.\build\gen','.\build\classes','.\build\dex' | Out-Null

Write-Output "[2/8] aapt2 compile"
& $Aapt2 compile --dir .\res -o .\build\res.zip
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Output "[3/8] aapt2 link"
& $Aapt2 link -o .\build\base.apk -I $PLAT --manifest .\AndroidManifest.xml -R .\build\res.zip --java .\build\gen --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Output "[4/8] javac"
& $Javac -source 8 -target 8 -encoding UTF-8 -nowarn -bootclasspath $PLAT -d .\build\classes .\src\com\wxts\downloader\MainActivity.java .\src\com\wxts\downloader\DownloadKeepAliveService.java .\build\gen\com\wxts\downloader\R.java
if ($LASTEXITCODE -ne 0) { throw "javac failed" }
$classes = Get-ChildItem '.\build\classes' -Recurse -Filter *.class | ForEach-Object { (Resolve-Path -Relative $_.FullName) }
Write-Output ("    classes: " + $classes.Count)

Write-Output "[5/8] d8 (build-tools 35)"
# @classes 是 PowerShell 数组展开（splatting）：把每个 .class 文件名作为独立参数传给 d8
& $D8 --lib $PLAT --min-api 24 --output .\build\dex @classes
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }
if (-not (Test-Path '.\build\dex\classes.dex')) { throw "classes.dex missing" }

Write-Output "[6/8] zip classes.dex into apk"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open((Resolve-Path '.\build\base.apk').Path, 'Update')
try {
  $old = $zip.Entries | Where-Object { $_.FullName -eq 'classes.dex' }
  if ($old) { $old.Delete() }
  [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Resolve-Path '.\build\dex\classes.dex').Path, 'classes.dex') | Out-Null
} finally { $zip.Dispose() }

Write-Output "[7/8] align + sign"
& $ZipAlign -f -p 4 .\build\base.apk .\build\aligned.apk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }
$ks = '.\debug.keystore'
if (-not (Test-Path $ks)) {
  & $Keytool -genkeypair -keystore $ks -alias androiddebugkey -storepass android -keypass android -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=Android Debug,O=Android,C=US"
  if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
}
if (Test-Path '.\build\wxts-downloader.apk') { Remove-Item '.\build\wxts-downloader.apk' -Force }
& $ApkSigner sign --ks $ks --ks-pass pass:android --key-pass pass:android --ks-key-alias androiddebugkey --out .\build\wxts-downloader.apk .\build\aligned.apk
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }
& $ApkSigner verify .\build\wxts-downloader.apk
if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed" }

Write-Output "[8/8] verify badging"
& $Aapt2 dump badging .\build\wxts-downloader.apk | Select-Object -First 2
Write-Output ("APK: " + (Resolve-Path '.\build\wxts-downloader.apk').Path + "  size=" + (Get-Item '.\build\wxts-downloader.apk').Length)
Write-Output "BUILD OK"
