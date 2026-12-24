$ErrorActionPreference = 'Stop'
$calibration = 'src/Baballonia.Desktop/Calibration/Windows'
$overlay = "$calibration/Overlay"
$trainer = "$calibration/Trainer"
$firmware = 'src/Baballonia/Firmware/Windows'
New-Item -ItemType Directory -Force -Path $overlay, $trainer, $firmware | Out-Null

if ($env:BABBLE_OVERLAY_DIR) {
    Copy-Item "$env:BABBLE_OVERLAY_DIR/*" -Destination $overlay -Recurse -Force
} else {
    $downloaded = $false
    if (Get-Command gh -ErrorAction SilentlyContinue) {
        gh run download 51538761497 --repo Project-Babble/BabbleCalibration --name Windows --dir $overlay
        $downloaded = $LASTEXITCODE -eq 0
    }
    if (!$downloaded) {
        Write-Warning 'Using the release overlay. Guided face capture requires a newer overlay than 1.0.8.'
        Invoke-WebRequest -Uri "https://github.com/Project-Babble/BabbleCalibration/releases/latest/download/Windows.zip" -OutFile "$overlay/Windows.zip"
        Expand-Archive -Path "$overlay/Windows.zip" -DestinationPath $overlay -Force
        Remove-Item -LiteralPath "$overlay/Windows.zip"
    }
}
if (!(Test-Path -LiteralPath "$overlay/BabbleCalibration.x86_64.exe")) { throw 'Missing Windows overlay' }

Invoke-WebRequest -Uri 'https://github.com/Project-Babble/BabbleTrainer/releases/download/1.5.2/BabbleTrainer-x64.exe' -OutFile "$trainer/BabbleTrainer.exe"

# Keep the trainer's pretrained backbone available on offline machines.
$model = 'timm/mobilenetv4_conv_small_050.e3000_r224_in1k'
$revision = '0ca27fbda87631d17b5a3d348af8e6b150dd9282'
$cache = "$trainer/hub/models--$($model.Replace('/', '--'))"
$weights = "$cache/snapshots/$revision/model.safetensors"
New-Item -ItemType Directory -Force -Path "$cache/refs", "$cache/snapshots/$revision" | Out-Null
Invoke-WebRequest -Uri "https://huggingface.co/$model/resolve/$revision/model.safetensors" -OutFile $weights
if ((Get-FileHash -LiteralPath $weights).Hash -ne 'f99769e8f0623ac941ce18d53bbc54b5f38d499af91034e290501bf78efb733d') {
    throw 'Unexpected trainer backbone checksum'
}
Set-Content -LiteralPath "$cache/refs/main" -Value $revision -Encoding ascii -NoNewline
Invoke-WebRequest -Uri 'https://www.apache.org/licenses/LICENSE-2.0.txt' -OutFile "$cache/LICENSE.txt"

Invoke-WebRequest -Uri "https://github.com/esp-rs/espflash/releases/latest/download/espflash-x86_64-pc-windows-msvc.zip" -OutFile "$firmware/espflash.zip"
Expand-Archive -Path "$firmware/espflash.zip" -DestinationPath $firmware -Force
Remove-Item -LiteralPath "$firmware/espflash.zip"
