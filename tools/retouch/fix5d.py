# 修补模型包第 1 版（docs/design/retouch.md 第 11 节第 0 步）：把常量折叠过的 LaMa 里的 5 维 MatMul 改成 Reshape + 3 维 MatMul，DirectML 才能跑。
# 用法：python fix5d.py lama_fixed.onnx lama.onnx（要 pip install onnx）
import sys,onnx,numpy as np
from onnx import shape_inference,helper,numpy_helper
m=onnx.load(sys.argv[1])
mi=shape_inference.infer_shapes(m)
shp={}
for v in list(mi.graph.value_info)+list(mi.graph.input)+list(mi.graph.output):
    shp[v.name]=[d.dim_value for d in v.type.tensor_type.shape.dim]
for i in m.graph.initializer: shp[i.name]=list(i.dims)
g=m.graph; new=[]; k=0
for n in g.node:
    if n.op_type=='MatMul' and len(shp.get(n.input[1],[]))==5:
        x=shp[n.input[1]]; a=shp[n.input[0]]
        b=int(np.prod(x[:3])); k+=1
        s_in=numpy_helper.from_array(np.array([b,x[3],x[4]],np.int64),f'fix5d_s_in{k}')
        s_out=numpy_helper.from_array(np.array([x[0],x[1],x[2],a[0],x[4]],np.int64),f'fix5d_s_out{k}')
        g.initializer.extend([s_in,s_out])
        r1=f'fix5d_r1_{k}'; mm=f'fix5d_mm_{k}'
        new.append(helper.make_node('Reshape',[n.input[1],s_in.name],[r1],name=f'fix5d_reshape_in{k}'))
        new.append(helper.make_node('MatMul',[n.input[0],r1],[mm],name=n.name))
        new.append(helper.make_node('Reshape',[mm,s_out.name],[n.output[0]],name=f'fix5d_reshape_out{k}'))
    else: new.append(n)
del g.node[:]; g.node.extend(new)
onnx.checker.check_model(m)
onnx.save(m,sys.argv[2]); print('rewrote',k)
