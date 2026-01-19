"""
GDAL-based image conversion to JP2 format.
Optimized for very large raster images (5-40GB).

Key optimizations:
- Adaptive quality (40-55) based on file size for optimal quality/speed balance
- Resolution pyramids (6 levels) for fast multi-scale access
- Progressive encoding (LRCP) for faster preview rendering
- Tiled output (512-2048 based on file size) for parallel encoding
- Multi-threaded processing via OpenJPEG
- Enhanced I/O with GDAL configuration optimizations
- Local SSD temp storage only
"""

import asyncio
import os
import shutil
import subprocess
import tempfile
import time
import uuid
from dataclasses import dataclass, field
from enum import Enum
from pathlib import Path
from typing import Optional

import structlog

from .config import settings, get_gdal_config_options, get_jp2_creation_options

logger = structlog.get_logger()


class ConversionStatus(str, Enum):
    """Status of a conversion job."""
    PENDING = "pending"
    RUNNING = "running"
    COMPLETED = "completed"
    FAILED = "failed"
    CANCELLED = "cancelled"


@dataclass
class ConversionJob:
    """Represents a single image conversion job."""
    job_id: str
    input_path: Path
    output_path: Optional[Path] = None
    status: ConversionStatus = ConversionStatus.PENDING
    started_at: Optional[float] = None
    completed_at: Optional[float] = None
    error_message: Optional[str] = None
    input_size_bytes: int = 0
    output_size_bytes: int = 0
    
    # Custom conversion parameters (optional overrides)
    quality: Optional[int] = None
    block_size: Optional[int] = None


@dataclass
class ConversionResult:
    """Result of a conversion operation."""
    success: bool
    job: ConversionJob
    duration_seconds: float = 0.0
    output_path: Optional[Path] = None


def get_adaptive_quality_settings(file_size_bytes: int) -> tuple[int, int]:
    """
    Determine optimal quality and block size based on input file size.
    
    Larger files benefit from larger block sizes and can tolerate slightly
    lower quality for speed, while smaller files can use higher quality.
    
    Args:
        file_size_bytes: Size of input file in bytes
    
    Returns:
        Tuple of (quality, block_size)
    """
    # Convert to GB for easier thresholds
    size_gb = file_size_bytes / (1024 ** 3)
    
    if size_gb > 20:  # Very large files (>20GB)
        # Prioritize speed and memory efficiency
        return 40, 2048
    elif size_gb > 5:  # Large files (5-20GB)
        # Balance quality and speed
        return 45, 1024
    elif size_gb > 1:  # Medium files (1-5GB)
        # Good quality
        return 50, 1024
    else:  # Small files (<1GB)
        # Maximum quality, smaller blocks
        return 55, 512



def build_gdal_translate_command(
    input_path: Path,
    output_path: Path,
    quality: Optional[int] = None,
    block_size: Optional[int] = None,
) -> list[str]:
    """
    Build the gdal_translate command with optimized settings.
    
    Equivalent shell command (example with default settings):
    
        gdal_translate -of JP2OpenJPEG \
            -co QUALITY=45 \
            -co BLOCKXSIZE=1024 \
            -co BLOCKYSIZE=1024 \
            -co NUM_THREADS=ALL_CPUS \
            -co REVERSIBLE=NO \
            -co YCBCR420=YES \
            -co RESOLUTIONS=6 \
            -co PROGRESSION=LRCP \
            -co CODEBLOCK_WIDTH=64 \
            -co CODEBLOCK_HEIGHT=64 \
            input.tif output.jp2
    
    Args:
        input_path: Path to input raster file
        output_path: Path for output JP2 file
        quality: Override default quality (1-100, higher = better quality)
        block_size: Override default tile size
    
    Returns:
        Command as list of strings for subprocess
    """
    cmd = [
        "gdal_translate",
        "-of", "JP2OpenJPEG",
    ]
    
    # Get base creation options from config
    creation_options = get_jp2_creation_options()
    
    # Apply overrides if provided
    if quality is not None:
        creation_options = [
            opt for opt in creation_options if not opt.startswith("QUALITY=")
        ]
        creation_options.append(f"QUALITY={quality}")
    
    if block_size is not None:
        creation_options = [
            opt for opt in creation_options 
            if not opt.startswith("BLOCKXSIZE=") and not opt.startswith("BLOCKYSIZE=")
        ]
        creation_options.extend([
            f"BLOCKXSIZE={block_size}",
            f"BLOCKYSIZE={block_size}",
        ])
    
    # Add creation options as -co KEY=VALUE
    for opt in creation_options:
        cmd.extend(["-co", opt])
    
    # Input and output paths
    cmd.append(str(input_path))
    cmd.append(str(output_path))
    
    return cmd


def get_gdal_environment() -> dict[str, str]:
    """
    Get environment variables for GDAL subprocess.
    Merges current environment with GDAL-specific optimizations.
    """
    env = os.environ.copy()
    env.update(get_gdal_config_options())
    return env


