---
adr: ADR063
title: "Select pull request validation and qualify immutable release candidates"
date: 2026-12-15
last-updated: 2026-12-15
status: Proposed
version-added: v4.2.0
summary: "DevOps selects affected PR checks. Branch integration retains the full platform matrix. Manual qualification adds stress and mutation evidence."
areas: [testing, tooling]
---

# ADR063: Select pull request validation and qualify immutable release candidates

- **Date:** 2026-12-15
- **Status:** Proposed

## Context

A stacked pull request needs feedback about the changes relative to its immediate parent. Repeating the full platform matrix for every update consumes capacity and ties routine feedback to macOS availability. A clean CI checkout also gives a working-tree diff no useful inputs.

## Decision

Use the managed DevOps area map and test registry to plan from the merge base of the immediate target and source commits. Record both revisions and the actual checkout. A rename contributes both paths. Ambiguous history stops planning. Shared build inputs, unknown production paths and an empty change set broaden the selection. Dedicated jobs own browser execution.

Always bootstrap, check architecture and run Linux platform and native smoke tests on pull requests. In observation mode, retain the proposed selection and run the wider Linux and Windows validation set. Compare failed tests with the proposed areas before enabling affected mode. Keep a single required PR result. Run the full platform matrix on pushes to main and vnext. Preserve the Build workflow identity and the main-only deployment admission rules.

Manual release qualification verifies the selected revision before starting integration, repeated chaos tests and the optional mutation job. Use the existing managed run evidence described in [ADR030](ADR030-unified-devops-artefact-and-test-evidence.md). Keep performance measurement separate.

This decision supersedes the hosted execution restriction in [ADR006](ADR006-stryker-deferred.md) for manual runs only. Use the committed critical Core profile, MTP, per-test coverage and the Mutation scope. One Ubuntu job has a 180-minute budget, including setup and report upload. Confirm individual findings serially. A requested run must complete and produce both reports. Surviving mutants have no score threshold.

## Consequences

The area map is part of the validation contract. Changes to shared code and build wiring need selection tests. Return to observation mode if a relevant failure escapes selection. A cancelled required job leaves the candidate unqualified. Manual qualification does not publish packages or deploy the site.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-15 | Proposed | Separate pull request, integration and manual release validation. | ADR006, ADR030 |
