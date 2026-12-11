$ErrorActionPreference = 'Stop'
# 路径全部可由环境变量覆盖，方便在别的机器 / CI 上构建：
#   ANDROID_HOME / ANDROID_SDK_ROOT : Android SDK 根目录（默认 C:\Android\Sdk）
#   JAVA_HOME                       : JDK 根目录（默认本机安装的 21）
# 需要的 SDK 组件：build-tools;34.0.0（aapt2）、build-tools;35.0.0（d8/zipalign/apksigner）、
# platforms;android-34。Windows / Linux 都能跑（自动适配 .exe/.bat 后缀与路径分隔符）。
$SDK = $env:ANDROID_HOME
if (-not $SDK) { $SDK = $env:ANDROID_SDK_ROOT }
if (-not $SDK) { $SDK = 'C:\Android.Sdk' }
$JDK = $env:JAVA_HOME
if (-not $JDK) { $JDK = 'C:\Program Files\Java\jdk-21.0.12' }
$IsWin = ($env:OS -eq 'Windows_NT')
$Exe  = if ($IsWin) { '.exe' } else { '' }

# 相对/拼接路径转换（注意别叫 RP：内置别名 rp=Remove-ItemProperty，别名优先级高于函数）：工程内文件一律用相对路径（aapt2/老 d8 对含中文的绝对路径有 bug，
# 所以必须 cd 进工程目录再用相对路径）；Windows 统一 \，Linux 统一 /，
# 避免「混分隔符路径」在不同工具链上行为不一致
function ToNativePath([string]$p) { if ($script:IsWin) { $p.Replace('/', '\') } else { $p } }

$BT   = ToNativePath (Join-Path $SDK 'build-tools/34.0.0')
$BT35 = ToNativePath (Join-Path $SDK 'build-tools/35.0.0')
$PLAT = ToNativePath (Join-Path $SDK 'platforms/android-34/android.jar')
$Aapt2     = ToNativePath (Join-Path $BT  ("aapt2$Exe"))
$D8        = if ($IsWin) { Join-Path $BT35 'd8.bat' } else { Join-Path $BT35 'd8' }
$ZipAlign  = ToNativePath (Join-Path $BT35 ("zipalign$Exe"))
$ApkSigner = if ($IsWin) { Join-Path $BT35 'apksigner.bat' } else { Join-Path $BT35 'apksigner' }
$Javac     = if ($IsWin) { Join-Path $JDK 'bin/javac.exe' } else { Join-Path $JDK 'bin/javac' }
$Keytool   = if ($IsWin) { Join-Path $JDK 'bin/keytool.exe' } else { Join-Path $JDK 'bin/keytool' }

# 定位工程目录：优先用脚本自身位置；CI 的 pwsh 会把脚本内容 dot-source 到
# 临时 wrapper 里执行，$PSScriptRoot 会指向临时目录 —— 这时从当前目录探测。
$Here = $PSScriptRoot
if (-not ($Here -and (Test-Path (Join-Path $Here 'AndroidManifest.xml')))) {
    $cwd = (Get-Location).Path
    if (Test-Path '.\AndroidManifest.xml') { $Here = $cwd }
    elseif (Test-Path '.\android\AndroidManifest.xml') { $Here = Join-Path $cwd 'android' }
    else { throw '无法定位 android 工程目录（脚本应位于仓库 android/ 目录下运行）' }
}
Set-Location $Here

Write-Output "[1/8] clean"
if (Test-Path (ToNativePath 'build')) { Remove-Item (ToNativePath 'build') -Recurse -Force }
New-Item -ItemType Directory -Force -Path (ToNativePath 'build/gen'), (ToNativePath 'build/classes'), (ToNativePath 'build/dex') | Out-Null

Write-Output "[2/8] aapt2 compile"
& $Aapt2 compile --dir (ToNativePath 'res') -o (ToNativePath 'build/res.zip')
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Output "[3/8] aapt2 link"
& $Aapt2 link -o (ToNativePath 'build/base.apk') -I $PLAT --manifest (ToNativePath 'AndroidManifest.xml') -R (ToNativePath 'build/res.zip') --java (ToNativePath 'build/gen') --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Output "[4/8] javac"
$SrcMain = ToNativePath 'src/com/wxts/downloader/MainActivity.java'
$SrcSvc  = ToNativePath 'src/com/wxts/downloader/DownloadKeepAliveService.java'
$SrcR    = ToNativePath 'build/gen/com/wxts/downloader/R.java'
& $Javac -source 8 -target 8 -encoding UTF-8 -nowarn -bootclasspath $PLAT -d (ToNativePath 'build/classes') $SrcMain $SrcSvc $SrcR
if ($LASTEXITCODE -ne 0) { throw "javac failed" }
# 相对路径（带 ./ 或 .\ 前缀，操作系统原生分隔符）—— 中文绝对路径会炸，必须相对
$classes = Get-ChildItem (ToNativePath 'build/classes') -Recurse -Filter *.class | ForEach-Object { (Resolve-Path -Relative $_.FullName) }
Write-Output ("    classes: " + $classes.Count)

Write-Output "[5/8] d8 (build-tools 35)"
# @classes 是 PowerShell 数组展开（splatting）：把每个 .class 文件名作为独立参数传给 d8
& $D8 --lib $PLAT --min-api 24 --output (ToNativePath 'build/dex') @classes
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }
if (-not (Test-Path (ToNativePath 'build/dex/classes.dex'))) { throw "classes.dex missing" }

Write-Output "[6/8] zip classes.dex into apk"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$apkPath = (Resolve-Path (ToNativePath 'build/base.apk')).Path
$dexPath = (Resolve-Path (ToNativePath 'build/dex/classes.dex')).Path
$zip = [System.IO.Compression.ZipFile]::Open($apkPath, 'Update')
try {
  $old = $zip.Entries | Where-Object { $_.FullName -eq 'classes.dex' }
  if ($old) { $old.Delete() }
  [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dexPath, 'classes.dex') | Out-Null
} finally { $zip.Dispose() }

Write-Output "[7/8] align + sign"
& $ZipAlign -f -p 4 (ToNativePath 'build/base.apk') (ToNativePath 'build/aligned.apk')
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

# FR-HP-07（规格 §4.G）：固定 release 签名信任根，消除「装过旧版请先卸载」。
#   优先级：WXTS_KEYSTORE 环境变量（受控 release keystore，口令走 WXTS_KEYSTORE_PASS /
#   WXTS_KEY_PASS / WXTS_KEY_ALIAS，缺省 androiddebugkey/android）→ 仓库内 debug.keystore
#   （存在即复用：首次生成之后固定不变，覆盖升级不再换签名）。
#   两种情况都保证「连续两次构建用同一把钥匙」，APK 可被系统安装器直接覆盖升级。
$ksPass   = if ($env:WXTS_KEYSTORE_PASS) { $env:WXTS_KEYSTORE_PASS } else { 'android' }
$keyPass  = if ($env:WXTS_KEY_PASS)      { $env:WXTS_KEY_PASS }      else { $ksPass }
$keyAlias = if ($env:WXTS_KEY_ALIAS)     { $env:WXTS_KEY_ALIAS }     else { 'androiddebugkey' }
$ks = $null
if ($env:WXTS_KEYSTORE -and (Test-Path $env:WXTS_KEYSTORE)) {
  $ks = $env:WXTS_KEYSTORE
  Write-Output ("sign: using WXTS_KEYSTORE = " + $ks + " (alias " + $keyAlias + ")")
} else {
  $ks = ToNativePath 'debug.keystore'
  if (-not (Test-Path $ks)) {
    & $Keytool -genkeypair -keystore $ks -alias androiddebugkey -storepass android -keypass android -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=Android Debug,O=Android,C=US"
    if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
  } else {
    Write-Output "sign: reusing debug.keystore (fixed since first build)"
  }
}
if (Test-Path (ToNativePath 'build/wxts-downloader.apk')) { Remove-Item (ToNativePath 'build/wxts-downloader.apk') -Force }
& $ApkSigner sign --ks $ks --ks-pass pass:$ksPass --key-pass pass:$keyPass --ks-key-alias $keyAlias --out (ToNativePath 'build/wxts-downloader.apk') (ToNativePath 'build/aligned.apk')
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }
& $ApkSigner verify (ToNativePath 'build/wxts-downloader.apk')
if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed" }

Write-Output "[8/8] verify badging"
& $Aapt2 dump badging (ToNativePath 'build/wxts-downloader.apk') | Select-Object -First 2
$finalApk = (Resolve-Path (ToNativePath 'build/wxts-downloader.apk')).Path
Write-Output ("APK: " + $finalApk + "  size=" + (Get-Item $finalApk).Length)
Write-Output "BUILD OK"
