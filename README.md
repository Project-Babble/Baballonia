![Baballonia Promo](BaballoniaPromo.png)

# Baballonia

**Baballonia** is a cross-platform, hardware-agnostic XR eye and face tracking application.

## Installation

### Steam

Baballonia is now on Steam! [Download it here!](https://store.steampowered.com/app/4091970/Project_Babble_Baballonia/)

*This is the suggested install method. You will automatically recieve updates with this method.*

### Windows (Alternative)

Head to the releases tab and [download the latest installer](https://github.com/Project-Babble/Baballonia/releases/latest).

You may be prompted to download the .NET runtime for desktop apps, install it if need be.

### Linux (Alternative)

Head to the releases tab and [download the latest tarball](https://github.com/Project-Babble/Baballonia/releases/latest).

You may be prompted to download the .NET runtime for desktop apps, install it if need be.

Camera discovery and capture use udev, Video4Linux and the GStreamer base libraries. On Ubuntu 24.04, install the runtime packages with

```sh
sudo apt install libudev1 libv4l-0t64 libgstreamer-plugins-base1.0-0
```

### MacOS

Baballonia currently does not have an installer for MacOS. You will need to follow our build instructions and run it from source.

## Platform Compatibility

To get started, follow the [quickstart guide on our documentation page](https://docs.babble.diy/docs/babbleofficaltracker).

### VRChat

Open **Apps** and choose the output that matches your setup.

- **Bundled VRCFaceTracking** sends avatar parameters directly to VRChat. Close the standalone VRCFaceTracking app first to avoid competing for OSC ports.
- **VRChat native eye and face tracking** lets you enable eye and face output independently. Avatar support varies.
- **Output to other apps** works with the standalone VRCFaceTracking app and other OSC consumers. The default output port is 8888.

#### Standalone VRCFaceTracking

1. Download and install the latest version of VRCFaceTracking from [Steam](https://store.steampowered.com/app/3329480/VRCFaceTracking/).
1. Install the `VRCFT-Babble` module within VRCFaceTracking.
1. In Baballonia, select **Output to other apps** and set the module mode (eyes, face or both). Restart VRCFaceTracking if your version requires it.

More information can be found on the [VRCFT Docs](https://docs.vrcft.io/docs/vrcft-software/vrcft\#module-registry)

### Resonite 

Resonite works natively with Baballonia's eye and face tracking - no external tools necessary!

### ChilloutVR

ChilloutVR has a mod-based integration for Baballonia's eye and face tracking. Please refer to our docs (below) for installation.

*For more game information and setup, refer to our [ChilloutVR documentation page](https://docs.babble.diy/docs/software/integrations/chilloutVR).*

## Supported Hardware

Baballonia supports many kinds of hardware for eye and face tracking:

| Device                            | Eyes | Face | Notes                                                                                        |
|-----------------------------------| ----- | ----- |-------------------------------------------------------------------------------------------|
| Official Babble Face Tracker      | :x: | ✅ |                                                                                                |
| DIY and 3rd party Babble Trackers | :x: | ✅ |                                                                                                |
| Vive Facial Tracker               | :x: | ✅ |                                                                                                |
| DIY EyetrackVR                    | ✅ | :x: |                                                                                                |
| Bigscreen Beyond 2E               | ✅ | :x: | *On Linux*, requires [go-bsb-cams](https://github.com/LilliaElaine/go-bsb-cams)                |
| Vive Pro Eye                      | ✅ | :x: | Requires [Revision](https://github.com/Blue-Doggo/ReVision)                                    |
| Varjo Aero                        | ✅ | :x: | Requires the [Varjo Streamer](https://docs.babble.diy/docs/software/baballonia/varjo-streamer) |
| HP Reverb G2 Omnicept             | ✅ | :x: | Requires [BrokenEye](https://github.com/ghostiam/BrokenEye)                                    |
| Pimax Crystal                     | ✅ | :x: | Requires [BrokenEye](https://github.com/ghostiam/BrokenEye)                                    |

*For more hardware information, refer to our [documentation pages](https://docs.babble.diy/docs/intro).*

---

## Build Instructions

### Baballonia.Desktop

1. Run `git submodule update --init --recursive` to fetch the pinned dependencies, including VRCFaceTracking.Core and its SDK.
1. Run the associated ``download_dependencies`` script for your given platform (``.ps1`` on Windows, ``.sh`` on Linux).
   For guided face capture, use an authenticated GitHub CLI to fetch the matching overlay artifact, or set `BABBLE_OVERLAY_DIR` to the exported platform folder from [BabbleCalibration at 85310f1](https://github.com/Project-Babble/BabbleCalibration/tree/85310f1aeac27948467c0b9cfccccaa6b9975440). Release builds export it directly. The fallback overlay in BabbleCalibration 1.0.8 supports eye calibration only.
2. If you are using an IDE, disable these projects:
- `VRCFaceTracking`
- `VRCFaceTracking.Baballonia`
- `Baballonia.iOS`
- `Baballonia.Android`
3. Run ``dotnet build`` inside the ``src/Baballonia.Desktop`` directory, or build with your IDE

#### Measuring tracking latency and CPU cost

From the repository root, run `dotnet test src/Baballonia.Tests -c Release --filter FullyQualifiedName~FrameToOscLatencyTests --logger "console;verbosity=detailed"`.
The test sends synthetic 640×480 frames through the capture SDK, face model, filter and OSC sender. It measures the first packet and all 45 channels on localhost after warm-up. The timings exclude sensor exposure, camera transport, decoding and avatar rendering.

For the eye and face models alone, replace the filter with `FullyQualifiedName~ModelLatencyTests`. This measures 600 calls per model, including tensor transfers and reading the output. Both benchmarks use CPU by default. Set `BABALLONIA_BENCH_GPU=1` to request acceleration and check the reported provider in the test output.

Both tests report process CPU milliseconds and managed bytes allocated per sample after warm-up. CPU time sums work across threads and can exceed elapsed latency. It includes the test harness, including synthetic frame generation and packet checks in the 400-frame OSC test. Run the tests in isolation on the same machine and compare repeated runs. They do not measure GPU time, native memory, camera hardware, UI rendering or whole-app CPU utilization.

#### Publishing

If you want to publish a standalone installer for Baballonia, download [NSIS](https://github.com/negrutiu/nsis) here, or use your package manager. Then, run the 
`.nsi` script located at `src/Baballonia.Desktop/main.nsi`

### Baballonia.Android/iOS

1. If you are using an IDE, disable these projects:
- `VRCFaceTracking`
- `VRCFaceTracking.Core`
- `VRCFaceTracking.SDK`
- `VRCFaceTracking.Baballonia`
- `Baballonia.Desktop`
- `Baballonia.iOS`, if you are building for Android
- `Baballonia.Android`, if you are building for iOS
2. Run ``dotnet build`` inside the ``src/Baballonia.Android`` or ``src/Baballonia.iOS`` directory, or build with your IDE

### VRCFaceTracking.Baballonia

1. If you are using an IDE, disable all projects except the following:
- `VRCFaceTracking.Core`
- `VRCFaceTracking.SDK`
- `VRCFaceTracking.Baballonia`
2. Run ``dotnet build`` inside the ``src/VRCFaceTracking.Baballonia`` directory, or build with your IDE

This will create a `VRCFaceTracking.Baballonia.zip` module which you can install manually.

*For more build information, refer to our [build documentation page](https://docs.babble.diy/docs/software/integrations).*
