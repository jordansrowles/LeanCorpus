# CodecKit test infrastructure

`CodecAtomicity.Decode` runs a codec against a caller-owned sequence and context.
Pass the prefix length already consumed by the surrounding format. On rejection,
the probe checks the position, original sequence and remaining bytes independently
of the exception. `CodecOutcome` classifies structured errors by family and code.

Keep these probes independent of test runners, fixture directories and the chaos
generator. A codec contract test can supply bytes directly. A chaos test can
supply a replayed sequence. The caller decides which outcomes satisfy its format.
