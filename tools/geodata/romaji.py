"""
日本地名的罗马字（docs/design/place-name-languages.md 第 12 节第 6 条）。

GeoNames 里没有罗马字名的市町村（只按 N03 边界加的「行政区地点」，川根本町、竹富町……），
用 Windows 自带的日语读音分析（Windows.Globalization.JapanesePhoneticAnalyzer，不联网）取读音，再转成罗马字：
  · 整个名字取读音（带着「町 / 村」读得准：北谷町 → ちゃたんちょう，单读「北谷」会读成きたたに），
    再去掉末尾「町 / 村 / 市 / 区」的读音（川根本町 → かわねほん → Kawanehon），和 GeoNames 多数的写法一样；
  · 赫本式，长音不标（おう、おお → o，うう → u：Taito、Chuo、Bunkyo），ん 一律写 n，不加撇号。
读音分析只在 Windows 上有；拿不到读音（结果里还有汉字）的名字返回 None，照旧显示汉字。
"""
import json
import os
import subprocess
import tempfile

_BASE = {
    'あ': 'a', 'い': 'i', 'う': 'u', 'え': 'e', 'お': 'o',
    'か': 'ka', 'き': 'ki', 'く': 'ku', 'け': 'ke', 'こ': 'ko',
    'さ': 'sa', 'し': 'shi', 'す': 'su', 'せ': 'se', 'そ': 'so',
    'た': 'ta', 'ち': 'chi', 'つ': 'tsu', 'て': 'te', 'と': 'to',
    'な': 'na', 'に': 'ni', 'ぬ': 'nu', 'ね': 'ne', 'の': 'no',
    'は': 'ha', 'ひ': 'hi', 'ふ': 'fu', 'へ': 'he', 'ほ': 'ho',
    'ま': 'ma', 'み': 'mi', 'む': 'mu', 'め': 'me', 'も': 'mo',
    'や': 'ya', 'ゆ': 'yu', 'よ': 'yo',
    'ら': 'ra', 'り': 'ri', 'る': 'ru', 'れ': 're', 'ろ': 'ro',
    'わ': 'wa', 'ゐ': 'i', 'ゑ': 'e', 'を': 'o', 'ん': 'n',
    'が': 'ga', 'ぎ': 'gi', 'ぐ': 'gu', 'げ': 'ge', 'ご': 'go',
    'ざ': 'za', 'じ': 'ji', 'ず': 'zu', 'ぜ': 'ze', 'ぞ': 'zo',
    'だ': 'da', 'ぢ': 'ji', 'づ': 'zu', 'で': 'de', 'ど': 'do',
    'ば': 'ba', 'び': 'bi', 'ぶ': 'bu', 'べ': 'be', 'ぼ': 'bo',
    'ぱ': 'pa', 'ぴ': 'pi', 'ぷ': 'pu', 'ぺ': 'pe', 'ぽ': 'po',
    'ぁ': 'a', 'ぃ': 'i', 'ぅ': 'u', 'ぇ': 'e', 'ぉ': 'o', 'ゔ': 'vu',
}
_SMALL_Y = {'ゃ': 'a', 'ゅ': 'u', 'ょ': 'o'}


def to_hiragana(s):
    return ''.join(chr(ord(ch) - 0x60) if 'ァ' <= ch <= 'ヶ' else ch for ch in s)


def kana_to_romaji(kana):
    """平假名 / 片假名 → 赫本式罗马字（小写，长音不标）。有假名以外的字返回 None。"""
    s = to_hiragana(kana).replace('ー', '')
    out = []
    i = 0
    double = False
    while i < len(s):
        ch = s[i]
        if ch == 'っ':
            double = True
            i += 1
            continue
        if ch not in _BASE:
            return None
        r = _BASE[ch]
        if i + 1 < len(s) and s[i + 1] in _SMALL_Y and r.endswith('i') and r not in ('i',):
            v = _SMALL_Y[s[i + 1]]
            r = (r[:-1] if r[:-1] in ('sh', 'ch', 'j') else r[:-1] + 'y') + v
            i += 1
        if double:
            r = ('t' + r) if r.startswith('ch') else (r[0] + r)
            double = False
        out.append(r)
        i += 1
    text = ''.join(out)
    # 长音不标
    text = text.replace('ou', 'o').replace('oo', 'o').replace('uu', 'u')
    return text


SUFFIX_READINGS = {'町': ('ちょう', 'まち'), '村': ('そん', 'むら'), '市': ('し',), '区': ('く',)}


def strip_suffix(name, yomi):
    """去掉末尾「町 / 村 / 市 / 区」的读音。"""
    for r in SUFFIX_READINGS.get(name[-1:], ()):
        if len(name) > 1 and yomi.endswith(r) and len(yomi) > len(r):
            return yomi[:-len(r)]
    return yomi


def readings(names):
    """名字 → 读音（平假名）。用 PowerShell 调 Windows 的 JapanesePhoneticAnalyzer；不在 Windows 上返回空表。"""
    names = sorted(set(names))
    if not names or os.name != 'nt':
        return {}
    with tempfile.TemporaryDirectory() as d:
        src, dst = os.path.join(d, 'in.json'), os.path.join(d, 'out.json')
        with open(src, 'w', encoding='utf-8') as f:
            json.dump(names, f, ensure_ascii=False)
        script = (
            "[void][Windows.Globalization.JapanesePhoneticAnalyzer, Windows.Globalization, ContentType=WindowsRuntime];"
            f"$names = Get-Content -Raw -Encoding UTF8 '{src}' | ConvertFrom-Json;"
            "$out = @{};"
            "foreach ($n in $names) { $out[$n] = (([Windows.Globalization.JapanesePhoneticAnalyzer]::GetWords($n)"
            " | ForEach-Object { $_.YomiText }) -join '') };"
            f"[IO.File]::WriteAllText('{dst}', ($out | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))"
        )
        subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', script], check=True)
        with open(dst, encoding='utf-8') as f:
            return json.load(f)


def romanize(names):
    """名字 → 罗马字（首字母大写，去掉末尾的 町 / 村 / 市 / 区）；拿不到读音的不在结果里。"""
    yomi = readings(names)
    result = {}
    for n in set(names):
        r = kana_to_romaji(strip_suffix(n, to_hiragana(yomi.get(n, ''))))
        if r:
            result[n] = r[0].upper() + r[1:]
    return result


if __name__ == '__main__':
    import sys
    for k, v in romanize(sys.argv[1:]).items():
        print(k, v)
