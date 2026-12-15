# Copilot Workspaces

A keyboard-first desktop workspace for reviewing changes and working with Copilot. Open a pull request to read its description and discussion as selectable Markdown, including embedded HTML tables and disclosures, and browse each changed file as a read-only, word-wrapped split diff of the whole file. Open a Copilot CLI session for its local transcript. User messages appear in right-aligned cards. Drag to select text in the transcript. Expand an activity group, then expand an individual entry for recorded tool output or a thinking summary. Both levels start collapsed and can be toggled by clicking their headings or pressing `Enter` or `za`. Transcripts are snapshots: reopen a session to see new activity.

See the [project goals](ROADMAP.md#project-goals) and [roadmap](ROADMAP.md#pull-request-review).

Requires the .NET 11 SDK, Git, and an authenticated GitHub CLI (`gh auth login`). Run `dotnet run --project src/CopilotWorkspaces.Desktop` and manage saved checkouts in Settings, or pass `-- <checkout-path>` to add and open one. Use `j`/`k` to move, `gg`/`G` to jump to the ends, `Enter` to open a pull request or session, `za` to fold a section, `Ctrl+H`/`Ctrl+L` to move between the sidebar and document, and `Ctrl+B` to toggle the sidebar. In a document, use `Shift+J/K` to select and `Ctrl+C` to copy. The sidebar lists local sessions from the checkout and linked worktrees, and open pull requests and issues from `upstream` (or `origin` if there is no `upstream`). When the GitHub CLI sign-in expires, a bar at the top offers to renew it with `gh auth refresh` in your browser. After renewing, the app ignores `GH_TOKEN`-style variables inherited from its launch environment for the rest of the session.

For a Native AOT build, run `dotnet publish src/CopilotWorkspaces.Desktop -c Release -r <runtime-id>` on the target OS with its native build toolchain installed.

**Editor lab** opens the native composition prototype: workspace source, split diffs against `HEAD`, editable review drafts, and a simulated streaming conversation share one virtualized surface, backed by an immutable rope and custom Avalonia text-input control. Mixed mode shows excerpts; Code and Diff show the full documents. Source is read-only, notes/messages live only in the current window, and neither Neovim nor an agent is connected. Drag to select text (on one side of a split diff), or use `Shift+J/K` to select whole lines. Use `Ctrl+C` to copy, `za` to fold, and `Enter`/`i` to edit a draft (`Esc` to return).

### Pull request review

Use the search box in the review browser to filter changed files by path, or select **Overview** to return to the PR description, compact review-readiness summary, activity timeline, reviewers, labels, and checks reported by GitHub CLI. Overview text is selectable and does not behave like a navigation item.

- Reviews use a commit-to-commit diff when a local worktree is at the exact PR head and the merge base is available. Otherwise they use the GitHub patch. Unchanged lines come from local Git objects when present, otherwise from the GitHub contents API; files that cannot be matched show changed hunks only. The app does not fetch or check out revisions for review.
- For syntax colors, put the `tree-sitter` CLI (0.27 or newer) on `PATH` and configure directories containing trusted grammars with highlight queries. Run `tree-sitter dump-languages` to verify discovery. Tree-sitter sees complete files when they could be loaded, and patch excerpts otherwise.
- For semantic colors on the checked-out C# side, put `roslyn-language-server` on `PATH` and choose **Trust checkout for C# highlighting**. Only enable this for checkouts you trust: Roslyn loads local projects, which can run code. Tokens are applied only to lines matching the committed source. Without Roslyn, the view uses Tree-sitter where available.

Diffs remain readable without either tool. Highlighting runs after the diff opens, and unavailable highlighters are reported in the status bar.
