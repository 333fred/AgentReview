# Roadmap

This is a living checklist. Add future slices here as they take shape, and mark items complete as they land.

## Project goals

Match GitHub's presentation of comments, descriptions, and other content from GitHub. Preserve the same formatting, rich content, and accompanying metadata users see on GitHub, even when that content appears alongside code in our own review interface.

Design code browsing, diffs, and iteration review around our own workflow rather than reproducing GitHub's code review UI.

## Pull request review

Use CodeFlow as a workflow reference, not a visual template. Center the review on browsing files and comparing iterations. Preserve support for both local checkouts and remote-only PRs.

### File browser and overview

- [x] Put a searchable changed-file browser on the left for the current PR diff.
- [x] Make the PR overview the root of the browser. Show the PR description, discussion not attached to files, statuses and checks, approvals, and labels.
- [x] Structure the overview around a compact readiness summary, activity timeline, and reviewer/label/check sidebar.
- [x] Add a toggle between all repository files and files changed in the selected iterations. Have the search narrow either view.
- [x] Show files in an expandable directory tree.
- [x] Mark files as modified, added, deleted, or renamed.

### Iterations and file views

- [x] Show numbered iterations across the top. Support selecting a single iteration or an arbitrary set, including nonadjacent iterations, and use that selection to drive the diff and changed-file list.
- [x] Show the whole file by default, with word-wrapped side-by-side rows and without patch metadata.
- [x] Add a toggle to show only changed lines.
- [x] Add a toggle between side-by-side and inline diffs.
- [x] Add a toggle to show or hide whitespace markers.

### Window layout

- [x] Support resizable windows. Drag the right edge of the workspace sidebar or file browser to resize it.
- [x] Show each workspace issue, pull request, and chat as its own vertical tab.
- [ ] Add a horizontal layout option for workspace item tabs.

### Review comments

- [x] Post, edit, delete, and react to pull request and issue comments; close and reopen issues.
- [x] Comment from the diff, using pending reviews, immediate comments, replies, and thread resolution, and submit, approve, request changes on, or discard reviews from the overview.
- [x] Allow comments anywhere in a file, as far as GitHub's API allows. GitHub's web UI can comment on unchanged lines, but its public APIs can't: `addPullRequestReviewThread` returns no thread (with or without `startLine`, `subjectType: LINE`, or a `pullRequestId`), and REST returns 422 "could not be resolved" (rechecked December 2026; see [community discussion 187218](https://github.com/orgs/community/discussions/187218)). Those lines get a file comment whose body begins with a permalink at the PR head, or names the lines on the removed side.
- [ ] Post real line comments outside diff hunks once GitHub's public API accepts them.
- [ ] Mark lines that have review threads in the diff gutter, and render permalinked file comments back on their lines.
- [ ] Edit and delete submitted review summaries.
- [x] Suggest changes: **± Suggest change** (`Ctrl+G`) inserts a `suggestion` block prefilled with the commented head lines, and suggestions render as GitHub-style replacements.
- [ ] Apply suggested changes. GitHub has no public API for committing suggestions, so this would edit the local worktree.
- [ ] Make the reaction picker testable headlessly; its flyout currently needs a real window.
- [ ] Confirm the remote patch's revision when loading it, since `gh pr diff` is read separately from the PR head it's labeled with.
- [ ] Keep a composer locked when it's rebuilt during its own write, such as after switching files and back.
- [ ] Add review thread states beyond GitHub's resolved/unresolved distinction. Proposed mapping: 👀 for pending, 👍 for addressed, and GitHub's native thread resolution for resolved.

### Later

- [ ] Natively read and write the thread metadata CodeFlow puts into GitHub PRs.
- [ ] Add language-aware rendering for Markdown, JSON, XML (including MSBuild extensions such as `.csproj`, `.props`, and `.targets`), YAML, and INI in file and diff views.

## Workspace restructure

The app knows a set of repositories. A workspace is a named, composable collection of zero or more items: repositories, pull requests, issues, and Copilot sessions. One item can belong to multiple workspaces. Review each phase before starting the next.

### Phase 1: catalog persistence

- [x] Model repositories, workspaces, and items in Core, with validation. Import legacy `workspaces.json` workspaces as one repository item each.
- [x] Store the catalog in SQLite through SQLitePCLRaw directly. Use one long-lived connection, WAL, BLOB GUID keys, items clustered by workspace and position, and incremental saves that refuse to overwrite another process's changes. Against Microsoft.Data.Sqlite with whole-catalog saves, NativeAOT measurements (100 repositories, 50 workspaces, 2,000 items) showed:
  - warm loads drop from 5.4 ms to 1.5 ms
  - cold in-process loads drop from 9.5 ms to 7.1 ms
  - typical edits save in 0.6–1.8 ms instead of 55 ms
