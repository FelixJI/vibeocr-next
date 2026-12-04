"""DeviceScheduler: per-GPU single-heavy-lease with priority + aging.

Plan §3/§4 Phase 3 goals:

* Each GPU runs at most one heavy inference lease by default.
* Interactive priority preempts at microbatch boundaries; background jobs use
  priority aging to avoid starvation.
* The scheduler exposes ``enqueue/cancel/drain`` and a lease abstraction. It
  does NOT know about Paddle/MinerU types — adapters acquire a lease and run
  their own microbatches inside it.

This implementation is deterministic and uses an injected fake clock so tests
do not rely on wall-clock sleeps.
"""

from __future__ import annotations

import threading
from collections.abc import Callable
from dataclasses import dataclass

from vibeocr.runtime_contracts import JobPriority

Clock = Callable[[], float]


@dataclass(frozen=True, slots=True)
class _QueueEntry:
    job_id: str
    device: str
    priority: JobPriority
    enqueued_at: float


@dataclass(slots=True)
class DeviceLease:
    """A granted exclusive lease on a device for one heavy task."""

    device: str
    job_id: str
    acquired_at: float


class DeviceScheduler:
    """Single-heavy-lease scheduler with priority aging.

    Acquire blocks until the queue entry receives a lease or is removed.
    """

    def __init__(
        self,
        *,
        devices: list[str] | None = None,
        clock: Clock | None = None,
        aging_interval: float = 1.0,
    ) -> None:
        self._devices = list(devices or ["gpu:0"])
        self._clock = clock or _monotonic
        self._aging_interval = aging_interval
        self._lock = threading.RLock()
        self._changed = threading.Condition(self._lock)
        self._queue: dict[str, _QueueEntry] = {}
        self._leases: dict[str, DeviceLease] = {}  # device -> lease

    # ------------------------------------------------------------------
    # Enqueue / cancel / drain
    # ------------------------------------------------------------------

    def enqueue(self, *, job_id: str, device: str, priority: JobPriority) -> None:
        if device not in self._devices:
            raise ValueError(f"unknown device: {device}")
        with self._changed:
            if job_id in self._queue:
                return
            self._queue[job_id] = _QueueEntry(job_id, device, priority, self._clock())
            self._changed.notify_all()

    def cancel(self, job_id: str) -> bool:
        with self._changed:
            if self._queue.pop(job_id, None) is None:
                return False
            self._changed.notify_all()
            return True

    def drain(self) -> list[str]:
        """Cancel every queued job and return the cancelled ids."""
        with self._changed:
            drained = list(self._queue)
            self._queue.clear()
            self._changed.notify_all()
            return drained

    # ------------------------------------------------------------------
    # Acquire / release
    # ------------------------------------------------------------------

    def try_acquire(self, job_id: str, device: str) -> DeviceLease | None:
        """Grant only the current queue head when the device is free."""
        with self._lock:
            if device in self._leases or job_id not in self._queue:
                return None
            if self.next_job_for(device) != job_id:
                return None
            lease = DeviceLease(device=device, job_id=job_id, acquired_at=self._clock())
            self._leases[device] = lease
            del self._queue[job_id]
            return lease

    def acquire(
        self,
        *,
        job_id: str,
        device: str,
        priority: JobPriority,
        cancelled: Callable[[], bool] | None = None,
    ) -> DeviceLease | None:
        """Block until this queue entry receives a lease or is cancelled."""
        with self._changed:
            self.enqueue(job_id=job_id, device=device, priority=priority)
            entry = self._queue[job_id]
            # The same job can be enqueued again before its old waiter wakes.
            while self._queue.get(job_id) is entry:
                if cancelled is not None and cancelled():
                    self.cancel(job_id)
                    return None
                lease = self.try_acquire(job_id, device)
                if lease is not None:
                    return lease
                self._changed.wait(timeout=0.05)
        return None

    def release(self, lease: DeviceLease) -> None:
        with self._changed:
            current = self._leases.get(lease.device)
            if current is not None and current.job_id == lease.job_id:
                self._leases.pop(lease.device, None)
                self._changed.notify_all()

    @property
    def busy_devices(self) -> list[str]:
        with self._lock:
            return list(self._leases.keys())

    def queue_depth(self, device: str | None = None) -> int:
        with self._lock:
            if device is None:
                return len(self._queue)
            return sum(entry.device == device for entry in self._queue.values())

    # ------------------------------------------------------------------
    # Aging
    # ------------------------------------------------------------------

    def effective_priority(self, job_id: str, priority: JobPriority) -> float:
        """Return dynamic priority. Old background jobs can tie interactive jobs."""
        base = 0.0 if priority is JobPriority.INTERACTIVE else 1.0
        with self._lock:
            entry = self._queue.get(job_id)
        if entry is None or priority is JobPriority.INTERACTIVE:
            return base
        age = self._clock() - entry.enqueued_at
        return max(0.0, base - age / self._aging_interval * 0.1)

    def next_job_for(self, device: str) -> str | None:
        """Peek at the next job for the device, breaking ties by insertion order."""
        with self._lock:
            best = min(
                (entry for entry in self._queue.values() if entry.device == device),
                key=lambda entry: self.effective_priority(entry.job_id, entry.priority),
                default=None,
            )
            return best.job_id if best is not None else None


def _monotonic() -> float:
    import time

    return time.monotonic()


__all__ = ["Clock", "DeviceLease", "DeviceScheduler"]
