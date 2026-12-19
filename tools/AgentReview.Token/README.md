# AgentReview App token helper

Publish only from reviewed `main`. Install outside the checkout; do not use
`dotnet run` or run a checkout build. Callers invoke the installed copy by its
absolute path rather than through `PATH`.

From the repository root in PowerShell:

```powershell
dotnet publish .\tools\AgentReview.Token -c Release -o "$env:LOCALAPPDATA\AgentReviewPublisher\bin"
```

The published `agentreview-token.exe` requires the .NET runtime specified by
the repository.

Create `config.json` next to the installed executable, in
`%LOCALAPPDATA%\AgentReviewPublisher\bin\config.json`. Publishing again does
not remove it.

```json
{
  "clientId": "YOUR_GITHUB_APP_CLIENT_ID",
  "privateKeyPath": "C:\\path\\outside\\the\\checkout\\agentreview-app.pem",
  "owner": "333fred",
  "repo": "AgentReview"
}
```

Keep both the configuration and PEM outside all working trees and restrict
access to your Windows account. The App must be installed on the configured
repository with the requested permissions. GitHub rulesets, not this helper,
enforce branch restrictions.

## Usage

Run `gh` as the App:

```powershell
& "$env:LOCALAPPDATA\AgentReviewPublisher\bin\agentreview-token.exe" gh pr list
```

This sets `GH_TOKEN` and `GH_REPO` for the `gh` process only and returns its
exit code. If no token is issued, `gh` is not started. Prefer this to
`$env:GH_TOKEN = agentreview-token.exe`: if the helper fails, that assignment
clears `GH_TOKEN` and `gh` falls back to your personal login.

As a Git credential helper, use
`C:/Users/<you>/AppData/Local/AgentReviewPublisher/bin/agentreview-token.exe git-credential`.
The helper does not configure Git.

With no arguments, the helper prints only the token.
