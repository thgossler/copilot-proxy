# Auto-Routing Performance Benchmark

Generated: 2026-12-16T17:17:55.8906200+00:00
Environment: macOS 27.2.1 (Arm64), .NET 11.0.1, 14 logical processors
Configuration: median of 3 fresh cold initializations per mode, 5 warm-up requests, 30 measured rounds of 3 requests, one inference thread per ONNX router.

## Scope

- Measures synchronous pre-dispatch routing through the production resolver with the checked-in ONNX models.
- Excludes HTTP parsing, upstream provider/network time, model generation, and client transfer time.
- `No auto-routing` is the concrete-model bypass path and establishes framework-level benchmark overhead.
- Cold latency is the median of fresh lazy router instances and includes ONNX session/tokenizer loading; the content cold path also embeds its route examples. It is process-local and does not force an OS page-cache flush.
- Warm values exclude cold initialization. Stickiness is disabled so every measured request performs routing.
- The `Both` cold request is deliberately a content miss, so it initializes and executes both routers. Its warm mixed workload contains one content hit and two misses that continue to complexity routing.
- Managed allocations are process-level totals measured around sequential requests and can include runtime/GC noise; they are directional, not memory-capacity measurements.
- A semantic miss returns no component latency in the current routing contract, so use wall-clock path values for content-only and combined fallback requests.

## Representative Configuration

- Complexity model: `routellm/bert_gpt4_augmented` quantized ONNX, 266.3 MiB, maximum 512 tokens, one intra-op thread.
- Content model: `sentence-transformers/all-MiniLM-L6-v2` quantized ONNX, 21.9 MiB, maximum 256 tokens, one knowledge-base route with three examples, one intra-op thread.
- Three complexity targets: low/medium/high, 262,144/819,200/1,048,576 total context tokens.
- Representative workload: one knowledge-base lookup, one complex systems-design request, and one simple coding request.

## Mode Comparison

| Mode | Cold median (ms) | Warm mean (ms) | Warm p50 (ms) | Warm p95 (ms) | Warm max (ms) | Added mean vs none (ms) | Warm throughput (req/s) | Managed allocation (KiB/req) | Observed paths |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| No auto-routing | 0.003 | <0.001 | <0.001 | <0.001 | 0.018 | <0.001 | n/a | 0.0 | `bypass` (90) |
| Complexity only | 666.709 | 6.842 | 5.887 | 9.020 | 9.804 | 6.842 | 146.2 | 7.8 | `score` (90) |
| Content only | 46.397 | 1.484 | 1.408 | 1.807 | 2.040 | 1.484 | 673.7 | 298.7 | `fallback` (60), `content-vector:knowledge-base` (30) |
| Both | 514.894 | 6.388 | 6.931 | 11.202 | 11.540 | 6.387 | 156.6 | 303.0 | `score` (60), `content-vector:knowledge-base` (30) |

## Warm Per-Request Paths

| Mode | Representative request | Mean (ms) | p50 (ms) | p95 (ms) | Reported router latency (ms) | Managed allocation (KiB/req) | Route reason |
|---|---|---:|---:|---:|---:|---:|---|
| No auto-routing | content-hit | <0.001 | <0.001 | <0.001 | <0.001 | 0.0 | `bypass` (30) |
| No auto-routing | complex-request | <0.001 | <0.001 | <0.001 | <0.001 | 0.0 | `bypass` (30) |
| No auto-routing | simple-request | <0.001 | <0.001 | <0.001 | <0.001 | 0.0 | `bypass` (30) |
| Complexity only | content-hit | 5.788 | 5.805 | 5.943 | 5.762 | 6.9 | `score` (30) |
| Complexity only | complex-request | 8.767 | 8.770 | 8.957 | 8.742 | 8.3 | `score` (30) |
| Complexity only | simple-request | 5.470 | 5.497 | 5.631 | 5.448 | 6.9 | `score` (30) |
| Content only | content-hit | 1.361 | 1.345 | 1.443 | 1.350 | 263.5 | `content-vector:knowledge-base` (30) |
| Content only | complex-request | 1.719 | 1.685 | 1.883 | <0.001 | 370.0 | `fallback` (30) |
| Content only | simple-request | 1.341 | 1.312 | 1.430 | <0.001 | 262.7 | `fallback` (30) |
| Both | content-hit | 1.313 | 1.290 | 1.463 | 1.307 | 264.5 | `content-vector:knowledge-base` (30) |
| Both | complex-request | 10.508 | 10.423 | 11.015 | 8.718 | 375.8 | `score` (30) |
| Both | simple-request | 6.772 | 6.757 | 6.942 | 5.350 | 268.3 | `score` (30) |

## Interpretation

- Cold values describe one-time lazy initialization and should be compared by mode on the same machine, not treated as constants.
- Warm values are the added pre-dispatch delay visible to a request when stickiness does not bypass inference.
- Content hits stop after semantic matching. Content misses in combined mode continue into complexity routing, so that path pays both ONNX queries.
- Timings vary with CPU model, thermal state, operating-system scheduling, ONNX Runtime version, prompt length, and route count.

Run again with `scripts/benchmark-auto-routing.sh --iterations 50 --warmup 10`.
