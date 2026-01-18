"""
High-Performance GDAL JP2 Conversion Microservice

FastAPI-based service for converting large raster images (5-40GB) to JPEG2000.
Optimized for Kubernetes deployment with horizontal scaling.

Endpoints:
    POST /convert     - Submit a conversion job
    GET  /health      - Health check
    GET  /ready       - Readiness check  
    GET  /metrics     - Prometheus metrics
    GET  /jobs/{id}   - Get job status
"""

import asyncio
import time
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Optional

import structlog
from fastapi import FastAPI, HTTPException, BackgroundTasks
from pydantic import BaseModel, Field, field_validator
from prometheus_client import Counter, Histogram, Gauge, generate_latest, CONTENT_TYPE_LATEST
from starlette.responses import Response

from .config import settings
from .converter import (
    ConversionJob,
    ConversionStatus,
    ConversionResult,
    create_conversion_job,
    run_conversion,
    cleanup_job_files,
    validate_input_file,
)
from .uploader import upload_file_streaming, UploadError

# =============================================================================
# Logging Setup
# =============================================================================

structlog.configure(
    processors=[
        structlog.stdlib.filter_by_level,
        structlog.stdlib.add_logger_name,
        structlog.stdlib.add_log_level,
        structlog.processors.TimeStamper(fmt="iso"),
        structlog.processors.JSONRenderer(),
    ],
    wrapper_class=structlog.stdlib.BoundLogger,
    context_class=dict,
    logger_factory=structlog.stdlib.LoggerFactory(),
    cache_logger_on_first_use=True,
)

logger = structlog.get_logger()

# =============================================================================
# Prometheus Metrics
# =============================================================================

CONVERSION_DURATION = Histogram(
    "conversion_duration_seconds",
    "Time spent converting images",
    buckets=[30, 60, 120, 300, 600, 900, 1200, 1800, 3600],
)

CONVERSION_FILE_SIZE = Histogram(
    "conversion_input_size_bytes",
    "Size of input files in bytes",
    buckets=[1e8, 5e8, 1e9, 5e9, 1e10, 2e10, 4e10],  # 100MB to 40GB
)

UPLOAD_DURATION = Histogram(
    "upload_duration_seconds",
    "Time spent uploading files",
    buckets=[10, 30, 60, 120, 300, 600, 1200],
)

ACTIVE_CONVERSIONS = Gauge(
    "active_conversions",
    "Number of currently running conversions",
)

CONVERSION_TOTAL = Counter(
    "conversion_total",
    "Total number of conversions",
    ["status"],
)

UPLOAD_TOTAL = Counter(
    "upload_total",
    "Total number of uploads",
    ["status"],
)

# =============================================================================
# Concurrency Control
# =============================================================================

# Semaphore limits concurrent conversions to prevent CPU oversubscription
conversion_semaphore: asyncio.Semaphore = None

# Track active jobs
active_jobs: dict[str, ConversionJob] = {}
completed_jobs: dict[str, ConversionJob] = {}

# =============================================================================
# Request/Response Models
# =============================================================================

class ConversionRequest(BaseModel):
    """Request to convert an image to JP2."""
    
    input_path: str = Field(
        ...,
        description="Filesystem path to input raster image",
        examples=["/mnt/data/input/large_image.tif"],
    )
    
    downstream_url: Optional[str] = Field(
        default=None,
        description="Override downstream URL for this request",
    )
    
    # Optional conversion parameters
    quality: Optional[int] = Field(
        default=None,
        ge=1,
        le=100,
        description="JP2 compression quality (1-100, lower = faster/smaller)",
    )
    
    tile_size: Optional[int] = Field(
        default=None,
        ge=256,
        le=4096,
        description="Tile size for JP2 encoding (must be >= 1024 for requirements)",
    )
    
    # Metadata to pass to downstream
    metadata: Optional[dict] = Field(
        default=None,
        description="Additional metadata to include in upload",
    )
    
    @field_validator("input_path")
    @classmethod
    def validate_path(cls, v):
        path = Path(v)
        if not path.is_absolute():
            raise ValueError("input_path must be an absolute path")
        return v


class ConversionResponse(BaseModel):
    """Response from conversion endpoint."""
    
    job_id: str
    status: str
    message: str
    input_path: str
    input_size_bytes: Optional[int] = None


class JobStatusResponse(BaseModel):
    """Status of a conversion job."""
    
    job_id: str
    status: str
    input_path: str
    input_size_bytes: int
    output_size_bytes: Optional[int] = None
    output_path: Optional[str] = None  # Path to output file (when keep_output=True)
    started_at: Optional[float] = None
    completed_at: Optional[float] = None
    duration_seconds: Optional[float] = None
    error_message: Optional[str] = None


