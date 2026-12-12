"""Document preparation shares the existing frozen-provider cache."""

import hashlib
import json
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace

import pytest
from vibeocr.runtime.environments import model_cache as cache
from vibeocr.runtime.environments.document_models import document_models


@pytest.mark.parametrize("source", ["modelscope", "huggingface"])
def test_minimal_document_assets(source):
    (layout,) = document_models("layout", source)
    (region,) = document_models("region", source)
    assert document_models("document", source) == (layout, region)
    assert set(layout.required_paths) == {"inference.yml", "inference.onnx"}
    assert set(region.required_paths) == {
        "PaddleOCR-VL-1.8-GGUF.gguf",
        "PaddleOCR-VL-1.8-GGUF-mmproj.gguf",
        "chat_template.jinja",
    }
    for asset in (layout, region):
        assert asset.source == source and asset.revision
        assert tuple(entry.path for entry in asset.files) == asset.required_paths


def test_missing_projector_cancel_and_concurrent_retry(tmp_path, monkeypatch):
    (region,) = document_models("region", "modelscope")
    # Stand in for the provider listing with tiny versioned downloads.
    payloads = {name: name.encode() for name in region.required_paths}
    files = tuple(
        cache.ModelFile(key, len(value), "sha256", hashlib.sha256(value).hexdigest())
        for key, value in payloads.items()
    )
    region = replace(region, files=files)
    private = tmp_path / "region"
    shared = tmp_path / "shared"
    missing = "PaddleOCR-VL-1.8-GGUF-mmproj.gguf"
    failure = "missing"
    calls = []

    def download(_root, _asset, _manifest, entry):
        key = entry["path"]
        calls.append(key)
        target = tmp_path / key
        if key == missing and failure == "absent":
            raise FileNotFoundError(key)
        if key == missing and failure == "missing":
            raise ConnectionError("offline")
        target.write_bytes(
            b"x" * len(payloads[key])
            if key == missing and failure == "mixed"
            else payloads[key]
        )
        return target

    monkeypatch.setattr(cache, "_download", download)

    def prepare(**kwargs):
        return cache.prepare_models((region,), private, shared_root=shared, **kwargs)

    binding = private / "current.json"
    events = []
    with (
        cache.model_progress(lambda *args: events.append(args)),
        pytest.raises(ConnectionError),
    ):
        prepare()
    assert not binding.exists()
    assert ("downloading", region.local_name) in events
    for failure in ("absent", "mixed"):
        with pytest.raises(cache.ModelCacheError) as error:
            prepare()
        assert error.value.file_path == missing
    assert not binding.exists()
    failure = None

    def cancel():
        if missing in calls:
            raise InterruptedError("cancelled")

    calls.clear()
    with pytest.raises(InterruptedError):
        prepare(check_cancelled=cancel)
    assert not binding.exists()
    calls.clear()
    with ThreadPoolExecutor(max_workers=2) as pool:
        left, right = list(pool.map(lambda _: prepare(), range(2)))
    assert calls.count(missing) == 1
    assert left.root == right.root
    assert json.loads(binding.read_text())["generation"] == left.root.name
    assert (left.root / region.local_name / missing).read_bytes() == payloads[missing]
    calls.clear()
    assert prepare(local_only=True).root == left.root
    assert not calls

    # Fail after both new weights have been staged, before the template.
    # The prior complete view must still work offline.
    payloads = {key: value + b"-new" for key, value in payloads.items()}
    newer = replace(
        region,
        revision="b" * 40,
        files=tuple(
            cache.ModelFile(
                key, len(value), "sha256", hashlib.sha256(value).hexdigest()
            )
            for key, value in payloads.items()
        ),
    )
    missing = "chat_template.jinja"
    failure = "missing"
    with pytest.raises(ConnectionError):
        cache.prepare_models((newer,), private, shared_root=shared)
    assert calls == list(region.required_paths)
    for key in region.required_paths:
        if key.endswith(".gguf"):
            assert (
                cache._asset_root(shared, newer) / "payload" / key
            ).read_bytes() == payloads[key]
            assert (
                cache._asset_root(shared, region) / "payload" / key
            ).read_bytes() == key.encode()
            assert (left.root / region.local_name / key).read_bytes() == key.encode()
    calls.clear()
    assert prepare(local_only=True).root == left.root
    assert not calls


