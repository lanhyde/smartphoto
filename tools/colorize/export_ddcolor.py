# 老照片上色第 0 步（docs/design/colorize.md 第 11 节）：把 DDColor 的权重导成 ONNX（512×512，输出 ab）。
# 用法：python -I export_ddcolor.py <DDColor 仓库> <权重文件夹> <输出文件夹>
# 要 torch、onnx==1.16.1；DDColor 仓库 https://github.com/piddnad/DDColor（提交 2adb63f）
import sys, types, importlib.util, torch
dd, W, O = sys.argv[1:4]
# load DDColor arch without basicsr/__init__ (it pulls in training deps)
sys.path.insert(0, dd)
for name in ['basicsr', 'basicsr.archs', 'basicsr.utils']:
    m = types.ModuleType(name); m.__path__ = [dd + '/' + name.replace('.', '/')]; sys.modules[name] = m
reg = types.ModuleType('basicsr.utils.registry')
class R:
    def register(self, *a, **k):
        return (lambda c: c) if not a or not callable(a[0]) else a[0]
reg.ARCH_REGISTRY = R(); sys.modules['basicsr.utils.registry'] = reg
from basicsr.archs.ddcolor_arch import DDColor
for size, wfile in [('tiny', 'ddcolor_paper_tiny.pth'), ('large', 'ddcolor_modelscope.pth')]:
    m = DDColor(encoder_name='convnext-t' if size == 'tiny' else 'convnext-l', decoder_name='MultiScaleColorDecoder',
                input_size=[512, 512], num_output_channels=2, last_norm='Spectral', do_normalize=False,
                num_queries=100, num_scales=3, dec_layers=9)
    sd = torch.load(f'{W}/{wfile}', map_location='cpu', weights_only=True)['params']
    missing, unexpected = m.load_state_dict(sd, strict=False)
    print(size, 'missing', len(missing), 'unexpected', len(unexpected))
    m.eval()
    with torch.no_grad():
        torch.onnx.export(m, torch.rand(1, 3, 512, 512), f'{O}/ddcolor_{size}.onnx', opset_version=17,
                          input_names=['input'], output_names=['ab'], dynamo=False)
    print('exported', size)
