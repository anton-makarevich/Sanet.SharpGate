# Sanet.SharpGate

Diff-scoped .NET analyzer and style gate, packaged as a .NET tool (`sharpgate`).

SharpGate runs `dotnet format analyzers` and `dotnet format style` only on the C# files changed
against a base ref, adds the custom `AG0001` record-equality rule, and rejects newly introduced
suppressions. Rule IDs are derived from the repository's root `.editorconfig`, and all
repository-specific paths live in a small per-repository `config.json`, so every Sanet repository
can consume one pinned tool version instead of maintaining a drifting `AnalyzerGate.cs` copy.

## Installation

Install globally:

```bash
dotnet tool install --global Sanet.SharpGate
```

Or pin it in a repository-local tool manifest:

```bash
dotnet new tool-manifest
dotnet tool install Sanet.SharpGate
dotnet tool restore
dotnet sharpgate
```

The package targets `net11.0` and the command name is `sharpgate`.

## CLI usage

```text
sharpgate [--config <path>] [files...]
```

- With no file arguments, the gate diffs against a base ref and analyzes changed C# files
  (including committed, uncommitted, and untracked files).
- With explicit files, only those files are analyzed. Explicit-file mode never checks for unused
  exclusions because it only sees a slice of the diff.
- `--config <path>` overrides the default configuration file at
  `tools/analyzer-gate/config.json` (relative to the repository root). An explicit relative path is
  resolved against the current working directory.

### Environment variables

| Variable | Description |
|----------|-------------|
| `ANALYZER_BASE` | Git ref to diff against. Defaults to `origin/main`. If an explicitly set base does not exist, the gate fails; if the default `origin/main` is missing, it falls back to `main`. |
| `ANALYZER_GATE_KEEP_REPORT` | Set to `1` to keep the temporary report directory instead of deleting it. |

### Exit codes

- `0` — no findings outside the allowlist, no new suppressions, no unused exclusions, and any
  code-metrics validation passed.
- Non-zero — analyzer/style findings, `AG0001` findings, newly added suppressions, unused
  exclusions, a missing/malformed config or `.editorconfig`, or another tool failure.

## Repository configuration

Create `tools/analyzer-gate/config.json` in the consuming repository:

```json
{
  "analyzedProjectPrefixes": [
    "src/MyProject/"
  ],
  "styleOnlyProjectPrefixes": [
    "src/MyProject.Desktop/",
    "tests/MyProject.Test/"
  ],
  "platformHeadPrefixes": [
    "src/MyProject.Android/",
    "src/MyProject.Browser/",
    "src/MyProject.iOS/"
  ],
  "codeMetricsConfigPath": "CodeMetricsConfig.txt",
  "codeMetricsConfigValidationProject": "src/MyProject/MyProject.csproj",
  "exclusionsFile": "tools/analyzer-gate/exclusions.txt"
}
```

| Property | Description |
|----------|-------------|
| `analyzedProjectPrefixes` | Required, non-empty list of path prefixes whose projects get both the analyzer and style passes. |
| `styleOnlyProjectPrefixes` | Path prefixes whose projects get only the style/IDE pass. May be empty. |
| `platformHeadPrefixes` | Path prefixes skipped with a platform-head message (for example mobile/browser heads validated by separate platform build stages). May be empty. |
| `codeMetricsConfigPath` | Repository-relative path to the code-metrics configuration file. A change to this file triggers `dotnet build <validationProject> -warnaserror:CA1509`. |
| `codeMetricsConfigValidationProject` | Repository-relative project path used for the CA1509 validation build. It must exist when validation is needed. |
| `exclusionsFile` | Repository-relative path to the allowlist file. It is optional on disk; a missing file means no exclusions. |

Prefixes are normalized to forward slashes with a trailing `/`. All values are repository-relative.
The tool contains no fallback project prefixes or repository-specific constants. Configuration is
validated before analysis: missing files, malformed JSON, missing required properties, empty
`analyzedProjectPrefixes`, and a missing validation project when validation is required all fail
with a clear error.

