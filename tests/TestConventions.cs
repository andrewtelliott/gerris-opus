// Linked into every *.Tests project by tests/Directory.Build.props (docs/testing.md).
// Method-level parallelism keeps isolation honest: tests that share state fail fast instead of passing by ordering.
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
