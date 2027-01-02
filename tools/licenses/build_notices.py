"""
生成 Assets/THIRD-PARTY-NOTICES.txt（应用里「设置 › 关于 › 第三方许可证」显示的就是它）。
docs/design/release.md 第 3 节、第 11 节第 1 步。

用法（在仓库根目录）：先编译一次（要有 obj/project.assets.json），然后
    python tools/licenses/build_notices.py

NuGet 库（包括间接引用的）从 obj/project.assets.json 和 SmartPhoto.Core/obj/project.assets.json 读，
许可证从本机 NuGet 缓存里的 .nuspec 读；只在编译时用、不进应用的包（SDK BuildTools）跳过。
认不出许可证的包会让脚本报错，要在 KNOWN 里补上。
模型、数据、音乐、字体这些写在下面的表里；音乐从 Assets/music/tracks.json 读。
"""
import glob
import json
import os
import re
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
OUT = os.path.join(ROOT, "Assets", "THIRD-PARTY-NOTICES.txt")
NUGET = os.path.expanduser("~/.nuget/packages")

# 只在编译时用的包：不进应用
BUILD_ONLY = {"Microsoft.Windows.SDK.BuildTools", "Microsoft.Windows.SDK.BuildTools.MSIX"}

# nuspec 里没有标准写法（只有一个网址或文件）的包：手写
KNOWN = {
    "Microsoft.Graphics.Win2D": ("MIT", "Microsoft Corporation", "https://github.com/microsoft/Win2D"),
    "Microsoft.ML.OnnxRuntime.Managed": ("MIT", "Microsoft Corporation", "https://github.com/microsoft/onnxruntime"),
    "Microsoft.Web.WebView2": ("BSD-3-Clause", "Microsoft Corporation", "https://aka.ms/webview2"),
    "SQLite": ("Public Domain", "SQLite (D. Richard Hipp et al.), packaged by Eric Sink", "https://sqlite.org/copyright.html"),
    "XmpCore": ("BSD-3-Clause", "Adobe Systems Incorporated; .NET port by Drew Noakes", "https://github.com/drewnoakes/xmp-core-dotnet"),
}
MS_TERMS = "Microsoft Software License Terms"
MS_TERMS_PREFIX = ("Microsoft.WindowsAppSDK", "Microsoft.Windows.AI.MachineLearning")


def nuget_packages():
    libs = {}
    for rel in ("obj/project.assets.json", "SmartPhoto.Core/obj/project.assets.json"):
        path = os.path.join(ROOT, rel)
        if not os.path.exists(path):
            sys.exit(f"missing {rel}: build the solution first")
        data = json.load(open(path, encoding="utf-8"))
        for key, value in data["libraries"].items():
            if value.get("type") != "package":
                continue
            name, version = key.split("/")
            if name not in BUILD_ONLY:
                libs[name] = version
    rows = []
    for name, version in sorted(libs.items(), key=lambda x: x[0].lower()):
        nuspec = glob.glob(os.path.join(NUGET, name.lower(), version, "*.nuspec"))
        text = open(nuspec[0], encoding="utf-8", errors="ignore").read() if nuspec else ""
        authors = (re.search(r"<authors>([^<]+)<", text) or [None, ""])[1]
        project = (re.search(r"<projectUrl>([^<]+)<", text) or [None, ""])[1]
        expr = re.search(r'<license type="expression"[^>]*>([^<]+)<', text)
        if name in KNOWN:
            lic, authors, project = KNOWN[name]
        elif name.startswith(MS_TERMS_PREFIX):
            lic = MS_TERMS
        elif expr:
            lic = expr.group(1)
        else:
            sys.exit(f"unknown license for {name} {version}: add it to KNOWN")
        rows.append((name, version, lic, authors, project))
    return rows


