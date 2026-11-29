"""Apply Supervisor upload quotas while Starlette consumes multipart data."""

from collections.abc import AsyncIterator

from starlette.datastructures import FormData, UploadFile
from starlette.formparsers import MultiPartException, MultiPartParser
from starlette.requests import Request
from vibeocr.runtime.jobs.staging import InputStager, OversizedUpload, StagingQuotaError


class JobUploadParser(MultiPartParser):
    def __init__(self, request: Request, stager: InputStager) -> None:
        # Keep the existing 1 MiB manifest limit; allow bounded framing overhead.
        max_body = (
            stager.max_total_bytes
            + self.max_part_size
            + (stager.max_file_count + 1) * 65536
        )

        self.complete = False

        async def limited_stream() -> AsyncIterator[bytes]:
            received = 0
            async for chunk in request.stream():
                received += len(chunk)
                if received > max_body:
                    raise StagingQuotaError("multipart body exceeds request limit")
                yield chunk
            if not self.complete:
                raise MultiPartException("Incomplete multipart form.")

        super().__init__(
            request.headers,
            limited_stream(),
            max_files=stager.max_file_count,
            max_fields=1,
        )
        self.total_limit = stager.max_total_bytes
        self.file_limit = stager.max_per_file_bytes
        self.file_bytes = 0
        self.total_file_bytes = 0
        self.oversized: dict[str, OversizedUpload] = {}

    def on_end(self) -> None:
        self.complete = True

    def on_part_begin(self) -> None:
        super().on_part_begin()
        self.file_bytes = 0

    def on_headers_finished(self) -> None:
        try:
            super().on_headers_finished()
        except MultiPartException as exc:
            if self._current_files > self.max_files:
                raise StagingQuotaError("too many multipart files") from exc
            raise

    def on_part_data(self, data: bytes, start: int, end: int) -> None:
        if self._current_part.file is not None:
            self.file_bytes += end - start
            self.total_file_bytes += end - start
            if self.total_file_bytes > self.total_limit:
                raise StagingQuotaError("multipart files exceed total byte limit")
            if self.file_bytes > self.file_limit:
                # Keep counting until the next boundary so valid siblings proceed.
                self.oversized[self._current_part.field_name] = OversizedUpload(
                    self.file_bytes
                )
                return
        super().on_part_data(data, start, end)

    async def attachments(
        self, form: FormData, expected: set[str]
    ) -> dict[str, tuple[str | None, bytes | OversizedUpload]]:
        files: dict[str, UploadFile] = {}
        for name, upload in form.multi_items():
            if name == "manifest":
                continue
            if not isinstance(upload, UploadFile) or name in files:
                raise ValueError("attachment must occur exactly once as a file")
            files[name] = upload
        if not expected.issubset(files):
            raise ValueError("missing manifest attachment")
        if files.keys() - expected:
            raise StagingQuotaError("unreferenced multipart attachment")
        return {
            name: (
                upload.content_type,
                self.oversized[name] if name in self.oversized else await upload.read(),
            )
            for name, upload in files.items()
        }
