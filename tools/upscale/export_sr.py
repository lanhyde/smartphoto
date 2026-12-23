# Real-ESRGAN 两个模型转 ONNX：python -I export_sr.py <权重文件夹> <输出文件夹>
import sys, torch, torch.nn as nn, torch.nn.functional as F
src, dst = sys.argv[1], sys.argv[2]

class SRVGGNetCompact(nn.Module):  # realesr-general-x4v3 的结构（basicsr/archs/srvgg_arch.py）
    def __init__(s, num_feat=64, num_conv=32, upscale=4):
        super().__init__(); s.upscale = upscale
        b = [nn.Conv2d(3, num_feat, 3, 1, 1), nn.PReLU(num_parameters=num_feat)]
        for _ in range(num_conv): b += [nn.Conv2d(num_feat, num_feat, 3, 1, 1), nn.PReLU(num_parameters=num_feat)]
        b += [nn.Conv2d(num_feat, 3 * upscale * upscale, 3, 1, 1)]
        s.body = nn.ModuleList(b); s.up = nn.PixelShuffle(upscale)
    def forward(s, x):
        o = x
        for m in s.body: o = m(o)
        return s.up(o) + F.interpolate(x, scale_factor=s.upscale, mode='nearest')

class RDB(nn.Module):
    def __init__(s, f=64, g=32):
        super().__init__()
        s.conv1 = nn.Conv2d(f, g, 3, 1, 1); s.conv2 = nn.Conv2d(f + g, g, 3, 1, 1); s.conv3 = nn.Conv2d(f + 2 * g, g, 3, 1, 1)
        s.conv4 = nn.Conv2d(f + 3 * g, g, 3, 1, 1); s.conv5 = nn.Conv2d(f + 4 * g, f, 3, 1, 1); s.l = nn.LeakyReLU(0.2, True)
    def forward(s, x):
        x1 = s.l(s.conv1(x)); x2 = s.l(s.conv2(torch.cat((x, x1), 1))); x3 = s.l(s.conv3(torch.cat((x, x1, x2), 1)))
        x4 = s.l(s.conv4(torch.cat((x, x1, x2, x3), 1))); x5 = s.conv5(torch.cat((x, x1, x2, x3, x4), 1))
        return x5 * 0.2 + x
class RRDB(nn.Module):
    def __init__(s, f=64, g=32):
        super().__init__(); s.rdb1 = RDB(f, g); s.rdb2 = RDB(f, g); s.rdb3 = RDB(f, g)
    def forward(s, x): return s.rdb3(s.rdb2(s.rdb1(x))) * 0.2 + x
class RRDBNet(nn.Module):  # RealESRGAN_x4plus（basicsr/archs/rrdbnet_arch.py）
    def __init__(s, f=64, nb=23, g=32):
        super().__init__()
        s.conv_first = nn.Conv2d(3, f, 3, 1, 1); s.body = nn.Sequential(*[RRDB(f, g) for _ in range(nb)])
        s.conv_body = nn.Conv2d(f, f, 3, 1, 1); s.conv_up1 = nn.Conv2d(f, f, 3, 1, 1); s.conv_up2 = nn.Conv2d(f, f, 3, 1, 1)
        s.conv_hr = nn.Conv2d(f, f, 3, 1, 1); s.conv_last = nn.Conv2d(f, 3, 3, 1, 1); s.l = nn.LeakyReLU(0.2, True)
    def forward(s, x):
        feat = s.conv_first(x); feat = feat + s.conv_body(s.body(feat))
        feat = s.l(s.conv_up1(F.interpolate(feat, scale_factor=2, mode='nearest')))
        feat = s.l(s.conv_up2(F.interpolate(feat, scale_factor=2, mode='nearest')))
        return s.conv_last(s.l(s.conv_hr(feat)))

for name, net, file in [("general_x4v3", SRVGGNetCompact(), "realesr-general-x4v3.pth"), ("x4plus", RRDBNet(), "RealESRGAN_x4plus.pth")]:
    sd = torch.load(f"{src}/{file}", map_location="cpu", weights_only=True)
    sd = sd.get("params_ema", sd.get("params", sd))
    net.load_state_dict(sd, strict=True); net.eval()
    x = torch.rand(1, 3, 64, 64)
    torch.onnx.export(net, x, f"{dst}/{name}.onnx", input_names=["input"], output_names=["output"], opset_version=17,
                      dynamic_axes={"input": {2: "h", 3: "w"}, "output": {2: "H", 3: "W"}}, dynamo=False)
    print(name, "ok")
