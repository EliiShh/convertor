"""
Streaming HTTP multipart uploader for large JP2 files.

Key features:
- Streams file in chunks (no full file buffering in memory)
- Configurable retry with exponential backoff
- Connection pooling for efficiency
- Timeout handling
"""

import asyncio
from pathlib import Path
from typing import AsyncIterator, Optional

import aiohttp
import aiofiles
import structlog

from .config import settings

logger = structlog.get_logger()


class UploadError(Exception):
    """Raised when upload fails after all retries."""
    pass


async def file_chunk_generator(
    file_path: Path,
    chunk_size: int = 8388608,  # 8MB default
) -> AsyncIterator[bytes]:
    """
    Async generator that yields file chunks for streaming upload.
    
    This avoids loading the entire file into memory, which is critical
    for 40GB+ JP2 files.
    
    Args:
        file_path: Path to file to stream
        chunk_size: Size of each chunk in bytes
    
    Yields:
        Bytes chunks of the file
    """
    async with aiofiles.open(file_path, "rb") as f:
        while True:
            chunk = await f.read(chunk_size)
            if not chunk:
                break
            yield chunk


class StreamingFileReader:
    """
    Wrapper for aiohttp that provides streaming file content.
    Implements the async iterator protocol for multipart upload.
    """
    
    def __init__(self, file_path: Path, chunk_size: int):
        self.file_path = file_path
        self.chunk_size = chunk_size
        self.file_size = file_path.stat().st_size
        self._file = None
    
    async def __aenter__(self):
        self._file = await aiofiles.open(self.file_path, "rb")
        return self
    
    async def __aexit__(self, exc_type, exc_val, exc_tb):
        if self._file:
            await self._file.close()
    
    async def read(self, size: int = -1) -> bytes:
        """Read method for aiohttp compatibility."""
        if size == -1:
            size = self.chunk_size
        return await self._file.read(size)


async def upload_file_streaming(
    file_path: Path,
    downstream_url: Optional[str] = None,
    job_id: Optional[str] = None,
    metadata: Optional[dict] = None,
) -> tuple[bool, str, int]:
    """
    Upload a file using streaming multipart/form-data.
    
    This function streams the file in chunks to avoid loading the entire
    file into memory. It implements retry logic with exponential backoff.
    
    Args:
        file_path: Path to file to upload
        downstream_url: Override destination URL (default from settings)
        job_id: Job ID for logging/tracking
        metadata: Additional metadata to include in the upload
    
    Returns:
        Tuple of (success, response_message, status_code)
    
    Raises:
        UploadError: If upload fails after all retries
    """
    url = downstream_url or settings.upload.downstream_url
    chunk_size = settings.upload.chunk_size_bytes
    max_retries = settings.upload.retry_count
    retry_delay = settings.upload.retry_delay_seconds
    
    log = logger.bind(
        job_id=job_id,
        file_path=str(file_path),
        url=url,
    )
    
    if not file_path.exists():
        raise UploadError(f"File not found: {file_path}")
    
    file_size = file_path.stat().st_size
    file_name = file_path.name
    
    log.info("Starting streaming upload", file_size_mb=round(file_size / 1024 / 1024, 2))
    
    # Configure connection timeout
    timeout = aiohttp.ClientTimeout(
        total=settings.upload.timeout_seconds,
        connect=30,
        sock_read=300,  # 5 min read timeout per chunk
    )
    
    # Connection pooling
    connector = aiohttp.TCPConnector(
        limit=settings.upload.max_connections,
        limit_per_host=settings.upload.max_connections,
    )
    
    last_error = None
    
    for attempt in range(max_retries + 1):
        try:
            async with aiohttp.ClientSession(
                timeout=timeout,
                connector=connector,
            ) as session:
                
                # Create multipart form data with streaming file
                data = aiohttp.FormData()
                
                # Add metadata fields
                if job_id:
                    data.add_field("job_id", job_id)
                
                if metadata:
                    for key, value in metadata.items():
                        data.add_field(key, str(value))
                
                # Add file field with streaming content
                # Use a generator-based approach for true streaming
                async def file_sender():
                    async with aiofiles.open(file_path, "rb") as f:
                        while True:
                            chunk = await f.read(chunk_size)
                            if not chunk:
                                break
                            yield chunk
                
                data.add_field(
                    "file",
                    file_sender(),
                    filename=file_name,
                    content_type="image/jp2",
                )
                
                log.debug("Sending multipart request", attempt=attempt + 1)
                
                async with session.post(url, data=data) as response:
                    response_text = await response.text()
                    status_code = response.status
                    
                    if 200 <= status_code < 300:
                        log.info(
                            "Upload completed successfully",
                            status_code=status_code,
                            attempt=attempt + 1,
                        )
                        return True, response_text, status_code
                    
                    # Server error - may be retryable
                    if status_code >= 500:
                        last_error = f"Server error {status_code}: {response_text}"
                        log.warning(
                            "Server error, will retry",
                            status_code=status_code,
                            attempt=attempt + 1,
                            response=response_text[:200],
                        )
                    else:
                        # Client error - not retryable
                        log.error(
                            "Upload failed with client error",
                            status_code=status_code,
                            response=response_text,
                        )
                        return False, response_text, status_code
                        
        except asyncio.TimeoutError:
            last_error = "Upload timed out"
            log.warning("Upload timeout", attempt=attempt + 1)
            
        except aiohttp.ClientError as e:
            last_error = str(e)
            log.warning("Upload client error", error=str(e), attempt=attempt + 1)
            
        except Exception as e:
            last_error = str(e)
            log.error("Unexpected upload error", error=str(e), attempt=attempt + 1)
        
        # Wait before retry (exponential backoff)
        if attempt < max_retries:
            wait_time = retry_delay * (2 ** attempt)
            log.debug("Waiting before retry", wait_seconds=wait_time)
            await asyncio.sleep(wait_time)
    
    # All retries exhausted
    error_msg = f"Upload failed after {max_retries + 1} attempts: {last_error}"
    log.error("Upload failed permanently", error=error_msg)
    raise UploadError(error_msg)


async def check_downstream_health(url: Optional[str] = None) -> tuple[bool, str]:
    """
    Check if the downstream service is reachable.
    
    Args:
        url: Override URL (default uses settings)
    
    Returns:
        Tuple of (is_healthy, message)
    """
    target_url = url or settings.upload.downstream_url
    
    # Try to reach the base URL or a health endpoint
    health_url = target_url.rstrip("/upload") + "/health"
    
    timeout = aiohttp.ClientTimeout(total=10)
    
    try:
        async with aiohttp.ClientSession(timeout=timeout) as session:
            async with session.get(health_url) as response:
                if response.status < 400:
                    return True, "Downstream service is healthy"
                return False, f"Downstream returned status {response.status}"
                
    except Exception as e:
        return False, f"Cannot reach downstream: {str(e)}"