MODELS_BUNDLED = [
    ("YuNet face detector (face_detection_yunet_2026may.onnx)", "MIT", "Copyright (c) 2020 Shiqi Yu",
     "https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet"),
    ("SFace face recognizer (face_recognition_sface_2021dec.onnx)", "Apache-2.0", "OpenCV Zoo",
     "https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface"),
    ("YOLOX-S object detector (object_detection_yolox_2022nov.onnx)", "Apache-2.0", "Megvii Inc.; converted by OpenCV Zoo",
     "https://github.com/Megvii-BaseDetection/YOLOX"),
    ("DINOv2 ViT-S/14 (dinov2_small_fp16.onnx)", "Apache-2.0", "Meta Platforms, Inc.; ONNX export by onnx-community",
     "https://huggingface.co/facebook/dinov2-small"),
    ("Real-ESRGAN realesr-general-x4v3 (upscale photo, realesr_general_x4v3.onnx)", "BSD-3-Clause",
     "Copyright (c) 2021, Xintao Wang; converted to ONNX for SmartPhoto", "https://github.com/xinntao/Real-ESRGAN"),
]
MODELS_DOWNLOADED = [
    ("OpenCLIP XLM-RoBERTa base ViT-B/32 (search by content, visual look up)", "MIT",
     "Copyright (c) 2012-2021 Gabriel Ilharco, Mitchell Wortsman, Nicholas Carlini, Rohan Taori, Achal Dave, "
     "Vaishaal Shankar, John Miller, Hongseok Namkoong, Hannaneh Hajishirzi, Ali Farhadi, Ludwig Schmidt",
     "https://github.com/mlfoundations/open_clip"),
    ("LaMa (retouch)", "Apache-2.0", "Copyright 2021 Samsung Research", "https://github.com/advimman/lama"),
    ("BiRefNet-lite (cut out subject)", "MIT", "Copyright (c) 2024 ZhengPeng", "https://github.com/ZhengPeng7/BiRefNet"),
    ("DDColor-L (colorize old photos)", "Apache-2.0", "Xiaoyang Kang et al. (DAMO Academy, Alibaba Group)",
     "https://github.com/piddnad/DDColor"),
    ("FLUX.2 [klein] 4B (cartoon; picture model, GGUF conversion by leejet)", "Apache-2.0", "Black Forest Labs",
     "https://huggingface.co/black-forest-labs/FLUX.2-klein-4B, https://huggingface.co/leejet/FLUX.2-klein-4B-GGUF"),
    ("FLUX.2 VAE (cartoon; packaged by Comfy-Org)", "Apache-2.0", "Black Forest Labs",
     "https://huggingface.co/Comfy-Org/flux2-klein-4B"),
    ("Qwen3-4B (cartoon; reads the instruction)", "Apache-2.0", "Alibaba Cloud", "https://huggingface.co/Qwen/Qwen3-4B-GGUF"),
]
# 卡通化的计算程序（tools/cartoon/get-sdcli.ps1），许可证全文在安装目录的 cartoon\\*.txt
PROGRAMS = [
    ("stable-diffusion.cpp master-1352-400a530 (cartoon, cartoon\\sd-cli.exe)", "MIT", "Copyright (c) 2023 leejet",
     "https://github.com/leejet/stable-diffusion.cpp"),
    ("ggml (part of stable-diffusion.cpp)", "MIT", "Copyright (c) 2023-2026 The ggml authors", "https://github.com/ggml-org/ggml"),
    ("libwebp (part of stable-diffusion.cpp)", "BSD-3-Clause", "Copyright (c) 2010, Google Inc.", "https://chromium.googlesource.com/webm/libwebp"),
    ("libwebm (part of stable-diffusion.cpp)", "BSD-3-Clause", "Copyright (c) 2010, Google Inc.", "https://chromium.googlesource.com/webm/libwebm"),
    ("Opus (part of stable-diffusion.cpp)", "BSD-3-Clause",
     "Copyright 2001-2023 Xiph.Org, Skype Limited, Octasic, Jean-Marc Valin, Timothy B. Terriberry, CSIRO, Gregory Maxwell, "
     "Mark Borgerding, Erik de Castro Lopo, Mozilla, Amazon", "https://opus-codec.org/"),
    ("BoringSSL (part of stable-diffusion.cpp)", "Apache-2.0", "The BoringSSL authors", "https://boringssl.googlesource.com/boringssl/"),
    ("Microsoft Visual C++ runtime (cartoon\\msvcp140*.dll, vcruntime140*.dll, vcomp140.dll)", "Microsoft Software License Terms",
     "Copyright (c) Microsoft Corporation", "https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files"),
]
DATA = [
    ("GeoNames (place names)", "CC BY 4.0", "https://www.geonames.org/"),
    ("国土数値情報 行政区域データ N03 (Japan administrative boundaries), 国土交通省. "
     "Processed: simplified to about 50 m, wards of designated cities merged", "CC BY 4.0",
     "https://nlftp.mlit.go.jp/ksj/gml/datalist/KsjTmplt-N03-2026.html"),
    ("geoBoundaries ADM2, China (Runfola et al.)", "ODC PDDL", "https://www.geoboundaries.org/"),
    ("Natural Earth (offline basemap)", "Public Domain", "https://www.naturalearthdata.com/"),
    ("OpenStreetMap contributors (online map, served by OpenFreeMap / OpenMapTiles)", "ODbL 1.0",
     "https://www.openstreetmap.org/copyright"),
    ("Wikidata (visual look up names)", "CC0 1.0", "https://www.wikidata.org/"),
    ("日本郵便 郵便番号データ (Japan Post postal codes; Japan Post claims no copyright)", "No copyright claimed",
     "https://www.post.japanpost.jp/zipcode/download.html"),
]
FONTS_WEB = [
    ("Noto Sans (map labels)", "SIL Open Font License 1.1", "Copyright 2022 The Noto Project Authors",
     "https://github.com/notofonts/latin-greek-cyrillic"),
    ("MapLibre GL JS", "BSD-3-Clause", "Copyright (c) 2023, MapLibre contributors", "https://maplibre.org/"),
]