- [x] Resolve repository identity (host/owner/name) from a checkout's review remote (`upstream`, else `origin`) when it's added or imported, so remote-only items and local checkouts share one repository record. Conflicting identities are rejected rather than merged. Imported checkouts gain their identity the first time their review loads.

### Phase 2: switch the app to the catalog

- [x] Replace `WorkspaceStore` in `ReviewWindow` with the catalog store. Load it off the UI thread at startup, since loading the native SQLite library dominates the cold load. Keep the rail showing workspaces, and keep the legacy file read-only until the catalog is saved.
- [x] Add a repositories view for adding, locating, and removing repositories independent of workspaces. Removing a repository that items still reference requires confirmation.
- [x] Let a repository hold several checkouts, such as worktrees of one remote. Adding or launching from another checkout of a known remote attaches it to that repository and opens a workspace that has it. Reviews run in the repository's primary checkout, chosen from its menu in Settings, and sessions are listed from every checkout.
- [x] Show saved items, including closed PRs and issues and sessions that ran elsewhere. Keep discovery in the Add items dialog.

### Phase 3: composing workspaces

- [x] Add and remove items from the sidebar and Settings ("Add to workspace"), including creating a new workspace from an item.
- [x] Create blank workspaces from the rail and use an add-items dialog for discovery, starting a chat, and creating an issue or PR worktree. Keep only added items in the sidebar.
- [x] Open issues locally with a GitHub escape hatch. Add GitHub's linked closing issues to the workspace when adding a PR.
- [x] Offer "Add to workspace" from the PR overview and the session view.
- [x] Allow empty workspaces.
- [x] Allow workspaces whose items span several repositories. Pick each item's checkout from its repository record, and fall back to remote-only review when no checkout exists.
- [x] Reorder tabs by dragging or with Shift+J/K, and persist the order.
- [x] Reorder workspaces in the rail by dragging. A press on the rail selects on release, so dragging a workspace doesn't switch to it.
- [x] Show where else an item appears ("also in: …") so shared items stay discoverable.

### Phase 4: item state

- [x] Persist per-pull-request review state in a separate SQLite database keyed by the PR's GitHub identity, with targeted upserts. It records the head of the last visit, so iterations pushed since then are highlighted, and files marked viewed with `v`. A file stays viewed until its whole-PR patch changes, ignoring blob ids and line numbers so merging the base branch doesn't reset it.
- [ ] Persist local review thread states alongside, once threads render (see the comments work above).
- [x] Cache each repository's open PR and issue lists in a disposable SQLite database, and show them at startup while fresh lists load. A checkout is cached by path along with the remote it was listed from, so pull requests open from the cached list. A failed refresh keeps the cached lists and says how old they are.
- [x] Cache pinned items' details (closed PRs and issues) too, so pinned items show at startup while they refresh, and keep their last details when `gh` can't reach them.
- [x] Link sessions to the open PRs whose head branch they ran on (fork PRs require the session's repository to be the fork). Each PR shows its session count, and either side's menu opens the other.
- [ ] Link sessions to issues once session metadata records the issue it works on; the Copilot CLI's `workspace.yaml` doesn't today.

### Phase 5: proposed, not started

These need review before work starts.

- [ ] Add items by reference: paste a PR or issue URL, or `owner/repo#123`, to add it to a workspace. Unknown repositories join the catalog as remote-only.
- [ ] Mark pinned and listed PRs that have iterations since the last visit, from the review state and the listing's head commit, so the sidebar shows what needs another look.
- [ ] Show running sessions distinctly in the sidebar, and keep the list current while the window is open.
- [ ] Refresh lists in the background on a modest cadence while the window is focused, respecting `gh` rate limits. Measure whether conditional requests through `gh api` are worth it.
- [ ] Prune the metadata cache at startup: listings of checkouts and repositories no longer in the catalog, and details of items no longer pinned anywhere.
- [ ] Quick open across a workspace's items (PRs, issues, sessions, files) from the keyboard.
- [ ] Hide merged and closed pinned items on request, without removing them from the workspace.
- [ ] Measure cold start with the catalog and caches under NativeAOT, and set a budget for first paint with cached lists.
- [ ] Decide how workspaces choose among a repository's checkouts.

### Scope decisions

- Sessions can belong to a workspace without a repository.
- Resolve a fork checkout to its upstream repository when configured. Use `origin` only when there is no upstream; don't resolve or register the fork as a second repository by default.
- Cross-machine sync is out of scope for now. Keep workspace and item identities independent of machine-local checkout paths so sync can be added later.
- Defer fast checkout work that depends on repository-specific build or artifact reuse. Builds and their outputs remain the repository's responsibility.

### Open questions

- Whether a workspace should own a default checkout, or always derive it from its first repository item. Repositories now hold several checkouts and review in their primary one; a workspace might instead choose its checkout per repository item.
- Whether to use app-managed bare Git repositories with linked worktrees under a standard location. This is separate from build artifact reuse.
