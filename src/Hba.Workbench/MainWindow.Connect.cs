using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Hba.Core;

namespace Hba.Workbench;

public partial class MainWindow
{
    // --- Claude Code integration -----------------------------------------------------

    // Builds the integration controller (minting a token on first use) and restores the persisted
    // mode, so leaving it on "Observe" brings the local MCP server back up on the next launch.
    private void InitIntegration()
    {
        if (string.IsNullOrEmpty(_settings.IntegrationToken))
        {
            _settings.IntegrationToken = System.Convert
                .ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            _settings.Save();
        }

        _integration = new IntegrationController(this, _settings.IntegrationPort, _settings.IntegrationToken);
        _integration.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateIntegrationUi);
        _integration.Log += line =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText.Text = $"Claude: {line}");

        // Restore the persisted mode so leaving integration on (Observe or Full) brings the server
        // back up on the next launch.
        IntegrationMode restore = ParseMode(_settings.IntegrationMode);
        if (restore != IntegrationMode.Off)
        {
            string? err = _integration.SetMode(restore);
            if (err is not null)
            {
                StatusText.Text = $"Claude integration failed to start: {err}";
            }
        }
        UpdateIntegrationUi();
    }

    private static IntegrationMode ParseMode(string? s) =>
        string.Equals(s, "Observe", System.StringComparison.OrdinalIgnoreCase) ? IntegrationMode.Observe
        : string.Equals(s, "Full", System.StringComparison.OrdinalIgnoreCase) ? IntegrationMode.Full
        : IntegrationMode.Off;

    private void OnIntegrationOff(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Off);

    private void OnIntegrationObserve(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Observe);

    private void OnIntegrationFull(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Full);

    private void ApplyIntegrationMode(IntegrationMode mode)
    {
        if (_integration is null)
        {
            return;
        }
        string? err = _integration.SetMode(mode);
        _settings.IntegrationMode = mode.ToString();
        _settings.Save();
        if (err is not null)
        {
            StatusText.Text = $"Claude integration failed: {err}";
        }
        else if (mode != IntegrationMode.Off)
        {
            StatusText.Text = $"Claude integration on ({mode}). Tools > Copy connect command to hook up Claude Code.";
        }
        UpdateIntegrationUi();
    }

    private async void OnCopyConnectCommand(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_integration is null)
        {
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(_integration.ConnectCommand);
        }
        StatusText.Text = _integration.IsRunning
            ? "Connect command copied to clipboard."
            : "Turn on Observe mode first, then copy the connect command.";
    }

    private void UpdateIntegrationUi()
    {
        var mode = _integration is { IsRunning: true } ? _integration.Mode : IntegrationMode.Off;
        bool on = mode != IntegrationMode.Off;
        if (IntegrationStatus is not null)
        {
            IntegrationStatus.Text = on ? $"● Claude: {mode}  :{_integration!.Port}" : "";
            IntegrationStatus.IsVisible = on;
        }
        MarkModeItem(IntegrationOffItem, "Off", mode == IntegrationMode.Off);
        MarkModeItem(IntegrationObserveItem, "Observe (read-only)", mode == IntegrationMode.Observe);
        MarkModeItem(IntegrationFullItem, "Full (read/write)", mode == IntegrationMode.Full);
    }

    private static void MarkModeItem(MenuItem? item, string label, bool active)
    {
        if (item is not null)
        {
            item.Header = active ? "✓ " + label : label;
        }
    }

    // Called by App when the app is launched with --mcp: turns on Observe for this run without
    // flipping the persisted toggle (a CLI enable is a one-off, e.g. `exe --mcp foo.hba`).
    public void EnableIntegrationFromCli()
    {
        if (_integration is null)
        {
            return;
        }
        // If a persisted mode already brought the server up (Observe or Full), leave it - --mcp only
        // turns integration ON when it is off; it must never downgrade Full to Observe.
        if (_integration.IsRunning)
        {
            UpdateIntegrationUi();
            return;
        }
        string? err = _integration.SetMode(IntegrationMode.Observe);
        StatusText.Text = err is null
            ? "Claude integration on (Observe) via --mcp."
            : $"Claude integration failed to start: {err}";
        UpdateIntegrationUi();
    }

    private async void OnCopyServerUrl(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard($"http://127.0.0.1:{_integration?.Port ?? _settings.IntegrationPort}/mcp", "Server URL copied.");

    private async void OnCopyToken(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard(_integration?.Token ?? _settings.IntegrationToken, "Bearer token copied.");

    private async void OnCopyMcpJson(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard(_integration?.McpJsonConfig ?? "",
            "Copied .mcp.json config - paste into your project's .mcp.json for auto-connect.");

    private async System.Threading.Tasks.Task CopyToClipboard(string text, string status)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
        StatusText.Text = status;
    }

    // Handles a forwarded launch from a secondary instance: opens the files in this window, brings it
    // to the front, ensures the MCP server is on when --mcp was passed, and returns the live
    // connection details so the launching agent can attach to THIS instance. Runs on the pipe
    // server's thread, which waits for the opens (they run on the UI thread and the pool) to finish.
    private ForwardResponse HandleForward(ForwardRequest req)
    {
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var opened = new System.Collections.Generic.List<string>();
            foreach (var f in req.Files)
            {
                if ((await LoadArchiveAsync(f)).Ok)
                {
                    opened.Add(f);
                }
                else if (_openFailure != OpenFailure.Other)
                {
                    // Not asked from inside this synchronous reply: the prompt follows it.
                    string file = f;
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () => await OpenWithKeyPromptAsync(file));
                }
            }
            if (opened.Count > 0)
            {
                UpdateStatus();
            }
            BringToFront();
            if (req.EnableMcp && _integration is { IsRunning: false })
            {
                EnableIntegrationFromCli();
            }
            bool on = _integration is { IsRunning: true };
            return new ForwardResponse(
                true,
                opened.ToArray(),
                on,
                on ? $"http://127.0.0.1:{_integration!.Port}/mcp" : null,
                on ? _integration!.Token : null,
                on ? _integration!.ConnectCommand : null,
                on ? _integration!.McpJsonConfig : null,
                on
                    ? "MCP server is enabled on the existing instance."
                    : "MCP server is OFF on the existing instance - enable it via Tools > Claude Code Integration, or relaunch with --mcp.");
        }).GetAwaiter().GetResult();
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Topmost = false, Avalonia.Threading.DispatcherPriority.Background);
    }
}
