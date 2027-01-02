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
- [x] Lay the overview out like GitHub's conversation page: a timeline with file comments under their reviews, then the merge box, with reviewers, labels, and linked issues beside it.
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
- [x] Show review threads inline under their lines, with gutter marks; minimized threads leave only the mark, and resolved threads start minimized.
- [ ] Render permalinked file comments back on their lines.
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

### Discovery providers

Discovery destinations are compiled-in, typed providers rather than ordinary persisted workspaces. The app owns navigation, selection, the page frame, lifecycle and refresh ordering, repository identity, handoff, and auth state. Providers own their typed data and provider-specific page behavior.

Notifications and Insertions are pinned built-in destinations, not catalog workspaces. They cannot be renamed, removed, hidden, duplicated, or reordered. Existing workspace and catalog behavior remains unchanged.

GitHub.com PR and issue targets resolve by numeric repository ID and map to existing persisted item kinds only when handed to an ordinary workspace. Discovery-only rows use external links or provider-specific targets and do not add persisted item kinds. Service-specific adapters own credentials and report typed failures without changing permissions automatically.

### Phase 1: catalog persistence

- [x] Model repositories, workspaces, and items in Core, with validation. Import legacy `workspaces.json` workspaces as one repository item each.
- [x] Store the catalog in SQLite through SQLitePCLRaw directly. Use one long-lived connection, WAL, BLOB GUID keys, items clustered by workspace and position, and incremental saves that refuse to overwrite another process's changes. Against Microsoft.Data.Sqlite with whole-catalog saves, NativeAOT measurements (100 repositories, 50 workspaces, 2,000 items) showed:
  - warm loads drop from 5.4 ms to 1.5 ms
  - cold in-process loads drop from 9.5 ms to 7.1 ms
  - typical edits save in 0.6–1.8 ms instead of 55 ms
- [x] Resolve repository identity (GitHub.com owner/name and numeric ID) from a checkout's review remote (`upstream`, else `origin`) when it's added or imported, so remote-only items and local checkouts share one repository record. Conflicting identities are rejected rather than merged. Imported checkouts gain their identity the first time their review loads.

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

### Phase 5: editor interaction

Every surface uses Neovim keybindings: code and diff views, overviews, issues, transcripts, comment composers, and the review browser and sidebars. Local checkouts open files and the working-tree side of diffs as editable, whether or not the checkout matches the PR head. Remote-only, base, and historical content is read-only.

**Decision:** a native modal engine over the app's own rope and layout, not headless Neovim behind editor surfaces. Headless Neovim answered motions and edits within about 1 ms p99 (startup about 58 ms; a 10k-line buffer loads in about 31 ms; 20 MiB per process), so latency isn't the obstacle. The reasons are architectural:

- Most surfaces aren't Neovim buffers, so a native engine is needed regardless. Backing only editable buffers with Neovim would add a second engine at the seam between read-only and editable panes.
- The most-used mappings depend on app state Neovim can't see: display-line `j`/`k`, folds, and diff spacer rows.
- Neovim would add buffer synchronization, UTF-8/UTF-16 conversion, and an undo model separate from app edits, plus an external process.

Independent reviews by three other model families reached the same decision. Neovim stays out of the keystroke path. It records test expectations, and a later non-interactive ex-command service is allowed if Vim regex fidelity proves costly.

Bindings follow the user's Neovim configuration:

