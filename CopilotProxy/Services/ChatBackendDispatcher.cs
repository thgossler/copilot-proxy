// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

public interface IChatBackend
{
    Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken);
}

public sealed class ChatBackendDispatcher : IChatBackend
{
    private readonly ICopilotBackend _copilot;
    private readonly IOpenAiCompatibleChatBackend _openAi;

    public ChatBackendDispatcher(ICopilotBackend copilot, IOpenAiCompatibleChatBackend openAi)
    {
        _copilot = copilot;
        _openAi = openAi;
    }

    public Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken)
    {
        return request.UpstreamProvider == AutoRoutingProvider.Custom
            ? _openAi.ChatAsync(request, textStream, toolDeltaStream, reasoningStream, cancellationToken)
            : _copilot.ChatAsync(request, textStream, toolDeltaStream, reasoningStream, cancellationToken);
    }
}