async def validate_input_file(input_path: Path) -> tuple[bool, str, int]:
    """
    Validate that the input file exists and is a supported raster format.
    
    Returns:
        Tuple of (is_valid, error_message, file_size_bytes)
    """
    if not input_path.exists():
        return False, f"Input file does not exist: {input_path}", 0
    
    if not input_path.is_file():
        return False, f"Input path is not a file: {input_path}", 0
    
    file_size = input_path.stat().st_size
    
    # Quick validation using gdalinfo
    try:
        result = await asyncio.create_subprocess_exec(
            "gdalinfo", "-json", str(input_path),
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            env=get_gdal_environment(),
        )
        stdout, stderr = await asyncio.wait_for(
            result.communicate(),
            timeout=60.0  # 1 minute timeout for gdalinfo
        )
        
        if result.returncode != 0:
            return False, f"Invalid raster file: {stderr.decode()}", file_size
        
        return True, "", file_size
        
    except asyncio.TimeoutError:
        return False, "Timeout validating input file", file_size
    except Exception as e:
        return False, f"Error validating input file: {str(e)}", file_size


async def run_conversion(job: ConversionJob) -> ConversionResult:
    """
    Execute GDAL conversion for a single job.
    
    This function runs gdal_translate in a subprocess and monitors its progress.
    The conversion runs on local SSD storage only (settings.conversion.temp_dir).
    
    Args:
        job: ConversionJob with input_path set
    
    Returns:
        ConversionResult with success status and output path
    """
    log = logger.bind(job_id=job.job_id, input_path=str(job.input_path))
    log.info("Starting conversion")
    
    job.status = ConversionStatus.RUNNING
    job.started_at = time.time()
    
    # Create unique output filename in temp directory
    output_filename = f"{job.job_id}.jp2"
    output_path = settings.conversion.temp_dir / output_filename
    job.output_path = output_path
    
    try:
        # Use adaptive quality settings if not explicitly set
        quality = job.quality
        block_size = job.block_size
        
        if quality is None or block_size is None:
            adaptive_quality, adaptive_block_size = get_adaptive_quality_settings(job.input_size_bytes)
            if quality is None:
                quality = adaptive_quality
                log.info("Using adaptive quality", quality=quality, file_size_mb=round(job.input_size_bytes / 1024 / 1024, 2))
            if block_size is None:
                block_size = adaptive_block_size
                log.info("Using adaptive block size", block_size=block_size, file_size_mb=round(job.input_size_bytes / 1024 / 1024, 2))
        
        # Build command
        cmd = build_gdal_translate_command(
            input_path=job.input_path,
            output_path=output_path,
            quality=quality,
            block_size=block_size,
        )
        
        log.info("Executing gdal_translate", command=" ".join(cmd))
        
        # Run conversion subprocess
        process = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            env=get_gdal_environment(),
        )
        
        # Wait with timeout
        try:
            stdout, stderr = await asyncio.wait_for(
                process.communicate(),
                timeout=settings.conversion.conversion_timeout_seconds,
            )
        except asyncio.TimeoutError:
            process.kill()
            await process.wait()
            raise TimeoutError(
                f"Conversion timed out after {settings.conversion.conversion_timeout_seconds}s"
            )
        
        # Check result
        if process.returncode != 0:
            error_msg = stderr.decode().strip()
            raise RuntimeError(f"gdal_translate failed: {error_msg}")
        
        # Verify output exists and has size
        if not output_path.exists():
            raise RuntimeError("Output file was not created")
        
        job.output_size_bytes = output_path.stat().st_size
        if job.output_size_bytes == 0:
            raise RuntimeError("Output file is empty")
        
        # Success
        job.status = ConversionStatus.COMPLETED
        job.completed_at = time.time()
        duration = job.completed_at - job.started_at
        
        log.info(
            "Conversion completed",
            duration_seconds=round(duration, 2),
            input_size_mb=round(job.input_size_bytes / 1024 / 1024, 2),
            output_size_mb=round(job.output_size_bytes / 1024 / 1024, 2),
            compression_ratio=round(job.input_size_bytes / job.output_size_bytes, 2) if job.output_size_bytes > 0 else 0,
        )
        
        return ConversionResult(
            success=True,
            job=job,
            duration_seconds=duration,
            output_path=output_path,
        )
        
    except Exception as e:
        job.status = ConversionStatus.FAILED
        job.error_message = str(e)
        job.completed_at = time.time()
        duration = job.completed_at - job.started_at if job.started_at else 0
        
        log.error("Conversion failed", error=str(e), duration_seconds=round(duration, 2))
        
        # Cleanup partial output
        if output_path.exists():
            try:
                output_path.unlink()
            except Exception:
                pass
        
        return ConversionResult(
            success=False,
            job=job,
            duration_seconds=duration,
        )


def cleanup_job_files(job: ConversionJob) -> None:
    """
    Clean up all temporary files associated with a conversion job.
    Call this after successful upload or on failure.
    """
    log = logger.bind(job_id=job.job_id)
    
    if job.output_path and job.output_path.exists():
        try:
            job.output_path.unlink()
            log.debug("Cleaned up output file", path=str(job.output_path))
        except Exception as e:
            log.warning("Failed to cleanup output file", path=str(job.output_path), error=str(e))


def create_conversion_job(
    input_path: str | Path,
    quality: Optional[int] = None,
    block_size: Optional[int] = None,
) -> ConversionJob:
    """
    Create a new conversion job.
    
    Args:
        input_path: Path to input raster file
        quality: Optional quality override (1-100)
        block_size: Optional tile size override
    
    Returns:
        New ConversionJob instance
    """
    input_path = Path(input_path)
    
    job = ConversionJob(
        job_id=str(uuid.uuid4()),
        input_path=input_path,
        quality=quality,
        block_size=block_size,
    )
    
    if input_path.exists():
        job.input_size_bytes = input_path.stat().st_size
    
    return job
