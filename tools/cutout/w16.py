# 权重存 fp16、加载时 Cast 回 fp32（计算还是 fp32）：下载小一半。用法：python w16.py in.onnx out.onnx
import onnx,sys,numpy as np
from onnx import numpy_helper,helper,TensorProto
m=onnx.load(sys.argv[1]); g=m.graph
new=[]; casts=[]; n=0
for i in list(g.initializer):
    if i.data_type==TensorProto.FLOAT and np.prod(i.dims)>=1024:
        a=numpy_helper.to_array(i); h=numpy_helper.from_array(a.astype(np.float16),i.name+'_fp16')
        new.append(h); casts.append(helper.make_node('Cast',[h.name],[i.name],to=TensorProto.FLOAT,name=i.name+'_cast')); n+=1
    else: new.append(i)
del g.initializer[:]; g.initializer.extend(new)
nodes=casts+list(g.node); del g.node[:]; g.node.extend(nodes)
onnx.save(m,sys.argv[2]); import os; print(n,'weights',os.path.getsize(sys.argv[2])//1000000,'MB')
