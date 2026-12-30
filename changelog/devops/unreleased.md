# LeanCorpus DevOps: unreleased

## Works with

- **LeanCorpus Engine Support:** 4.x
- **.NET Support:** needs the .NET 11 SDK

## Added

- Run managed ABI tests with `./devops test abi` or `--managed`. The managed tests also run under `test all`. Use `--native` to publish and exercise the LineIndex example and engine wrapper, or `--all` for both suites. The `nativeabi` alias remains available. ([1055eb41f](https://github.com/jordansrowles/LeanCorpus/commit/1055eb41f))

- The native ABI job runs C11, C++17 and Python clients on Linux x64, Linux ARM64 and Windows x64 with .NET 10 and 11. ([d7e1408c5](https://github.com/jordansrowles/LeanCorpus/commit/d7e1408c52d6a7f492393b274a4bcdd3878bf7e1))

- Mutate a whole part of Core, or `Rowles.Text`, with `./devops stryker run --area <name>`. Narrow it to files or folders with `--file`, set the number of workers with `--concurrency`, and include the chaos tests with `--chaos`. (#124)

- Compare published releases with `./devops benchmark release`. It runs the same scenarios against each selected LeanCorpus and Rowles.Text package, with Lucene.NET first and last as a drift control, and resumes after an interruption. Scenarios that a package is known to fail are listed in `release-matrix.json` and reported with their reason, and a cell stops after an hour.

- Build a 500,000-document Wikipedia reference with `./devops dataforge reference build -Tier 500k`. Its first records are identical to the existing 20k reference.

- The complete coverage report includes the Rowles.Text tests. Analysis source is compiled into both Rowles.Text and LeanCorpus, so the report lists it once, under Rowles.Text, with the tests of both. ([2e124d4c2](https://github.com/jordansrowles/LeanCorpus/commit/2e124d4c2904b8fc5cf6683560e4afb7a20e7c5d))

- Collect Orchard provider coverage with `./devops coverage --suite server-orchard`. Select `server-orchard-functional` separately for Chromium coverage.

- Run browser WebAssembly contracts with `./devops test browser`. Affected PRs use interpreted Chromium on both frameworks. Integration and release qualification also run Firefox and WASM AOT. (#138)

- Preview affected pull request checks with `./devops ci plan`. PRs run Linux smoke checks without macOS. Integration runs on main and vnext. Manual release qualification records stress and optional Stryker results.

- Generate observability tables from `.config/devops/telemetry-contract.json`. Package validation follows the Server.Client, Server.AdminUI and Server.AdminUI.DI names.

- Internal `RemoveIn` annotations fail Core and Rowles.Text builds when their independently versioned removal deadlines are reached, without adding runtime or consumer package dependencies.

- Documentation builds publish selected repository report metrics and JSON on a Project statistics page, with source provenance, shallow-history limits and a skip option.
- The root README lists the full package catalogue, distinguishes planned 5.0 projects and shows current status, branch and coverage badges using GitHub-compatible Markdown.

- Documentation contribution controls use compact edit and Markdown icons with accessible labels and hover titles.

- Documentation builds publish robots.txt, a canonical sitemap and llms.txt, plus clean Markdown versions of public guides and API pages with alternate links and source provenance. Hosting resources provide explicit Markdown content types and genuine missing-page responses.

- The homepage presents coverage in a responsive table with compact linked badges and explicit preview markers.

- Direct Project menu links and local homepage line and branch badges for complete, PropertyBased, StateMachine and Metamorphic coverage reports, with availability pages when evidence is missing.

- Project menu access to coverage reports, explicitly labelled retained-run previews, JSON coverage metrics and Shields badge endpoints.

- Coverage can retain the complete report and collect independent reports for each registered testing technique with `--by-technique`. Documentation publishes both with source-run provenance and explicit suite scope, rejecting partial or mismatched evidence.

- DevOps 1.1.0 adds `lab validate` and `lab run` with strict declarative playlists, publish-once preparation, serial fresh processes, verified runtime settings and retained per-child evidence.
- GC and vector lab workloads provide deterministic correctness checks, stock-GC controls, scalar vector ground truth, retrieval quality/cost observations and integrated qualification playlists.

- `./devops lexicon build` downloads hash-pinned language-pack sources, compiles MeCab dictionaries deterministically and verifies resource identities and hashes before packing. CI builds the data before product builds and tests. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- Package validation includes the four optional language packs and isolated consumers that register each pack and check its tokens and analysis identity. API validation uses Rowles.Text 2.0.0 and LeanCorpus 4.0.2 as baselines. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- `./devops benchmark` writes a versioned `environment.json` to every run directory, recording the source state, benchmark target framework and selected SDK, operating system, processors and memory, the filesystem and volume holding the benchmark data, virtualisation and runner metadata, with `unknown` for anything that cannot be determined. `environmentInstanceId` identifies the machine allocation (`LEANCORPUS_ENVIRONMENT_INSTANCE_ID`, otherwise a hash of the Linux machine and boot IDs) so repeated launches on one machine are not mistaken for independent samples, and benchmark children receive it. ([1a54c6ac1](https://github.com/jordansrowles/LeanCorpus/commit/1a54c6ac164c7ab617e08ec032e8e8d55af897d2))
- `./devops benchmark` collects and schema-checks Store evidence records that benchmarks write under `store-evidence/`, lists them as run artifacts, and fails the run on a malformed record. ([1a54c6ac1](https://github.com/jordansrowles/LeanCorpus/commit/1a54c6ac164c7ab617e08ec032e8e8d55af897d2))
- Package validation covers `LeanCorpus.Server.Security`, `LeanCorpus.Server.Client` and `LeanCorpus.Server.AdminUI` with isolated consumers: a secured host that refuses anonymous API calls, typed gRPC messages that keep Int64 values exact, and Admin UI pages rendered under a host prefix and policy. The Studio consumer now proves that `/studio` requires sign-in. ([8400f3cb0](https://github.com/jordansrowles/LeanCorpus/commit/8400f3cb0d37d5fc188b330ba83f3aaabb798b1a), [f0630d107](https://github.com/jordansrowles/LeanCorpus/commit/f0630d107c142420744b1bcece9aed0f05765fcc))
- A `hosting` test suite covers `LeanCorpus.DI` and `LeanCorpus.Options` on .NET 10 and .NET 11. Package validation includes both packages with consumers that open named indexes through dependency injection and bind named settings, and the Native AOT smoke suite exercises both. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- The documentation changelog has independent release streams for `LeanCorpus.DI`, `LeanCorpus.Options` and each language pack, with the packs listed under Rowles.Text. Each page belongs to the stream with the longest matching folder, so pack releases never appear in Text's history; a page in an unknown language-pack folder fails the build, and static validation requires a release page and navigation for every stream. ([c12e01332](https://github.com/jordansrowles/LeanCorpus/commit/c12e01332d40254a6531633567ac1538a93de764))
- Package validation includes `LeanCorpus.Server.AdminUI.DI` with a consumer that registers an index through `LeanCorpus.DI`, then lists, searches and is refused a create through the adapter. ([8e87eab4f](https://github.com/jordansrowles/LeanCorpus/commit/8e87eab4fdd54ec2ef5c48120c3e6f117bf70180))

- A `server-studio-functional` Playwright suite and a Linux CI job run Studio in Chromium and Firefox under its enforced Content-Security-Policy, failing on any policy violation, console error, request to another origin or unrendered component text, and cover role-limited sessions, revocation, hostile text, phone width, the data-plane tools and live operations. ([c1dfad54e](https://github.com/jordansrowles/LeanCorpus/commit/c1dfad54ec14e22f155a93cf0b50b87b8fd85c07), [98f2a7ca5](https://github.com/jordansrowles/LeanCorpus/commit/98f2a7ca53414dda093d4452f2dbcd00bc834764), [4f99b031b](https://github.com/jordansrowles/LeanCorpus/commit/4f99b031b72255a3dc508247310aaffbdd81e5ba), [e44400962](https://github.com/jordansrowles/LeanCorpus/commit/e444009628856e06a2f75d6692190ef18d7c9659))

- `./devops fixtures` generates a frozen LeanCorpus 4.1.0 postings fixture (loose and compound) from the published package, pinned by package and assembly hash, as the exact-migration oracle for postings version 5. ([7e3904d3e](https://github.com/jordansrowles/LeanCorpus/commit/7e3904d3e54bf0f9e61ac31d421fee7226b65ec7))

## Changed

- Native qualification verifies the published symbols and header against a frozen LineIndex manifest. It checks the ABI version and contract hash from C, then runs the original executable against a library with an extended result struct.
- CI also runs the native ABI job when LeanCorpus or Rowles.Text changes. The engine wrapper exercises the full projection and compares native searches with managed results. The wrapper is a test fixture in 4.4. ([c46b094ca](https://github.com/jordansrowles/LeanCorpus/commit/c46b094caf25b3dde34ed5ba862d25673eb81cb6))
- The macOS jobs in Build and Release qualification are off by default, because hosted macOS runners are often not allocated. Tick `macos` when dispatching, or set the repository variable `LEANCORPUS_MACOS_CI` to `true`.

- Chinese benchmark setup supplies the existing historical dictionary explicitly after removal of the factory fallback; the recorded input file and hash are unchanged.

- The vnext package validation contract targets Core 5.0.0, Rowles.Text 3.0.0 and optional compression 3.0.0. Compression consumers reject Core 4.1.0. Released API baselines restart at these intentional major breaks; same-release archive and cross-framework API validation remain enabled.

- Package validation checks the Fluent UI Blazor packages: the Admin UI consumer is an interactive server host rendering the Admin UI under its own prefix, and both it and the Studio consumer fetch the Fluent UI, Admin UI, Studio and `blazor.web.js` assets from the installed packages; the Studio consumer also checks the Content-Security-Policy. ([84c0980fd](https://github.com/jordansrowles/LeanCorpus/commit/84c0980fd9006ed23b896351e585b673089f43a3))

- `./devops server start -External` sets the first browser and gRPC listeners to `0.0.0.0:5080` and `0.0.0.0:5081` instead of passing `--urls`, which replaced the reference host's gRPC listener. ([83a299e19](https://github.com/jordansrowles/LeanCorpus/commit/83a299e1924165935144e389aff1687879249b6b))

- `./devops server start -External` sets `LeanCorpus:Security:AllowInsecureHttp=true`, because Community Server now refuses a non-loopback plain HTTP listener unless that is acknowledged. ([8400f3cb0](https://github.com/jordansrowles/LeanCorpus/commit/8400f3cb0d37d5fc188b330ba83f3aaabb798b1a))

- The homepage groups build, NuGet, download, framework, AOT, documentation and changelog badges, with explicit Live, Main and vNext version badges.

- The homepage moves Feature tour above the code examples and adds cards for embedded search, typed mapping, document modelling, configuration, production, recovery, highlighting, geo search, query syntax, pagination and rescoring.

- The homepage installation box offers .NET CLI, PowerShell, Paket and PackageReference tabs with keyboard navigation and copy controls.

- The homepage package catalogue uses contrasting slate native accordion headings and matching current-page navigation highlights for core libraries, compression, language resources and the planned 5.0 server family, with separate server component and implementation tables, and removes the separate Navigate list.

- The homepage includes feature examples with desktop tabs, a mobile selector, copy controls and guides for configuration, telemetry, typed documents, LINQ, analysis and search. Examples remain readable without JavaScript.

- Homepage feature cards use compact native accordions with chevron controls, slate backgrounds, light text and icons, and permanently highlighted guide buttons. The documentation site uses self-hosted Inter, Space Grotesk and JetBrains Mono fonts and Lucide feature icons. Navigation groups Engine and Server ADRs, links to Engine 4.1.0 and Rowles.Text 2.1.0 releases, and uses shorter Managed DevOps labels. All homepage feature cards have icons; the package table shows NuGet versions without a separate repository-version column.

- `./devops pack --validate-packages` checks the LeanCorpus API against the published 4.0.1 package instead of 3.1.1, so a 4.0.x patch that removes or changes an API shipped in 4.0.0 now fails validation. The compression consumer check takes the Core version the codecs must reject from a new `incompatibleCoreVersion` field in the compression contract of `.config/devops/package-policy.json` (still 3.1.1), so the two settings no longer share one value. ([afd094024](https://github.com/jordansrowles/LeanCorpus/commit/afd094024bb0c439749939851c4319bd34a9686d))

## Fixed

- A coverage run fails when one of its test targets has no report, even if another target left two. It only counted the reports before. ([7f848660c](https://github.com/jordansrowles/LeanCorpus/commit/7f848660cd560f807df9adc3af7df87200f5db9d))

- A sustained workload ends at its deadline on a busy machine as well. Its timer needs a free pool thread, which may come late. ([4d083c75a](https://github.com/jordansrowles/LeanCorpus/commit/4d083c75a65ee68e27fc52d8b512cdf9933f4a40))

- Publish coverage reports and badges again. Documentation builds no longer require the explicit-only `server-orchard-functional` suite, which the complete coverage run never collects.

- Honour the coverage framework when a suite has a different default framework.

- `./devops report` no longer fails with "An item with the same key has already been added" when two tracked projects share a file name. The project graph is keyed by repository-relative path; each project row also reports its `Path` and `RefPaths`, and dependency cycles are listed by path. ([e0bd98312](https://github.com/jordansrowles/LeanCorpus/commit/e0bd98312f6eadbca6a8e29378f461f173f27999))
- `./devops pack` no longer rejects a package whose dependency the target framework supplies itself. NuGet prunes such a dependency from that framework's group, as .NET 11 does for `Microsoft.Extensions.DependencyInjection.Abstractions` in `LeanCorpus.DI`; validation now reads the pruned packages from restore output and excuses them for that framework only. ([cb16b669d](https://github.com/jordansrowles/LeanCorpus/commit/cb16b669dd6cf8589f7602ce8b0e35b5148e1a60))

- Exclusive DevOps lease acquisition retries a marker collision even when its holder releases the file before the exception is handled, preventing spurious infrastructure failures in concurrent benchmark and lab commands and their tests. ([a0e91ee0f](https://github.com/jordansrowles/LeanCorpus/commit/a0e91ee0f25d874bd161924cebbfd613abf578bb))
- DevOps lease markers no longer take an exclusive Unix file lock while being written. A reader opening a new marker before it was locked could leave an empty, ownerless marker that blocked every later lease until its wait timed out. ([869153aa9](https://github.com/jordansrowles/LeanCorpus/commit/869153aa9daead154b5d15a7f4b9ec856d2e4f5f))

- Package archive validation excludes private project references from shipping dependency expectations, so the internal removal analyser does not prevent Core and Rowles.Text packaging.

- Homepage feature cards render inline code identifiers correctly after their HTML headings.

- The DevOps release archive dependency lock now matches the ILLink version requested by the pinned stable SDK, so locked distribution builds can complete.
- `./devops docs test` accepts a changelog stream whose only release page is a dated version file, so a release that renames `unreleased.md` no longer fails static validation with "Required staged document is missing". ([fcfce5bfa](https://github.com/jordansrowles/LeanCorpus/commit/fcfce5bfa306e8b8eee90267eda53b23fd6dabf0))
- `./devops docs build` groups each changelog stream into one `N.x` section per major version, with releases newest first inside it, instead of one section per release, so the 4.0.x and other patch releases no longer each appear under their own repeated `4.x` heading. ([a2e5a9aef](https://github.com/jordansrowles/LeanCorpus/commit/a2e5a9aef904b973a128e9216431a382710bff42))
