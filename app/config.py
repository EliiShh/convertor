"""
Configuration management for the GDAL JP2 Conversion Service.
All settings are loaded from environment variables with sensible defaults.
"""

import os
from pathlib import Path
from pydantic_settings import BaseSettings
from pydantic import Field, field_validator


class GDALSettings(BaseSettings):
    """GDAL-specific performance tuning settings."""
    
    # Cache size in MB (set to ~25% of available RAM)
    cache_max_mb: int = Field(default=4096, alias="GDAL_CACHEMAX")
    
    # Number of threads for GDAL operations
    num_threads: str = Field(default="ALL_CPUS", alias="GDAL_NUM_THREADS")
    
    # VSI cache size in bytes (256MB default)
    vsi_cache_size: int = Field(default=268435456, alias="VSI_CACHE_SIZE")
    
    class Config:
        env_prefix = ""
        populate_by_name = True


class JP2Settings(BaseSettings):
    """JP2 encoding settings for optimal speed/quality balance."""
    
    # Compression quality (1-100, lower = faster/smaller)
    # Upgraded from 25 to 45 for much better quality while maintaining good speed
    quality: int = Field(default=45, ge=1, le=100)
    
    # Tile dimensions (must be >= 1024 per requirements)
    block_x_size: int = Field(default=1024, ge=256)
    block_y_size: int = Field(default=1024, ge=256)
    
    # Lossy compression (faster than lossless)
    reversible: bool = Field(default=False)
    
    # YCbCr 4:2:0 subsampling for RGB images (significant speedup)
    ycbcr420: bool = Field(default=True)
    
    # Number of resolution levels (6 = optimal for most cases, creates image pyramid)
    num_resolution_levels: int = Field(default=6, ge=0)
    
    # Progressive encoding order (LRCP = Layer-Resolution-Component-Position)
    # Enables progressive loading and faster preview rendering
    progression_order: str = Field(default="LRCP")
    
    # Codeblock dimensions for parallel encoding/decoding
    codeblock_width: int = Field(default=64, ge=32, le=1024)
    codeblock_height: int = Field(default=64, ge=32, le=1024)


class ConversionSettings(BaseSettings):
    """Conversion job settings."""
    
    # Temporary directory for output files (must be local SSD, not NFS!)
    temp_dir: Path = Field(default=Path("/tmp/conversions"), alias="TEMP_DIR")
    
    # Maximum concurrent conversion jobs per pod
    max_concurrent_jobs: int = Field(default=2, ge=1, le=16, alias="MAX_CONCURRENT_JOBS")
    
    # Timeout for conversion in seconds (2 hours default for 40GB files)
    conversion_timeout_seconds: int = Field(default=7200, alias="CONVERSION_TIMEOUT_SECONDS")
    
    # Skip upload step (for local testing without downstream service)
    skip_upload: bool = Field(default=False, alias="SKIP_UPLOAD")
    
    # Keep output file after conversion (for local testing/debugging)
    keep_output: bool = Field(default=False, alias="KEEP_OUTPUT")
    
    # Output directory for keeping files (only used if keep_output=True)
    output_dir: Path = Field(default=Path("/tmp/output"), alias="OUTPUT_DIR")
    
    @field_validator("temp_dir", mode="before")
    @classmethod
    def create_temp_dir(cls, v):
        path = Path(v)
        path.mkdir(parents=True, exist_ok=True)
        return path


class UploadSettings(BaseSettings):
    """HTTP upload settings for downstream service."""
    
    # Downstream service URL
    downstream_url: str = Field(default="http://downstream-service/upload", alias="DOWNSTREAM_URL")
    
    # Chunk size for streaming upload (8MB default)
    chunk_size_bytes: int = Field(default=8388608, ge=1048576, alias="UPLOAD_CHUNK_SIZE_BYTES")
    
    # Upload timeout in seconds
    timeout_seconds: int = Field(default=3600, alias="UPLOAD_TIMEOUT_SECONDS")
    
    # Retry configuration
    retry_count: int = Field(default=3, ge=0, alias="UPLOAD_RETRY_COUNT")
    retry_delay_seconds: float = Field(default=5.0, alias="UPLOAD_RETRY_DELAY_SECONDS")
    
    # Connection pool settings
    max_connections: int = Field(default=10, alias="UPLOAD_MAX_CONNECTIONS")


class Settings(BaseSettings):
    """Root settings container."""
    
    # Nested settings
    gdal: GDALSettings = Field(default_factory=GDALSettings)
    jp2: JP2Settings = Field(default_factory=JP2Settings)
    conversion: ConversionSettings = Field(default_factory=ConversionSettings)
    upload: UploadSettings = Field(default_factory=UploadSettings)
    
    # Application settings
    app_name: str = "gdal-jp2-converter"
    log_level: str = Field(default="INFO", alias="LOG_LEVEL")
    
    class Config:
        env_nested_delimiter = "__"


# Global settings instance
settings = Settings()


def get_gdal_config_options() -> dict[str, str]:
    """
    Get GDAL configuration options as a dictionary.
    These should be set via gdal.SetConfigOption() before any conversion.
    """
    return {
        "GDAL_CACHEMAX": str(settings.gdal.cache_max_mb),
        "GDAL_NUM_THREADS": settings.gdal.num_threads,
        "VSI_CACHE": "TRUE",
        "VSI_CACHE_SIZE": str(settings.gdal.vsi_cache_size),
        "GDAL_PAM_ENABLED": "NO",
        "CPL_VSIL_CURL_ALLOWED_EXTENSIONS": ".tif,.tiff,.TIF,.TIFF",
        # I/O optimization - skip directory listing on file open (faster)
        "GDAL_DISABLE_READDIR_ON_OPEN": "EMPTY_DIR",
        # Use temp files for random write operations (more efficient)
        "CPL_VSIL_USE_TEMP_FILE_FOR_RANDOM_WRITE": "YES",
        # Swath size for large file processing (256MB for 40GB files)
        "GDAL_SWATH_SIZE": "268435456",
        # Enable direct I/O when possible (bypass OS cache for large files)
        "GTIFF_DIRECT_IO": "YES",
    }


def get_jp2_creation_options() -> list[str]:
    """
    Get JP2OpenJPEG creation options for gdal_translate.
    Returns list of -co KEY=VALUE strings.
    """
    options = [
        f"QUALITY={settings.jp2.quality}",
        f"BLOCKXSIZE={settings.jp2.block_x_size}",
        f"BLOCKYSIZE={settings.jp2.block_y_size}",
        f"REVERSIBLE={'YES' if settings.jp2.reversible else 'NO'}",
        f"YCBCR420={'YES' if settings.jp2.ycbcr420 else 'NO'}",
        f"NUM_THREADS={settings.gdal.num_threads}",
        # Progressive encoding for faster previews
        f"PROGRESSION={settings.jp2.progression_order}",
        # Codeblock dimensions for parallel processing
        f"CODEBLOCK_WIDTH={settings.jp2.codeblock_width}",
        f"CODEBLOCK_HEIGHT={settings.jp2.codeblock_height}",
    ]
    
    if settings.jp2.num_resolution_levels > 0:
        options.append(f"RESOLUTIONS={settings.jp2.num_resolution_levels}")
    
    return options
