# Copilot Workspaces

A keyboard-first desktop workspace for reviewing changes and working with Copilot. The first slice opens local Git checkouts, lists open GitHub pull requests from `upstream` (or `origin` if there is no `upstream`), and displays a read-only diff.

Requires the .NET 11 SDK, Git, and an authenticated GitHub CLI (`gh auth login`). Run `dotnet run --project src/CopilotWorkspaces.Desktop` and manage saved checkouts in Settings, or pass `-- <checkout-path>` to add and open one. Use `j`/`k` to move, `gg`/`G` to jump to the ends, `Enter` to open a diff, `za` to fold a sidebar section, `Ctrl+H`/`Ctrl+L` to move between the sidebar and diff, and `Ctrl+B` to toggle the sidebar. The sidebar lists the workspace's Copilot CLI sessions (from its checkout and linked worktrees, running sessions first) and the open pull requests and issues of its upstream repository. When the GitHub CLI sign-in expires, a bar at the top offers to renew it with `gh auth refresh` in your browser. After renewing, the app ignores `GH_TOKEN`-style variables inherited from its launch environment for the rest of the session.

For a Native AOT build, run `dotnet publish src/CopilotWorkspaces.Desktop -c Release -r <runtime-id>` on the target OS with its native build toolchain installed.
