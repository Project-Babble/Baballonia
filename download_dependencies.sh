#!/bin/bash
set -euo pipefail

calibration="src/Baballonia.Desktop/Calibration/Linux"
overlay="$calibration/Overlay"
trainer="$calibration/Trainer"
firmware="src/Baballonia/Firmware/Linux"
arch=x64
overlayName=Linux
executable=BabbleCalibration.x86_64
espArch=x86_64
case "$(uname -m)" in
  arm*|aarch64) arch=arm64; overlayName=Linux-ARM; executable=BabbleCalibration.arm64; espArch=aarch64 ;;
esac
mkdir -p "$overlay" "$trainer" "$firmware"

if [[ -n "${BABBLE_OVERLAY_DIR:-}" ]]; then
  cp -R "$BABBLE_OVERLAY_DIR/." "$overlay/"
elif command -v gh >/dev/null && gh run download 51183566893 --repo Project-Babble/BabbleCalibration --name "$overlayName" --dir "$overlay"; then
  echo "Using the guided face capture overlay"
else
  echo "Using the release overlay. Guided face capture requires a newer overlay than 1.0.8." >&2
  curl -fsSL --retry 3 "https://github.com/Project-Babble/BabbleCalibration/releases/latest/download/$overlayName.zip" -o "$overlay/Linux.zip"
  unzip -qo "$overlay/Linux.zip" -d "$overlay"
  rm "$overlay/Linux.zip"
fi
chmod +x "$overlay/$executable"

curl -fsSL --retry 3 "https://github.com/Project-Babble/BabbleTrainer/releases/download/1.5.2/BabbleTrainer-$arch" -o "$trainer/BabbleTrainer"
chmod +x "$trainer/BabbleTrainer"

# Keep the trainer's pretrained backbone available on offline machines.
model=timm/mobilenetv4_conv_small_050.e3000_r224_in1k
revision=0ca27fbda87631d17b5a3d348af8e6b150dd9282
cache="$trainer/hub/models--${model//\//--}"
weights="$cache/snapshots/$revision/model.safetensors"
mkdir -p "$cache/refs" "$(dirname "$weights")"
curl -fsSL --retry 3 "https://huggingface.co/$model/resolve/$revision/model.safetensors" -o "$weights"
echo "f99769e8f0623ac941ce18d53bbc54b5f38d499af91034e290501bf78efb733d  $weights" | sha256sum -c -
printf '%s' "$revision" > "$cache/refs/main"
curl -fsSL --retry 3 https://www.apache.org/licenses/LICENSE-2.0.txt -o "$cache/LICENSE.txt"

curl -fsSL --retry 3 "https://github.com/esp-rs/espflash/releases/latest/download/espflash-$espArch-unknown-linux-gnu.zip" -o "$firmware/espflash.zip"
unzip -qo "$firmware/espflash.zip" -d "$firmware"
rm "$firmware/espflash.zip"
