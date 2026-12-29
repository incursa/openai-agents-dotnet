# Quality Scripts

## Scripts
- [``scripts/quality/run-smoke-tests.ps1``](run-smoke-tests.ps1)
  - Runs the curated fast smoke suite from the explicit `Category=Smoke` test set in the maintained smoke projects.
  - Default output: `artifacts/test-results/smoke/`
- [``scripts/quality/run-blocking-tests.ps1``](run-blocking-tests.ps1)
- Runs the required CI-safe non-Docker lane against the platform-only `Incursa.OpenAI.Agents.slnx`.
  - Default output: `artifacts/test-results/blocking/`
- [``scripts/quality/run-observational-tests.ps1``](run-observational-tests.ps1)
  - Runs `Category=KnownIssue` tests without blocking the overall process.
  - Default output: `artifacts/test-results/observational/`
- [``scripts/quality/run-advisory-quality-tests.ps1``](run-advisory-quality-tests.ps1)
  - Produces advisory TRX results and Cobertura coverage reports.
  - Default outputs: `artifacts/test-results/advisory/` and `artifacts/coverage/advisory/`
- [``scripts/quality/run-quality-evidence.ps1``](run-quality-evidence.ps1)
  - Runs the [advisory lane](run-advisory-quality-tests.ps1), [mutation tests](run-library-mutation.ps1), and [fuzz corpus checks](run-fuzz-corpus.ps1).
- [``scripts/quality/run-library-coverage.ps1``](run-library-coverage.ps1)
  - Runs package-level unit coverage gates for configurable targets.
  - Supports line threshold, optional branch threshold, and custom output roots.
- [``scripts/quality/run-library-mutation.ps1``](run-library-mutation.ps1)
  - Runs required mutation configs for the public packages in this repo.
  - Default output: `artifacts/quality/library-mutation-summary.md`
- [``scripts/quality/run-fuzz-corpus.ps1``](run-fuzz-corpus.ps1)
  - Builds the fuzz harness and runs the checked-in seed corpus from [``fuzz/corpus/README.md``](../../fuzz/corpus/README.md).
  - Default output: `artifacts/quality/fuzz-corpus-summary.md`
- [``scripts/quality/validate-library-traceability.ps1``](validate-library-traceability.ps1)
  - Verifies that `LIB-*` scenario IDs in specs are fully represented in the library conformance matrix.
  - Validates matrix mapped file paths for `Covered` rows, including PublicAPI baseline references for `PublicApi` coverage rows.

## Related Workflows
- [``.github/workflows/ci.yml``](../../.github/workflows/ci.yml) - Standard push/PR CI that now includes blocking tests plus the full quality evidence lane
- [``.github/workflows/library-fast-quality.yml``](../../.github/workflows/library-fast-quality.yml)
- PR/manual fast library validation for traceability, public API baselines, coverage, and non-Docker tests
- [``.github/workflows/testdocs.yml``](../../.github/workflows/testdocs.yml)

## Running quality checks

The [test contract](../../docs/30-contracts/test-gate.contract.yaml) describes each lane and its outputs. Run these commands from the repository root.

| Checks | Command |
| --- | --- |
| Smoke | [`pwsh -File scripts/quality/run-smoke-tests.ps1`](run-smoke-tests.ps1) |
| Blocking | [`pwsh -File scripts/quality/run-blocking-tests.ps1`](run-blocking-tests.ps1) |
| Observational | [`pwsh -File scripts/quality/run-observational-tests.ps1`](run-observational-tests.ps1) |
| Advisory tests and coverage | [`pwsh -File scripts/quality/run-advisory-quality-tests.ps1`](run-advisory-quality-tests.ps1) |
| Advisory tests, coverage, mutation, and fuzz corpus | [`pwsh -File scripts/quality/run-quality-evidence.ps1`](run-quality-evidence.ps1) |
