# 和 ffmpeg 对帧号：dotnet run -c Release -- --dump <文件> <视频> 3 6 <宽> <高> 写出的小灰度图，逐帧找 ffmpeg 里一样的那一帧。
# 测试视频（每帧把自己的帧号用上半边 12 条黑白条画出来）：
#   G="lum='if(lt(Y,H/2),255*mod(floor(N/pow(2,floor(X*12/W))),2),128)':cb=128:cr=128"
#   ffmpeg -f lavfi -i "color=c=gray:s=1920x1080:r=30:d=12" -vf "geq=$G" -c:v libx264 -bf 3 -g 30 -pix_fmt yuv420p n_h264_30.mp4
#   ffmpeg -f lavfi -i "color=c=gray:s=1920x1080:r=60:d=10" -vf "geq=$G" -c:v libx265 -x265-params keyint=60:bframes=4 -tag:v hvc1 -pix_fmt yuv420p n_hevc_60.mov
#   ffmpeg -display_rotation 90 -i n_hevc_60.mov -c copy n_hevc_60_rot.mov
# python matchframes.py <视频> <dump 文件> <宽> <高> <帧率>
import sys, subprocess, numpy as np
video, binf, W, H, fps = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), float(sys.argv[5])
raw = subprocess.run(['ffmpeg','-v','error','-i',video,'-vf',f'scale={W}:{H}:flags=area','-f','rawvideo','-pix_fmt','gray','-'],capture_output=True).stdout
ff = np.frombuffer(raw,np.uint8).reshape(-1,H,W)
def cls(a): return np.digitize(a,[64,192])
ffc = cls(ff)
data = open(binf,'rb').read(); rec = 8+W*H
offs=[]; worst=0; bad=0
for i in range(len(data)//rec):
    t = np.frombuffer(data[i*rec:i*rec+8],np.int64)[0]/1e7
    img = np.frombuffer(data[i*rec+8:(i+1)*rec],np.uint8).reshape(H,W)
    mism = (ffc != cls(img)).reshape(len(ff),-1).sum(1)
    k = int(mism.argmin()); exp = round(t*fps)
    offs.append(k-exp); worst=max(worst,mism[k])
    if mism[k] > W*H*0.03: bad+=1
from collections import Counter
print(f"  {len(offs)} 帧，时间 {np.frombuffer(data[:8],np.int64)[0]/1e7:.4f}–{t:.4f}；ffmpeg 帧号 - 时间×帧率：{dict(Counter(offs))}；最差那帧不一样的像素 {worst}/{W*H}，对不上的帧 {bad}")