MIT_TEXT = """Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""

BSD3_TEXT = """Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

  * Redistributions of source code must retain the above copyright notice, this
    list of conditions and the following disclaimer.
  * Redistributions in binary form must reproduce the above copyright notice,
    this list of conditions and the following disclaimer in the documentation
    and/or other materials provided with the distribution.
  * Neither the name of the copyright holder nor the names of its contributors
    may be used to endorse or promote products derived from this software
    without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE."""


def apache_text():
    # Assets/models/LICENSES.txt 第 2 节就是 Apache 2.0 全文
    text = open(os.path.join(ROOT, "Assets", "models", "LICENSES.txt"), encoding="utf-8").read()
    start = text.index("Apache License")
    start = text.rfind("\n", 0, start) + 1
    end = text.find("END OF TERMS AND CONDITIONS", start)
    return text[start:end + len("END OF TERMS AND CONDITIONS")].rstrip()


def ofl_text():
    return open(os.path.join(ROOT, "Assets", "map", "glyphs", "NOTO-SANS-OFL.txt"), encoding="utf-8").read().strip()


def rule(title):
    return f"\n{'=' * 78}\n{title}\n{'=' * 78}\n"


def main():
    rows = nuget_packages()
    tracks = json.load(open(os.path.join(ROOT, "Assets", "music", "tracks.json"), encoding="utf-8"))
    out = []
    out.append("SmartPhoto - Third-party notices\n")
    out.append("SmartPhoto uses the following third-party software, AI models, data, music and fonts.\n"
               "Each is used under the license named next to it. Full license texts are at the end of this file.\n"
               "Generated by tools/licenses/build_notices.py; do not edit by hand.\n")

    out.append(rule("1. Libraries"))
    for name, version, lic, authors, project in rows:
        line = f"- {name} {version} - {lic}"
        if authors:
            line += f" - {authors}"
        if project:
            line += f"\n  {project}"
        out.append(line)
    out.append("\nA separate program included with the 64-bit app and used only for cartoons. Its license files are in\n"
               "the \"cartoon\" folder of the app.\n")
    for name, lic, holder, url in PROGRAMS:
        out.append(f"- {name} - {lic}\n  {holder}\n  {url}")

    out.append(rule("2. AI models included with the app"))
    for name, lic, holder, url in MODELS_BUNDLED:
        out.append(f"- {name} - {lic}\n  {holder}\n  {url}")
    out.append("\nThe model files are unmodified, except that Real-ESRGAN was converted from the released PyTorch weights\nto ONNX (checksums in Assets/models/models.json).")

    out.append(rule("3. AI models downloaded when you turn a feature on"))
    out.append("Downloaded from https://huggingface.co/promisecode81/smartphoto-scene-models,\n"
               "which also contains each model's license file and a description of any conversion.\n")
    for name, lic, holder, url in MODELS_DOWNLOADED:
        out.append(f"- {name} - {lic}\n  {holder}\n  {url}")

    out.append(rule("4. Data"))
    for name, lic, url in DATA:
        out.append(f"- {name} - {lic}\n  {url}")

    out.append(rule("5. Music in memories (Kevin MacLeod, incompetech.com)"))
    out.append("Licensed under Creative Commons: By Attribution 4.0 (https://creativecommons.org/licenses/by/4.0/).\n"
               "Converted to AAC; the music itself is unchanged.\n")
    for t in tracks:
        out.append(f"- \"{t['title']}\" Kevin MacLeod (incompetech.com) - {t.get('source', '')}")

    out.append(rule("6. Fonts and web components"))
    for name, lic, holder, url in FONTS_WEB:
        out.append(f"- {name} - {lic}\n  {holder}\n  {url}")

    # ---------- 全文 ----------
    mit_holders = sorted({f"{a} ({n})" for n, v, l, a, p in rows if l == "MIT" and a}) \
        + [f"{h} ({n})" for n, l, h, u in MODELS_BUNDLED + MODELS_DOWNLOADED + PROGRAMS if l == "MIT"]
    out.append(rule("License text: MIT License"))
    out.append("Applies to the components marked MIT above. Copyright holders:")
    out.extend(f"  {h}" for h in mit_holders)
    out.append("\n" + MIT_TEXT)

    out.append(rule("License text: Apache License 2.0"))
    out.append("Applies to the components marked Apache-2.0 above.\n")
    out.append(apache_text())

    out.append(rule("License text: BSD 3-Clause License"))
    out.append("Applies to Real-ESRGAN (Copyright (c) 2021, Xintao Wang), MapLibre GL JS (Copyright (c) 2023,\n"
               "MapLibre contributors), Microsoft.Web.WebView2\n"
               "(Copyright (C) Microsoft Corporation) and XmpCore (Copyright (c) 1999 - 2007, Adobe Systems Incorporated).\n"
               "libwebp, libwebm (Copyright (c) 2010, Google Inc.) and Opus are under the same kind of license; their exact\n"
               "texts are in the \"cartoon\" folder of the app.\n")
    out.append(BSD3_TEXT)

    out.append(rule("License text: SIL Open Font License 1.1 (Noto Sans)"))
    out.append(ofl_text())

    out.append(rule("Microsoft Software License Terms"))
    out.append("The Windows App SDK and Windows ML runtime packages are redistributed under the Microsoft Software\n"
               "License Terms included in those packages (https://aka.ms/windowsappsdk). The Visual C++ runtime files are redistributed\n"
               "under the Microsoft Visual Studio license terms.")

    out.append(rule("Creative Commons and data licenses"))
    out.append("CC BY 4.0: https://creativecommons.org/licenses/by/4.0/legalcode\n"
               "CC0 1.0: https://creativecommons.org/publicdomain/zero/1.0/legalcode\n"
               "ODbL 1.0: https://opendatacommons.org/licenses/odbl/1-0/\n"
               "ODC PDDL: https://opendatacommons.org/licenses/pddl/1-0/")

    text = "\n".join(out).rstrip() + "\n"
    open(OUT, "w", encoding="utf-8", newline="\r\n").write(text)
    print(f"wrote {OUT}: {len(rows)} libraries, {len(text.splitlines())} lines")


if __name__ == "__main__":
    main()
