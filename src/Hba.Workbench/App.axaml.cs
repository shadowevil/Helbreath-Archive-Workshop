using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Hba.Workbench;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;

            var args = desktop.Args ?? Array.Empty<string>();
            if (args.Length > 0)
            {
                // OpenFromArgs ignores non-file args (like --mcp), opening only real .hba paths.
                window.OpenFromArgs(args);
            }
            // `--mcp` launches with the Claude Code MCP server on (Observe), so a one-shot
            // `exe --mcp foo.hba` opens the file and serves it without hand-enabling the toggle.
            if (args.Any(a => string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase)))
            {
                window.EnableIntegrationFromCli();
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