class HealthResponse(BaseModel):
    """Health check response."""
    
    status: str
    active_jobs: int
    max_concurrent_jobs: int
    temp_dir_available: bool
    gdal_version: Optional[str] = None
    skip_upload: bool = False
    keep_output: bool = False


# =============================================================================
# Background Task: Full Pipeline
# =============================================================================

async def run_conversion_pipeline(
    job: ConversionJob,
    downstream_url: Optional[str],
    metadata: Optional[dict],
) -> None:
    """
    Execute the full conversion + upload pipeline.
    
    This runs as a background task to allow immediate response to client.
    
    Steps:
    1. Run GDAL conversion
    2. Stream upload to downstream service
    3. Cleanup temporary files
    """
    log = logger.bind(job_id=job.job_id)
    
    async with conversion_semaphore:
        ACTIVE_CONVERSIONS.inc()
        active_jobs[job.job_id] = job
        
        try:
            # Step 1: Convert
            log.info("Starting pipeline: conversion phase")
            result = await run_conversion(job)
            
            CONVERSION_DURATION.observe(result.duration_seconds)
            CONVERSION_FILE_SIZE.observe(job.input_size_bytes)
            
            if not result.success:
                CONVERSION_TOTAL.labels(status="failed").inc()
                log.error("Pipeline failed at conversion", error=job.error_message)
                return
            
            CONVERSION_TOTAL.labels(status="success").inc()
            
            # Step 2: Upload (skippable for testing)
            if settings.conversion.skip_upload:
                log.info("Skipping upload (SKIP_UPLOAD=True)")
                UPLOAD_TOTAL.labels(status="skipped").inc()
                
                # Optionally keep output file for inspection
                if settings.conversion.keep_output and result.output_path:
                    import shutil
                    settings.conversion.output_dir.mkdir(parents=True, exist_ok=True)
                    final_path = settings.conversion.output_dir / result.output_path.name
                    shutil.move(str(result.output_path), str(final_path))
                    job.output_path = final_path  # Update path to kept file
                    log.info("Output file kept", output_path=str(final_path))
            else:
                log.info("Starting pipeline: upload phase")
                upload_start = time.time()
                
                try:
                    success, response, status_code = await upload_file_streaming(
                        file_path=result.output_path,
                        downstream_url=downstream_url,
                        job_id=job.job_id,
                        metadata=metadata,
                    )
                    
                    upload_duration = time.time() - upload_start
                    UPLOAD_DURATION.observe(upload_duration)
                    
                    if success:
                        UPLOAD_TOTAL.labels(status="success").inc()
                        log.info(
                            "Pipeline completed successfully",
                            upload_duration_seconds=round(upload_duration, 2),
                        )
                    else:
                        UPLOAD_TOTAL.labels(status="failed").inc()
                        job.status = ConversionStatus.FAILED
                        job.error_message = f"Upload failed: {response}"
                        log.error("Pipeline failed at upload", response=response)
                        
                except UploadError as e:
                    UPLOAD_TOTAL.labels(status="failed").inc()
                    job.status = ConversionStatus.FAILED
                    job.error_message = str(e)
                    log.error("Pipeline failed at upload", error=str(e))
            
        finally:
            # Step 3: Cleanup (skip if keeping output)
            if not (settings.conversion.skip_upload and settings.conversion.keep_output):
                cleanup_job_files(job)
            
            # Move job to completed
            active_jobs.pop(job.job_id, None)
            completed_jobs[job.job_id] = job
            
            # Limit completed job history
            if len(completed_jobs) > 1000:
                oldest = next(iter(completed_jobs))
                completed_jobs.pop(oldest)
            
            ACTIVE_CONVERSIONS.dec()


# =============================================================================
# Application Lifecycle
# =============================================================================

@asynccontextmanager
async def lifespan(app: FastAPI):
    """Application startup and shutdown."""
    global conversion_semaphore
    
    # Initialize semaphore for concurrency control
    conversion_semaphore = asyncio.Semaphore(settings.conversion.max_concurrent_jobs)
    
    logger.info(
        "Starting GDAL JP2 conversion service",
        max_concurrent_jobs=settings.conversion.max_concurrent_jobs,
        temp_dir=str(settings.conversion.temp_dir),
        gdal_cache_mb=settings.gdal.cache_max_mb,
    )
    
    yield
    
    logger.info("Shutting down service")


