"""設計 §8 の CER 物差し。リポジトリの Cer.cs（Nemotron/Cer.cs）と同じ手順:
NFKC → 小文字化 → 空白・記号除去（Unicode の文字 L* と数字 N* のみ保持）→ コードポイント編集距離 ÷ 正規化後の原稿長。
空白のみ除去する旧モード（strip_punctuation=False）も持つ（既存ベンチ tools/cer.py と同じ）。
標準ライブラリのみ。"""
import unicodedata


def normalize(s, strip_punctuation=True):
    s = unicodedata.normalize("NFKC", s).lower()
    if strip_punctuation:
        return "".join(c for c in s if unicodedata.category(c)[0] in "LN")
    return "".join(c for c in s if not c.isspace())


def distance(a, b):
    prev = list(range(len(b) + 1))
    for i, x in enumerate(a, 1):
        cur = [i]
        for j, y in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (x != y)))
        prev = cur
    return prev[-1]


def compute(reference, hypothesis, strip_punctuation=True):
    """(CER, 編集距離, 正規化後の原稿長)。丸め前の値を返す。"""
    a, b = normalize(reference, strip_punctuation), normalize(hypothesis, strip_punctuation)
    if not a:
        return (0.0 if not b else 1.0), len(b), 0
    d = distance(a, b)
    return d / len(a), d, len(a)
