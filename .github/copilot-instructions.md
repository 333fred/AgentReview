# Copilot instructions

## UI

- Render read-only content (descriptions, comments, transcripts, overviews) as selectable text. Prefer `SelectableTextBlock` or a text surface with native selection. A click must not select or highlight the whole block or row. Do not make read-only text behave like a button; reserve click and hover affordances for controls that actually do something, such as navigation items and fold headings. Cards may group content, but their text must remain selectable and non-interactive.

## Validation

- Before declaring a change or iteration done, all three must pass with no warnings:
  - `dotnet build src/AgentReview.Desktop -c Release`
  - `dotnet test AgentReview.slnx -c Release`
  - `dotnet publish src/AgentReview.Desktop -c Release --use-current-runtime -o <temp dir>`
- The Desktop app ships with NativeAOT, and some trim and AOT problems surface only when ILC compiles the publish, not in `dotnet build`. A failing publish blocks the change even if the error is in code it didn't touch.
- To diagnose a failed CI run, open the run's **Summary** in GitHub Actions and download **`build-logs-<rid>`** for the failing job. It contains the MSBuild binlogs and any `.complog` files created on failure. Artifacts expire after seven days.

## Tests

- A test earns its place by catching a regression someone could plausibly introduce: new behavior, or a bug fixed. It should fail without the change.
- Don't write tests that only restate the implementation, check constants or defaults, or prove something is absent. Removing a feature removes its tests; it doesn't add one showing the feature is gone, since there would have been no such test had it never existed.
- Don't suggest such tests in issues or plans either.

## Issues

- Work from an issue labelled `accepted`; its **Done when** list is the bar for finishing. Issues labelled `needs design` need a decision first, so write up options rather than implementing.
- A pull request closes its issue with `Closes #N`.
- Follow-ups found along the way become new issues, not edits to a checklist file.

## Branches

- Agent-driven contributions must be pushed to a branch named `automation/<name>`. Pushes to any other branch name are rejected.
