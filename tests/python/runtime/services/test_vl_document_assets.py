"""Result assets follow the outcome of each VL document page attempt."""

import base64
from types import SimpleNamespace
from unittest.mock import Mock

import pytest
from PIL import Image
from vibeocr.runtime.jobs.budgets import InputItem
from vibeocr.runtime.recognition.result_assets import ResultAssetBudget, ResultAssetSink
from vibeocr.runtime.recognition.vl_adapter import VLAdapter


def _resident_asset(directory, item_id):
    return ResultAssetSink(directory, item_id).save(Image.new("RGB", (16, 16), "blue"))


@pytest.mark.parametrize(
    ("failure_point", "error", "message"),
    [
        ("layout", RuntimeError, "layout stream exited"),
        ("recognition", RuntimeError, "VL inference failed"),
        ("projection", ValueError, "invalid table structure"),
        ("cancelled", InterruptedError, "document cancelled"),
    ],
)
def test_failed_document_page_returns_capacity_to_following_pages(
    tmp_path, failure_point, error, message
):
    results = tmp_path / "results"
    item = InputItem("it-current", 3, 100, data=b"png", asset_dir=str(results))
    # Preserve successful references, including a longer item ID that shares
    # the failed item's prefix and an existing file from the same item.
    _resident_asset(results, "it-current-prior")
    _resident_asset(results, item.item_id)
    keep_existing = set(results.iterdir())
    partial = results / f"{item.item_id}-{'1' * 32}.png"
    non_asset = results / f"{item.item_id}-notes.png"
    asset = {}
    cancelled = False

    def plan(*_):
        asset.update(_resident_asset(results, item.item_id))
        non_asset.write_bytes(b"metadata")
        if failure_point == "layout":
            # The worker can exit with no reply after opening a result PNG.
            partial.write_bytes(b"partial")
            raise RuntimeError("layout stream exited")
        return {
            "regions": [{"task": "text", "png": base64.b64encode(b"crop").decode()}]
        }

    def recognize(*_):
        if failure_point == "recognition":
            raise RuntimeError("VL inference failed")
        return "text"

    def finish(_plan):
        nonlocal cancelled
        if failure_point == "projection":
            raise ValueError("invalid table structure")
        cancelled = True
        return {"pipeline_type": "PaddleOCR-VL-Document"}

    def check():
        if cancelled:
            raise InterruptedError("document cancelled")

    worker = SimpleNamespace(plan_document=plan, finish_document=finish)
    server = SimpleNamespace(recognize=recognize)
    adapter = SimpleNamespace(
        _layout_dir=tmp_path,
        _worker=worker,
        _server=server,
        _check=check,
        _cancelled=Mock(),
    )

    with pytest.raises(error, match=message):
        VLAdapter._document(adapter, item, {})

    assert not partial.exists()
    assert set(results.iterdir()) == keep_existing | {non_asset}
    remaining_bytes = sum(p.stat().st_size for p in results.iterdir())
    budget = ResultAssetBudget(
        results, max_total_bytes=remaining_bytes + asset["size_bytes"]
    )
    assert (
        ResultAssetSink(results, "it-next", budget)
        .save(Image.new("RGB", (16, 16), "blue"))
        .get("asset_id")
    )


def test_successful_document_page_keeps_new_assets(tmp_path):
    results = tmp_path / "results"
    item = InputItem("it-ok", 3, 100, data=b"png", asset_dir=str(results))

    def plan(*_):
        return {"regions": [{"image": _resident_asset(results, item.item_id)}]}

    adapter = SimpleNamespace(
        _layout_dir=tmp_path,
        _worker=SimpleNamespace(plan_document=plan, finish_document=lambda page: page),
        _check=Mock(),
    )
    output = VLAdapter._document(adapter, item, {})
    image = output["regions"][0]["image"]
    assert (results / f"{item.item_id}-{image['asset_id']}.png").is_file()
