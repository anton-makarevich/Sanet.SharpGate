# tests/AGENTS.md

Guidance for writing and updating tests in Sanet.SharpGate.

## Testing conventions

- Use xUnit with Shouldly assertions, following the patterns of the surrounding
  tests. Do not add other test frameworks or assertion libraries.
- Tests live in `tests/Sanet.SharpGate.Tests/`, use file-scoped namespaces
  (`Sanet.SharpGate.Tests`), and name test classes `<ClassName>Tests.cs`.
- Test methods use descriptive `Method_Scenario_ExpectedResult` names and
  arrange/act/assert order. Use `[Fact]` for a single case and `[Theory]` with
  `[InlineData]` where inputs vary.
- Cover meaningful behavior and edge cases; do not add tests that only execute
  lines or assert implementation details. Assert a meaningful outcome such as a
  return value, parsed rule set, finding, or failure message.
- Keep tests deterministic and isolated. Tests that need a git repository or
  temporary filesystem use `TempDirectory`/`ProcessRunner` helpers and clean up
  after themselves. Restore environment variables and console writers in
  `finally` blocks.
- Do not weaken or delete existing tests to make a change pass.
- Only edit test source files under `tests/**/*.cs` when writing coverage
  tests; never change production code or test project files to make coverage
  pass.

## Commands

| Task | Command |
| --- | --- |
| Run all tests | `dotnet test Sanet.SharpGate.slnx` |
| Run focused test class | `dotnet test tests/Sanet.SharpGate.Tests/Sanet.SharpGate.Tests.csproj --filter "FullyQualifiedName~<TestClass>"` |
