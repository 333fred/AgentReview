# Vim support

Editor surfaces use a native modal engine (`src/CopilotWorkspaces.Core/Editing`). It follows Neovim's defaults,
plus the options from the user's configuration: `shiftwidth=4`, `tabstop=4`, `softtabstop=4`, `expandtab`,
`nostartofline`, `wrapscan`, and `Y` as `y$`.

`tests/CopilotWorkspaces.Core.Tests/Editing/VimCases.txt` holds the expected results, recorded from
`nvim --clean`. To add a case, append it to that file and run `dotnet run tools/record-vim.cs` with Neovim on the
path. CI only replays the recorded results.

## Normal mode

- Counts on motions, operators, and most commands; `"x` registers.
- Motions: `h` `l` `j` `k` `+` `-` `_` `0` `^` `$` `|` `w` `W` `b` `B` `e` `E` `ge` `gE` `gg` `G` `g_` `gj` `gk`
  `g0` `g$` `f` `F` `t` `T` `;` `,` `%` `{` `}` `H` `M` `L` `n` `N` `*` `#` `g*` `g#` `'x` `` `x `` `''`
  `[(` `[{` `])` `]}`, Space, Backspace, Enter, and the arrow, Home, and End keys.
- Operators: `d` `c` `y` `>` `<` `g~` `gu` `gU`, doubled for whole lines, with any motion, text object, or search.
- Text objects: `iw` `aw` `iW` `aW` `ip` `ap`, quotes (`"` `'` `` ` ``), and brackets (`(` `)` `b` `[` `]` `{` `}`
  `B` `<` `>`).
- Commands: `x` `X` `D` `C` `s` `S` `Y` `i` `a` `I` `A` `gI` `gi` `o` `O` `p` `P` `gp` `gP` `J` `gJ` `~` `r`
  `u` `Ctrl+R` `.` `v` `V` `gv` `m`, and scrolling with `Ctrl+D` `Ctrl+U` `Ctrl+F` `Ctrl+B` `Ctrl+E` `Ctrl+Y` `zt`
  `zz` `zb`.
- Esc clears the search highlight.

## Insert mode

Typing, Enter with autoindent, Backspace (removing a soft tab of spaces at once), Delete, Tab, `Ctrl+W` (or Ctrl+Backspace), `Ctrl+U`,
`Ctrl+R x`, and the arrow, Home, and End keys. Counts repeat the insert (`3ix`, `2o`).

## Visual mode

`v` and `V` with any motion or text object, `o` to switch ends, and `d` `x` `y` `c` `s` `r` `J` `gJ` `~` `u` `U`
`>` `<` `p` `P`. `.` repeats a Visual change over the same amount of text. Visual block mode isn't supported.

## Pasting with Ctrl+V

Unlike Vim, `Ctrl+V` in code pastes the system clipboard in every mode, rather than starting Visual block mode or
inserting the next key literally. Normal mode puts it before the cursor, as `"+P` does; Insert mode inserts it at the
caret without autoindent; Visual mode replaces the selection, keeping the clipboard and registers as they were; and
the command line and search prompts take its first line. Comment composers keep their own paste.

## Registers

The unnamed register, `0`–`9` (deletes shift through `1`–`9`), `a`–`z` (uppercase appends), `-` for small deletes,
`_`, and `+`/`*` for the system clipboard.

## Search

`/` and `?` translate Vim patterns to .NET regular expressions. Supported: magic and very magic (`\v`) syntax, `\c`
and `\C`, `\<` `\>`, `\(` `\)` `\|`, `\{n,m}`, `\s` `\S` `\d` `\D` `\w` `\W` `\a` `\l` `\u` `\x`, character
classes, and `.` `*` `\+` `\=` `\?` `^` `$`. Searches wrap around the buffer. Patterns match within a line.

## Command line

`:` opens the command line, and so does `;` in Normal mode, as in the user's configuration (`,` and `;` still repeat
`f`/`t` in other modes). A count gives a range (`3:` is `.,.+2`), and Visual mode gives `'<,'>`. Up and Down recall
earlier commands that start with what's typed; Ctrl+U and Ctrl+W (or Ctrl+Backspace) delete; Esc cancels.

- Ranges: line numbers, `.`, `$`, `%`, marks (`'a`, `'<`, `'>`), `/pattern/` and `?pattern?`, `+n`/`-n` offsets, and
  `,` or `;` between two addresses. A range alone goes to its last line.
