"""Export a face tracking checkpoint for Baballonia.

Run with PyTorch 2.9, timm 1.0, ONNX 1.18 and ONNX Runtime 1.27.
Example: python tools/export_face.py checkpoint.pt src/Baballonia/faceModel.onnx
"""
import argparse
import json
from pathlib import Path
import tempfile

import numpy as np
import onnx
import onnxruntime as ort
import timm
import torch
from torch import nn


# ParameterSenderService.FaceExpressionMap order. Average subdivisions of a
# shared control. The checkpoint has no independent targets for the last seven.
CHANNELS = {
    "CheekPuffLeft": "cheek_puff_l",
    "CheekPuffRight": "cheek_puff_r",
    "CheekSuckLeft": "cheek_suck_l",
    "CheekSuckRight": "cheek_suck_r",
    "JawOpen": "jaw_drop",
    "JawForward": "jaw_thrust",
    "JawLeft": "jaw_sideways_left",
    "JawRight": "jaw_sideways_right",
    "NoseSneerLeft": "nose_wrinkler_l",
    "NoseSneerRight": "nose_wrinkler_r",
    "MouthFunnel": "lip_funneler_lt lip_funneler_rt lip_funneler_lb lip_funneler_rb",
    "MouthPucker": "lip_pucker_l lip_pucker_r",
    "MouthLeft": "mouth_left",
    "MouthRight": "mouth_right",
    "MouthRollUpper": "lip_suck_lt lip_suck_rt",
    "MouthRollLower": "lip_suck_lb lip_suck_rb",
    "MouthShrugUpper": "chin_raiser_t",
    "MouthShrugLower": "chin_raiser_b",
    "MouthClose": "lips_toward",
    "MouthSmileLeft": "lip_corner_puller_l",
    "MouthSmileRight": "lip_corner_puller_r",
    "MouthFrownLeft": "lip_corner_depressor_l",
    "MouthFrownRight": "lip_corner_depressor_r",
    "MouthDimpleLeft": "dimpler_l",
    "MouthDimpleRight": "dimpler_r",
    "MouthUpperUpLeft": "upper_lip_raiser_l",
    "MouthUpperUpRight": "upper_lip_raiser_r",
    "MouthLowerDownLeft": "lower_lip_depressor_l",
    "MouthLowerDownRight": "lower_lip_depressor_r",
    "MouthPressLeft": "lip_pressor_l",
    "MouthPressRight": "lip_pressor_r",
    "MouthStretchLeft": "lip_stretcher_l",
    "MouthStretchRight": "lip_stretcher_r",
    "TongueOut": "tongue_out",
    "TongueUp": "tongue_up",
    "TongueDown": "tongue_down",
    "TongueLeft": "tongue_left",
    "TongueRight": "tongue_right",
    "TongueRoll": "",
    "TongueBendDown": "",
    "TongueCurlUp": "",
    "TongueSquish": "",
    "TongueFlat": "",
    "TongueTwistLeft": "",
    "TongueTwistRight": "",
}


class FaceModel(nn.Module):
    def __init__(self, checkpoint):
        super().__init__()
        names = list(checkpoint["names"])
        if (checkpoint["format"] != "mouth-efficientnetv2-b0-v1" or
                checkpoint["input_size"] != 240 or len(set(names)) != len(names)):
            raise ValueError("Expected a 240px grayscale face checkpoint with unique channel names")
        self.net = timm.create_model("tf_efficientnetv2_b0.in1k", pretrained=False,
                                     in_chans=1, num_classes=len(names), drop_rate=0.15)
        self.load_state_dict(checkpoint["model"], strict=True)
        projection = torch.zeros(len(names), len(CHANNELS))
        for col, sources in enumerate(CHANNELS.values()):
            group = sources.split()
            for source in group:
                projection[names.index(source), col] = 1.0 / len(group)
        # Only ship classifier rows used by the app's expression channels.
        keep = projection.any(dim=1)
        classifier = self.net.classifier
        self.net.classifier = nn.Linear(classifier.in_features, int(keep.sum()))
        with torch.no_grad():
            self.net.classifier.weight.copy_(classifier.weight[keep])
            self.net.classifier.bias.copy_(classifier.bias[keep])
        self.register_buffer("projection", projection[keep])

    def forward(self, gray):
        # The app already divides by 255. Scale the training variance floor
        # into the same units to avoid a full-frame multiply.
        x = gray - gray.mean((2, 3), keepdim=True)
        variance = x.square().mean((2, 3), keepdim=True)
        x = x * variance.clamp_min((12 / 255) ** 2).rsqrt()
        return self.net(x).sigmoid() @ self.projection


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkpoint", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    torch.set_num_threads(3)
    checkpoint = torch.load(args.checkpoint, weights_only=True, map_location="cpu")
    model = FaceModel(checkpoint).eval()
    sample = torch.rand((1, 1, 240, 240), generator=torch.Generator().manual_seed(42))
    with tempfile.TemporaryDirectory() as folder, torch.inference_mode():
        raw = Path(folder) / "raw.onnx"
        folded = Path(folder) / "folded.onnx"
        torch.onnx.export(model, sample, raw, input_names=["gray"], output_names=["expressions"],
                          dynamo=False, opset_version=17, do_constant_folding=True)
        # Fold static shape/pad arithmetic without baking CPU-specific kernels into the file.
        options = ort.SessionOptions()
        options.intra_op_num_threads = 3
        options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
        options.optimized_model_filepath = str(folded)
        ort.InferenceSession(str(raw), options, providers=["CPUExecutionProvider"])
        graph = onnx.load(folded)
        if any(node.domain not in ("", "ai.onnx") for node in graph.graph.node):
            raise ValueError("Export requires nonstandard operators")
        onnx.helper.set_model_props(graph, {
            "blendshape_names": json.dumps(list(CHANNELS)),
        })
        onnx.checker.check_model(graph, full_check=True)
        options.optimized_model_filepath = ""
        options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        session = ort.InferenceSession(graph.SerializeToString(), options, providers=["CPUExecutionProvider"])
        for frame in [sample, sample * 0.02 + 0.5, torch.zeros_like(sample), torch.ones_like(sample)]:
            result = session.run(None, {"gray": frame.numpy()})[0]
            np.testing.assert_allclose(result, model(frame).numpy(), atol=5e-5, rtol=1e-5, equal_nan=False)
        onnx.save(graph, args.output)


if __name__ == "__main__":
    main()