## Maintainer decisions

- **Single-target projects only.** SharpGate supports projects with a single `TargetFramework`.
  Multi-target projects (`TargetFrameworks`) are rejected with a clear evaluation error. This tool
  is for internal Sanet projects, which always target the latest .NET runtime, so per-target
  evaluation, baseline matching, and merged findings are intentionally out of scope.

## `.editorconfig` rule derivation

SharpGate reads the repository root `.editorconfig` and derives the gated rule set automatically:

- Every section applicable to C# files (`*.cs`, path-scoped patterns such as
  `[src/MyProject/**/*.cs]`, and brace lists such as `[*.{cs,vb}]`) is considered.
- Entries matching `dotnet_diagnostic.<ID>.severity = warning|error` are collected.
- `none`, `suggestion`, `silent`, and `hidden` severities are ignored.
- `IDE*` rule IDs are classified as style rules; all other IDs (`CA*`, `S*`, etc.) are analyzer
  rules.
- The custom `AG0001` rule is always included independently of `.editorconfig`.

The full derived set is used for suppression scanning on analyzed projects; style-only projects
scan only style/IDE rules plus `AG0001`, so suppressions of analyzer rules that are not enforced
there are not rejected. A missing or unreadable root `.editorconfig` fails the gate clearly.

## Exclusions file

The allowlist at `exclusionsFile` contains one entry per line:

```text
# path:RULE or path:RULE:symbol
src/MyProject/Views/MainView.axaml.cs:CA1501:MainView
src/MyProject/Converters/OldConverter.cs:IDE0005
```

- `path:RULE` excludes every finding of that rule in the file.
- `path:RULE:symbol` excludes only findings whose message quotes `'symbol'`.
- Blank lines and `#` comments are ignored.
- Invalid lines produce a warning and are ignored.

An entry is checked only when its file is part of the analyzed diff. If the file is analyzed and
the entry matches no finding, the gate fails (except in explicit-file mode).

## Suppression scanning

A diff may keep suppressions that already existed on the base ref, but it cannot add new
`#pragma warning disable` / `#pragma warning restore` regions or `[SuppressMessage]` attributes
for gated rules. Suppressions are keyed by rule and declaration identity (not line numbers), and
the scan handles aliases, constants, conditional compilation, attribute usage targets, scopes,
multiline attributes, multiple attributes in one list, and partial records.

Project compile scope, target framework, preprocessor symbols, and global `using` items/aliases come
from real MSBuild evaluation (`dotnet msbuild -getProperty/-getItem`), including SDK-generated
framework symbols, so conditions, property expansion, item ordering,
`Include`/`Exclude`/`Remove`, and imported props/targets match the compiler. The current tree and
the resolved baseline commit are both evaluated; the baseline is checked out once per run into a
temporary directory without applying distribution-archive exclusions. Suppression detection and
argument evaluation use Roslyn syntax/semantic analysis (`Microsoft.CodeAnalysis.CSharp`) instead
of custom C# parsing, and `AG0001` uses the same Roslyn syntax/symbol model. Files excluded from
compilation do not contribute global aliases in either the current or baseline scan.

The CLI restores touched projects with surviving changed files before evaluation and restores each
baseline project inside its temporary checkout, so restored props/targets are visible to every
check; MSBuild evaluation itself does not build. Roslyn references are taken from the host runtime
assemblies rather than a full `ResolveReferences` design-time build. This keeps the tool package
self-contained at the cost of spawning `dotnet msbuild` for each touched project and baseline
snapshot; results are cached for the duration of a run. `dotnet` (with the consuming repository's
SDK) must be on `PATH`, as it already is for `dotnet format`. Baseline evaluation restores and runs
the baseline revision's MSBuild project files under the runner's identity, so treat the selected
base revision as trusted build input or isolate the gate from credentials and unrelated assets.

`AG0001` reports record members (primary constructor parameters, properties, and fields) whose
type is an array or a known collection type with reference-based equality. Records that declare
explicit custom equality are skipped; types resolved by Roslyn that merely share a collection name
are not reported.

