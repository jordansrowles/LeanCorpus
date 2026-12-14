# CodecKit tests

```bash
./devops test core --area CodecKit --category Chaos
```

A rejected value must leave the reader at its starting position. A useful test checks both the reason for rejection and the exact reader state. The probes in `Rowles.LeanCorpus.Tests.Shared/CodecKit/` accept a caller-owned sequence, context and prefix length. They have no dependency on xUnit or the chaos generator.

## Reject a value after a prefix

In a Core test, use the shared CodecKit namespace and the same codec imports as `CodecKit/Chaos/CodecChaosTests.cs`. Here the enclosing record has consumed one byte. The next byte is neither zero nor one.

```csharp
var input = new ReadOnlySequence<byte>(new byte[] { 0x7E, 0x02, 0x00 });
var context = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
var result = CodecAtomicity.Decode(Codec.Bool, input, "flag", context, prefixLength: 1);

Assert.Null(result.Failure);
Assert.Equal(CodecOutcomeKind.Validation, result.Outcome.Kind);
Assert.Equal("InvalidBoolean", result.Outcome.Code);
Assert.Equal(1L, result.Consumed);
```

`Failure` reports an unexpected exception or a reader that moved on rejection. A successful decode can also have a null failure, so always assert the expected outcome. The probe checks the original sequence boundaries, position, consumed byte count and unread bytes. The prefix catches implementations that rewind all the way to the start.

Replace `0x02` with `0x01` for the valid control. Expect `CodecOutcome.Decoded` and two bytes consumed. Repeat with a sequence split at the value boundary when the codec supports segmented input.

## Test a persistent format

Start with bytes emitted by the production writer. Verify a clean round trip, mutate one named region and check the error family and code for that format. Restore the original bytes and verify that they still decode. A checksum assertion is meaningful only for regions protected by that checksum.

For catalogue coverage, run `./devops test core --filter 'FullyQualifiedName~CatalogueConsumerTests'`. Keep the fixture identity and segment boundaries in a [replay case](chaos.md). See [adding persistent formats](../codeckit/02-adding-formats.md) for version and compatibility requirements.

[Choose another test](index.md)
