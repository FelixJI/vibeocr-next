"""Frozen, provider-listed assets for layout and document recognition."""

from __future__ import annotations

from typing import Literal

from vibeocr.runtime.environments.model_cache import ModelAsset, ModelFile

# Both PaddlePaddle repositories are Apache-2.0. The providers publish SHA-256
# for LFS files; Hugging Face publishes Git blob IDs for ordinary files.
_LAYOUT = "PP-DocLayoutV4_onnx"
_VL = "PaddleOCR-VL-1.8-GGUF"
_REVISIONS = {
    _LAYOUT: {
        "huggingface": "70eac53301e3c064b848e7c9ec89b30a6f8d65ff",
        "modelscope": "22a15de40785ff01b40332a5576d68bfe2f0e593",
    },
    _VL: {
        "huggingface": "160d75aebaf1c56c6bd3b8b195e14d2a2b9b52a2",
        "modelscope": "c4d04eb93b9ddd7f36bac9343710b4419affeb23",
    },
}


def document_models(
    purpose: Literal["layout", "region", "document"], source: str
) -> tuple[ModelAsset, ...]:
    """Freeze the minimum assets before handing the request to a worker."""
    if purpose not in ("layout", "region", "document") or source not in _REVISIONS[_VL]:
        raise ValueError("Unsupported document model selection")

    def asset(name: str, *entries: ModelFile) -> ModelAsset:
        return ModelAsset(
            "paddle-document",
            source,
            f"PaddlePaddle/{name}",
            name,
            tuple(entry.path for entry in entries),
            _REVISIONS[name][source],
            entries,
        )

    assets = []
    if purpose in ("layout", "document"):
        assets.append(
            asset(
                _LAYOUT,
                ModelFile(
                    "inference.onnx",
                    136864450,
                    "sha256",
                    "88729081d05408c7435a0c8766dc62f03d655767cca220bae00742e7a0cdf49a",
                ),
                ModelFile(
                    "inference.yml",
                    1482,
                    "git-sha1",
                    "78a2bc5a88434e63bc89dfa24610827c4d89e2fa",
                )
                if source == "huggingface"
                else ModelFile(
                    "inference.yml",
                    1482,
                    "sha256",
                    "12073ce49d0f7c96fc5ad5ebda2098267913b6b4a21fe453a9085765034ee408",
                ),
            )
        )
    if purpose in ("region", "document"):
        assets.append(
            asset(
                _VL,
                ModelFile(
                    f"{_VL}.gguf",
                    935768736,
                    "sha256",
                    "01583c92c074f87c87b6b79f40097848fdc79c752eb312dd77dfed4af61414ac",
                ),
                ModelFile(
                    f"{_VL}-mmproj.gguf",
                    881770560,
                    "sha256",
                    "7562bdda11508e21e988791409a01b2e65a7e7dd97d8ecd5baec475ec76ab567",
                ),
                ModelFile(
                    "chat_template.jinja",
                    1831,
                    "git-sha1",
                    "2755cf9e4ff507cd56889585720934092b058513",
                )
                if source == "huggingface"
                else ModelFile(
                    "chat_template.jinja",
                    1831,
                    "sha256",
                    "1369e43952c7a84e834be95732d65111e96cbefe30aa32a4826eca344f5ef939",
                ),
            )
        )
    return tuple(assets)