## Migrating from an embedded `AnalyzerGate.cs`

1. Remove the embedded `tools/analyzer-gate/AnalyzerGate.cs` from the repository.
2. Create `tools/analyzer-gate/config.json` with that repository's prefixes, code-metrics
   validation project, and exclusions file path (see the example above).
3. Keep `tools/analyzer-gate/exclusions.txt`; review and rename entries if needed. Rule IDs now
   come from `.editorconfig` instead of a hardcoded list.
4. Ensure the root `.editorconfig` lists every rule the gate should enforce with `warning` or
   `error` severity (the gate derives its rule set from it).
5. Install or pin the tool, and update the `mise` task, for example:

   ```toml
   [tasks.analyzer-gate]
   run = "dotnet tool run sharpgate --"
   ```

   Or, after `dotnet tool restore`, run `dotnet sharpgate` (or `sharpgate` if installed globally).
6. Verify the gate reproduces the existing results on a representative diff, including explicit
   file mode (`sharpgate -- src/path/File.cs`) and `ANALYZER_BASE=origin/develop sharpgate`.

## Target architecture

Sanet.SharpGate is a small .NET tool split into focused pieces:

- `src/Sanet.SharpGate/AnalyzerGateConfiguration.cs` loads and validates the
  per-repository `config.json` (prefixes, code-metrics paths, exclusions file).
- `src/Sanet.SharpGate/EditorConfigRuleSet.cs` derives analyzer and style rule
  IDs from every C#-applicable `.editorconfig` section and always adds `AG0001`.
- `src/Sanet.SharpGate/ProjectEvaluation.cs` evaluates MSBuild compile items
  and preprocessor symbols for current and baseline snapshots (single target
  framework only), with cached analysis context and baseline checkout.
- `src/Sanet.SharpGate/RoslynProjectCompilation.cs` builds the Roslyn
  compilation and metadata reference set for evaluated projects.
- `src/Sanet.SharpGate/SuppressionScanner.cs` and
  `src/Sanet.SharpGate/RecordEqualityAnalyzer.cs` implement the Roslyn-based
  suppression and `AG0001` scans; `ConditionalCompilation.cs` tracks
  conditional contexts and works around unknown standalone symbols.
- `src/Sanet.SharpGate/AnalyzerGate.cs` contains the CLI entry point,
  diff/rename/path handling, `dotnet format` orchestration, masking, and
  allowlist handling.
- `tests/Sanet.SharpGate.Tests/` covers MSBuild evaluation, Roslyn parsing,
  configuration validation, suppression scanning, record equality,
  git diff/rename behavior, and CLI smoke flows.
- `.opencode/agents/` and `.opencode/skills/code-review/` hold the trusted
  reviewer/remediation/test-coverage definitions used by the Sanet.Forge
  reusable workflows.

## Development

- `dotnet test Sanet.SharpGate.slnx` — run the test suite.
- `dotnet pack src/Sanet.SharpGate/Sanet.SharpGate.csproj -c Release -o artifacts` — build the
  `.NET tool` package.
- `mise run test`, `mise run pack`, `mise run analyzer-gate` — equivalent tasks.
- Bump `<Version>` in `Directory.Build.props` for every package release; `dotnet nuget push`
  intentionally fails when that version already exists instead of silently skipping a changed
  artifact.

CI builds and tests on Linux and Windows. The `Publish NuGet` workflow packs and pushes
`Sanet.SharpGate` to nuget.org from `main` using NuGet Trusted Publishing (OIDC) via `NuGet/login`;
manual runs on other refs skip publishing. Configure the `NUGET_USER` repository variable and the
trusted publishing policy on nuget.org for this repository and workflow before triggering a
publish.

Reusable repository automation (opencode `/oc`, PR review, fork notice, remediation, and coverage
comments) is invoked as thin wrappers around pinned `anton-makarevich/Sanet.Forge` workflows in
`.github/workflows/`. Repository conventions live in `AGENTS.md` and `tests/AGENTS.md`.
