// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.CommandLine;
using CopilotProxy.Hosting;
using CopilotProxy.Services;
using CopilotProxy.Services.BackgroundService;

namespace CopilotProxy.Cli;

internal static class ProxyServiceCommand
{
    public static Command Create(ProxyCommandLineOptions options)
    {
        var service = new Command(
            "service",
            "Install and control Copilot Proxy as a per-user background service.");
        service.Subcommands.Add(CreateInstall(options));
        service.Subcommands.Add(CreateSimpleCommand("uninstall", "Remove the installed background service.",
            (manager, cancellationToken) => manager.UninstallAsync(cancellationToken)));
        service.Subcommands.Add(CreateSimpleCommand("start", "Start the installed background service.",
            (manager, cancellationToken) => manager.StartAsync(cancellationToken)));
        service.Subcommands.Add(CreateSimpleCommand("stop", "Stop the installed background service.",
            (manager, cancellationToken) => manager.StopAsync(cancellationToken)));
        service.Subcommands.Add(CreateSimpleCommand("restart", "Restart the installed background service.",
            (manager, cancellationToken) => manager.RestartAsync(cancellationToken)));
        service.Subcommands.Add(CreateStatus());
        service.Subcommands.Add(CreateRun());
        service.Subcommands.Add(CreateReauthenticate());
        return service;
    }

    private static Command CreateInstall(ProxyCommandLineOptions options)
    {
        var preserveConfig = new Option<bool>("--preserve-service-config")
        {
            Hidden = true
        };
        var command = new Command(
            "install",
            "Install and start the proxy for the current user using the active OS service manager.");
        command.Add(preserveConfig);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var manager = new ProxyServiceManager();
            var requested = options.Bind(parseResult);
            var installOptions = await ProxyServiceManager.ResolveInstallOptionsAsync(
                requested,
                parseResult.GetValue(preserveConfig),
                parseResult.GetResult(options.AutoRoutingConfig) != null,
                parseResult.GetValue(options.Https),
                cancellationToken);
            await manager.InstallAsync(installOptions, cancellationToken);
            Console.WriteLine($"Installed Copilot Proxy as a per-user background service.");
            Console.WriteLine(await manager.GetStatusAsync(cancellationToken));
        });
        return command;
    }

    private static Command CreateSimpleCommand(
        string name,
        string description,
        Func<ProxyServiceManager, CancellationToken, Task> action)
    {
        var command = new Command(name, description);
        command.SetAction(async (_, cancellationToken) =>
        {
            await action(new ProxyServiceManager(), cancellationToken);
            Console.WriteLine($"Copilot Proxy service {name} completed.");
        });
        return command;
    }

    private static Command CreateStatus()
    {
        var command = new Command("status", "Show operating-system status for the installed service.");
        command.SetAction(async (_, cancellationToken) =>
        {
            Console.WriteLine(await new ProxyServiceManager().GetStatusAsync(cancellationToken));
        });
        return command;
    }

    private static Command CreateRun()
    {
        var command = new Command(
            "run",
            "Run the server from protected service configuration. Used by installed OS service definitions.");
        var config = CreateConfigurationOption();
        command.Add(config);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var options = await ProxyServiceManager.LoadAsync(parseResult.GetValue(config), cancellationToken);
            options.Service.Managed = true;
            if (OperatingSystem.IsWindows())
            {
                WindowsUserServicePlatform.WriteCurrentProcessMarker();
            }

            try
            {
                await ProxyHost.RunAsync(options, cancellationToken);
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    WindowsUserServicePlatform.ClearCurrentProcessMarker();
                }
            }
        });
        return command;
    }

    private static Command CreateReauthenticate()
    {
        var command = new Command(
            "reauth",
            "Open an interactive Copilot login and restart the installed service after success.");
        var config = CreateConfigurationOption();
        command.Add(config);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var options = await ProxyServiceManager.LoadAsync(parseResult.GetValue(config), cancellationToken);
            if (options.GitHubEnterpriseServer.IsConfigured)
            {
                Console.Error.WriteLine(
                    "GitHub Enterprise Server uses COPILOT_PROVIDER_GHES_TOKEN, not interactive Copilot login. " +
                    "Rotate the protected service token and run 'service restart' instead.");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(options.Copilot.GithubToken))
            {
                Console.Error.WriteLine(
                    "Interactive login cannot override the stored --copilot-github-token value. " +
                    "Update that protected service option and run 'service restart' instead.");
                return 1;
            }

            Console.WriteLine("Copilot Proxy needs a GitHub Copilot sign-in refresh.");
            Console.WriteLine("Complete the interactive login below. The service will restart automatically after success.");
            var exitCode = await CopilotCliCommands.LoginAsync(options, [], force: false, cancellationToken);
            if (exitCode != 0)
            {
                return exitCode;
            }

            var manager = new ProxyServiceManager();
            await manager.RestartAsync(cancellationToken);
            Console.WriteLine("Authentication refreshed and Copilot Proxy restarted.");
            return 0;
        });
        return command;
    }

    private static Option<string> CreateConfigurationOption() =>
        new("--config")
        {
            Description = "Protected service options file.",
            HelpName = "FILE",
            DefaultValueFactory = _ => ProxyServicePaths.ConfigurationPath
        };
}
