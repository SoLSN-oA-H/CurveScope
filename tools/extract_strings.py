"""
Lists every UI string (T("...") in C#, {l:Tr '...'} in XAML) and checks the translation files.
Usage: python tools/extract_strings.py            → report missing / unused keys per language
       python tools/extract_strings.py --keys     → print all keys as JSON (for translators)
"""
import glob, json, os, re, sys

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
os.chdir(root)


def csharp_string(lit):
    # regular C# string literal (no verbatim/interpolated strings are used with T())
    return json.loads('"' + lit.replace('\\\'', "'") + '"')


keys = []
for f in glob.glob('**/*.cs', recursive=True):
    if {'obj', 'bin'} & set(re.split(r'[\\/]', f)):
        continue
    s = open(f, encoding='utf-8-sig').read()
    for m in re.finditer(r'\bT\(\s*"((?:[^"\\]|\\.)*)"', s):
        keys.append(csharp_string(m.group(1)))
for f in glob.glob('*.xaml'):
    s = open(f, encoding='utf-8-sig').read()
    for m in re.finditer(r"\{l:Tr '((?:[^'\\]|\\.)*)'\}", s):
        keys.append(re.sub(r'\\(.)', r'\1', m.group(1)).replace('&amp;', '&').replace('&quot;', '"').replace('&lt;', '<').replace('&gt;', '>'))

seen, ordered = set(), []
for k in keys:
    if k not in seen:
        seen.add(k)
        ordered.append(k)

if '--keys' in sys.argv:
    print(json.dumps(ordered, ensure_ascii=False, indent=1))
    sys.exit(0)

print(f'{len(ordered)} strings')
bad = False
for code in ('ja', 'zh', 'ko'):
    path = os.path.join('Lang', code + '.json')
    tr = json.load(open(path, encoding='utf-8')) if os.path.exists(path) else {}
    missing = [k for k in ordered if not tr.get(k)]
    unused = [k for k in tr if k not in seen]
    print(f'{code}: {len(tr)} translated, {len(missing)} missing, {len(unused)} unused')
    for k in missing[:15]:
        print('   missing:', k[:100])
    for k in unused[:10]:
        print('   unused :', k[:100])
    bad |= bool(missing)
sys.exit(1 if bad else 0)