# =============================================================================
# FastAPI Application
# =============================================================================

app = FastAPI(
    title="GDAL JP2 Conversion Service",
    description="High-performance image conversion microservice for large raster files",
    version="1.0.0",
    lifespan=lifespan,
)


@app.post("/convert", response_model=ConversionResponse)
async def convert_image(
    request: ConversionRequest,
    background_tasks: BackgroundTasks,
):
    """
    Submit an image for conversion to JP2 format.
    
    The conversion runs asynchronously. Use GET /jobs/{job_id} to check status.
    After successful conversion, the JP2 file is streamed to the downstream service.
    """
    log = logger.bind(input_path=request.input_path)
    
    # Check capacity
    if conversion_semaphore.locked() and len(active_jobs) >= settings.conversion.max_concurrent_jobs:
        raise HTTPException(
            status_code=503,
            detail=f"At capacity: {len(active_jobs)} active jobs. Try again later.",
        )
    
    # Validate input file
    input_path = Path(request.input_path)
    is_valid, error_msg, file_size = await validate_input_file(input_path)
    
    if not is_valid:
        raise HTTPException(status_code=400, detail=error_msg)
    
    # Create job
    job = create_conversion_job(
        input_path=input_path,
        quality=request.quality,
        block_size=request.tile_size,
    )
    
    log.info(
        "Accepted conversion request",
        job_id=job.job_id,
        file_size_gb=round(file_size / 1024 / 1024 / 1024, 2),
    )
    
    # Start background pipeline
    background_tasks.add_task(
        run_conversion_pipeline,
        job=job,
        downstream_url=request.downstream_url,
        metadata=request.metadata,
    )
    
    return ConversionResponse(
        job_id=job.job_id,
        status="accepted",
        message="Conversion started. Use GET /jobs/{job_id} to check status.",
        input_path=request.input_path,
        input_size_bytes=file_size,
    )


@app.get("/jobs/{job_id}", response_model=JobStatusResponse)
async def get_job_status(job_id: str):
    """Get the status of a conversion job."""
    
    # Check active jobs first
    if job_id in active_jobs:
        job = active_jobs[job_id]
    elif job_id in completed_jobs:
        job = completed_jobs[job_id]
    else:
        raise HTTPException(status_code=404, detail=f"Job not found: {job_id}")
    
    duration = None
    if job.started_at and job.completed_at:
        duration = job.completed_at - job.started_at
    elif job.started_at:
        duration = time.time() - job.started_at
    
    return JobStatusResponse(
        job_id=job.job_id,
        status=job.status.value,
        input_path=str(job.input_path),
        input_size_bytes=job.input_size_bytes,
        output_size_bytes=job.output_size_bytes,
        output_path=str(job.output_path) if job.output_path else None,
        started_at=job.started_at,
        completed_at=job.completed_at,
        duration_seconds=round(duration, 2) if duration else None,
        error_message=job.error_message,
    )


@app.get("/health", response_model=HealthResponse)
async def health_check():
    """
    Liveness probe. Returns 200 if service is running.
    """
    # Check temp directory is accessible
    temp_available = settings.conversion.temp_dir.exists()
    
    # Get GDAL version
    gdal_version = None
    try:
        from osgeo import gdal
        gdal_version = gdal.__version__
    except Exception:
        pass
    
    return HealthResponse(
        status="healthy",
        active_jobs=len(active_jobs),
        max_concurrent_jobs=settings.conversion.max_concurrent_jobs,
        temp_dir_available=temp_available,
        gdal_version=gdal_version,
        skip_upload=settings.conversion.skip_upload,
        keep_output=settings.conversion.keep_output,
    )


@app.get("/ready")
async def readiness_check():
    """
    Readiness probe. Returns 200 if service can accept requests.
    """
    # Check we have capacity
    if len(active_jobs) >= settings.conversion.max_concurrent_jobs:
        raise HTTPException(
            status_code=503,
            detail="At capacity",
        )
    
    # Check temp directory
    if not settings.conversion.temp_dir.exists():
        raise HTTPException(
            status_code=503,
            detail="Temp directory not available",
        )
    
    return {"status": "ready"}


@app.get("/metrics")
async def metrics():
    """Prometheus metrics endpoint."""
    return Response(
        content=generate_latest(),
        media_type=CONTENT_TYPE_LATEST,
    )


@app.get("/")
async def root():
    """Root endpoint with service info."""
    return {
        "service": "gdal-jp2-converter",
        "version": "1.0.0",
        "docs": "/docs",
        "health": "/health",
        "metrics": "/metrics",
    }
