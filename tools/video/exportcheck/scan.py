# 逐帧找黑帧：python scan.py <mp4> [...]
# ffmpeg 把每一帧解成 160×90 的灰度，算平均亮度；某一帧比前后 20 帧以内都亮得多的帧暗一半以上，就算「黑帧」（结尾变黑后面没有更亮的帧，不算）。
# 另外数一下和前一帧一模一样的帧（片段该动的地方停住 = 读到旧画面）。
import subprocess, sys
import numpy as np

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
W, H, WIN = 160, 90, 20

for path in sys.argv[1:]:
    raw = subprocess.run([FFMPEG, "-v", "error", "-i", path, "-vf", f"scale={W}:{H}", "-pix_fmt", "gray", "-f", "rawvideo", "-"],
                         capture_output=True, check=True).stdout
    frames = np.frombuffer(raw, np.uint8).reshape(-1, H, W).astype(np.float32)
    luma = frames.mean(axis=(1, 2))
    n = len(luma)
    bad = []
    for i in range(n):
        before = luma[max(0, i - WIN):i]
        after = luma[i + 1:i + 1 + WIN]
        if len(before) == 0 or len(after) == 0:
            continue
        ref = min(before.max(), after.max())
        if ref > 40 and luma[i] < 0.5 * ref:
            bad.append(i)
    diffs = np.abs(np.diff(frames, axis=0)).mean(axis=(1, 2))
    same = int((diffs < 0.05).sum())
    print(f"{path}: {n} 帧，平均亮度 {luma.mean():.1f}（最暗 {luma.min():.1f}，第 {int(luma.argmin())} 帧），黑帧 {len(bad)}，和前一帧一样 {same}")
    if bad:
        runs, start = [], bad[0]
        for a, b in zip(bad, bad[1:] + [None]):
            if b != a + 1:
                runs.append((start, a)); start = b
        for s, e in runs:
            print(f"  第 {s}–{e} 帧（{s / 30:.2f} 秒，{e - s + 1} 帧），亮度 {luma[s:e + 1].min():.1f}，前后 {luma[max(0, s - 1)]:.1f} / {luma[min(n - 1, e + 1)]:.1f}")
