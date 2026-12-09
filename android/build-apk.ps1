$ErrorActionPreference = 'Stop'
$SDK  = 'C:\Android\Sdk'
$BT   = "$SDK\build-tools\34.0.0"
$BT35 = "$SDK\build-tools\35.0.0"
$PLAT = "$SDK\platforms\android-34\android.jar"
$JDK  = 'C:\Program Files\Java\jdk-21.0.12'
Set-Location 'E:\公网文件站\tools\android'

Write-Output "[1/8] clean"
if (Test-Path '.\build') { Remove-Item '.\build' -Recurse -Force }
New-Item -ItemType Directory -Force -Path '.\build\gen','.\build\classes','.\build\dex' | Out-Null

Write-Output "[2/8] aapt2 compile"
& "$BT\aapt2.exe" compile --dir .\res -o .\build\res.zip
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Output "[3/8] aapt2 link"
& "$BT\aapt2.exe" link -o .\build\base.apk -I $PLAT --manifest .\AndroidManifest.xml -R .\build\res.zip --java .\build\gen --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Output "[4/8] javac"
& "$JDK\bin\javac.exe" -source 8 -target 8 -encoding UTF-8 -nowarn -bootclasspath $PLAT -d .\build\classes .\src\com\wxts\downloader\MainActivity.java .\src\com\wxts\downloader\DownloadKeepAliveService.java .\build\gen\com\wxts\downloader\R.java
if ($LASTEXITCODE -ne 0) { throw "javac failed" }
$classes = Get-ChildItem '.\build\classes' -Recurse -Filter *.class | ForEach-Object { (Resolve-Path -Relative $_.FullName) }
Write-Output ("    classes: " + $classes.Count)

Write-Output "[5/8] d8 (build-tools 35)"
& "$BT35\d8.bat" --lib $PLAT --min-api 24 --output .\build\dex @classes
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
& "$BT35\zipalign.exe" -f -p 4 .\build\base.apk .\build\aligned.apk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }
$ks = '.\debug.keystore'
if (-not (Test-Path $ks)) {
  & "$JDK\bin\keytool.exe" -genkeypair -keystore $ks -alias androiddebugkey -storepass android -keypass android -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=Android Debug,O=Android,C=US"
  if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
}
if (Test-Path '.\build\wxts-downloader.apk') { Remove-Item '.\build\wxts-downloader.apk' -Force }
& "$BT35\apksigner.bat" sign --ks $ks --ks-pass pass:android --key-pass pass:android --ks-key-alias androiddebugkey --out .\build\wxts-downloader.apk .\build\aligned.apk
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }
& "$BT35\apksigner.bat" verify .\build\wxts-downloader.apk
if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed" }

Write-Output "[8/8] verify badging"
& "$BT\aapt2.exe" dump badging .\build\wxts-downloader.apk | Select-Object -First 2
Write-Output ("APK: " + (Resolve-Path '.\build\wxts-downloader.apk').Path + "  size=" + (Get-Item '.\build\wxts-downloader.apk').Length)
Write-Output "BUILD OK"