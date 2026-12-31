---
adr: ADR056
title: "Language packs are optional data-only packages registered through the shared analysis source"
date: 2026-12-01
status: Accepted
version-added: v4.1.0
last-updated: 2026-12-30
summary: "Lexicon data for Chinese, Japanese, Korean, Thai, Lao, Burmese and Khmer ships in optional packages that reference nothing; applications register a pack explicitly, its identity becomes part of the analysis identity, and MeCab-format dictionaries compile deterministically into a version 2 lattice codec."
areas: [analysis, packaging, compatibility]
extends: [ADR021, ADR050]
relates-to: [ADR051]
---

# ADR056: Language packs are optional data-only packages registered through the shared analysis source

- **Date:** 2026-12-01
- **Status:** Accepted

## Context

No package shipped lexicon data. The files lived in the repository's `lexicons/` folder and only
the test projects copied them, so every NuGet consumer, on desktop and in the browser, saw this:

- `zh` fell back silently to a 41-word list under the identity `rowles-analysis/zh/0.3.0`, which
  breaks ADR051's rule that an identity changes whenever the output can.
- `ja` threw `FileNotFoundException`.
- `ko` had no morphological segmentation, and Thai, Lao, Burmese and Khmer had no factory
  language at all.

Both CJK files in the repository also failed the licence policy (MIT, Apache 2.0, BSD or
permissive Unicode terms; no GPL, no share-alike, no extra conditions): `chinese-dict.txt` derives
from CC-CEDICT (CC BY-SA 3.0) and `japanese.jlc` from mecab-ipadic, whose licence adds an ICOT
clause. ADR021 said no package embeds dictionary data, and the `.jlc` codec stored one context ID
per entry, which UniDic and mecab-ko-dic cannot use.

## Decision

1. **Packs are data only.** `Rowles.LeanCorpus.Chinese`, `.Japanese`, `.Korean` and
   `.SouthEastAsian` (under `src/core/langs/`, published to NuGet as `LeanCorpus.Chinese`,
   `LeanCorpus.Japanese`, `LeanCorpus.Korean` and `LeanCorpus.SouthEastAsian`) embed their lexicons as manifest resources and
   reference nothing. Neither LeanCorpus nor Rowles.Text references a pack, so both keep zero
   dependencies and one package per language serves both. A pack exposes a static class with
   `Open()` (a stream over the embedded resource) and a runtime `Identity` property. Identities
   must not be constants inlined into applications that may run with an upgraded pack DLL.
2. **Registration is explicit.** The shared analysis source adds `LanguageLexicon`
   (`FromStream`, `FromFile`) and `AnalyserFactory.UseLexicon`, `GetLexicon`,
   `CreateWithLexicon(code, lexicon)` and `GetAnalysisId(code, lexicon)`:
   `AnalyserFactory.UseLexicon("zh", ChineseLexiconPack.Open, ChineseLexiconPack.Identity)`. There
   is no reflection or assembly scanning. Registration loads and validates the data, is once per
   language per process, and is idempotent for the same identity. Loading and identity resolution
   happen outside the registry lock, with registration rechecked before publishing the candidate.
   Files stay supported, which is
   how UniDic is used.
   From Core 5.0 and Text 3.0, `UseLexiconOnDemand` registers without loading. The data loads, and
   is validated, when the language's first analyser is created. `AddLeanCorpusLexicon` in
   `LeanCorpus.DI` registers this way before any index opens. Community Server's reference host
   registers all four packs like this, because loading them all at start takes about 0.6 seconds and
   100 MB of working set. The Server offers `zh`, `ja`, `th`, `lo`, `my` and `km` only when their
   lexicon is registered. Server packages other than `Server.Local` do not reference a pack.
3. **The lexicon is part of the identity.** With a lexicon, a language's pipeline is
   `rowles-analysis/<code>-lexicon/<version>+<lexicon identity>`. The `<code>-lexicon` entries live
   in `analysis-versions.json` (kind `lexicon`), fingerprinted over small test lexicons so the
   fingerprint follows the algorithm, while the appended lexicon identity follows the data. A
   pack's identity is `<source>/<version>+sha256:<first 16 hex digits>`; a compiled codec records
   its own, derived from every source file, the options and the compiler revision; a file without
   one is identified by its content hash.
4. **Additive in 4.x and Text 2.x.** Without a registered lexicon every existing pipeline keeps its tokens and
   identity. The silent `zh` fallback stays, but `ChineseLexicon.Default` is `[Obsolete]`, the
   fallback is reported by `ChineseLexicon.IsFallback` and a `Trace` warning, and its removal waits
   for the next major version. `th`, `lo`, `my` and `km` join the factory with lexicon-free
   pipelines (`rowles-analysis/<code>/0.1.0`) that keep each script run whole, as `IcuTokeniser`
   always did.
   In Core 5.0 and Text 3.0, the scheduled removal takes effect: `ChineseLexicon`
   (including `Default` and `IsFallback`) is removed. Chinese factory creation and default
   identity lookup require `UseLexicon` registration; `CreateWithLexicon` remains available
   without registration. No runtime dependency on a language pack is added. The retired
   `zh/0.3.0` identity and its dictionary remain only as historical regression fixtures;
   existing lexicon pipeline identities and fingerprints are unchanged.
