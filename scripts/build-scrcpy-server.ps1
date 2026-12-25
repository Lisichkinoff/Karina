param([switch]$Test)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$stage = Join-Path $root 'tools\scrcpy-live'
$zip = Join-Path $stage 'scrcpy-5.0.1.zip'
if ((Get-FileHash -LiteralPath $zip).Hash -ne '79cd9d6eaf874f41cbff081014ddc15a4e4a3e156c7b338dd199b3bcb701302d') { throw 'Проверьте исходники scrcpy 5.0.1.' }
$patch = Join-Path $PSScriptRoot 'scrcpy-adaptive.patch'
$live = Join-Path $PSScriptRoot 'scrcpy-rate.patch'
$rate = Join-Path $PSScriptRoot 'AdaptiveBitrate.java'
$matcher = Join-Path $PSScriptRoot 'LayoutMatcher.java'
$keyboard = Join-Path $PSScriptRoot 'KeyboardLayoutSync.java'
$output = Join-Path $stage 'scrcpy-server'
$stamp = Join-Path $stage 'server.sha256'
$key = (Get-FileHash -LiteralPath $patch,$live,$rate,$matcher,$keyboard,$PSCommandPath).Hash -join ''
if (!$Test -and (Test-Path $output) -and (Test-Path $stamp) -and [IO.File]::ReadAllText($stamp) -eq $key) { return $output }
$sdk = Join-Path $root 'tools\native-monitor'
$jdk = Get-ChildItem (Join-Path $sdk 'jdk') -Directory | Select-Object -First 1 -ExpandProperty FullName
$tools = Get-ChildItem (Join-Path $sdk 'android-tools') -Directory | Select-Object -First 1 -ExpandProperty FullName
$platform = Get-ChildItem (Join-Path $sdk 'platform') -Filter android.jar -File -Recurse | Select-Object -First 1 -ExpandProperty DirectoryName
$relative = 'tools/scrcpy-live/server-build'
$dir = Join-Path $root $relative
New-Item -ItemType Directory -Force -Path $dir | Out-Null
& tar.exe -xf $zip -C $dir 'scrcpy-5.0.1/server/src/main'
if ($LASTEXITCODE) { throw 'Ошибка распаковки сервера scrcpy.' }
& git.exe -C $root apply "--directory=$relative/scrcpy-5.0.1" --whitespace=nowarn $patch
if ($LASTEXITCODE) { throw 'Ошибка применения изменений сервера scrcpy.' }
& git.exe -C $root apply "--directory=$relative/scrcpy-5.0.1" --whitespace=nowarn $live
if ($LASTEXITCODE) { throw 'Ошибка применения динамического битрейта.' }
Push-Location -LiteralPath $dir
try {
    $source = 'scrcpy-5.0.1/server/src/main'
    $package = "$source/java/com/genymobile/scrcpy"
    Copy-Item -LiteralPath $rate -Destination "$package/video/AdaptiveBitrate.java" -Force
    Copy-Item -LiteralPath $matcher,$keyboard -Destination "$package/control" -Force
    Set-Content -Encoding ascii -LiteralPath "$package/BuildConfig.java" -Value 'package com.genymobile.scrcpy; public final class BuildConfig { public static final boolean DEBUG = false; public static final String VERSION_NAME = "5.0.1"; }'
    New-Item -ItemType Directory -Force -Path 'generated','compiled','checks' | Out-Null
    Copy-Item -LiteralPath (Join-Path $platform 'framework.aidl') -Destination 'framework.aidl' -Force
    foreach ($aidl in 'android/content/IOnPrimaryClipChangedListener','android/view/IDisplayWindowListener') {
        $inputFile = "$source/aidl/$aidl.aidl".Replace('/','\')
        & (Join-Path $tools 'aidl.exe') '-ogenerated' ("-I$source/aidl".Replace('/','\')) '-pframework.aidl' $inputFile
        if ($LASTEXITCODE) { throw "Ошибка AIDL $aidl" }
    }
    # Windows AIDL includes its local ANSI command path in a generated comment.
    foreach ($file in (Get-ChildItem 'generated' -Recurse -Filter '*.java')) {
        [IO.File]::WriteAllLines($file.FullName, [string[]]([IO.File]::ReadAllLines($file.FullName) | Where-Object { $_ -notlike '*Using:*' }))
    }
    $jar = Join-Path $platform 'android.jar'
    $sources = Get-ChildItem -Path "$source/java",'generated' -Recurse -Filter '*.java' -File | ForEach-Object { $_.FullName.Substring($dir.Length+1).Replace('\','/') }
    Set-Content -LiteralPath 'sources.txt' -Value $sources -Encoding ascii
    & (Join-Path $jdk 'bin\javac.exe') -encoding UTF-8 -source 8 -target 8 -bootclasspath $jar -classpath (Join-Path $tools 'core-lambda-stubs.jar') -d compiled '@sources.txt'
    if ($LASTEXITCODE) { throw 'Ошибка компиляции сервера scrcpy.' }
    $classes = Get-ChildItem -Path 'compiled' -Recurse -Filter '*.class' -File | ForEach-Object { $_.FullName.Substring($dir.Length+1).Replace('\','/') }
    Set-Content -LiteralPath 'classes.txt' -Value $classes -Encoding ascii
    & (Join-Path $jdk 'bin\java.exe') -cp (Join-Path $tools 'lib\d8.jar') com.android.tools.r8.D8 --lib $jar --min-api 21 --output server.zip '@classes.txt'
    if ($LASTEXITCODE) { throw 'Ошибка сборки DEX сервера scrcpy.' }
    if ($Test) {
        & (Join-Path $jdk 'bin\javac.exe') -encoding UTF-8 -classpath compiled -d checks $rate (Join-Path $root 'tests\AdaptiveBitrateTest.java') (Join-Path $root 'tests\RateProtocolTest.java') (Join-Path $root 'tests\LayoutMatcherTest.java')
        if ($LASTEXITCODE) { throw 'Ошибка компиляции проверок битрейта.' }
        & (Join-Path $jdk 'bin\java.exe') -cp checks com.genymobile.scrcpy.video.AdaptiveBitrateTest | Out-Host
        if ($LASTEXITCODE) { throw 'Ошибка проверки адаптивного битрейта.' }
        & (Join-Path $jdk 'bin\java.exe') -cp 'checks;compiled' com.genymobile.scrcpy.control.RateProtocolTest | Out-Host
        if ($LASTEXITCODE) { throw 'Ошибка протокола битрейта.' }
        & (Join-Path $jdk 'bin\java.exe') -cp 'checks;compiled' com.genymobile.scrcpy.control.LayoutMatcherTest | Out-Host
        if ($LASTEXITCODE) { throw 'Ошибка синхронизации клавиатуры.' }
    }
    Copy-Item -LiteralPath 'server.zip' -Destination $output -Force
    [IO.File]::WriteAllText($stamp,$key)
} finally { Pop-Location }
return $output
