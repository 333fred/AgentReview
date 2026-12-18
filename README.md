# Agent Review

A keyboard-first desktop app for reviewing GitHub pull requests and working with GitHub Copilot CLI sessions. It puts pull requests, issues, and Copilot chats for your repositories in one workspace. Diffs, navigation, and editing follow Neovim conventions.

This is a personal tool built around my own workflow, not a general-purpose product. Its design choices, from key bindings to review flow, reflect how I work, and I'm not trying to make it suit everyone. See the [project goals](ROADMAP.md#project-goals).

Agent Review is an independent project. It is not affiliated with or endorsed by GitHub or Microsoft.

## Getting started

Requires the .NET 11 SDK, Git, and an authenticated GitHub CLI (`gh auth login`). Run it with:

```
dotnet run --project src/CopilotWorkspaces.Desktop
```

In the GitHub Copilot app, review and accept the repository configuration, then select **Run**. For a Native AOT build, run `dotnet publish src/CopilotWorkspaces.Desktop -c Release -r <runtime-id>` on the target OS with its native build toolchain installed.

## Documentation

- [Features](docs/features.md): workspaces, pull request review, and comments
- [Vim keys](docs/vim.md)
- [Roadmap](ROADMAP.md)

## Contributing

Issues and pull requests are welcome, but they are judged against how I want the tool to work.

- **Bug fixes** are welcome any time.
- **Features and larger changes** need an issue labelled `accepted` first. Open an issue describing what you want before writing code.
- **Changes that reverse a design decision**, such as different key bindings, a different layout, or support for a workflow I don't use, will usually be declined. If the app doesn't work the way you'd like, fork it. That's what the license is for.

## License

[GPL-3.0-or-later](LICENSE). Third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
