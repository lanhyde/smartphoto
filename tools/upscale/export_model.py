# Real-ESRGAN realesr-general-x4v3 转 ONNX：python -I export_model.py <realesr-general-x4v3.pth> <输出.onnx>
# 网络结构照 basicsr 的 srvgg_arch.py 写的，不用装 basicsr。输入固定 1×3×320×320（RGB 0..1），输出 1×3×1280×1280。
import hashlib, os, sys
import torch, torch.nn as nn, torch.nn.functional as F

SHA256 = "8dc7edb9ac80ccdc30c3a5dca6616509367f05fbc184ad95b731f05bece96292"
SIZE = 320


class SRVGGNetCompact(nn.Module):
    def __init__(self, feat=64, convs=32, scale=4):
        super().__init__()
        self.scale = scale
        body = [nn.Conv2d(3, feat, 3, 1, 1), nn.PReLU(num_parameters=feat)]
        for _ in range(convs):
            body += [nn.Conv2d(feat, feat, 3, 1, 1), nn.PReLU(num_parameters=feat)]
        body += [nn.Conv2d(feat, 3 * scale * scale, 3, 1, 1)]
        self.body = nn.ModuleList(body)
        self.up = nn.PixelShuffle(scale)

    def forward(self, x):
        y = x
        for m in self.body:
            y = m(y)
        return self.up(y) + F.interpolate(x, scale_factor=self.scale, mode="nearest")


src, dst = sys.argv[1], sys.argv[2]
assert hashlib.sha256(open(src, "rb").read()).hexdigest() == SHA256, "权重文件不对"
state = torch.load(src, map_location="cpu", weights_only=True)
net = SRVGGNetCompact()
net.load_state_dict(state.get("params_ema", state.get("params", state)), strict=True)
net.eval()
torch.onnx.export(net, torch.rand(1, 3, SIZE, SIZE), dst, input_names=["input"], output_names=["output"],
                  opset_version=17, dynamo=False)
print(os.path.getsize(dst), hashlib.sha256(open(dst, "rb").read()).hexdigest())
