"""Tests for scheduler cancellation and recovery policy branches."""

from __future__ import annotations

import threading
import time

import pytest
from vibeocr.runtime.jobs.recovery import (
    FailureClass,
    RecoveryAction,
    RecoveryPolicy,
)
from vibeocr.runtime.jobs.scheduler import DeviceScheduler
from vibeocr.runtime_contracts import JobPriority

# ---------------------------------------------------------------------------
# DeviceScheduler: idempotent enqueue, cancel unknown, try_acquire unknown
# ---------------------------------------------------------------------------


def test_enqueue_is_idempotent_for_same_job() -> None:
    """Re-enqueueing the same job_id is a no-op (line 84)."""
    sched = DeviceScheduler(devices=["gpu:0"])
    sched.enqueue(job_id="j1", device="gpu:0", priority=JobPriority.INTERACTIVE)
    sched.enqueue(job_id="j1", device="gpu:0", priority=JobPriority.BACKGROUND)
    # Only one entry exists.
    assert sched.queue_depth() == 1


def test_cancel_unknown_job_returns_false() -> None:
    """Cancelling a job that was never enqueued returns False (line 99)."""
    sched = DeviceScheduler(devices=["gpu:0"])
    assert sched.cancel("never-enqueued") is False


def test_try_acquire_unknown_job_returns_none() -> None:
    """try_acquire for a job not in the queue returns None (line 126)."""
    sched = DeviceScheduler(devices=["gpu:0"])
    assert sched.try_acquire("unknown", "gpu:0") is None


def test_cancel_preserves_the_remaining_order_for_each_device() -> None:
    sched = DeviceScheduler(devices=["gpu:0", "gpu:1"])
    sched.enqueue(job_id="j1", device="gpu:0", priority=JobPriority.INTERACTIVE)
    sched.enqueue(job_id="j2", device="gpu:0", priority=JobPriority.INTERACTIVE)
    sched.enqueue(job_id="j3", device="gpu:1", priority=JobPriority.INTERACTIVE)
    assert sched.next_job_for("gpu:0") == "j1"

    assert sched.cancel("j1")
    assert sched.queue_depth("gpu:0") == sched.queue_depth("gpu:1") == 1
    assert sched.next_job_for("gpu:0") == "j2"
    assert sched.next_job_for("gpu:1") == "j3"


# ---------------------------------------------------------------------------
# DeviceScheduler.acquire: blocking happy path + cancellation
# ---------------------------------------------------------------------------


def test_acquire_blocks_until_device_free_then_grants() -> None:
    """acquire() blocks while the device is busy, then grants the lease
    (lines 144-153)."""
    sched = DeviceScheduler(devices=["gpu:0"])
    # Hold the device with job-1 first.
    sched.enqueue(job_id="j1", device="gpu:0", priority=JobPriority.INTERACTIVE)
    lease1 = sched.try_acquire("j1", "gpu:0")
    assert lease1 is not None

    granted: list = []

    def wait_for_j2():  # type: ignore[no-untyped-def]
        lease = sched.acquire(
            job_id="j2", device="gpu:0", priority=JobPriority.INTERACTIVE
        )
        granted.append(lease)

    t = threading.Thread(target=wait_for_j2, daemon=True)
    t.start()
    # Give the acquire loop a moment to enter the wait.
    time.sleep(0.1)
    assert granted == []  # still blocked
    sched.release(lease1)
    t.join(timeout=1.0)
    assert len(granted) == 1
    assert granted[0].job_id == "j2"


@pytest.mark.parametrize(
    ("cancellation", "requeue"),
    [
        ("callback", False),
        ("cancel", False),
        ("drain", False),
        ("cancel", True),
    ],
)
def test_acquire_returns_none_when_cancelled_before_grant(
    cancellation: str, requeue: bool
) -> None:
    sched = DeviceScheduler(devices=["gpu:0"])
    held = sched.acquire(
        job_id="holder", device="gpu:0", priority=JobPriority.INTERACTIVE
    )
    assert held is not None

    entered = threading.Event()
    finished = threading.Event()
    cancelled = threading.Event()
    results = []

    def check_cancelled() -> bool:
        entered.set()
        return cancelled.is_set()

    def wait_for_lease() -> None:
        try:
            results.append(
                sched.acquire(
                    job_id="waiting",
                    device="gpu:0",
                    priority=JobPriority.INTERACTIVE,
                    cancelled=check_cancelled,
                )
            )
        finally:
            finished.set()

    waiter = threading.Thread(target=wait_for_lease, daemon=True)
    waiter.start()
    try:
        assert entered.wait(2)
        # A replacement can be enqueued before the old waiter resumes.
        with sched._changed:
            if cancellation == "callback":
                cancelled.set()
            elif cancellation == "cancel":
                assert sched.cancel("waiting")
            else:
                assert sched.drain() == ["waiting"]
            if requeue:
                sched.enqueue(
                    job_id="waiting", device="gpu:0", priority=JobPriority.INTERACTIVE
                )
        assert finished.wait(2), (
            "acquire kept waiting after its queue entry was removed"
        )
        assert results == [None]
        assert sched.busy_devices == ["gpu:0"]
        assert sched.queue_depth() == int(requeue)
    finally:
        cancelled.set()
        waiter.join(timeout=2)
        sched.release(held)
        assert not waiter.is_alive()

    if requeue:
        replacement = sched.try_acquire("waiting", "gpu:0")
        assert replacement is not None
        sched.release(replacement)
        assert not sched.busy_devices


# ---------------------------------------------------------------------------
# RecoveryPolicy.classify: remaining branches
# ---------------------------------------------------------------------------


def test_classify_deterministic_model_branches() -> None:
    """The 'shape'/'dtype'/'inference' substrings classify as DETERMINISTIC_MODEL
    (lines 71-72)."""
    policy = RecoveryPolicy()
    assert policy.classify("incompatible shape") is FailureClass.DETERMINISTIC_MODEL
    assert policy.classify("dtype mismatch") is FailureClass.DETERMINISTIC_MODEL
    assert policy.classify("inference failed") is FailureClass.DETERMINISTIC_MODEL


def test_classify_unknown_for_unrecognised_messages() -> None:
    """An unrecognised message returns UNKNOWN (line 73)."""
    policy = RecoveryPolicy()
    assert policy.classify("something completely different") is FailureClass.UNKNOWN


def test_classify_empty_message_returns_unknown() -> None:
    policy = RecoveryPolicy()
    assert policy.classify("") is FailureClass.UNKNOWN


# ---------------------------------------------------------------------------
# RecoveryPolicy.next_action: UNKNOWN decision matrix
# ---------------------------------------------------------------------------


def test_unknown_failure_retries_once_then_failfast() -> None:
    """An UNKNOWN failure on the first attempt retries; on the second it FAIL_FASTs
    (lines 139-143)."""
    policy = RecoveryPolicy()
    d1 = policy.next_action(
        failure=FailureClass.UNKNOWN, current_batch_size=4, attempt=0
    )
    assert d1.action is RecoveryAction.BACKOFF_RETRY
    assert d1.degraded is True
    d2 = policy.next_action(
        failure=FailureClass.UNKNOWN, current_batch_size=4, attempt=1
    )
    assert d2.action is RecoveryAction.FAIL_FAST
    assert d2.degraded is True
