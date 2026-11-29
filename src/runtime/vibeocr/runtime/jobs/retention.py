"""Retention policy for terminal jobs.

Terminal jobs (and their staging) are kept for a bounded window so clients
can read partial/final results after completion, then purged. The policy is
intentionally simple and deterministic for testing.
"""

from __future__ import annotations

import threading
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import TYPE_CHECKING

from vibeocr.runtime_contracts import TERMINAL_JOB_STATES

if TYPE_CHECKING:
    from vibeocr.runtime.jobs.registry import JobRecord

Clock = Callable[[], float]


@dataclass
class RetentionPolicy:
    """Track terminal jobs until the supervisor finishes retiring their resources."""

    retention_seconds: float = 3600.0
    clock: Clock = field(default=time.monotonic)
    _terminal_at: dict[str, float] = field(default_factory=dict, repr=False)
    _retiring: set[str] = field(default_factory=set, repr=False)
    _lock: threading.Lock = field(default_factory=threading.Lock, repr=False)

    def mark_terminal(self, record: JobRecord) -> None:
        if record.state in TERMINAL_JOB_STATES:
            with self._lock:
                self._terminal_at[record.job_id] = self.clock()

    def due(self) -> list[str]:
        now = self.clock()
        with self._lock:
            return [
                jid
                for jid, ts in self._terminal_at.items()
                if jid in self._retiring or now - ts >= self.retention_seconds
            ]

    def mark_retiring(self, job_id: str) -> None:
        with self._lock:
            self._retiring.add(job_id)

    def is_retiring(self, job_id: str) -> bool:
        with self._lock:
            return job_id in self._retiring

    def forget(self, job_id: str) -> None:
        with self._lock:
            self._terminal_at.pop(job_id, None)
            self._retiring.discard(job_id)


__all__ = ["RetentionPolicy"]
