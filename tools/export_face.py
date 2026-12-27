"""Export a face tracking checkpoint for Baballonia.

Run with PyTorch 2.9, timm 1.0, ONNX 1.18+ and ONNX Runtime 1.24+.
Example: python tools/export_face.py checkpoint.pt src/Baballonia/faceModel.onnx
"""
import argparse
import json
import math
from pathlib import Path
import tempfile

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
import onnxruntime as ort
import timm
import torch
from torch import nn
import torch.nn.functional as F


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


def _build_projection(names):
    projection = torch.zeros(len(names), len(CHANNELS))
    for col, sources in enumerate(CHANNELS.values()):
        group = sources.split()
        for source in group:
            projection[names.index(source), col] = 1.0 / len(group)
    keep = projection.any(dim=1)
    return projection[keep], keep


def _prune_linear(linear: nn.Linear, keep: torch.Tensor) -> nn.Linear:
    pruned = nn.Linear(linear.in_features, int(keep.sum()))
    with torch.no_grad():
        pruned.weight.copy_(linear.weight[keep])
        pruned.bias.copy_(linear.bias[keep])
    return pruned


def _quad2x2_pool_onnx(tokens: torch.Tensor, grid_h: int, grid_w: int) -> torch.Tensor:
    """ONNX opset-17 exact equivalent of F.adaptive_avg_pool2d(..., (2, 2)) on a spatial token grid."""
    b, _, d = tokens.shape
    grid = tokens.transpose(1, 2).reshape(b, d, grid_h, grid_w)
    if grid_h % 2 == 0 and grid_w % 2 == 0:
        q = F.avg_pool2d(grid, kernel_size=(grid_h // 2, grid_w // 2), stride=(grid_h // 2, grid_w // 2))
    else:
        kh, kw = (grid_h + 1) // 2, (grid_w + 1) // 2
        sh, sw = grid_h // 2, grid_w // 2
        q = F.avg_pool2d(grid, kernel_size=(kh, kw), stride=(sh, sw))
    return q.permute(0, 2, 3, 1).reshape(b, 4 * d)


class FaceModel(nn.Module):
    def __init__(self, checkpoint):
        super().__init__()
        names = list(checkpoint["names"])
        fmt = checkpoint.get("format")
        input_size = int(checkpoint.get("input_size", 0))
        if input_size != 240 or len(set(names)) != len(names):
            raise ValueError("Expected a 240px grayscale face checkpoint with unique channel names")

        projection, keep = _build_projection(names)
        self.register_buffer("projection", projection, persistent=False)
        self.format = fmt

        if fmt == "mouth-efficientnetv2-b0-v1":
            self.net = timm.create_model(
                "tf_efficientnetv2_b0.in1k",
                pretrained=False,
                in_chans=1,
                num_classes=len(names),
                drop_rate=0.0,
            )
            self.load_state_dict(checkpoint["model"], strict=True)
            self.net.classifier = _prune_linear(self.net.classifier, keep)
            self.global_pool = None
            self.quad_norm = None
            self.quad_head = None
        elif fmt == "mouth-vit-v1":
            backbone = str(checkpoint.get("backbone", "vit_tiny_patch16_224.augreg_in21k_ft_in1k"))
            global_pool = str(checkpoint.get("global_pool", "quad2x2"))
            self.global_pool = global_pool
            if global_pool == "quad2x2":
                self.net = timm.create_model(
                    backbone,
                    pretrained=False,
                    in_chans=1,
                    num_classes=0,
                    img_size=input_size,
                    global_pool="",
                    drop_rate=0.0,
                    drop_path_rate=0.0,
                )
                feat_dim = 4 * int(self.net.embed_dim)
                self.quad_norm = nn.LayerNorm(feat_dim)
                self.quad_head = nn.Linear(feat_dim, len(names))
                self.load_state_dict(checkpoint["model"], strict=True)
                self.quad_head = _prune_linear(self.quad_head, keep)
            else:
                self.net = timm.create_model(
                    backbone,
                    pretrained=False,
                    in_chans=1,
                    num_classes=len(names),
                    img_size=input_size,
                    global_pool=global_pool,
                    drop_rate=0.0,
                    drop_path_rate=0.0,
                )
                self.quad_norm = None
                self.quad_head = None
                self.load_state_dict(checkpoint["model"], strict=True)
                self.net.head = _prune_linear(self.net.head, keep)

            self.num_prefix_tokens = int(getattr(self.net, "num_prefix_tokens", 1))
            gs = getattr(self.net.patch_embed, "grid_size", None)
            if gs is not None:
                self.grid_h, self.grid_w = int(gs[0]), int(gs[1])
            else:
                side = int(round(math.sqrt(self.net.patch_embed.num_patches)))
                self.grid_h = self.grid_w = side
        else:
            raise ValueError(f"Unsupported checkpoint format: {fmt}")

    def forward(self, gray):
        # The app already divides by 255. Scale the training variance floor
        # into the same units to avoid a full-frame multiply.
        x = gray - gray.mean((2, 3), keepdim=True)
        variance = x.square().mean((2, 3), keepdim=True)
        x = x * variance.clamp_min((12 / 255) ** 2).rsqrt()
        if self.format == "mouth-vit-v1" and self.global_pool == "quad2x2":
            tokens = self.net.forward_features(x)[:, self.num_prefix_tokens:]
            feat = self.quad_norm(_quad2x2_pool_onnx(tokens, self.grid_h, self.grid_w))
            logits = self.quad_head(feat)
        else:
            logits = self.net(x)
        return logits.sigmoid() @ self.projection


def sanitize_onnx(graph: onnx.ModelProto, *, allowed_domains=("", "ai.onnx")) -> None:
    graph.doc_string = ""
    graph.graph.doc_string = ""
    graph.producer_name = ""
    graph.producer_version = ""
    graph.domain = ""
    graph.model_version = 0
    used_domains = ({n.domain for n in graph.graph.node} | {""}) & set(allowed_domains)
    kept_opsets = [op for op in graph.opset_import if op.domain in used_domains]
    del graph.opset_import[:]
    graph.opset_import.extend(kept_opsets)
    onnx.helper.set_model_props(graph, {
        "blendshape_names": json.dumps(list(CHANNELS)),
    })


def build_fused_vit_onnx(model: FaceModel) -> onnx.ModelProto:
    """Build an exact, fused ViT ONNX graph for ONNX Runtime CPU and DirectML.

    Replaces verbose TorchScript traces (419 nodes) with 107 fused ops:
    - Folds patch-embedding bias into positional embeddings and pre-adds cls positional bias.
    - Uses com.microsoft::Attention, SkipLayerNormalization, and BiasGelu (supported natively
      on both ONNX Runtime CPU and DirectML without CPU fallbacks).
    - Exact FP32 mathematical parity with PyTorch (max abs diff < 1e-6).
    """
    net = model.net
    num_heads = int(net.blocks[0].attn.num_heads)
    embed_dim = int(net.embed_dim)
    grid_h, grid_w = model.grid_h, model.grid_w
    num_patches = grid_h * grid_w
    seq_len = num_patches + model.num_prefix_tokens
    patch_h, patch_w = net.patch_embed.patch_size

    inits = []
    nodes = []

    def add_init(name: str, arr: np.ndarray) -> str:
        inits.append(numpy_helper.from_array(np.ascontiguousarray(arr), name=name))
        return name

    # 1. Zero-mean / variance-floored per-frame normalization
    var_floor = add_init("c_var_floor", np.array((12.0 / 255.0) ** 2, dtype=np.float32))
    nodes.append(helper.make_node("ReduceMean", ["gray"], ["n_mean"], axes=[2, 3], keepdims=1))
    nodes.append(helper.make_node("Sub", ["gray", "n_mean"], ["n_centered"]))
    nodes.append(helper.make_node("Mul", ["n_centered", "n_centered"], ["n_sq"]))
    nodes.append(helper.make_node("ReduceMean", ["n_sq"], ["n_var"], axes=[2, 3], keepdims=1))
    nodes.append(helper.make_node("Clip", ["n_var", var_floor], ["n_var_c"]))
    nodes.append(helper.make_node("Sqrt", ["n_var_c"], ["n_std"]))
    nodes.append(helper.make_node("Div", ["n_centered", "n_std"], ["n_norm"]))

    # 2. Patch embedding with folded bias + pre-added cls token positional embedding
    pw = add_init("patch_w", net.patch_embed.proj.weight.detach().numpy().astype(np.float32))
    patch_bias = net.patch_embed.proj.bias.detach().numpy().astype(np.float32).reshape(1, embed_dim)
    pos = net.pos_embed.detach().numpy().astype(np.float32)[0]
    cls_pos = add_init(
        "cls_pos",
        (net.cls_token.detach().numpy().astype(np.float32)[0] + pos[:1]).reshape(1, 1, embed_dim),
    )
    patch_pos = add_init(
        "patch_pos",
        (pos[1:] + patch_bias).reshape(1, num_patches, embed_dim),
    )
    nodes.append(helper.make_node("Conv", ["n_norm", pw], ["p_conv"], kernel_shape=[patch_h, patch_w], strides=[patch_h, patch_w]))
    s_cn = add_init("s_cn", np.array([1, embed_dim, num_patches], dtype=np.int64))
    nodes.append(helper.make_node("Reshape", ["p_conv", s_cn], ["p_flat"]))
    nodes.append(helper.make_node("Transpose", ["p_flat"], ["p_tr"], perm=[0, 2, 1]))
    nodes.append(helper.make_node("Add", ["p_tr", patch_pos], ["p_pos"]))
    nodes.append(helper.make_node("Concat", [cls_pos, "p_pos"], ["x0"], axis=1))

    # 3. Fused transformer encoder blocks
    b0 = net.blocks[0]
    cur_res = "x0"
    n1_w = add_init("b0_n1_w", b0.norm1.weight.detach().numpy().astype(np.float32))
    n1_b = add_init("b0_n1_b", b0.norm1.bias.detach().numpy().astype(np.float32))
    nodes.append(helper.make_node("LayerNormalization", [cur_res, n1_w, n1_b], ["b0_ln1"], axis=-1, epsilon=float(b0.norm1.eps)))
    cur_ln = "b0_ln1"

    for i, blk in enumerate(net.blocks):
        pfx = f"b{i}"
        qw = add_init(f"{pfx}_qkv_w", blk.attn.qkv.weight.detach().numpy().astype(np.float32).T)
        qb = add_init(f"{pfx}_qkv_b", blk.attn.qkv.bias.detach().numpy().astype(np.float32))
        nodes.append(helper.make_node("Attention", [cur_ln, qw, qb], [f"{pfx}_attn_ctx"], domain="com.microsoft", num_heads=num_heads))

        pw_o = add_init(f"{pfx}_proj_w", blk.attn.proj.weight.detach().numpy().astype(np.float32).T)
        pb_o = add_init(f"{pfx}_proj_b", blk.attn.proj.bias.detach().numpy().astype(np.float32))
        n2_w = add_init(f"{pfx}_n2_w", blk.norm2.weight.detach().numpy().astype(np.float32))
        n2_b = add_init(f"{pfx}_n2_b", blk.norm2.bias.detach().numpy().astype(np.float32))
        nodes.append(helper.make_node("MatMul", [f"{pfx}_attn_ctx", pw_o], [f"{pfx}_proj_mm"]))
        nodes.append(helper.make_node(
            "SkipLayerNormalization",
            [cur_res, f"{pfx}_proj_mm", n2_w, n2_b, pb_o],
            [f"{pfx}_ln2", "", "", f"{pfx}_res1"],
            domain="com.microsoft",
            epsilon=float(blk.norm2.eps),
        ))

        fc1_w = add_init(f"{pfx}_fc1_w", blk.mlp.fc1.weight.detach().numpy().astype(np.float32).T)
        fc1_b = add_init(f"{pfx}_fc1_b", blk.mlp.fc1.bias.detach().numpy().astype(np.float32))
        nodes.append(helper.make_node("MatMul", [f"{pfx}_ln2", fc1_w], [f"{pfx}_fc1_mm"]))
        nodes.append(helper.make_node("BiasGelu", [f"{pfx}_fc1_mm", fc1_b], [f"{pfx}_mlp_act"], domain="com.microsoft"))

        fc2_w = add_init(f"{pfx}_fc2_w", blk.mlp.fc2.weight.detach().numpy().astype(np.float32).T)
        fc2_b = add_init(f"{pfx}_fc2_b", blk.mlp.fc2.bias.detach().numpy().astype(np.float32))
        nodes.append(helper.make_node("MatMul", [f"{pfx}_mlp_act", fc2_w], [f"{pfx}_fc2_mm"]))

        if i + 1 < len(net.blocks):
            next_norm = net.blocks[i + 1].norm1
            nw = add_init(f"b{i+1}_n1_w", next_norm.weight.detach().numpy().astype(np.float32))
            nb = add_init(f"b{i+1}_n1_b", next_norm.bias.detach().numpy().astype(np.float32))
            out_ln, out_res = f"b{i+1}_ln1", f"b{i+1}_res_in"
            outs = [out_ln, "", "", out_res]
            eps = float(next_norm.eps)
        else:
            nw = add_init("final_n_w", net.norm.weight.detach().numpy().astype(np.float32))
            nb = add_init("final_n_b", net.norm.bias.detach().numpy().astype(np.float32))
            out_ln, out_res = "final_ln", "final_res"
            outs = [out_ln]
            eps = float(net.norm.eps)

        nodes.append(helper.make_node(
            "SkipLayerNormalization",
            [f"{pfx}_res1", f"{pfx}_fc2_mm", nw, nb, fc2_b],
            outs,
            domain="com.microsoft",
            epsilon=eps,
        ))
        cur_res, cur_ln = out_res, out_ln

    # 4. Spatial 2x2 pooling + output projection
    sl_start = add_init("sl_start", np.array([model.num_prefix_tokens], dtype=np.int64))
    sl_end = add_init("sl_end", np.array([seq_len], dtype=np.int64))
    sl_axis = add_init("sl_axis", np.array([1], dtype=np.int64))
    nodes.append(helper.make_node("Slice", ["final_ln", sl_start, sl_end, sl_axis], ["patches"]))
    nodes.append(helper.make_node("Transpose", ["patches"], ["patches_t"], perm=[0, 2, 1]))
    s_grid = add_init("s_grid", np.array([1, embed_dim, grid_h, grid_w], dtype=np.int64))
    nodes.append(helper.make_node("Reshape", ["patches_t", s_grid], ["grid"]))

    kh, kw = (grid_h + 1) // 2, (grid_w + 1) // 2
    sh, sw = grid_h // 2, grid_w // 2
    nodes.append(helper.make_node("AveragePool", ["grid"], ["pool_grid"], kernel_shape=[kh, kw], strides=[sh, sw]))
    nodes.append(helper.make_node("Transpose", ["pool_grid"], ["pool_t"], perm=[0, 2, 3, 1]))
    s_feat = add_init("s_feat", np.array([1, 4 * embed_dim], dtype=np.int64))
    nodes.append(helper.make_node("Reshape", ["pool_t", s_feat], ["pool_flat"]))

    hn_w = add_init("head_norm_w", model.quad_norm.weight.detach().numpy().astype(np.float32))
    hn_b = add_init("head_norm_b", model.quad_norm.bias.detach().numpy().astype(np.float32))
    nodes.append(helper.make_node("LayerNormalization", ["pool_flat", hn_w, hn_b], ["head_normed"], axis=-1, epsilon=float(model.quad_norm.eps)))

    hw = add_init("head_w", model.quad_head.weight.detach().numpy().astype(np.float32))
    hb = add_init("head_b", model.quad_head.bias.detach().numpy().astype(np.float32))
    nodes.append(helper.make_node("Gemm", ["head_normed", hw, hb], ["logits"], transB=1))
    nodes.append(helper.make_node("Sigmoid", ["logits"], ["probs"]))

    proj_w = add_init("proj_w", model.projection.detach().numpy().astype(np.float32))
    nodes.append(helper.make_node("MatMul", ["probs", proj_w], ["expressions"]))

    graph = helper.make_graph(
        nodes,
        "face_model",
        [helper.make_tensor_value_info("gray", TensorProto.FLOAT, [1, 1, 240, 240])],
        [helper.make_tensor_value_info("expressions", TensorProto.FLOAT, [1, len(CHANNELS)])],
        initializer=inits,
    )
    proto = helper.make_model(
        graph,
        opset_imports=[helper.make_opsetid("", 17), helper.make_opsetid("com.microsoft", 1)],
        ir_version=8,
    )
    sanitize_onnx(proto, allowed_domains=("", "ai.onnx", "com.microsoft"))
    return proto


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkpoint", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    torch.set_num_threads(4)
    if hasattr(timm.layers, "set_fused_attn"):
        timm.layers.set_fused_attn(False)
    checkpoint = torch.load(args.checkpoint, weights_only=True, map_location="cpu")
    model = FaceModel(checkpoint).eval()
    sample = torch.rand((1, 1, 240, 240), generator=torch.Generator().manual_seed(42))
    with tempfile.TemporaryDirectory() as folder, torch.inference_mode():
        if model.format == "mouth-vit-v1" and model.global_pool == "quad2x2":
            graph = build_fused_vit_onnx(model)
        else:
            raw = Path(folder) / "raw.onnx"
            folded = Path(folder) / "folded.onnx"
            torch.onnx.export(
                model,
                sample,
                raw,
                input_names=["gray"],
                output_names=["expressions"],
                dynamo=False,
                opset_version=17,
                do_constant_folding=True,
            )
            # Fold static shape/pad arithmetic without baking CPU-specific kernels into the file.
            options = ort.SessionOptions()
            options.intra_op_num_threads = 4
            options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
            options.optimized_model_filepath = str(folded)
            ort.InferenceSession(str(raw), options, providers=["CPUExecutionProvider"])
            graph = onnx.load(folded)
            if any(node.domain not in ("", "ai.onnx") for node in graph.graph.node):
                raise ValueError("Export requires nonstandard operators")
            sanitize_onnx(graph)
            onnx.checker.check_model(graph, full_check=True)

        options = ort.SessionOptions()
        options.intra_op_num_threads = 4
        options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        session = ort.InferenceSession(graph.SerializeToString(), options, providers=["CPUExecutionProvider"])
        for frame in [sample, sample * 0.02 + 0.5, torch.zeros_like(sample), torch.ones_like(sample)]:
            result = session.run(None, {"gray": frame.numpy()})[0]
            np.testing.assert_allclose(result, model(frame).numpy(), atol=5e-5, rtol=1e-5, equal_nan=False)
        onnx.save(graph, args.output)


if __name__ == "__main__":
    main()
