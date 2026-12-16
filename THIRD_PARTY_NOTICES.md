# Third-Party Notices

## RouteLLM

Copilot Proxy's optional complexity router uses the `routellm/bert_gpt4_augmented` model checkpoint and ONNX export from the RouteLLM project:

- Project: https://github.com/lm-sys/RouteLLM
- Model: https://huggingface.co/routellm/bert_gpt4_augmented
- License: Apache-2.0

The local model bundle includes the model's Apache-2.0 license. The checkpoint and tokenizer content are not owned by Copilot Proxy. The Copilot Proxy-specific ONNX export, quantization metadata, C# tokenizer/inference integration, multi-tier policy, context constraints, provider dispatch, and escalation logic are implemented in this repository.

The conceptual basis for estimating a prompt's strong-model win probability and applying a cost/quality threshold comes from RouteLLM and the following research. This project extends that idea to three configured tiers, local providers, conversation escalation, and context-window constraints.

```bibtex
@misc{ong2024routellmlearningroutellms,
  title={RouteLLM: Learning to Route LLMs with Preference Data},
  author={Isaac Ong and Amjad Almahairi and Vincent Wu and Wei-Lin Chiang and Tianhao Wu and Joseph E. Gonzalez and M Waleed Kadous and Ion Stoica},
  year={2024},
  eprint={2406.18665},
  archivePrefix={arXiv},
  primaryClass={cs.LG},
  url={https://arxiv.org/abs/2406.18665}
}
```

The RouteLLM README and paper are the authoritative sources for the original training framework and router evaluation. Copilot Proxy does not claim affiliation with or endorsement by the RouteLLM or LMSYS projects.

## Sentence Transformers all-MiniLM-L6-v2

Copilot Proxy's optional content-vector router uses the `sentence-transformers/all-MiniLM-L6-v2` embedding checkpoint:

- Project: https://www.sbert.net/
- Model: https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2
- License: Apache-2.0

The local model bundle includes the model's Apache-2.0 license. The checkpoint and WordPiece vocabulary are third-party assets. Copilot Proxy's ONNX export, quantization, mean-pooling implementation, route-example centroids, ambiguity thresholding, and exact-target dispatch are independent integration work in this repository.

## Open Neural Components

The optional router bundle is produced from third-party model and tokenizer files using Microsoft ONNX Runtime and Microsoft ML Tokenizers. Their package licenses apply in addition to this project's MIT license and are available in the corresponding NuGet distributions.
