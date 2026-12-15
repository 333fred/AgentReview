# Roadmap

This is a living checklist. Add future slices here as they take shape, and mark items complete as they land.

## Pull request review

Use CodeFlow as a workflow reference, not a visual template. GitHub's PR overview can inform the overview page; the review itself should center on browsing files and comparing iterations. Preserve support for both local checkouts and remote-only PRs.

### File browser and overview

- [ ] Put a file browser on the left, with a search box at the top and a toggle between all repository files and files changed in the selected iterations. Have the search narrow either view.
- [ ] Make the PR overview the root of the browser. Show the PR description, discussion not attached to files, statuses and checks, approvals, and labels.

### Iterations and file views

- [ ] Show numbered iterations across the top. Support selecting a single iteration or an arbitrary set, including nonadjacent iterations, and use that selection to drive the diff and changed-file list.
- [ ] Show the whole file by default, with a toggle to show only changed lines.

### Review comments

- [ ] Allow comments anywhere in a file, including unchanged lines, using GitHub-native review comments. Verify how GitHub stores anchors outside diff hunks before choosing how to submit them.
- [ ] Add review thread states beyond GitHub's resolved/unresolved distinction. Proposed mapping: 👀 for pending, 👍 for addressed, and GitHub's native thread resolution for resolved.

### Later

- [ ] Natively read and write the thread metadata CodeFlow puts into GitHub PRs.
