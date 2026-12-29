# Rowles.NativeABI 0.1.0

## Works with

- **.NET Support:** .NET 10 and .NET 11 on 64-bit targets

## Added

- Generate a C header and Native AOT exports for selected .NET 10 and 11 APIs. The package includes handle and buffer support, ABI compatibility checks and a tool for reviewing behaviour changes. ([3313e4dab](https://github.com/jordansrowles/LeanCorpus/commit/3313e4dab))
- Use `select` to write a manifest of approved operations, supporting types and release functions. Set `NativeABIMode=Frozen` to exclude new managed members and fail the build if a selected binding or contract changes. Discovery remains the default.
- Choose the manifest with `NativeABIContractPath` or keep `native-abi.lock` in the project directory. Release builds can check the expected ABI version, native hash and wrapper version.
- Compare two manifests with `diff`. It reports changes to C declarations separately from changes to the managed targets. Use `--strict` to flag rebindings, new enum values and extensions to sized structs for review.
- Read the contract hash and wrapper version from a frozen library with `<prefix>_abi_contract_hash` and `<prefix>_library_version`. Free each UTF-8 buffer with `<prefix>_buffer_free`.
- Check committed ABI locks and published exports, inspect projection reports and review implementation or reachability changes in CI. ([4a52f16cd](https://github.com/jordansrowles/LeanCorpus/commit/4a52f16cd))
- Query the ABI version, copy typed lists in bulk and pass primitive callbacks, GUIDs, enum arrays and exact microsecond durations. ([1b32383e7](https://github.com/jordansrowles/LeanCorpus/commit/1b32383e7))
- The LineIndex example shows how to expose a .NET library to C, read UTF-8 text by line number and copy search results into a caller's buffer. ([cecec5fd4](https://github.com/jordansrowles/LeanCorpus/commit/cecec5fd4b272007c85956985878b427c49a62d1))
- On Windows, publishing places the import library beside the DLL for C and C++ clients. ([e9793bc07](https://github.com/jordansrowles/LeanCorpus/commit/e9793bc077f833210c524e43cfb877a765c72fec))

## Fixed

- Release async-only resources, roll back failed result conversions and reject incomplete struct fields and unsupported explicit selections. Init-only properties expose getters only. ([4e18bb619](https://github.com/jordansrowles/LeanCorpus/commit/4e18bb619))
- `verify` accepts the Brotli functions that .NET exports from Windows libraries that use compression.
- A result with a list of disposable items needs `Owns = false`, because the list never disposes them. Before, objects made for the list were never released. ([a641b7456](https://github.com/jordansrowles/LeanCorpus/commit/a641b74565df3b87ee981338608d373b2a75a7f8))
- A frozen contract that only selects a derived type keeps the `ClosedBy` function of its base type. Before, the ordinary free function skipped it. ([a641b7456](https://github.com/jordansrowles/LeanCorpus/commit/a641b74565df3b87ee981338608d373b2a75a7f8))
