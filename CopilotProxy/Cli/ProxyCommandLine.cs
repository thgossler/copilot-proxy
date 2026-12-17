// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.CommandLine;
using CopilotProxy.Hosting;
using CopilotProxy.Services;

namespace CopilotProxy.Cli;

/// <summary>
/// Owns the root command, subcommands, option parsing, and application cancellation policy.
/// </summary>
internal static class ProxyCommandLine
{
    public static async Task<int> InvokeAsync(string[] args)
    {
        if (args.Contains("--help-advanced", StringComparer.Ordinal))
        {
            var advancedRoot = CreateRootCommand(showAdvanced: true);
            return await advancedRoot.Parse(["--help"], new ParserConfiguration()).InvokeAsync();
        }

        var root = CreateRootCommand();
        var parseResult = root.Parse(args, new ParserConfiguration());
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += HandleCancellation;

        try
        {
            var exitCode = await parseResult.InvokeAsync(
                new InvocationConfiguration { EnableDefaultExceptionHandler = true },
                cancellation.Token);
            return cancellation.IsCancellationRequested ? 0 : exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= HandleCancellation;
        }

        void HandleCancellation(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        }
    }

    public static RootCommand CreateRootCommand(bool showAdvanced = false)
    {
        var options = new ProxyCommandLineOptions();
        var root = new RootCommand("GitHub Copilot proxy with OpenAI- and Anthropic-compatible endpoints");

        foreach (var option in options.All)
        {
            root.Add(option);
        }
        options.ConfigureAdvancedVisibility(showAdvanced);

        root.SetAction(async (parseResult, cancellationToken) =>
        {
            await Hosting.ProxyHost.RunAsync(options.Bind(parseResult), cancellationToken);
        });

        root.Subcommands.Add(CreateListModelsCommand(options));
        root.Subcommands.Add(CreateLoginCommand(options));
        root.Subcommands.Add(ProxyServiceCommand.Create(options));
        root.Subcommands.Add(CreateForcedLoginBrowserCommand());
        return root;
    }

    private static Command CreateForcedLoginBrowserCommand()
    {
        var url = new Argument<string>("url");
        var command = new Command(CopilotLogin.ForcedBrowserCommandName)
        {
            Hidden = true
        };
        command.Arguments.Add(url);
        command.SetAction(parseResult =>
            CopilotLogin.OpenForcedLoginBrowser(parseResult.GetRequiredValue(url)));
        return command;
    }

    private static Command CreateListModelsCommand(ProxyCommandLineOptions options)
    {
        var command = new Command(
            "list-models",
            "List models from all configured providers and exit.");
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            await CopilotCliCommands.PrintModelsAsync(options.Bind(parseResult), cancellationToken);
        });
        return command;
    }

    private static Command CreateLoginCommand(ProxyCommandLineOptions options)
    {
        var command = new Command(
            "login",
            "Authenticate the Copilot CLI into the proxy-owned isolated data directory.");
        var loginOptions = new LoginCommandOptions();
        foreach (var option in loginOptions.All)
        {
            command.Add(option);
        }
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            return await CopilotCliCommands.LoginAsync(
                options.Bind(parseResult),
                loginOptions.Bind(parseResult),
                loginOptions.IsForced(parseResult),
                cancellationToken);
        });
        return command;
    }
}