def test_seed_without_receipt_survives_a_new_pinned_download(tmp_path, monkeypatch):
    shared = tmp_path / "shared"
    private = tmp_path / "private"
    legacy = cache.ModelAsset("paddle", "modelscope", "fixture/det", "det")
    root = cache._asset_root(shared, legacy)
    seed = root / "payload" / "inference.onnx"
    seed.parent.mkdir(parents=True)
    seed.write_bytes(b"old")

    def pinned(revision, content):
        listing = cache.ModelFile(
            seed.name, len(content), "sha256", hashlib.sha256(content).hexdigest()
        )
        return replace(
            legacy, revision=revision, files=(listing,), required_paths=(seed.name,)
        )

    download = tmp_path / "download"
    download.write_bytes(b"new")
    monkeypatch.setattr(cache, "_download", lambda *_args: download)
    result = cache.prepare_models(
        (pinned("b" * 40, b"new"),), private, shared_root=shared
    )
    assert (result.root / "det" / seed.name).read_bytes() == b"new"
    assert seed.read_bytes() == b"old"
    assert not (root / "provider-files.json").exists()
    old = cache.prepare_models(
        (pinned("a" * 40, b"old"),), private, shared_root=shared, local_only=True
    )
    assert (old.root / "det" / seed.name).read_bytes() == b"old"


def test_missing_text_presets_do_not_borrow_other_sources_or_sizes(
    tmp_path, monkeypatch
):
    monkeypatch.setenv("VIBEOCR_SHARED_MODEL_CACHE", str(tmp_path))
    catalog = cache._paddle_onnx_catalog()
    assert ("paddle_text", "OCR", "small") in cache.missing_paddle_models("modelscope")
    for role in ("det", "rec"):
        item = catalog[f"PP-OCRv6_small_{role}"]
        asset = cache.ModelAsset("paddlex-onnx-3.7.2", "modelscope", item["repo_id"])
        payload = cache._asset_root(tmp_path, asset) / "payload"
        payload.mkdir(parents=True)
        for entry in item["sources"]["modelscope"]["files"]:
            with (payload / entry["path"]).open("wb") as stream:
                stream.truncate(entry["size"])
    hints = cache.missing_paddle_models("modelscope")
    assert {role for mode, _, role in hints if mode == "paddle_text"} == {
        "tiny",
        "medium",
        "doc_orientation",
        "doc_unwarping",
        "textline_orientation",
    }
    assert ("paddle_table", "TABLE_RECOGNITION", "tables") in hints
    assert ("paddle_table", "TABLE_RECOGNITION", "layout") in hints
    assert ("paddle_structure", "PP-StructureV3", "layout") in hints
    assert ("paddle_text", "OCR", "small") in cache.missing_paddle_models("huggingface")


def test_paddle_layout_groups_reuse_document_v4_and_keep_region_for_structure_only(
    tmp_path, monkeypatch
):
    monkeypatch.setenv("VIBEOCR_SHARED_MODEL_CACHE", str(tmp_path))
    assert "layout" not in cache.paddle_model_groups("OCR", "small")
    assert cache.paddle_model_groups("TABLE_RECOGNITION", "small")["layout"] == (
        "PP-DocLayoutV4_onnx",
    )
    assert cache.paddle_model_groups("PP-StructureV3", "small")["layout"] == (
        "PP-DocLayoutV4_onnx",
        "PP-DocBlockLayout",
    )

    (layout_v4,) = document_models("layout", "modelscope")
    v4_payload = cache._asset_root(tmp_path, layout_v4) / "payload"
    v4_payload.mkdir(parents=True)
    for entry in layout_v4.files:
        with (v4_payload / entry.path).open("wb") as stream:
            stream.truncate(entry.size)

    hints = cache.missing_paddle_models("modelscope")
    # 独立表格仅依赖 PP-DocLayoutV4_onnx，放好后 layout 缺失提示即消失；
    # 结构管线仍需 PP-DocBlockLayout 负责 region，因此尚未就绪。
    assert ("paddle_table", "TABLE_RECOGNITION", "layout") not in hints
    assert ("paddle_structure", "PP-StructureV3", "layout") in hints

    catalog = cache._paddle_onnx_catalog()
    region = catalog["PP-DocBlockLayout"]
    region_asset = cache.ModelAsset(
        "paddlex-onnx-3.7.2",
        "modelscope",
        region["repo_id"],
        revision=region["sources"]["modelscope"].get("revision", ""),
    )
    region_payload = cache._asset_root(tmp_path, region_asset) / "payload"
    region_payload.mkdir(parents=True)
    for entry in region["sources"]["modelscope"]["files"]:
        with (region_payload / entry["path"]).open("wb") as stream:
            stream.truncate(entry["size"])

    hints_after_region = cache.missing_paddle_models("modelscope")
    assert ("paddle_structure", "PP-StructureV3", "layout") not in hints_after_region
    assert not any(
        role == "layout"
        for mode, _, role in hints_after_region
        if mode == "paddle_text"
    )


def test_local_only_never_looks_up_remote_metadata(tmp_path, monkeypatch):
    monkeypatch.setattr(
        cache, "_remote_manifest", lambda _: pytest.fail("offline request")
    )
    with pytest.raises(cache.LocalModelsNotPrepared):
        cache.prepare_models(
            [cache.ModelAsset("legacy", "huggingface", "org/model")],
            tmp_path / "private",
            shared_root=tmp_path / "shared",
            local_only=True,
        )
