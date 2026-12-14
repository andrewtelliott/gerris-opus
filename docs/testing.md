# Testing conventions

These rules apply to every automated correctness test (MSTest 4.5.3). Performance work uses BenchmarkDotNet (`bench/Gerris.Benchmarks`) and the external harness (`bench/Gerris.Bench`) described in `docs/benchmarks/methodology.md`.

## Projects

- `tests/<Project>.Tests` mirrors `src/<Project>`. A component's test project is created together with its first test.
- `tests/Gerris.TestKit` holds shared deterministic fixtures: temporary workspaces, a controllable process, and an in-memory protocol transport. It's a plain library with no MSTest dependency.
- `tests/Gerris.Architecture.Tests` holds cross-cutting structural rules (layering, UI isolation) and checks on the test infrastructure itself.
- Any project whose name ends in `.Tests` automatically gets the `MSTest` package, a global `using Microsoft.VisualStudio.TestTools.UnitTesting`, and `tests/TestConventions.cs`, which applies method-level parallelism (see `Directory.Build.props` and `tests/Directory.Build.props`).

## Names

- Class: `<TypeOrFeatureUnderTest>Tests`, for example `WorkspacePathResolverTests`.
- Method: `Member_Scenario_ExpectedOutcome`, for example `Resolve_SymlinkEscapingRoot_IsRejected`.
- Categories: `Integration` for tests that start real processes or touch real OS facilities; `UI` for Avalonia headless tests.

## Rules

1. Test observable behavior through public or internal APIs. Don't test private details, echoes or tautologies.
2. Tests run in parallel at method level, so each one isolates its own state (temporary directories from TestKit, no shared static mutable state).
3. Never use sleep for synchronization. Wait on deterministic signals (tasks, events, sequence numbers) under a bounded timeout.
4. Use deterministic fakes only at real external boundaries (filesystem failure injection, processes, protocols). Real providers get real integration fixtures.
5. Platform-specific tests are marked with the OS condition. On other platforms they appear as **not run** in the output, and task evidence lists them under "Platform checks not run". A skipped test never counts as success.
6. Before a task is marked complete, run its targeted tests and then the full regression suite through `scripts/verify-task.sh G-NNN "<filter>"`, which appends the observed output to `docs/evidence/G-NNN.md`.
7. Failures must surface as a nonzero exit code from `dotnet test`. `TestInfrastructureTests` proves this with a real intentionally failing fixture.
