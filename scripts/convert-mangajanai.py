# MangaJaNai V1（1600p 档 2x / 4x）→ ncnn 转换
# 权重来自 the-database/MangaJaNai v1.0.0 的 ONNX fp16 包（CC BY-NC 4.0，非商业）；
# 2x 模型含 PixelUnshuffle，经 PyTorch 重建后 pnnx 转换；4x 模型 fp16→fp32 后直接 pnnx 转换。
import os
import re
import subprocess
import sys
import urllib.request

import numpy as np
import onnx
from onnx import TensorProto, numpy_helper
import py7zr
import torch
import torch.nn as nn
import torch.nn.functional as F

if os.environ.get("IU_LOW_PRIORITY") == "1" and sys.platform == "win32":
    import ctypes

    ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, ".."))
TMP = os.path.join(REPO, "tmp")
OUT_2X = os.path.join(REPO, "models", "mangajanai-1600p-2x")
OUT_4X = os.path.join(REPO, "models", "mangajanai-1600p-4x")

ONNX_URL = "https://github.com/the-database/MangaJaNai/releases/download/1.0.0/MangaJaNai_V1_ONNX_fp16.7z"
ONNX_ARCHIVE = os.path.join(TMP, "MangaJaNai_V1_ONNX_fp16.7z")
ONNX_2X = "2x_MangaJaNai_1600p_V1_ESRGAN_90k_fp16.onnx"
ONNX_4X = "4x_MangaJaNai_1600p_V1_ESRGAN_70k_fp16.onnx"


class ResidualDenseBlock(nn.Module):
    """RDB；conv5 的 0.2 缩放已融合进 ONNX 权重，故这里不再乘。"""

    def __init__(self, nf=64, gc=32):
        super().__init__()
        self.conv1 = nn.Conv2d(nf, gc, 3, 1, 1)
        self.conv2 = nn.Conv2d(nf + gc, gc, 3, 1, 1)
        self.conv3 = nn.Conv2d(nf + 2 * gc, gc, 3, 1, 1)
        self.conv4 = nn.Conv2d(nf + 3 * gc, gc, 3, 1, 1)
        self.conv5 = nn.Conv2d(nf + 4 * gc, nf, 3, 1, 1)
        self.lrelu = nn.LeakyReLU(negative_slope=0.2, inplace=True)

    def forward(self, x):
        x1 = self.lrelu(self.conv1(x))
        x2 = self.lrelu(self.conv2(torch.cat((x, x1), 1)))
        x3 = self.lrelu(self.conv3(torch.cat((x, x1, x2), 1)))
        x4 = self.lrelu(self.conv4(torch.cat((x, x1, x2, x3), 1)))
        x5 = self.conv5(torch.cat((x, x1, x2, x3, x4), 1))
        return x5 + x


class RRDB(nn.Module):
    def __init__(self, nf=64, gc=32):
        super().__init__()
        self.RDB1 = ResidualDenseBlock(nf, gc)
        self.RDB2 = ResidualDenseBlock(nf, gc)
        self.RDB3 = ResidualDenseBlock(nf, gc)

    def forward(self, x):
        out = self.RDB1(x)
        out = self.RDB2(out)
        out = self.RDB3(out)
        return out * 0.2 + x


class RRDBNet2x(nn.Module):
    """2x：PixelUnshuffle 缩半 + 两次 2x 上采样，净倍率 2x。"""

    def __init__(self, nf=64, nb=23, gc=32):
        super().__init__()
        self.unshuffle = nn.PixelUnshuffle(2)
        self.conv_first = nn.Conv2d(12, nf, 3, 1, 1)
        self.body = nn.ModuleList([RRDB(nf, gc) for _ in range(nb)])
        self.conv_body = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_up1 = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_up2 = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_hr = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_last = nn.Conv2d(nf, 3, 3, 1, 1)
        self.lrelu = nn.LeakyReLU(negative_slope=0.2, inplace=True)

    def forward(self, x):
        feat = self.conv_first(self.unshuffle(x))
        body_feat = feat
        for block in self.body:
            body_feat = block(body_feat)
        feat = feat + self.conv_body(body_feat)
        feat = self.lrelu(self.conv_up1(F.interpolate(feat, scale_factor=2.0, mode="nearest")))
        feat = self.lrelu(self.conv_up2(F.interpolate(feat, scale_factor=2.0, mode="nearest")))
        return self.conv_last(self.lrelu(self.conv_hr(feat)))


def ensure_archive():
    os.makedirs(TMP, exist_ok=True)
    if os.path.exists(ONNX_ARCHIVE):
        return
    print("downloading MangaJaNai V1 ONNX fp16 archive...")
    urllib.request.urlretrieve(ONNX_URL, ONNX_ARCHIVE)


def extract_onnx(name):
    dst = os.path.join(TMP, name)
    if not os.path.exists(dst):
        with py7zr.SevenZipFile(ONNX_ARCHIVE) as z:
            z.extract(path=TMP, targets=[name])
    return dst


def load_inits(onnx_path):
    m = onnx.load(onnx_path)
    return {i.name: numpy_helper.to_array(i).astype(np.float32) for i in m.graph.initializer}


