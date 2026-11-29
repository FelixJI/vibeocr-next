"""Exercise job ownership through the loopback HTTP contract with worker gates."""

from __future__ import annotations

import json
import threading
from typing import TYPE_CHECKING

import httpx
import pytest
import uvicorn
from vibeocr.runtime.environments.product_job_leases import ProductJobLeases
from vibeocr.runtime.host.app import create_app
from vibeocr.runtime.host.bootstrap import bind_loopback_socket
from vibeocr.runtime.jobs.module import SupervisorModule, SupervisorOptions
from vibeocr.runtime.jobs.registry import JobRecord
from vibeocr.runtime_contracts import CancelMode, JobState

if TYPE_CHECKING:
    from collections.abc import Callable, Iterable
    from pathlib import Path
    from socket import socket

    from vibeocr.runtime.jobs.staging import StagedInput


@pytest.mark.parametrize(
    "scenario", ["queued", "stale_cooperative", "stale_forced", "forced"]
)
def test_cancel_serializes_with_worker_start_and_releases_only_after_stop(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, scenario: str
) -> None:
    start, running, stop, releasing, released, terminal, ready = (
        threading.Event() for _ in range(7)
    )
    try_start = JobRecord.try_start

    def wait_to_start(record: JobRecord) -> bool:
        assert start.wait(5)
        return try_start(record)

    class Leases(ProductJobLeases):
        def release(self, job_id: str) -> None:
            super().release(job_id)
            terminal.set()

    class Executor:
        def reserve(self, record: JobRecord) -> Callable[[], None]:
            def release() -> None:
                releasing.set()
                assert released.wait(5)

            return release

        def cancel_mode_for(self, record: JobRecord) -> CancelMode:
            if scenario == "forced":
                assert record.state is JobState.RUNNING
                return CancelMode.FORCED
            if record.state is JobState.QUEUED:
                if scenario in {"stale_cooperative", "stale_forced"}:
                    start.set()
                    assert running.wait(5)
                return CancelMode.QUEUED_ONLY
            if scenario == "stale_forced":
                return CancelMode.FORCED
            return CancelMode.COOPERATIVE

        def execute(self, record: JobRecord, staged: Iterable[StagedInput]) -> None:
            if record.source_job_id is None:
                running.set()
                assert stop.wait(5)
            else:
                for item in staged:
                    record.commit_item_success(
                        item.item_id, payload_type="ocr", payload={"text": "retried"}
                    )
            record.finish_recognition()

    class ReadyServer(uvicorn.Server):
        async def startup(self, sockets: list[socket] | None = None) -> None:
            await super().startup(sockets=sockets)
            ready.set()

    monkeypatch.setattr(JobRecord, "try_start", wait_to_start)
    lease_root = tmp_path / "locks"
    module = SupervisorModule(
        options=SupervisorOptions(instance_id="cancel-http"),
        stager_root=tmp_path / "stage",
        executor=Executor(),
        product_job_leases=Leases(lease_root),
    )

    with bind_loopback_socket() as sock:
        server = ReadyServer(uvicorn.Config(create_app(module, "synthetic-token")))
        worker = threading.Thread(
            target=server.run, kwargs={"sockets": [sock]}, daemon=True
        )
        worker.start()
        try:
            assert ready.wait(5)
            with httpx.Client(
                base_url=f"http://127.0.0.1:{sock.getsockname()[1]}",
                headers={"Authorization": "Bearer synthetic-token"},
                trust_env=False,
            ) as client:
                manifest = {
                    "schema_version": 2,
                    "request_id": "a" * 32,
                    "kind": "recognition",
                    "priority": "interactive",
                    "pipeline": {
                        "pipeline_id": "OCR",
                        "options_version": 1,
                        "options": {},
                    },
                    "items": [
                        {
                            "client_item_key": "first",
                            "ordinal": 0,
                            "display_name": "synthetic.png",
                            "source": {"type": "upload.v1", "attachment": "input"},
                        }
                    ],
                }
                response = client.post(
                    "/v2/jobs",
                    data={"manifest": json.dumps(manifest)},
                    files={"input": ("synthetic.png", b"test image", "image/png")},
                )
                assert response.is_success, response.text
                ref = response.json()
                job_id = ref["job_id"]
                command_path = "/v2/jobs/command"
                observe_path = f"/v2/jobs/{job_id}/observe"
                if scenario == "forced":
                    start.set()
                    assert running.wait(5)
                expected = {
                    "queued": "queued_only",
                    "stale_cooperative": "cooperative",
                    "stale_forced": "forced",
                    "forced": "forced",
                }[scenario]
                command = {"command_id": "cancel", "kind": "cancel", "job_id": job_id}
                receipt = (
                    client.post(command_path, json=command).raise_for_status().json()
                )
                assert receipt["cancel_mode"] == expected
                start.set()
                stop.set()
                assert releasing.wait(5)
                in_flight = client.get(observe_path).raise_for_status().json()
                assert in_flight["snapshot"]["state"] == "cancel_requested"
                assert in_flight["snapshot"]["cancel_mode"] == expected
                assert in_flight["outcomes"] == []
                assert not terminal.is_set()
                with pytest.raises(ValueError, match="识别任务仍在进行"):
                    with ProductJobLeases(lease_root).device_change():
                        pytest.fail("job lost its lease before reservation release")

                released.set()
                assert terminal.wait(5)
                final = client.get(observe_path).raise_for_status().json()
                snapshot = final["snapshot"]
                assert snapshot["state"] == "cancelled"
                assert snapshot["summary"] == {
                    "succeeded": 0,
                    "failed": 0,
                    "cancelled": 1,
                    "total": 1,
                }
                assert snapshot["progress_current"] == snapshot["progress_total"] == 1
                assert final["outcomes"][0]["state"] == "cancelled"
                assert snapshot["items"][0]["state"] == "cancelled"
                assert running.is_set() == (scenario != "queued")
                repeated = (
                    client.post(command_path, json=command).raise_for_status().json()
                )
                assert repeated["cancel_mode"] == expected
                assert client.get(observe_path).raise_for_status().json() == final
                with ProductJobLeases(lease_root).device_change():
                    assert terminal.is_set()
                terminal.clear()
                retry = (
                    client.post(
                        command_path,
                        json={**command, "command_id": "retry", "kind": "retry"},
                    )
                    .raise_for_status()
                    .json()["job_ref"]
                )
                assert (
                    retry["items"][0]["source_item_id"]
                    == snapshot["items"][0]["item_id"]
                )
                assert terminal.wait(5)
                retried = (
                    client.get(f"/v2/jobs/{retry['job_id']}/observe")
                    .raise_for_status()
                    .json()
                )
                assert retried["snapshot"]["state"] == "completed"
                assert retried["outcomes"][0]["payload"] == {"text": "retried"}
        finally:
            start.set()
            stop.set()
            released.set()
            server.should_exit = True
            worker.join(timeout=5)
        assert not worker.is_alive()
