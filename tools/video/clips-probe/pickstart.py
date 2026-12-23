# 第 0 步 ③：读 --score 写的 scores.tsv（<文件夹>/scores.tsv，视频在 <文件夹>/realclips/），按清晰度 + 动静挑开始时间，和「从 1/3 处」各截 4 帧拼成对照图（<文件夹>/sheets/）。
# python pickstart.py <文件夹> [片段秒数]。结论：打分不比 1/3 好（docs/design/memory-clips.md 第 12 节）。
import csv, collections, subprocess, os, sys, io
import numpy as np
from PIL import Image, ImageDraw
S=sys.argv[1]; L=float(sys.argv[2]) if len(sys.argv)>2 else 6.0
d=collections.defaultdict(list)
for r in csv.DictReader(open(S+'/scores.tsv'),delimiter='\t'):
    d[r['video']].append((float(r['t']),float(r['sharp']),float(r['motion']),float(r['duration'])))
def pick(rows):
    t=np.array([r[0] for r in rows]); s=np.array([r[1] for r in rows]); m=np.array([r[2] for r in rows]); dur=rows[0][3]
    sn=np.clip(s/np.median(s),0,2)/2                      # 0..1，中位数 = 0.5
    mm=m.copy(); mm[0]=np.nanmedian(m[1:]) if len(m)>1 else 0
    rank=np.argsort(np.argsort(mm))/max(1,len(mm)-1)      # 0 最不动 .. 1 最晃
    ms=1-np.abs(rank-0.5)*2                               # 中间那一档 = 1
    best=None
    lo, hi = 0.5, dur-0.5-L
    if hi < lo: return min(lo, max(0,dur-L)), None
    for st in np.arange(lo, hi+1e-6, 0.5):
        w=(t>=st-0.01)&(t<=st+L+0.01)
        if not w.any(): continue
        sc=sn[w].mean()+0.5*ms[w].mean()
        if (sn[w]<0.15).any(): sc-=1                       # 窗口里有糊掉 / 黑掉的一帧
        if best is None or sc>best[1]: best=(st,sc)
    return best
def third(dur): return min(max(0.5,dur/3), max(0.5,dur-0.5-L))
def grab(video, at, h=240):
    png=subprocess.run(['ffmpeg','-v','error','-ss',f'{at:.3f}','-i',video,'-frames:v','1','-vf',f'scale=-2:{h}','-f','image2pipe','-vcodec','png','-'],capture_output=True).stdout
    return Image.open(io.BytesIO(png)).convert('RGB')
os.makedirs(S+'/sheets',exist_ok=True)
for v,rows in d.items():
    dur=rows[0][3]; a=third(dur); b,sc=pick(rows)
    print(f"{v}: {dur:.0f} 秒，1/3 处 {a:.1f} 秒，打分挑的 {b:.1f} 秒" + ("（一样）" if abs(a-b)<1 else ""))
    video=os.path.join(S,'realclips',v)
    offs=[0,2,4,L-0.1]
    rowsimg=[[grab(video,st+o) for o in offs] for st in (a,b)]
    w=sum(i.width for i in rowsimg[0])+10*(len(offs)-1)+90; h=rowsimg[0][0].height
    sheet=Image.new('RGB',(w,h*2+10),'white'); dr=ImageDraw.Draw(sheet)
    for k,(label,st,imgs) in enumerate((('1/3',a,rowsimg[0]),('score',b,rowsimg[1]))):
        y=k*(h+10); dr.text((4,y+4),f"{label}\n{st:.1f}s",fill='black')
        x=90
        for im in imgs: sheet.paste(im,(x,y)); x+=im.width+10
    sheet.save(f"{S}/sheets/{os.path.splitext(v)[0]}.jpg",quality=85)