def load_2x(onnx_path):
    inits = load_inits(onnx_path)
    model = RRDBNet2x().eval()
    with torch.no_grad():
        model.conv_first.weight.copy_(torch.from_numpy(inits["model.0.weight"]))
        model.conv_first.bias.copy_(torch.from_numpy(inits["model.0.bias"]))
        for b in range(23):
            for r in range(1, 4):
                rdb = getattr(model.body[b], f"RDB{r}")
                for c in range(1, 5):
                    conv = getattr(rdb, f"conv{c}")
                    conv.weight.copy_(torch.from_numpy(inits[f"model.1.sub.{b}.RDB{r}.conv{c}.0.weight"]))
                    conv.bias.copy_(torch.from_numpy(inits[f"model.1.sub.{b}.RDB{r}.conv{c}.0.bias"]))
                # conv5 的 0.2 缩放已被 onnx 融合进 ConvMulFusion 权重
                rdb.conv5.weight.copy_(
                    torch.from_numpy(inits[f"ConvMulFusion_W_model.1.sub.{b}.RDB{r}.conv5.0.weight"])
                )
                rdb.conv5.bias.copy_(
                    torch.from_numpy(
                        inits[f"ConvMulFusion_Mul_B_/model/model.1/sub/sub.{b}/RDB{r}/Constant_output_0"]
                    )
                )
        for name, key in (
            ("conv_body", "model.1.sub.23"),
            ("conv_up1", "model.3"),
            ("conv_up2", "model.6"),
            ("conv_hr", "model.8"),
            ("conv_last", "model.10"),
        ):
            getattr(model, name).weight.copy_(torch.from_numpy(inits[f"{key}.weight"]))
            getattr(model, name).bias.copy_(torch.from_numpy(inits[f"{key}.bias"]))
    return model


def onnx_fp16_to_fp32(src_path, dst_path):
    m = onnx.load(src_path)
    for init in m.graph.initializer:
        if init.data_type == TensorProto.FLOAT16:
            arr = numpy_helper.to_array(init).astype(np.float32)
            init.CopyFrom(numpy_helper.from_array(arr, name=init.name))
    for n in m.graph.node:
        for a in n.attribute:
            if a.type == onnx.AttributeProto.TENSOR and a.t.data_type == TensorProto.FLOAT16:
                arr = numpy_helper.to_array(a.t).astype(np.float32)
                a.t.CopyFrom(numpy_helper.from_array(arr, name=a.t.name))
            if a.type == onnx.AttributeProto.INT and n.op_type == "Cast" and a.i == TensorProto.FLOAT16:
                a.i = TensorProto.FLOAT
    for vi in list(m.graph.input) + list(m.graph.output) + list(m.graph.value_info):
        if vi.type.HasField("tensor_type") and vi.type.tensor_type.elem_type == TensorProto.FLOAT16:
            vi.type.tensor_type.elem_type = TensorProto.FLOAT
    onnx.save(m, dst_path)


def find_pnnx():
    exe = os.path.join(sys.prefix, "Scripts", "pnnx.exe")
    return exe if os.path.exists(exe) else "pnnx"


def run_pnnx(src_path, stem, out_dir):
    os.makedirs(out_dir, exist_ok=True)
    ncnn_param = os.path.join(out_dir, f"{stem}.param")
    ncnn_bin = os.path.join(out_dir, f"{stem}.bin")
    cmd = [
        find_pnnx(),
        src_path,
        "fp16=1",
        "inputshape=[1,3,64,64]",
        f"ncnnparam={ncnn_param}",
        f"ncnnbin={ncnn_bin}",
        f"pnnxparam={os.path.join(TMP, stem + '.pnnx.param')}",
        f"pnnxbin={os.path.join(TMP, stem + '.pnnx.bin')}",
        f"pnnxpy={os.path.join(TMP, stem + '_pnnx.py')}",
    ]
    r = subprocess.run(cmd, cwd=TMP, capture_output=True, text=True)
    if r.returncode != 0 or not os.path.exists(ncnn_param):
        print(r.stdout[-2000:])
        print(r.stderr[-2000:])
        raise SystemExit(f"pnnx failed for {src_path}")

    # blob 名规范化：引擎约定 data / output
    with open(ncnn_param, "r", encoding="utf-8") as f:
        text = f.read()
    text = re.sub(r"\bin0\b", "data", text)
    text = re.sub(r"\binput\b", "data", text)
    text = re.sub(r"\bout0\b", "output", text)
    with open(ncnn_param, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    return ncnn_param, ncnn_bin


def main():
    ensure_archive()
    onnx_2x = extract_onnx(ONNX_2X)
    onnx_4x = extract_onnx(ONNX_4X)

    # 2x：PyTorch 重建后 pnnx
    model = load_2x(onnx_2x)
    dummy = torch.rand(1, 3, 64, 64)
    with torch.no_grad():
        torch_out = model(dummy).numpy()
    import onnxruntime as ort

    sess = ort.InferenceSession(onnx_2x, providers=["CPUExecutionProvider"])
    ort_out = sess.run(None, {"input": dummy.numpy().astype(np.float16)})[0].astype(np.float32)
    err = np.abs(torch_out - ort_out)
    print(f"2x PT vs ORT: max={err.max():.6f} mean={err.mean():.6f}")
    if err.mean() > 0.01:
        raise SystemExit("2x PyTorch reconstruction mismatch")

    pt_path = os.path.join(TMP, "mangajanai-1600p-2x.pt")
    torch.jit.trace(model, dummy).save(pt_path)
    run_pnnx(pt_path, "mangajanai-1600p-2x", OUT_2X)

    # 4x：fp16 ONNX → fp32 ONNX 后直接 pnnx
    fp32_4x = os.path.join(TMP, "mj_4x_fp32.onnx")
    onnx_fp16_to_fp32(onnx_4x, fp32_4x)
    run_pnnx(fp32_4x, "mangajanai-1600p-4x", OUT_4X)

    for d in (OUT_2X, OUT_4X):
        print("done:", d, sorted(os.listdir(d)))


if __name__ == "__main__":
    main()
