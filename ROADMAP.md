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

- [ ] Show numbered iterations across the top. Support selecting a single iteration or an arbitrary set, including nonadjacent iterations, and use that selection to drive the diff and changed-file list.
- [x] Show the whole file by default, with word-wrapped side-by-side rows and without patch metadata.
- [ ] Add a toggle to show only changed lines.
- [ ] Add a toggle between side-by-side and inline diffs.
- [ ] Add a toggle to show or hide whitespace markers.

### Window layout

- [ ] Support resizable windows.

### Review comments

- [ ] Allow comments anywhere in a file, including unchanged lines, using GitHub-native review comments. Verify how GitHub stores anchors outside diff hunks before choosing how to submit them.
- [ ] Add review thread states beyond GitHub's resolved/unresolved distinction. Proposed mapping: 👀 for pending, 👍 for addressed, and GitHub's native thread resolution for resolved.

### Later

- [ ] Natively read and write the thread metadata CodeFlow puts into GitHub PRs.
