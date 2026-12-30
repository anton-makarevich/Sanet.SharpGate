# AGENTS.md

Guidance for AI coding agents working in Sanet.SharpGate.

## Hard rules

1. Keep the tool repository-independent: no repository-specific project names,
   project prefixes, validation paths, exclusion paths, or fallback project
   lists in tool source. All repository-specific values belong in
   `tools/analyzer-gate/config.json` in the consuming repository.
2. Rule IDs come from the consuming repository's root `.editorconfig`
   (`warning`/`error` severities), with the custom `AG0001` rule always included
   independently. Do not reintroduce hardcoded analyzer/style rule lists as a
   source of truth.
3. Keep the documented CLI contract: `sharpgate [--config <path>] [files...]`,
   `ANALYZER_BASE`, `ANALYZER_GATE_KEEP_REPORT`, explicit-file mode, exit codes,
   and readable failure output.
4. Reusable repository automation (opencode, PR review, fork notice,
   remediation, coverage comments) is called from
   `anton-makarevich/Sanet.Forge` at a pinned immutable commit. Keep only thin
   wrappers with triggers, eligibility/concurrency policy, permissions, and
   repository inputs in `.github/workflows/`.
5. Keep changes focused. Do not commit build outputs, local tool directories,
   or secrets.

## Conventions

- C# / .NET 11, nullable reference types and implicit usings enabled.
- File-scoped namespaces, minimal comments, XML documentation on public
  contracts, and clear error messages that fail the gate rather than failing
  open.
- Normalize repository-relative paths to `/` so behavior matches on Windows and
  Linux; preserve git's rename mapping for baseline comparisons.
- Tests use xUnit and Shouldly in `tests/Sanet.SharpGate.Tests/`. Add
  deterministic coverage for behavior changes, including edge cases and failure
  paths. Tests that create temporary repositories or files must clean them up.
- Analyzer gate self-configuration lives in `tools/analyzer-gate/`; rule
  severities live in root `.editorconfig` and thresholds in
  `CodeMetricsConfig.txt`.
- SharpGate intentionally supports single-target (`TargetFramework`) projects only and rejects
  multi-target (`TargetFrameworks`) projects. This is a maintainer decision: internal projects
  target the latest .NET runtime, so multi-target evaluation is out of scope.

## Commands

| Task | Command |
| --- | --- |
| Run all tests | `dotnet test Sanet.SharpGate.slnx` |
| Run focused test class | `dotnet test tests/Sanet.SharpGate.Tests/Sanet.SharpGate.Tests.csproj --filter "FullyQualifiedName~<TestClass>"` |
| Pack tool | `mise run pack` |
| Analyzer gate | `mise run analyzer-gate -- <files>` |
| Install pinned repo skills | `mise run install-skills` |
