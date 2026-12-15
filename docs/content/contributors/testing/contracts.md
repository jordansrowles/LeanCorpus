# Unit, integration and architecture tests

## Unit tests

```bash
./devops test core --area Search --category Unit
```

Start with the smallest input that distinguishes correct behaviour from a plausible bug. For a range query, put one value on each boundary and one just outside. Assert exactly which values match when each boundary is inclusive or exclusive.

Place the test in the owning area's `Unit/` directory. Give the class a category and an area so both selectors can find it.

```csharp
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
```

If the rule must hold for many combinations of bounds, keep the boundary examples and add a [generated property](generated.md#property-based-tests).

## Integration tests

```bash
./devops test core --area Index --category Integration
```

Use an owned temporary directory. Write documents with stable IDs, commit, dispose the writer and open a fresh reader. Check the exact IDs and stored values. A reader that shares the writer's live state cannot establish that the commit survived reopening.

For an example of testing backpressure, see `Index/Integration/AdmissionFlushTests.cs` in the Core suite. The test establishes a known distribution of buffered documents, adds one more and checks which buffer was detached and how many documents remain. If timing matters, [coordinate the operations](concurrency.md).

## Architecture tests

```bash
./devops test architecture --framework net10.0
```

Use architecture tests for rules that apply across many source files or projects. In `Rowles.LeanCorpus.Tests.Architecture`, `TestInfrastructureBoundaryTests` checks namespace and file ownership. Shared chaos code must remain independent of the engine and test runner. The [CodecKit probes](codeckit.md) may use production codec contracts.

When extending a source scanner, include both a valid and a forbidden example. Check aliases and fully qualified names so a namespace prefix alone cannot create a false positive.

[Choose another test](index.md) · [Test metadata and project layout](../devops-and-tests.md)
