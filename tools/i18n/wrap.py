"""把界面上的中文字符串包装成 L("…") / {l:T Text='…'}（docs/design/i18n-setup-wizard.md 第 6 节）。

用法：python wrap.py [--dry] 文件...
  打印每个文件包装了几处、哪些没法自动改（要手改或写进 allow.txt）。
规则和测试里的 SmartPhoto.Tests/Support/SourceStrings.cs 一样：
  - C#：认得注释、字符、普通 / 逐字 / 带变量 / 原始字符串；带变量的字符串洞里套着的字符串单独包装。
  - 不包装：tools/i18n/allow.txt 里的文件和「前面紧挨着的代码」；const、特性参数、模式（case / is / or / =>）、
    FormattableString.Invariant 里的。
  - XAML：属性值 → {l:T Text='…'}；<Hyperlink>文字</Hyperlink> → <Run Text=…/>；ComboBoxItem 等 → Content 属性；
    <x:String> 里的没法改，报出来。
"""
import os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))


def is_cjk(c):
    o = ord(c)
    return 0x3040 <= o <= 0x30ff or 0x3400 <= o <= 0x9fff or 0xac00 <= o <= 0xd7af


def has_chinese(s):
    """汉字、假名、谚文，或者中文标点、全角符号（「、」「（」这些分隔符英文里也要换）。"""
    return any(is_cjk(c) or 0x3000 <= ord(c) <= 0x303f or 0xff00 <= ord(c) <= 0xffef for c in s)


def read_allow():
    files, before = [], []
    for raw in open(os.path.join(HERE, 'allow.txt'), encoding='utf-8'):
        line = raw.split(' #', 1)[0].strip()
        if not line or line.startswith('#'):
            continue
        if line.startswith('file:'):
            files.append(line[5:].strip())
        elif line.startswith('before:'):
            before.append(re.compile(line[7:].strip() + r'\s*$'))
        else:
            raise ValueError('allow.txt: ' + raw)
    return files, before


# ---------------- C# 词法 ----------------

class Lit:
    def __init__(self, start, end, body, nested):
        self.start, self.end, self.body, self.nested = start, end, body, nested


def lex(s, i, to, lits, stop_at_brace=False, nested=False):
    depth = 0
    while i < to:
        c = s[i]
        if c == '/' and i + 1 < to and s[i + 1] == '/':
            n = s.find('\n', i); i = n if n >= 0 else to; continue
        if c == '/' and i + 1 < to and s[i + 1] == '*':
            n = s.find('*/', i + 2); i = n + 2 if n >= 0 else to; continue
        if c == "'":
            i = skip_char(s, i); continue
        if stop_at_brace:
            if c == '{':
                depth += 1
            elif c == '}':
                if depth == 0:
                    return i
                depth -= 1
        if c == '"' or (c in '$@' and i + 1 < to and s[i + 1] in '"$@'):
            i = read_string(s, i, lits, nested); continue
        i += 1
    return i


def skip_char(s, i):
    j = i + 1
    if j < len(s) and s[j] == '\\':
        j += 2
    else:
        j += 1
    while j < len(s) and s[j] not in "'\n":
        j += 1
    return j + 1


def read_string(s, start, lits, nested):
    i = start; dollars = 0; verbatim = False
    while s[i] in '$@':
        if s[i] == '$': dollars += 1
        else: verbatim = True
        i += 1
    q = 0
    while i + q < len(s) and s[i + q] == '"':
        q += 1
    if q >= 3:  # 原始字符串
        close = '"' * q
        end = s.find(close, i + q)
        if end < 0: end = len(s) - q
        body = s[i + q:end]
        if dollars:
            opn = '{' * dollars; k = i + q
            while True:
                k = s.find(opn, k)
                if k < 0 or k >= end: break
                k = lex(s, k + dollars, end, lits, True, True) + 1
        lits.append(Lit(start, end + q, body, nested))
        return end + q
    i += 1
    body = []
    while i < len(s):
        c = s[i]
        if verbatim and c == '"' and i + 1 < len(s) and s[i + 1] == '"':
            body.append('"'); i += 2; continue
        if not verbatim and c == '\\':
            body.append(s[i:i + 2]); i += 2; continue
        if c == '"':
            i += 1; break
        if not verbatim and c == '\n':
            break
        if dollars and c == '{':
            if i + 1 < len(s) and s[i + 1] == '{':
                body.append('{{'); i += 2; continue
            i = lex(s, i + 1, len(s), lits, True, True) + 1
            body.append('{…}'); continue
        body.append(c); i += 1
    lits.append(Lit(start, i, ''.join(body), nested))
    return i


WRAPPED = re.compile(r'(?<![\w.])L\(\s*$')
PATTERN_BEFORE = re.compile(r'(\bcase|\bis|\bis not|\bor|\band|\bnot|\bwhen\s+\w+\s*==)\s*$')