- `,` is the leader for editor actions: files, buffers, symbols, diagnostics, explorer, jumps, Copilot, and sessions.
- `\` is the local leader for Git and review, grouped by subject: `\r` reviews, `\c` comments, `\p` pull requests, `\d` diffs, `\h` hunks, `\g` Git, and `\x` merge conflicts.
- Frequent navigation gets dedicated keys, such as `\j`/`\k` for the next and previous change.
- `j`/`k` move by display line, Space toggles folds, `;` opens the command line, and Alt+hjkl moves between panes.
- `gd`/`gr`/`gi` are code navigation, and Ctrl+. shows code actions.
- Comment editors open in Insert mode, send with Ctrl+S, and cancel with Esc.

- [x] Foundations:
  - Normalize `KeyDown` and `TextInput` into Vim key notation so `,`, `;`, and `\` work on any layout. Leave IME composition alone outside Normal mode.
  - Add one command registry with keymaps per mode and context, prefixes that wait for their next key, and which-key-style hints generated from the registry (`,?` lists everything).
  - Add undo transactions to `VersionedDocument` so an Insert session, `.`, a counted operator, and app edits such as inserting a suggestion each undo as one step and restore the cursor. Undo stays linear.
  - Move window keys that collide with Vim (`v`, `c`, `p`, `Shift+J`/`K`) to their `\` groups.
- [x] Engine core over a surface abstraction (positions across blocks, display lines, read-only spans, edits through the rope):
  - Counts, motions, operators, text objects, registers including `+`, `.`, visual modes, `/` search, and folds.
  - Grapheme-aware motions with Vim's keyword rules.
  - A checked-in list of supported behavior, tested against expectations recorded from `nvim --clean` so CI doesn't need Neovim.
- [ ] Read-only surfaces: code and diff views, overview and issue text, transcripts, and the review browser and sidebars. This replaces today's ad hoc keys. Visual selection, yank, and search work across blocks; editing keys on read-only text do nothing and say why.
- [x] Comment composers move to the modal editor before file editing, since they exercise Insert and Normal mode, Ctrl+S, and IME without file I/O.
- [x] Edit checkout files opened from the palette: `:w`, `:wa`, `:e!`, dirty state, unsaved buffers kept across navigation, a prompt before closing with unsaved changes, refusing to overwrite external changes, and preserving encoding, BOM, line endings, and Unix permissions.
- [x] Editable diffs:
  - A workspace has one or more checkouts. Any editor view whose text is the real source in one of the workspace's worktrees is editable, and edits write that working-tree file. A file open in several views shares one buffer.
  - Diffs compare the base with the working tree. The iteration bar gains an "Uncommitted changes" iteration for local changes that aren't committed; the same bar will later show agent edit turns.
  - The right side is editable only on the latest iteration: "Uncommitted changes" when there are any, otherwise the last commit. Older selections stay read-only.
  - The left side, removed rows in inline view, and deleted, binary, and submodule changes stay read-only. Renamed files edit the new path. Editing near a changed-only fold leaves it folded.
  - Rows and change markers are recomputed after an idle pause, at least every couple of seconds while typing, and on save. Until then, edited lines are marked as modified locally.
  - Map local lines to PR-head lines for comments. Lines that exist only locally can't take new comments, and say why. Existing threads and drafts follow the edits on screen, keep their head-line anchors when sent, and are marked stale when their line changed locally. Never make text read-only because of an anchor; only block new comments on stale lines.
  - Done: base → working-tree diffs with untracked files, the "Uncommitted changes" iteration, head-line mapping for comments, suggestions, and threads, and editing the right side through the file's shared buffer. All Files, previews, symbols, and Roslyn read the working tree. "All" counts as the latest iteration.
  - Known gaps: renaming a file the pull request already renamed loses the head path for its threads and comments. An edit inside a changed-only fold shows the caret on the fold row.
  - Trusted checkouts get persistent, daemon-backed Roslyn sessions. The editor syncs versioned buffers for semantic highlighting; IDE features build on them; see IDE services below.
- [x] Review navigation: opening a file focuses its first change, the cursor keeps five lines of context above and below while scrolling, and the diff's scrollbar is an overview ruler that marks added, removed, and modified rows and jumps to wherever it's pressed.
- [x] Go-to-anything palette, centered over the window, which the `,` leader's pickers open:
  - Sources: files in the current workspace, issues, pull requests, and symbols. Filters scope a search to one source or a sensible combination, for example `,,` across everything, `,f` for files, and other `,` keys for the other sources.
  - Fuzzy matching that filters live as you type and stays fast on large workspaces. Typing never waits on the network or the file system; results stream in as sources finish.
  - Results on the left and a preview of the selected one on the right, like Snacks pickers: file contents at the matching line, rendered issues and pull requests, and the code around a symbol.
  - Follow-ups: symbols for languages beyond C#, syntax colors in code previews, recent files first in `,,`, and editable files once local editing lands.
- [x] Command line: `;`/`:` with `:w`, `:q`, `:noh`, `:s`, `:g`, and a few `:set` options. Document the supported regex subset.
- [x] Open the current file and line in Neovim as an escape hatch for edits the engine doesn't support yet.
- [ ] Performance gate for every step: p99 time from keystroke to rendered frame under 4 ms on a 10k-line file and a 50k-line diff, with no steady-state allocation per motion, measured under NativeAOT.
  - `tools/measure-editor.cs` measures headlessly. Key handling is under 0.4 ms at p99 for motions, typing, and undo on both documents, but allocates 3–18 KB per key, mostly in key routing. Headless frames take 7–13 ms, dominated by software compositing and the framebuffer copy, so the frame half of the gate still needs measuring in a real window under NativeAOT.
- [ ] Revisit a Neovim-backed adapter for editable buffers only if dogfooding shows recurring editing gaps the engine can't close cheaply. Measure the interactive path first: `nvim_input` through the buffer event, with conversion and rope updates, under UI load.

#### Live checkouts

Checkouts change underneath the app: pull requests get new commits, bases move, and people pull, commit, and switch branches. Views, buffers, and language servers must follow instead of showing a stale mix.

**Decision:** one process-wide file watch service, which language servers share by delegating their watching to the client.

- Roslyn registers globs over `workspace/didChangeWatchedFiles` when the client supports dynamic registration, and then opens no watchers of its own. Its registrations are already consolidated to at most 1,000 directories. Otherwise it falls back to its own `FileSystemWatcher`s, so every session would duplicate the app's watches.
- .NET 11 shares one inotify instance across a process's watchers on Linux (dotnet/runtime#117148). That removes the 128-instance limit within a process, but not between processes, and each recursive watch still costs an inotify watch per directory.
- The service serves a directory from any recursive watch that covers it, and a new recursive watch absorbs the narrower ones beneath it. When the watch that needed a recursive watcher ends, its remaining watches move to narrower watchers, up to eight; past that, one wide watcher is cheaper. A directory that doesn't exist yet is watched from its nearest existing ancestor. Overflows tell consumers to rescan.

- [x] Shared file watch service, with language servers' watched-file registrations served from it. Verified against the Roslyn daemon: its registrations shared the app's watchers, and it saw a file created on disk.
- [x] Find a pull request's checkout by association, not only by an exact head match:
  - Remember the checkout a pull request uses, starting with the one "Checkout in worktree" creates. Otherwise, use a worktree at the head or on the head branch. A fork's branch name isn't matched, since it doesn't identify a local branch.
  - Show the checkout's state: at the head, ahead with local commits, behind, or elsewhere. A checkout ahead of the head stays local and editable; one that's behind or elsewhere falls back to the GitHub patch and says why.
  - Fetch the base when it isn't present locally, instead of falling back to the GitHub patch.
  - Offer "Update checkout", which fetches the head and checks it out in a detached checkout or fast-forwards a branch. It refuses when the checkout moved since loading or has commits the head doesn't.
- [x] Keep a pull request current:
  - Reloading its details reloads its diff and iterations together when the head or base moved, keeping the open file, so threads never sit on another revision's lines.
  - Watch the shown checkout and the checkouts of open buffers, files and Git state, and probe again when the window is activated. When the head moves, uncommitted changes appear or disappear, or a file in the diff or Git's status changes outside the app, reload the diff and iteration bar, which re-checks what's editable. Unedited buffers whose files changed on disk reload; edited ones say so. Files matching their buffer were saved by the app and don't count.
  - Files the pull request doesn't change open as their editable working-tree buffer when the head is the working tree. A checkout ahead of the head labels its working-tree iteration "Local".
- [ ] Follow-ups: a refresh drops the iteration selection; edited buffers on unchanged-file pages don't show `[+]`; overflows can't be forwarded to language servers, which have no rescan notification.

#### IDE services

Three tiers, chosen per file: full LSP features for files in a trusted checkout; Roslyn's miscellaneous-files workspace for C# in GitHub-only diffs; and syntax-only best effort everywhere else. Every tier uses the same keys and UI, and says when a feature isn't available instead of doing nothing.

Keys follow the user's Neovim configuration, with Visual Studio's function keys as well: `K` hover, `gd`/F12 definitions, `gr`/Shift+F12 references, `gi`/Ctrl+F12 implementations, `gD` declaration, `gy` type definition, Ctrl+. code actions, `,r`/F2 rename, `,d` diagnostics, `[d`/`]d` next and previous diagnostic, `,h`/`,l` back and forward through jumps (Ctrl+O/Ctrl+I too), `,m`/`gO` document symbols, `,s` workspace symbols, Ctrl+W d the diagnostics on the line. Neovim 0.11's `gr`-prefixed defaults (`grn`, `gra`, `grr`, `gri`) aren't bound: the user maps `gr` itself, and without a key timeout `gr` would wait for another key. In Insert mode, Ctrl+Space opens completion, Tab or Enter accepts, Up/Down or Ctrl+N/Ctrl+P move, Esc dismisses, and Ctrl+S shows signature help. Single-result navigation jumps straight there; several open in the palette.

- [x] Syntax colors for whole files opened from a checkout: Roslyn syntax for C# and Visual Basic, Tree-sitter for the rest, and LSP semantic tokens over a trusted checkout, refreshed after edits.
- [x] Typed LSP requests in Core, tested on recorded responses: hover, completion and resolve, signature help, definition, declaration, type definition, implementation, references, document highlight, document and workspace symbols, code actions with resolve, nested actions, and commands, rename, and pulled and published diagnostics. Workspace edits, including server-initiated `workspace/applyEdit`, apply to open buffers and loaded files only when every edit is valid; file operations are refused.
- [x] Editor UI on checkout buffers: hover and signature help cards, a completion list with resolved details, diagnostics as underlines with end-of-line text, a float, overview ruler marks, and a picker, and a jump list. Asking for a feature in an untrusted checkout offers to trust it.
- [x] Document highlight: after the cursor rests 300 ms in Normal mode on an identifier, matching references on screen get a subtle background, cleared when the cursor moves.
- [x] Sticky scroll: the signatures of the enclosing type, member, and block statements stay pinned at the top of the view while their bodies scroll, like `treesitter-context`.
- [x] Workspace symbols from the language server in the palette when the workspace has a trusted checkout, merged with Tree-sitter's index.
- [x] Roslyn's miscellaneous-files workspace for GitHub-only C# diffs. The PR head's text opens under a private temp folder the app trusts. Findings: it never reports the workspace ready and returns no semantic tokens, so colors stay syntactic; hover, signature help, completion, document highlight, and same-file definitions, references, and rename work for names declared in the file, and anything from a referenced assembly beyond the framework is unknown. Results outside the file are dropped, its diagnostics aren't shown (unresolved references make most of them noise), and edits aren't applied since the diff isn't editable.
- [x] Syntax-only best effort for other files: same-word highlight, document symbols and sticky scroll from Roslyn's syntax tree for C# and Visual Basic and from indentation elsewhere, and same-file go to definition by name.
- [x] Inlay hints (`,ch`), call and type hierarchies, and document, range (`gq`), and on-type formatting from the language server. Inlay hint settings come from `workspace/configuration`.
- [x] Snippet completions: placeholders, choices, and mirrors, with Tab and Shift+Tab between tabstops. Completion item commands run after insertion, including Roslyn's complex edits for overrides and partial members.
- [ ] Folding ranges, selection ranges, and linked editing from the language server.
- [x] Inlay hints on the editable side of checkout diffs.
- [ ] Visual Basic beyond syntax. The Roslyn language server opens `.vb` files but lacks Visual Basic's feature services (hover fails for want of `QuickInfoService`, and definitions come back empty, checked December 2026), so Visual Basic stays on the syntax tier.

### Phase 6: window composition

Every permanent surface in a workspace is a pane that can be tiled, tabbed, and moved, as Visual Studio arranges tool windows and documents: the item list, changed files, the document (diff, overview, or file), chat, issue, and output. A layout is a tree of row and column splits whose leaves are tab groups, and each group puts its tabs on the top or bottom.

#### Layout model and dock host

- [x] Layout model in Core: splits with size weights, and tab groups with an active pane and tab placement. Operations move a pane into a group, split a group from any side, dock to a window edge, close and reopen panes, and normalize the tree. Tested without UI.
- [x] Save each workspace's layout in SQLite, next to the catalog. A workspace with no layout of its own starts from the last layout arranged, and the first from today's arrangement.
- [x] A dock host that renders the tree with draggable splitters and tab strips, hosting the existing surfaces. A group shows only panes with something to show (the files of a shown pull request, a loaded chat or issue), and collapses when it has none.

#### Moving panes

- [x] Drag a tab onto a group's center to join it, onto its edges to split it, or onto the window's edges to dock there, with a preview of where it lands.
- [x] Tab context menus: split to any side, dock to a window edge, put the group's tabs on the top or bottom, and close.
- [x] Vim window keys: `Ctrl+W h/j/k/l` focus the neighboring pane (after a split diff's other side), `Ctrl+W H/J/K/L` move the pane to the window's far edge, `Ctrl+W s/v` split it out of its group, `Ctrl+W c` close it, `Ctrl+W o` maximize the group, `Ctrl+W =` equalize sizes, and `Ctrl+W < > + -` resize. Ctrl+PageUp and Ctrl+PageDown switch tabs; `Alt+h/j/k/l` keep focusing neighbors.
- [x] Reopen closed panes and reset the layout from the keyboard.

#### Multiple editors

- [x] Editor panes beyond the document: open a checkout file beside the diff, or the same file twice (`Ctrl+W v` on a file), each with its own Vim state, IDE services, and title. Per-view state moves out of the window into an editor controller per surface.
- [x] Open to the side from go-to-anything and results lists (`Ctrl+Enter`, `Ctrl+Shift+Enter`) and with `:vs`/`:sp`.

#### Proposed, not started

- [ ] Several items open at once as document tabs: pull requests, issues, and chats side by side, each with its own state.
- [ ] Float a group in its own OS window, as Visual Studio tears tabs off.

### Phase 7: proposed, not started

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
- Whether layouts belong to each workspace, as now planned, or are shared across workspaces with only open items per workspace, as Visual Studio keeps a global window layout and per-solution documents.
- Whether to use app-managed bare Git repositories with linked worktrees under a standard location. This is separate from build artifact reuse.