5. **MeCab dictionaries compile to codec version 2.** `MeCabDictionaryCompiler` (shared source,
   and the `leancorpus-lexicon compile` tool) reads `*.csv`, `matrix.def`, `char.def` and
   `unk.def` and writes a deterministic codec: separate left and right context IDs, UTF-16 surface
   keys in ordinal order (searched in place instead of an FST), any number of character classes
   with MeCab's `LENGTH`, mecab-ko-dic decompositions and metadata. Version 1 codecs are still
   read. UniDic is never embedded; applications compile their copy once and register it by path.
6. **Tokenisers.** `ChineseWordGraphTokeniser` takes jieba's most probable path (without its HMM);
   the Japanese and Korean front ends share one lattice search, with Korean decomposing compounds
   and inflected forms as Nori's `discard` mode does; `ScriptDictionaryTokeniser` segments Thai,
   Lao, Burmese and Khmer into the fewest dictionary words without splitting a grapheme cluster.
7. **Data is read in place.** An embedded resource is an `UnmanagedMemoryStream` over the loaded
   assembly; codec sections are read from it directly, and files are memory mapped (LeanCorpus
   borrows from its Store input). Streams without an unmanaged address, including SafeBuffer-backed
   mapped views, use a copied buffer. Text lexicons are parsed once into compact sorted key tables.
   `LanguageLexicon` retains its data until collection/finalisation, or for the process lifetime
   when registered. Deterministic file release uses the disposable dictionary APIs instead.
   First-load exceptions are cached; retrying requires a fresh lexicon instance.
   The resource and mapped-file storage classes require a reviewed exception to Sonar S6640:
   their private pointers expose only range-checked, read-only spans, and tokenisation holds a
   lifetime lease until every borrowed span is finished. Disposal excludes active leases before
   closing the stream or mapping. The scoped S2222 exception documents the read lock transferred
   to that synchronous `using` lease; regression tests cover release when a token sink throws.
8. **Sources are pinned, never committed.** `src/core/langs/lexicons.json` pins each upstream URL,
   SHA-256, licence, and each pack resource's identity and SHA-256. `./devops lexicon build`
   downloads, verifies, compiles and checks the result; packs build without data but refuse to
   pack without it, and CI builds the data before building or testing.

9. **Legacy fixtures stay test only.** By explicit user decision, `lexicons/chinese-dict.txt`
   and `lexicons/japanese.jlc` remain in the repository to verify the unchanged `zh` and `ja`
   0.3.0 fingerprints. They are exceptions to the repository data policy, carry their existing
   non-pack licence terms, and must never be embedded in or copied into a shipping package.
   The language packs use only the pinned sources above.

## Rationale

Data-only packs are the only shape that serves both libraries: a pack referencing Rowles.Text
would give LeanCorpus users duplicate analysis types (ADR021) and would register into the wrong
copy of the analysis code. Explicit registration keeps trimming and Native AOT safe. Putting the
lexicon identity into the analysis identity makes a lexicon change an ordinary ADR051 identity
change instead of a silent one. A sorted key table is trivial to write deterministically, is
read in place without a separate index, and serves the text lexicons too, so the compiler needs
no FST builder in the shared source. Pinning by hash keeps the repository free of upstream data
while making every build reproducible.

## Consequences

- `Rowles.Text` 2.1.0 and LeanCorpus gain the registration API, the new tokenisers, the compiler
  and codec version 2; both builds of the analysis source change together (ADR021).
- Registering a pack changes that language's identity, so an existing index needs
  `AcceptAnalysisIdentityChanges` or a reindex, which is the intended, explicit path.
- The Korean pack is about 47 MB (its connection matrix alone is 20.6 MB) and the Japanese pack
  about 16 MB; both are read in place.
- Building or testing needs `./devops lexicon build` first, which needs network access the first
  time.
- Korean decompounding modes, part-of-speech filtering and user dictionaries are a follow-up.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-01 | Proposed | Original proposal recorded. | `#142` |
| 2026-12-04 | Accepted | Accepted for the LeanCorpus 4.1.0 and Rowles.Text 2.1.0 release, which ships the four packs at 1.0.0. | `#145` |
| 2026-12-12 | Amended | Core 5.0 and Text 3.0 remove `ChineseLexicon`; Chinese factory analysis and default identity lookup require `UseLexicon` registration. | `535382d41` |
| 2026-12-30 | Amended | Lexicons can load on first use, `LeanCorpus.DI` can register them, and `Server.Local` ships all four packs with their licences. | `9314622be` |
