// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.CommandLine;

namespace CopilotProxy.Cli;

/// <summary>
/// Defines and validates the mutually exclusive Copilot login modes.
/// </summary>
internal sealed class LoginCommandOptions
{
    public Option<bool> DeviceCode { get; } = new("device-code", ["--device-code"])
    {
        Description = "Use the OAuth device-code flow."
    };

    public Option<bool> WebFlow { get; } = new("web-flow", ["--web-flow"])
    {
        Description = "Force the browser/web OAuth flow."
    };

    public Option<bool> WithToken { get; } = new("with-token", ["--with-token"])
    {
        Description = "Read an authentication token from standard input."
    };

    public Option<bool> Force { get; } = new("force", ["--force"])
    {
        Description = "Force account and authentication-provider selection again."
    };

    public IEnumerable<Option> All => [DeviceCode, WebFlow, WithToken, Force];

    public bool IsForced(ParseResult parseResult)
    {
        return parseResult.GetValue(Force);
    }

    public IReadOnlyList<string> Bind(ParseResult parseResult)
    {
        var selectedModes = 0;
        if (parseResult.GetValue(DeviceCode)) selectedModes++;
        if (parseResult.GetValue(WebFlow)) selectedModes++;
        if (parseResult.GetValue(WithToken)) selectedModes++;
        if (selectedModes > 1)
        {
            throw new ArgumentException("Choose at most one login mode: --device-code, --web-flow, or --with-token.");
        }

        return parseResult.GetValue(DeviceCode) ? ["--device-code"]
            : parseResult.GetValue(WebFlow) ? ["--web-flow"]
            : parseResult.GetValue(WithToken) ? ["--with-token"]
            : [];
    }
}
