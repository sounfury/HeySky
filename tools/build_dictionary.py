# 用 pypinyin 0.55.0 的普通话读音生成本地词典，运行应用时无需 Python。
from pathlib import Path
from pypinyin.constants import PINYIN_DICT, PHRASES_DICT

model = Path(__file__).resolve().parents[1] / 'model'
tokens = {line.split()[0] for line in (model / 'tokens.txt').read_text(encoding='utf8').splitlines()}

def phones(syllable):
    for initial in ('zh','ch','sh',*'bpmfdtnlgkhjqxrzcsyw',''):
        if syllable.startswith(initial) and syllable[len(initial):] in tokens:
            return ' '.join(filter(None, (initial,syllable[len(initial):])))
    return ''

entries = {}
for code, readings in PINYIN_DICT.items():
    if 0x3400 <= code <= 0x9fff:
        opts = [phones(p) for p in readings.split(',')]
        if any(opts):
            entries[chr(code)] = next(filter(None, opts))
for word, syllables in PHRASES_DICT.items():
    if not 2 <= len(word) <= 6 or not all(c in entries for c in word):
        continue
    pronunciation = [phones(p[0]) for p in syllables]
    if all(pronunciation) and pronunciation != [entries[c] for c in word]:
        entries[word] = ' '.join(pronunciation)
with (model / 'zh.phone').open('w', encoding='utf8',newline='\n') as f:
    for key, value in sorted(entries.items()):
        f.write(f'{key} {value}\n')
print(len(entries))
