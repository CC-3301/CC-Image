# RealESRNet_x4plus → ncnn 转换
# 权重来自 xinntao/Real-ESRGAN v0.1.1（BSD-3）；架构为 RRDBNet（23 block，4x）。
import os
import re
import subprocess
import sys
import urllib.request

import torch
import torch.nn as nn
import torch.nn.functional as F

if os.environ.get("IU_LOW_PRIORITY") == "1" and sys.platform == "win32":
    import ctypes

    ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, ".."))
TMP = os.path.join(REPO, "tmp")
OUT = os.path.join(REPO, "models", "realesrnet-x4plus")

PTH_URL = "https://github.com/xinntao/Real-ESRGAN/releases/download/v0.1.1/RealESRNet_x4plus.pth"
PTH_PATH = os.path.join(TMP, "RealESRNet_x4plus.pth")


class ResidualDenseBlock(nn.Module):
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
        return x5 * 0.2 + x


class RRDB(nn.Module):
    def __init__(self, nf=64, gc=32):
        super().__init__()
        self.rdb1 = ResidualDenseBlock(nf, gc)
        self.rdb2 = ResidualDenseBlock(nf, gc)
        self.rdb3 = ResidualDenseBlock(nf, gc)

    def forward(self, x):
        out = self.rdb1(x)
        out = self.rdb2(out)
        out = self.rdb3(out)
        return out * 0.2 + x


class RRDBNet(nn.Module):
    def __init__(self, nf=64, nb=23, gc=32):
        super().__init__()
        self.conv_first = nn.Conv2d(3, nf, 3, 1, 1)
        self.body = nn.ModuleList([RRDB(nf, gc) for _ in range(nb)])
        self.conv_body = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_up1 = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_up2 = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_hr = nn.Conv2d(nf, nf, 3, 1, 1)
        self.conv_last = nn.Conv2d(nf, 3, 3, 1, 1)
        self.lrelu = nn.LeakyReLU(negative_slope=0.2, inplace=True)

    def forward(self, x):
        feat = self.conv_first(x)
        body_feat = feat
        for block in self.body:
            body_feat = block(body_feat)
        feat = feat + self.conv_body(body_feat)
        feat = self.lrelu(self.conv_up1(F.interpolate(feat, scale_factor=2.0, mode="nearest")))
        feat = self.lrelu(self.conv_up2(F.interpolate(feat, scale_factor=2.0, mode="nearest")))
        return self.conv_last(self.lrelu(self.conv_hr(feat)))


def main():
    os.makedirs(TMP, exist_ok=True)
    if not os.path.exists(PTH_PATH):
        print("downloading RealESRNet_x4plus.pth...")
        urllib.request.urlretrieve(PTH_URL, PTH_PATH)

    sd = torch.load(PTH_PATH, map_location="cpu", weights_only=True)["params_ema"]
    model = RRDBNet().eval()
    model.load_state_dict(sd, strict=True)

    dummy = torch.rand(1, 3, 64, 64)
    pt_path = os.path.join(TMP, "realesrnet-x4plus.pt")
    torch.jit.trace(model, dummy).save(pt_path)

    os.makedirs(OUT, exist_ok=True)
    ncnn_param = os.path.join(OUT, "realesrnet-x4plus.param")
    ncnn_bin = os.path.join(OUT, "realesrnet-x4plus.bin")
    pnnx = os.path.join(sys.prefix, "Scripts", "pnnx.exe")
    if not os.path.exists(pnnx):
        pnnx = "pnnx"
    cmd = [
        pnnx,
        pt_path,
        "fp16=1",
        "inputshape=[1,3,64,64]",
        f"ncnnparam={ncnn_param}",
        f"ncnnbin={ncnn_bin}",
        f"pnnxparam={os.path.join(TMP, 'realesrnet-x4plus.pnnx.param')}",
        f"pnnxbin={os.path.join(TMP, 'realesrnet-x4plus.pnnx.bin')}",
        f"pnnxpy={os.path.join(TMP, 'realesrnet-x4plus_pnnx.py')}",
    ]
    r = subprocess.run(cmd, cwd=TMP, capture_output=True, text=True)
    if r.returncode != 0 or not os.path.exists(ncnn_param):
        print(r.stdout[-2000:])
        print(r.stderr[-2000:])
        raise SystemExit("pnnx failed for realesrnet-x4plus")

    # blob 名规范化：引擎约定 data / output
    with open(ncnn_param, "r", encoding="utf-8") as f:
        text = f.read()
    text = re.sub(r"\bin0\b", "data", text)
    text = re.sub(r"\binput\b", "data", text)
    text = re.sub(r"\bout0\b", "output", text)
    with open(ncnn_param, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)

    print("done:", OUT, sorted(os.listdir(OUT)))


if __name__ == "__main__":
    main()
