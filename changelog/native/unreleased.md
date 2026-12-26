# Rowles.NativeABI 0.1.0

## Works with

- **.NET Support:** .NET 10 and .NET 11

## Added

- Generate a C header and Native AOT exports for selected .NET 10 and 11 APIs. The package includes handle and buffer support, ABI compatibility checks and a tool for reviewing behaviour changes. ([3313e4dab](https://github.com/jordansrowles/LeanCorpus/commit/3313e4dab))

- Check committed ABI locks and published exports, inspect projection reports and review implementation or reachability changes in CI. ([4a52f16cd](https://github.com/jordansrowles/LeanCorpus/commit/4a52f16cd))
- Query the ABI version, copy typed lists in bulk and pass primitive callbacks, GUIDs, enum arrays and exact microsecond durations. ([1b32383e7](https://github.com/jordansrowles/LeanCorpus/commit/1b32383e7))
- On Windows, publishing places the import library beside the DLL for C and C++ clients. ([e9793bc07](https://github.com/jordansrowles/LeanCorpus/commit/e9793bc077f833210c524e43cfb877a765c72fec))

## Fixed

- Release async-only resources, roll back failed result conversions and reject incomplete struct fields and unsupported explicit selections. Init-only properties expose getters only. ([4e18bb619](https://github.com/jordansrowles/LeanCorpus/commit/4e18bb619))
