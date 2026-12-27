param([switch]$Test)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot
$toolRoot = Join-Path $projectRoot 'tools\native-monitor'
$jdk = Get-ChildItem -LiteralPath (Join-Path $toolRoot 'jdk') -Directory | Select-Object -First 1 -ExpandProperty FullName
$androidTools = Get-ChildItem -LiteralPath (Join-Path $toolRoot 'android-tools') -Directory | Select-Object -First 1 -ExpandProperty FullName
$androidJar = Get-ChildItem -LiteralPath (Join-Path $toolRoot 'platform') -Filter android.jar -Recurse -File | Select-Object -First 1 -ExpandProperty FullName
$androidQr = Join-Path $projectRoot 'downloads\zxing-core-3.5.4.jar'
if (!(Test-Path -LiteralPath $androidQr) -or
    (Get-FileHash -LiteralPath $androidQr -Algorithm SHA256).Hash -ne '71DE5D89341B5FCF5DD89DA7F44E84D825D0E084CDF3EC77C9ABE26B0F0CEB13') {
    throw 'Выполните scripts/get-qr-dependencies.ps1 для установки ZXing Core.'
}
$nativeSdkCache = Join-Path ([IO.Path]::GetTempPath()) 'Karina-Android-SDK35'
New-Item -ItemType Directory -Force -Path $nativeSdkCache | Out-Null
$nativeAndroidJar = Join-Path $nativeSdkCache 'android.jar'
if (!(Test-Path -LiteralPath $nativeAndroidJar) -or (Get-FileHash -LiteralPath $nativeAndroidJar).Hash -ne (Get-FileHash -LiteralPath $androidJar).Hash) { Copy-Item -LiteralPath $androidJar -Destination $nativeAndroidJar -Force }
$buildDir = Join-Path $projectRoot 'test-output\android-monitor'
$classes = Join-Path $buildDir 'classes'
$dex = Join-Path $buildDir 'dex'
$generatedJava = Join-Path $buildDir 'generated'
New-Item -ItemType Directory -Force -Path $buildDir,$classes,$dex,$generatedJava | Out-Null
$unsigned = Join-Path $buildDir 'unsigned.apk'
$aapt = Join-Path $androidTools 'aapt2.exe'
# AAPT2 cannot enumerate resource directories through every Windows system code page.
Push-Location -LiteralPath (Join-Path $projectRoot 'android')
try {
    & $aapt compile --dir res -o '..\test-output\android-monitor\resources.zip'
    if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции ресурсов Android.' }
    & $aapt link -I $nativeAndroidJar --manifest AndroidManifest.xml --java '..\test-output\android-monitor\generated' -o '..\test-output\android-monitor\unsigned.apk' '..\test-output\android-monitor\resources.zip'
    if ($LASTEXITCODE -ne 0) { throw 'Ошибка упаковки APK.' }
} finally { Pop-Location }
$sources = Get-ChildItem -LiteralPath (Join-Path $projectRoot 'android\src'),$generatedJava -Filter '*.java' -Recurse -File | ForEach-Object FullName
& (Join-Path $jdk 'bin\javac.exe') -encoding UTF-8 -source 8 -target 8 -classpath "$androidJar;$androidQr" -d $classes $sources
if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции Android-клиента.' }
if ($Test) {
    $testClasses = Join-Path $buildDir 'test-classes'
    & (Join-Path $jdk 'bin\javac.exe') -encoding UTF-8 -classpath $classes -d $testClasses (Join-Path $projectRoot 'tests\QrFileWireTest.java')
    if ($LASTEXITCODE -ne 0) { throw 'Ошибка компиляции проверок QR.' }
    & (Join-Path $jdk 'bin\java.exe') -cp "$testClasses;$classes" ru.morror.monitor.QrFileWireTest
    if ($LASTEXITCODE -ne 0) { throw 'Ошибка проверок QR для Android.' }
}
$classFiles = Get-ChildItem -LiteralPath $classes -Filter '*.class' -Recurse -File | ForEach-Object FullName
& (Join-Path $jdk 'bin\java.exe') -cp (Join-Path $androidTools 'lib\d8.jar') com.android.tools.r8.D8 --lib $androidJar --min-api 26 --output $dex $classFiles $androidQr
if ($LASTEXITCODE -ne 0) { throw 'Ошибка D8.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($unsigned,[System.IO.Compression.ZipArchiveMode]::Update)
try {
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $dex 'classes.dex'),'classes.dex') | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $projectRoot 'licenses\ZXing-LICENSE.txt'),'META-INF/ZXing-LICENSE.txt') | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $projectRoot 'licenses\ZXing-NOTICE.txt'),'META-INF/ZXing-NOTICE.txt') | Out-Null
} finally { $archive.Dispose() }
$aligned = Join-Path $buildDir 'aligned.apk'
& (Join-Path $androidTools 'zipalign.exe') -f 4 $unsigned $aligned
if ($LASTEXITCODE -ne 0) { throw 'Ошибка zipalign.' }
$keyStore = Join-Path $toolRoot 'karina-monitor.keystore'
$keyAlias = 'karina'
# Keep the existing app signing identity for in-place upgrades.
if (Test-Path -LiteralPath (Join-Path $toolRoot 'morror-monitor.keystore')) {
    $keyStore = Join-Path $toolRoot 'morror-monitor.keystore'
    $keyAlias = 'morror'
}
if (!(Test-Path -LiteralPath $keyStore)) {
    # Local development identity, not a production publishing certificate. Keep this file for APK updates.
    & (Join-Path $jdk 'bin\keytool.exe') -genkeypair -keystore $keyStore -storepass karina-local-build -keypass karina-local-build -alias karina -keyalg RSA -keysize 3072 -validity 10000 -dname 'CN=Karina Local Build' -storetype JKS
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать локальный ключ APK.' }
}
$output = if ($Test) { Join-Path $buildDir 'Karina.apk' } else { Join-Path $toolRoot 'Karina.apk' }
& (Join-Path $jdk 'bin\java.exe') -jar (Join-Path $androidTools 'lib\apksigner.jar') sign --ks $keyStore --ks-key-alias $keyAlias --ks-pass "pass:$keyAlias-local-build" --key-pass "pass:$keyAlias-local-build" --out $output $aligned
if ($LASTEXITCODE -ne 0) { throw 'Ошибка подписи APK.' }
& (Join-Path $jdk 'bin\java.exe') -jar (Join-Path $androidTools 'lib\apksigner.jar') verify $output
if ($LASTEXITCODE -ne 0) { throw 'APK не прошёл проверку подписи.' }
Write-Host ('Готов Android-клиент: ' + $output)
