# Generated tests

## Property-based tests

```bash
./devops test core --filter 'FullyQualifiedName~PostingsStorePropertyTests'
```

Write down a rule first. For postings, every generated term should occur in the same documents as it does in a small independent dictionary. Build the expected results directly from the input. Calling the production decoder to calculate both sides could hide a decoding error.

Bound the input size and include repeated terms, missing fields and non-ASCII text. Mark generated Core tests with `[Category(TestCategory.Chaos)]`, the owning area and `[Technique(TestTechnique.PropertyBased)]`. Retain the smallest failing input as a regression test.

## State machines

```bash
./devops test core --filter 'FullyQualifiedName~TwoPhaseCommitStateMachineTests'
```

Use a state machine when the order of operations determines the result. Keep the reference model, the real writer and the commands separate. Give each generated history a fresh directory.

| Operation | What to check |
| --- | --- |
| Add a document | The working model contains its ID. |
| Prepare a commit | The writer reports a prepared commit. A fresh reader still sees the previous publication. |
| Fail publication and roll back | The injected rename fault fired. The attempted marker is absent. |
| Reopen | The published IDs still match the last successful commit. |

Keep command descriptions readable during shrinking. See `Index/Chaos/StateMachine/TwoPhase/` in the Core suite and the [storage fault guide](storage.md).

## Metamorphic tests

```bash
./devops test core --filter 'FullyQualifiedName~IndexMetamorphicTests'
```

Choose a transformation and state what it must preserve. For example, index the same generated documents sequentially and concurrently in separate directories. Compare the resulting sets of logical IDs with `MetamorphicRelation.SetEquivalent`. Internal document numbers and segment ordering can differ.

Use a stronger comparison when duplicates or ordering matter. A set comparison cannot detect a duplicated hit. Keep both observations in the failure output.

[Choose another test](index.md) · [Save a reproducible case](chaos.md)
