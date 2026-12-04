# Analysis lexicon fixtures

Small lexicons written for the LeanCorpus tests (ADR056). They are not taken from any upstream
dictionary. The analysis identity tests fingerprint each lexicon pipeline (`zh-lexicon`,
`ja-lexicon` and so on) over these files, so the fingerprints track the algorithms and not the
language pack data, which carries its own identity.

| Path | Format | Used for |
| --- | --- | --- |
| `zh.txt` | jieba: word, frequency, optional tag | `ChineseWordGraphTokeniser` |
| `th.txt`, `lo.txt`, `my.txt`, `km.txt` | One word per line | `ScriptDictionaryTokeniser` |
| `ja-mecab/` | MeCab: `words.csv`, `matrix.def`, `char.def`, `unk.def` | `MeCabDictionaryCompiler`, `JapaneseTokeniser` |
| `ko-mecab/` | MeCab with mecab-ko-dic columns and decompositions | `MeCabDictionaryCompiler`, `KoreanTokeniser` |

Changing a file changes the fingerprint of the pipelines that use it, which then needs a new
identity (`./devops snowball generate --accept-fingerprints --bump <code>-lexicon=patch`).
