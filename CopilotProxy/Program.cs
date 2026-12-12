// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using CopilotProxy.Cli;

namespace CopilotProxy;

public static class Program
{
    // Keep process startup small; command parsing and web-host composition own their respective lifecycles.
    public static Task<int> Main(string[] args) => ProxyCommandLine.InvokeAsync(args);
}
