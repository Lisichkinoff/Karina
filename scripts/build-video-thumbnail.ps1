$ErrorActionPreference = 'Stop'
$sdk = Join-Path (Split-Path $PSScriptRoot) 'tools\native-monitor'
$jdk = Get-ChildItem (Join-Path $sdk 'jdk') -Directory | Select-Object -First 1 -ExpandProperty FullName
$tools = Get-ChildItem (Join-Path $sdk 'android-tools') -Directory | Select-Object -First 1 -ExpandProperty FullName
$jar = Get-ChildItem (Join-Path $sdk 'platform') -Filter android.jar -File -Recurse | Select-Object -First 1 -ExpandProperty FullName
$out = Join-Path $sdk 'video-thumbnail'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$archive = Join-Path $out 'thumbnail.zip'
& (Join-Path $jdk 'bin\javac.exe') -g:none -encoding UTF-8 -source 8 -target 8 -bootclasspath $jar -d $out (Join-Path $PSScriptRoot 'VideoThumbnail.java')
if ($LASTEXITCODE) { throw 'Video thumbnail compilation failed.' }
& (Join-Path $jdk 'bin\java.exe') -cp (Join-Path $tools 'lib\d8.jar') com.android.tools.r8.D8 --release --lib $jar --min-api 21 --output $archive (Join-Path $out 'VideoThumbnail.class')
if ($LASTEXITCODE) { throw 'Video thumbnail DEX build failed.' }
return $archive
