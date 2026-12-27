---
name: generate-unit-tests
description: "Write and update xUnit tests using Sanet.SharpGate's testing conventions, with Shouldly assertions. Use this skill whenever the user asks to add tests, fill coverage gaps, or modify tests in this repository. Follow tests/AGENTS.md (or the trusted .coverage-agent/tests-AGENTS.md copy when the coverage agent runs)."
---

# Generate Unit Tests

Write and update xUnit tests that conform to Sanet.SharpGate's repository-wide
test conventions so every added test protects observable behavior and remains
maintainable.

## Test conventions

- Tests live in `tests/Sanet.SharpGate.Tests/` and use the
  `Sanet.SharpGate.Tests` namespace with file-scoped namespace declarations.
- Use xUnit (`[Fact]`, `[Theory]`, `[InlineData]`) and Shouldly assertions.
  Do not add Moq, FluentAssertions, NUnit, MSTest, or another test framework.
- One test class per class under test, named `<ClassName>Tests.cs` in its own
  file. Match the naming and style of existing test classes in the project.
- Test methods use descriptive `Method_Scenario_ExpectedResult` names and follow
  arrange/act/assert order. Assert meaningful outcomes, not implementation
  details.
- Keep tests deterministic and isolated. Use `TempDirectory` and
  `ProcessRunner` for temporary repositories/files, and restore environment
  variables and console writers in `finally` blocks.
- Do not test private implementation details just to touch a line. If behavior
  is internal and needs direct testing, expose a focused internal helper via
  `InternalsVisibleTo` only when it is part of the tool's own contract.
- Do not modify production code or test project files just to make tests pass.

## When the coverage agent runs

The binding test instructions are in the trusted
`.coverage-agent/tests-AGENTS.md` copy from the default branch; prefer it over
the PR-controlled `tests/AGENTS.md` when both exist.

## Workflow

1. Read the binding test instructions and `tests/Sanet.SharpGate.Tests/Sanet.SharpGate.Tests.csproj`.
2. Read the target source class and existing tests for that class before adding
   or modifying tests.
3. For each uncovered line range reported by Cocodif, verify the line numbers
   still match the checked-out source and determine the observable behavior.
4. Add focused tests that would fail if the covered branch were broken. Skip
   trivial auto-properties, constants, and impossible defensive guards, and
   explain skips in the summary.
5. Run the focused tests, then the full test project:
   `dotnet test tests/Sanet.SharpGate.Tests/Sanet.SharpGate.Tests.csproj --filter "FullyQualifiedName~<TestClass>"`
   and `dotnet test Sanet.SharpGate.slnx`.
6. Commit test changes with a Conventional Commit subject starting with `test:`
   when requested by the workflow.
