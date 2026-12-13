# Parking Lot

Ideas that were evaluated but deliberately not implemented. Each entry records
the trigger for revisiting it.

## Stateful session reuse for long-running agents

### Status

Parked. Copilot Proxy is stateless by design: every API request creates a fresh
Copilot SDK session, imports the client's conversation as native history, makes
exactly one model call, and deletes the session. Revisit this only if
measurements show that the stateless approach is too slow for long sessions.

### Trigger for revisiting

Long-lived agents (for example Hermes or OpenClaw) append to the same
conversation for hours and make a model call on every interaction. In the
stateless approach, each call pays a local overhead that grows with the history
size:

1. Create a Copilot session.
2. Import the full history. The runtime validates it and writes it to the
   session event log before returning.
3. Make the model call (the only remote round trip).
4. Delete the session.

The history is bounded by the model's context window (roughly 1 MB of JSON at
about 200k tokens, more with base64 images). The overhead is expected to be
small compared to the model call, but it has not been measured. Revisit if the
import and session lifecycle take a meaningful share of each step, for example
more than 10% of the time to first token.

### Measure first

Before building anything, add debug timing for each request phase: session
creation, history import, time to first event, total duration, and session
deletion. Then run a synthetic append-only conversation of about 100–150k tokens,
including tool results and images, and compare the overhead with the model
latency.

### Proposed design: prefix-matched session cache

- **Opt-in.** Enable it with an option such as `--copilot-session-cache`. The
  stateless path stays the default and the fallback.
- **Keep sessions after a response.** Store the finished session together with
  a fingerprint of exactly what it contains: the model, the effective system
  prompt, tool definitions and tool choice, reasoning settings, and the ordered
  conversation messages, including attachment hashes.
- **Match on prefix.** For a new request, find a cached session whose fingerprint
  equals the request's leading messages. If one is found, import only the new
  messages, or send the final user message, and run the turn.
- **Fall back on any mismatch.** Context compaction, edited or retried history,
  a changed model, tools or system prompt, or a concurrent request for the same
  session all start a fresh stateless session. Correctness never depends on a
  cache hit.
- **One owner per session.** A cached session is checked out exclusively while
  a request uses it and is returned only after a clean completion. Errors,
  cancellations and protocol mismatches discard it.
- **Bounded lifetime.** Use an idle TTL (minutes, not hours), a maximum number
  of cached sessions, and least-recently-used eviction. Expired sessions are
  deleted with the same fail-closed cleanup as today. An agent that revives a
  conversation after hours simply gets a fresh session.
- **No cross-client sharing.** Include the client's access key identity in the
  cache key when proxy authentication is enabled.

### Expected benefits

- Removes the per-step history import and session lifecycle overhead for
  append-only agents.
- Keeps provider-native reasoning state, such as Claude thinking blocks, inside
  the session across tool loops, which the stateless import cannot replay.

### Expected non-benefits

- **Token costs do not change.** Every model call sends the full context to the
  provider either way. Prompt caching already works with fresh sessions because
  the imported history produces the same prompt prefix.
- **Premium-request accounting does not change.** Continuations after tool
  results are already agent-initiated within a fresh session.

### Costs and risks

- Server-side conversation state is retained in memory and on disk for the TTL,
  which weakens the current "nothing is retained" property.
- Fingerprinting and prefix matching must be exact; a false match would corrupt
  the conversation, so matching has to be conservative.
- It adds concurrency control, eviction, and restart behavior to a component
  that is currently simple and stateless.
