# 抠出主体第 0 步：把 BiRefNet 里导出成 im2col + GatherND 的可变形卷积，改成按卷积核一行一行地
# GridSample（双线性、零填充、align_corners）+ 1×1 卷积再相加。数学上一样，但中间张量从
# [64, 49, 256, 256]（fp32 820 MB，一个块里有十来个）降到 [7, 64, 256, 256]。
# 用法：python fixdeform.py in.onnx shapes.pkl out.onnx
import sys, pickle, numpy as np, onnx
from onnx import helper, numpy_helper, TensorProto

src, shp, dst = sys.argv[1:4]
m = onnx.load(src); g = m.graph
sh = pickle.load(open(shp, 'rb'))
prod = {o: n for n in g.node for o in n.output}
init = {i.name: i for i in g.initializer}
cst = {n.output[0]: numpy_helper.to_array(n.attribute[0].t) for n in g.node if n.op_type == 'Constant'}

prefixes = sorted({n.name.rsplit('/', 1)[0] + '/' for n in g.node if n.op_type == 'GatherND'})
print(len(prefixes), 'deformable blocks')
new_nodes, new_inits, rename = [], [], {}
uid = [0]
def C(arr, dtype=None):
    uid[0] += 1; name = f'fixdeform_c{uid[0]}'
    new_inits.append(numpy_helper.from_array(np.asarray(arr, dtype=dtype), name)); return name
def N(op, ins, **attrs):
    uid[0] += 1; out = f'fixdeform_t{uid[0]}'
    new_nodes.append(helper.make_node(op, ins, [out], name=f'fixdeform_n{uid[0]}', **attrs)); return out

for pre in prefixes:
    p = pre + 'Add_output_0'                      # [1,1,K,2,H,W] 采样位置（y, x），已经是补边后的坐标
    mask = pre + 'Mul_output_0'                   # [1,K,H,W]，2·sigmoid
    pad = prod[pre + 'Pad_output_0']
    conv = prod[pre + 'Conv_output_0']
    add3 = prod[pre + 'Add_3_output_0']
    X = pad.input[0]
    pads = cst[pad.input[1]].tolist()
    _, _, K, _, H, W = sh[p]
    C_in = sh[X][1]
    Wt = numpy_helper.to_array(init[conv.input[1]])   # [O, C, kh, kw]
    O, _, kh, kw = Wt.shape
    assert kh * kw == K, (pre, K, Wt.shape)
    Hp, Wp = H + pads[2] + pads[6], W + pads[3] + pads[7]
    Xp = pad.output[0]
    p4 = N('Reshape', [p, C([K, 2, H, W], np.int64)])
    m4 = N('Reshape', [mask, C([K, 1, H, W], np.int64)])
    Xe = N('Expand', [Xp, C([kw, C_in, Hp, Wp], np.int64)])
    scale = C(np.array([2.0 / (Wp - 1), 2.0 / (Hp - 1)], np.float32))
    one = C(np.array(1.0, np.float32))
    ys = []
    for i in range(kh):
        st, en, ax = C([i * kw], np.int64), C([(i + 1) * kw], np.int64), C([0], np.int64)
        pr = N('Slice', [p4, st, en, ax])                         # [kw,2,H,W]
        pxy = N('Gather', [pr, C([1, 0], np.int64)], axis=1)      # (x, y)
        grid = N('Transpose', [pxy], perm=[0, 2, 3, 1])           # [kw,H,W,2]
        gn = N('Sub', [N('Mul', [grid, scale]), one])
        s = N('GridSample', [Xe, gn], mode='bilinear', padding_mode='zeros', align_corners=1)  # [kw,C,H,W]
        mk = N('Slice', [m4, st, en, ax])
        sm = N('Mul', [s, mk])
        sr = N('Reshape', [sm, C([1, kw * C_in, H, W], np.int64)])
        wi = Wt[:, :, i, :].transpose(0, 2, 1).reshape(O, kw * C_in, 1, 1)   # 通道 = j*C + c
        ys.append(N('Conv', [sr, C(wi, np.float32)]))
    total = N('Sum', ys)
    out = N('Add', [total, add3.input[1]])
    rename[add3.output[0]] = out
    print(pre, f'K={K} C={C_in} O={O} H={H} W={W} pad={pads}')

for n in g.node:
    for k, x in enumerate(n.input):
        if x in rename: n.input[k] = rename[x]
for o in g.output:
    assert o.name not in rename
nodes = list(g.node) + new_nodes
# 拓扑排序 + 去掉用不到的节点
avail = {i.name for i in g.input} | {i.name for i in g.initializer} | {i.name for i in new_inits}
need = {o.name for o in g.output}
byout = {o: n for n in nodes for o in n.output}
keep = set(); stack = list(need)
while stack:
    t = stack.pop()
    n = byout.get(t)
    if n is None or id(n) in keep: continue
    keep.add(id(n)); stack.extend(x for x in n.input if x)
order, done = [], set(avail)
pending = [n for n in nodes if id(n) in keep]
while pending:
    rest = []
    for n in pending:
        if all((not x) or x in done for x in n.input): order.append(n); done.update(n.output)
        else: rest.append(n)
    if len(rest) == len(pending): raise SystemExit('cycle / missing input')
    pending = rest
del g.node[:]; g.node.extend(order)
used = {x for n in order for x in n.input}
keep_init = [i for i in list(g.initializer) + new_inits if i.name in used]
del g.initializer[:]; g.initializer.extend(keep_init)
onnx.save(m, dst)
print('nodes', len(order))
