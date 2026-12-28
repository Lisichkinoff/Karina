# Create a reference for an external recording of the mirrored window and PC audio.
# The reference is silent and black except for nine aligned flashes and clicks.
param([string]$Recording)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$ffmpeg = Get-ChildItem (Join-Path $root 'tools\native-monitor\ffmpeg') -Filter ffmpeg.exe -Recurse -File |
    Select-Object -First 1 -ExpandProperty FullName
if (!$ffmpeg) { throw 'The native monitor FFmpeg tools are required.' }
if ($Recording) {
    $clip = (Resolve-Path -LiteralPath $Recording).Path
} else {
    $out = New-Item -ItemType Directory -Force -Path (Join-Path $root 'test-output')
    $clip = Join-Path $out.FullName 'karina-av-sync.mp4'
    $video = "color=c=black:s=640x360:r=60:d=10,drawbox=x=200:y=60:w=240:h=240:color=white:t=fill:enable='gte(t,1)*lt(mod(t,1),0.1)'"
    $audio = "aevalsrc='0.15*sin(2*PI*1000*t)*between(mod(t,1),0,0.01)*gte(t,1)':s=48000:d=10"
    & $ffmpeg -v error -y -f lavfi -i $video -f lavfi -i $audio -c:v libopenh264 -b:v 800k -pix_fmt yuv420p -c:a aac -b:a 128k -movflags +faststart $clip
    if ($LASTEXITCODE) { throw 'Failed to encode the reference clip.' }
}
# Analyze decoded samples. A trailing black or silent interval also ends at EOF.
try {
    # Windows PowerShell 5 treats FFmpeg's status messages on stderr as errors.
    $ErrorActionPreference = 'Continue'
    $log = & $ffmpeg -hide_banner -nostats -i $clip -vf 'blackdetect=d=0.3:pix_th=0.10' -af 'silencedetect=n=-35dB:d=0.3' -f null NUL 2>&1 |
        ForEach-Object { $_.ToString() } | Out-String
} finally {
    $ErrorActionPreference = 'Stop'
}
if ($LASTEXITCODE) { throw $log }
function Get-PulseStart([string]$marker) {
    foreach ($match in [regex]::Matches($log, $marker + '_end:\s*([0-9.]+)')) {
        [double]::Parse($match.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
    }
}
$flashes = @(Get-PulseStart 'black')
$clicks = @(Get-PulseStart 'silence')
if ($flashes.Count -ne 10 -or $clicks.Count -ne 10) {
    throw "Expected nine pulses followed by black and silence. Check the crop, timing and noise level. Intervals: $($flashes.Count) video, $($clicks.Count) audio."
}
$offsets = foreach ($i in 0..8) {
    if (!$Recording -and [Math]::Abs($flashes[$i] - ($i + 1)) -gt 1/60) { throw 'Incorrect reference flash timing.' }
    [Math]::Round(1000 * ($clicks[$i] - $flashes[$i]), 2)
}
"$clip"
"Audio minus video (ms, positive means audio is late): $($offsets -join ' | ')"
if (!$Recording -and ($offsets | Where-Object { [Math]::Abs($_) -gt 1000/60 })) {
    throw 'Reference click and flash are more than one frame apart.'
}