def wrap_cs(s, allow_before):
    lits = []
    lex(s, 0, len(s), lits)
    lits.sort(key=lambda l: l.start)
    edits = []; skipped = []; prev_wrapped = None; n = 0
    for lit in lits:
        if not has_chinese(lit.body):
            continue
        before = s[max(0, lit.start - 300):lit.start]
        if WRAPPED.search(before) or (prev_wrapped and re.fullmatch(r'\s*,\s*', s[prev_wrapped.end:lit.start])):
            prev_wrapped = lit; continue
        prev_wrapped = None
        if any(r.search(before) for r in allow_before):
            continue
        line_start = s.rfind('\n', 0, lit.start) + 1
        line_end = s.find('\n', lit.end); line_end = len(s) if line_end < 0 else line_end
        line = s[line_start:line_end]
        after = s[lit.end:lit.end + 40]
        why = None
        if re.search(r'\bconst\b', s[line_start:lit.start]): why = 'const'
        elif line.lstrip().startswith('['): why = '特性参数'
        elif PATTERN_BEFORE.search(before) or re.match(r'\s*(=>|when\b|or\b)', after): why = '模式'
        elif re.search(r'FormattableString\.Invariant\(\s*$', before): why = 'Invariant'
        if why:
            skipped.append((why, lit.body[:50].replace('\n', ' ')))
            continue
        edits.append((lit.start, 'L('))
        edits.append((lit.end, ')'))
        n += 1
    # 从后往前插，里面的（嵌套的）和外面的位置不会重合
    out = s
    for pos, text in sorted(edits, key=lambda e: e[0], reverse=True):
        out = out[:pos] + text + out[pos:]
    return out, n, skipped


# ---------------- XAML ----------------

XMLNS = 'xmlns:l="using:SmartPhoto.Localization"'
CONTENT_TAGS = {'ComboBoxItem', 'Button', 'RadioButton', 'CheckBox', 'ToggleButton', 'HyperlinkButton', 'MenuFlyoutItem'}


def xaml_escape(v):
    return v.replace("\\", "\\\\").replace("'", "\\'")


def wrap_xaml(s):
    n = 0; skipped = []

    def attr(m):
        nonlocal n
        name, val = m.group(1), m.group(2)
        if not has_chinese(val) or val.lstrip().startswith('{') or name.startswith('x:') or name.startswith('xmlns'):
            return m.group(0)
        n += 1
        return f'{name}="{{l:T Text=\'{xaml_escape(val)}\'}}"'

    def node(m):
        nonlocal n
        tag, attrs, text = m.group(1), m.group(2), m.group(3)
        if not has_chinese(text): return m.group(0)
        if tag == 'x:String':
            skipped.append(('x:String', text.strip()[:40])); return m.group(0)
        n += 1
        v = xaml_escape(text.strip())
        if tag in CONTENT_TAGS:
            return f'<{tag}{attrs} Content="{{l:T Text=\'{v}\'}}" />'
        return f'<{tag}{attrs}><Run Text="{{l:T Text=\'{v}\'}}" /></{tag}>'

    parts = re.split(r'(<!--.*?-->)', s, flags=re.S)
    for i in range(0, len(parts), 2):
        p = re.sub(r'([\w:.]+)="([^"]*)"', attr, parts[i])
        p = re.sub(r'<([\w:.]+)((?:\s+[\w:.]+="[^"]*")*)\s*>([^<>]*)</\1>', node, p)
        for m in re.finditer(r'>([^<>]*)<', p):
            if has_chinese(m.group(1)) and not m.group(1).strip().startswith('{'):
                skipped.append(('元素内文字', m.group(1).strip()[:40]))
        parts[i] = p
    s = ''.join(parts)
    if n and XMLNS not in s:
        s = re.sub(r'(xmlns:x="[^"]*")', r'\1\n    ' + XMLNS, s, count=1)
    return s, n, skipped


def main():
    dry = '--dry' in sys.argv
    files = [a for a in sys.argv[1:] if a != '--dry']
    allow_files, allow_before = read_allow()
    total = 0; total_skipped = 0
    for p in files:
        rel = os.path.relpath(os.path.abspath(p), ROOT).replace('\\', '/')
        if any(rel.startswith(f) for f in allow_files):
            continue
        raw = open(p, 'rb').read()
        crlf = b'\r\n' in raw
        s = raw.decode('utf-8-sig').replace('\r\n', '\n')
        bom = raw.startswith(b'\xef\xbb\xbf')
        ns, n, sk = wrap_xaml(s) if p.endswith('.xaml') else wrap_cs(s, allow_before)
        total += n; total_skipped += len(sk)
        if n or sk:
            print(f'{rel}: 包装 {n}，没法自动改 {len(sk)}')
            for why, t in sk:
                print(f'    [{why}] {t}')
        if not dry and ns != s:
            if crlf: ns = ns.replace('\n', '\r\n')
            open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + ns.encode('utf-8'))
    print(f'合计包装 {total}，没法自动改 {total_skipped}')


if __name__ == '__main__':
    main()