- `:s/pattern/replacement/flags [count]` with any punctuation delimiter, the `g`, `i`, `I`, `e`, and `n` flags, and an
  empty pattern for the last search. Replacements take `&`, `\0`–`\9`, `~`, `\r` (and `\n`) for a line break, `\t`,
  and `\u` `\l` `\U` `\L` `\E`. `:s` and `&` repeat the last substitute.
- `:g/pattern/command` and `:v` (or `:g!`) run `:s`, `:d`, `:j`, `:normal`, or another command on each matching line, as one undo step. Lines an earlier run deleted are skipped.
- `:d [x] [count]`, `:y [x] [count]`, `:j[!] [count]`, `:normal keys` (one undo step), `:noh`, `:u`, and `:red`.
- `:set` with `ignorecase`, `smartcase`, `wrapscan`, `expandtab` (each with `no`, `inv`, `!`, and `?`), and
  `shiftwidth` and `tabstop` (`=n`, `?`).
- `:w`, `:q`, `:wq`, and `:x` belong to the surface and take no range. A comment composer sends on `:w` and closes on `:q`, which needs
  `!` when the draft has text. Read-only documents report that they can't be written.

## Read-only documents

Diffs, code, and transcripts are one read-only buffer: a line per code or diff row, a line per line of prose, and a
folded block's title. A split diff reads one side at a time; `Ctrl+W h` and `Ctrl+W l` switch sides, and clicking a
side switches to it; at the side that's already reading, they focus the pane beside the document instead. Yanks and `Ctrl+C` copy to the system clipboard, as with `clipboard=unnamedplus`. Editing keys
report that the text is read-only. Space, `za`, and Enter keep their fold and draft meanings.

`,n` opens the file under the cursor in Neovim, in a new terminal tab at the cursor's line. It works for files from a
local checkout: a checkout file, or a pull request's file when the repository is checked out, preferring the PR's
worktree.

`,o` toggles the Output pane, below the document until moved. Git, the GitHub CLI, Tree-sitter, and each language
server write to their own channel, picked from the pane's header. The pane is a read-only document that follows new
output while the cursor is on its last line.

## Windows

The workspace's panes (items, files, the document, chat, issue, and output) tile in splits and stack as tabs, and each
workspace keeps its own arrangement. Drag a tab onto another group to join it, onto a group's edge to split it, or onto
the window's edge to dock it across the window; right-click a tab to split it, dock it, move its group's tabs to the
bottom, maximize it, or close it.

Editors open checkout files beside the document. Each has its own cursor, Vim state, and IDE services, and edits to a
file show in every view of it. `:vs` and `:sp` open the current file (or a path relative to the checkout) to the right
or below, `:q` closes an editor, and `Ctrl+Enter` or `Ctrl+Shift+Enter` in go-to-anything opens a file to the right
or below.

| Keys | Action |
| --- | --- |
| Ctrl+W `h` `j` `k` `l`, `Alt+H` `Alt+J` `Alt+K` `Alt+L` | Focus the pane to the left, below, above, or right |
| Ctrl+W `w` `W` | Focus the next or previous pane |
| Ctrl+W `H` `J` `K` `L` | Move the pane to the window's left, bottom, top, or right edge |
| Ctrl+W `s` `v` | Open the file in an editor below or to the right; in other panes, split the pane out of its tabs |
| Ctrl+W `c` `q` | Close the pane (the document stays) |
| Ctrl+W `o` | Maximize the pane's group, or restore it |
| Ctrl+W `=`, Ctrl+W `<` `>` `+` `-` | Even out sizes; narrow, widen, heighten, or shorten (with counts) |
| Ctrl+PageUp, Ctrl+PageDown | Previous or next tab |
| `,wo`, `,wr`, `,wt` | Reopen a closed pane, reset the layout, move the tabs to the other edge |
| `Ctrl+H`, `Ctrl+L`, `Ctrl+B` | Focus the item list or the document; toggle the item list |

The `\r` group follows a Neovim review workflow: `\rp` shows every change in the pull request, `\rP` the iterations
since your last review, and `\rl` the checkout's uncommitted changes; `\rc` focuses the iteration bar.
`\rs` starts a pending review and `\ru` submits it: choose Comment, Approve, or Request changes, and all but Approve ask
for a summary. `\ra` approves, submitting the pending review when there is one. `\rd` discards the pending review after
you confirm. `\rm` marks the file viewed, and `\rt` makes the review's files read-only. In the file list, `\j` and
`\k` focus the diff.

The `\c` group works on review comments, which show inline under their lines with a mark in the gutter. `\ca` comments
on the cursor line or selection and `\cf` on the whole file. `\co` expands the cursor line's threads and moves focus
into them, `\ct` minimizes every thread in the file or expands them all, and `\cj`/`\ck` move to the next or previous
line with comments. `\cr` resolves the cursor line's thread and `\cR` reopens it. Minimized threads leave only their
gutter mark, which a click expands; resolved threads start minimized.

