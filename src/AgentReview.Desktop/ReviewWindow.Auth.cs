using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AgentReview.Core;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private readonly GitHubAuth _auth = new();
    private bool _authExpired;
    private CancellationTokenSource? _authFlow;
    private DeviceLogin? _deviceLogin;

    private async void ShowAuthExpired()
    {
        using var busy = _work.Begin();
        if (_authFlow is not null)
        {
            return;
        }

        var alreadyShown = AuthBar.IsVisible && _authExpired;
        _authExpired = true;
        AuthBar.IsVisible = true;
        if (alreadyShown)
        {
            return;
        }

        SetAuthFlowVisible(false);
        AuthMessage.Text = $"Your GitHub sign-in for {GitHubDotCom.Host} has expired.";
        var login = await Task.Run(() => _auth.GetActiveLoginAsync(CancellationToken.None));
        if (login is not null && _authExpired && _authFlow is null)
        {
            AuthMessage.Text = $"Your GitHub sign-in for {login} on {GitHubDotCom.Host} has expired.";
        }
    }

    private async void StartAuthRefresh(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (!_authExpired || _authFlow is not null)
        {
            return;
        }

        using var flow = new CancellationTokenSource();
        _authFlow = flow;
        _deviceLogin = null;
        SetAuthFlowVisible(true);
        AuthMessage.Text = "Starting GitHub sign-in...";
        try
        {
            await Task.Run(() => _auth.RefreshAsync(
                prompt => Dispatcher.UIThread.Post(() => ShowDevicePrompt(flow, prompt)), flow.Token), flow.Token);
            if (_authFlow == flow)
            {
                AuthBar.IsVisible = false;
                _authExpired = false;
                Status.Text = $"GitHub sign-in for {GitHubDotCom.Host} refreshed.";
                ReloadAfterSignIn();
            }
        }
        catch (OperationCanceledException) when (flow.IsCancellationRequested)
        {
            AuthMessage.Text = $"Sign-in canceled. Your GitHub sign-in for {GitHubDotCom.Host} is still expired.";
        }
        catch (CommandException error)
        {
            if (_authFlow == flow)
            {
                AuthMessage.Text = $"Sign-in didn't complete: {OneLine(error.Message)}";
            }
        }
        finally
        {
            if (_authFlow == flow)
            {
                _authFlow = null;
                SetAuthFlowVisible(false);
            }
        }
    }

    private async void ShowDevicePrompt(CancellationTokenSource flow, DeviceLogin prompt)
    {
        using var busy = _work.Begin();
        if (_authFlow != flow)
        {
            return;
        }

        _deviceLogin = prompt;
        AuthCode.Text = prompt.Code;
        AuthCodePanel.IsVisible = true;
        AuthMessage.Text = "Enter this code on GitHub to refresh your sign-in. Waiting for approval...";
        await OpenDevicePageAsync();
    }

    private async void OpenAuthPage(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        await OpenDevicePageAsync();
    }

    private async Task OpenDevicePageAsync()
    {
        if (_deviceLogin is { } login && !await Launcher.LaunchUriAsync(login.VerificationUri))
        {
            AuthMessage.Text = $"Couldn't open a browser. Go to {login.VerificationUri} and enter the code.";
        }
    }

    private async void CopyAuthCode(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_deviceLogin is { } login && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(login.Code);
        }
    }

    private void CancelAuthRefresh(object? sender, RoutedEventArgs args) => _authFlow?.Cancel();

    /// <summary>Hides the expired-sign-in bar once a request for a GitHub.com repository succeeds again.</summary>
    private void ClearAuthExpired(string repository)
    {
        if (_authFlow is null && _authExpired
            && repository.StartsWith(GitHubDotCom.Host + "/", StringComparison.OrdinalIgnoreCase))
        {
            AuthBar.IsVisible = false;
            _authExpired = false;
        }
    }

    private void SetAuthFlowVisible(bool running)
    {
        AuthRefreshButton.IsVisible = !running;
        AuthCancelButton.IsVisible = running;
        AuthProgress.IsVisible = running;
        if (!running)
        {
            AuthCodePanel.IsVisible = false;
            _deviceLogin = null;
        }
    }

    internal void ReloadAfterSignIn()
    {
        // The new sign-in may be another account, which the pages' next loads find out.
        _discoveryAccount = null;
        AdvanceAccountEpoch();
        if (_activeWorkspace is not { } shown)
        {
            return;
        }

        if (_workspace is null)
        {
            Track(LoadPrimaryAsync(shown));
        }
        else
        {
            Track(RefreshRepositoryItemsAsync());
        }
    }
}