Partly typed key sequences wait, with hints for the keys that can follow, until they complete or can't, or until
`Esc` cancels them, as with Vim's `notimeout`.

## Editing files

Files opened from a local checkout with the go-to-anything palette are editable, and so is the right side of a pull
request diff that compares the base with the checkout on disk at its newest iteration: **All** or **Uncommitted**, or
the last commit when nothing is uncommitted. A file shown in several places shares one buffer. As in Vim's diff mode,
reading the right or inline side moves over the file's lines and skips rows that only show the base; the left side
and older iterations stay read-only. The diff pairs changed lines again once typing pauses, at least every couple of
seconds, and before saving; new comments wait for that. `:w` saves, `:wa` saves every changed file, and `:e!`
discards changes and reloads. A changed file shows
`[+]` after its name and keeps its changes when you open something else. Saving refuses to overwrite a file that
changed on disk since it was opened (`:w!` overwrites it), and keeps the file's encoding, byte order mark, line
endings, and final line break; a file mixing line endings is saved with its most common one. Files that aren't valid
UTF-8 or UTF-16/32 with a byte order mark open read-only. `:wq` and `:x` save; there's no window to close.

## Comment composers

Composers open in Insert mode. Ctrl+Enter, Ctrl+S, or `:w` submits, Ctrl+G inserts a suggested change, and Esc in
Normal mode or `:q!` cancels the composer (or returns to the diff when it has nothing to cancel).

## Code intelligence

In code, from a checkout's file or a pull request diff, Normal mode has:

| Keys | Action |
|---|---|
| `K` | Hover information; `Esc` closes it |
| `gd` or F12, `gD`, `gy` | Go to definition, declaration, type definition |
| `gi` or Ctrl+F12, `gr` or Shift+F12 | Implementations, references |
| `gO` or `,m` | Symbols in the file |
| `,r` or F2 | Rename |
| Ctrl+. | Code actions, for the selection in Visual mode |
| `]d` `[d`, Ctrl+W `d`, `,d` | Next and previous diagnostic, the line's diagnostics, every error and warning |
| `,h` or Ctrl+O, `,l` or Ctrl+I | Back and forward through jumps |
| `,ci` `,co`, `,ct` `,cT` | Incoming and outgoing calls, supertypes and subtypes |
| `,cc` | Run the line's code lens, such as its references |
| `,cf` or Shift+Alt+F, `gq{motion}` | Format the file, format lines (Visual `gq` formats the selection) |
| `,ch` | Show or hide inlay hints |

In Insert mode, Ctrl+Space completes (Tab or Enter accepts, Up/Down or Ctrl+N/Ctrl+P move, Ctrl+E or Esc dismisses),
Ctrl+S shows the signature of the call, which typing `(` or `,` also shows, and Ctrl+. lists code actions. Accepting a
snippet selects its first placeholder: typing replaces it, and Tab and Shift+Tab move between placeholders. Servers that
format as you type do so after characters such as `;` and `}`. In files opened from a checkout, code lenses show at
the end of their lines and inlay hints between the characters. A single
result jumps straight there; several open in the palette. Resting the cursor on a name marks its other uses on screen,
and the headers of the type, member, and blocks the view is inside stay pinned at its top.

Files in a trusted checkout use its language server; asking for a feature in an untrusted one offers to trust it. C#
files on GitHub only, such as a pull request without a checkout, use Roslyn without a project, which knows the names
declared in the file. Everything else works from syntax: same-name highlights, symbols, pinned headers, and
definitions in the same file.

## Go to anything

`,,` opens the palette over every source; `,f` (files), `,m` (symbols in the shown file), `,s` (workspace symbols),
`,b` (tabs), `\po` (pull requests), and `\io` (issues) open it on one. Alt plus the source's letter (`b` `f` `p` `i`
`m` `s`) adds or removes a source while it's open. Space-separated terms must all match, in order within each term,
and a term with uppercase letters matches case. Ctrl+N/Ctrl+P (or Ctrl+J/Ctrl+K and the arrow keys) move,
Ctrl+D/Ctrl+U scroll the preview, Enter opens, and Esc closes.

Files come from `git ls-files` in each local checkout of the workspace, or from the shown pull request when it has no
checkout. Symbols come from the `tree-sitter` CLI with the C# grammar. Checkout files open read-only; a file or symbol
from the shown pull request opens in its diff, or at the pull request head when the line isn't in the diff.
