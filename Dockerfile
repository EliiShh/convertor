# =============================================================================
# High-Performance GDAL JP2 Conversion Service
# Optimized for 5-40GB raster images
# =============================================================================


# Use official GDAL image with full drivers (includes OpenJPEG JP2)
FROM ghcr.io/osgeo/gdal:ubuntu-full-3.8.4

# Build arguments for configuration
ARG PYTHON_VERSION=3.11
ARG DEBIAN_FRONTEND=noninteractive

# Labels
LABEL maintainer="ops@example.com" \
      description="High-performance GDAL JP2 conversion microservice" \
      version="1.0.0"

# -----------------------------------------------------------------------------
# System Dependencies
# -----------------------------------------------------------------------------
RUN apt-get update && apt-get install -y --no-install-recommends \
    python${PYTHON_VERSION} \
    python${PYTHON_VERSION}-venv \
    python3-pip \
    # Performance monitoring tools (optional, useful for debugging)
    procps \
    htop \
    # Cleanup
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/* /tmp/* /var/tmp/*

# Set Python 3.11 as default
RUN update-alternatives --install /usr/bin/python3 python3 /usr/bin/python${PYTHON_VERSION} 1 \
    && update-alternatives --install /usr/bin/python python /usr/bin/python${PYTHON_VERSION} 1

# -----------------------------------------------------------------------------
# Python Application Setup
# -----------------------------------------------------------------------------
WORKDIR /app

# Create non-root user for security
RUN groupadd -r converter && useradd -r -g converter converter

# Copy requirements first for layer caching
COPY requirements.txt .
RUN pip install --no-cache-dir --upgrade pip \
    && pip install --no-cache-dir -r requirements.txt

# Copy application code
COPY app/ ./app/

# Create temp directory structure
RUN mkdir -p /tmp/conversions && chown -R converter:converter /tmp/conversions

# -----------------------------------------------------------------------------
# GDAL Performance Tuning (defaults, overridable via env)
# -----------------------------------------------------------------------------
# Cache size in MB - set to ~25% of available RAM
ENV GDAL_CACHEMAX=4096

# Number of threads for GDAL operations
ENV GDAL_NUM_THREADS=ALL_CPUS

# OpenMP threads (used by OpenJPEG)
ENV OMP_NUM_THREADS=4

# VSI cache for input file buffering
ENV VSI_CACHE=TRUE
ENV VSI_CACHE_SIZE=268435456

# JP2OpenJPEG driver optimizations
ENV GDAL_JP2OPENJPEG_BLOCK_READ_WRITE=YES

# Disable PAM (.aux.xml) file creation
ENV GDAL_PAM_ENABLED=NO

# Disable config file reading for faster startup
ENV GDAL_DRIVER_PATH=disable

# Python optimizations
ENV PYTHONDONTWRITEBYTECODE=1
ENV PYTHONUNBUFFERED=1

# -----------------------------------------------------------------------------
# Runtime Configuration
# -----------------------------------------------------------------------------
# Application settings
ENV TEMP_DIR=/tmp/conversions
ENV MAX_CONCURRENT_JOBS=2
ENV UPLOAD_TIMEOUT_SECONDS=3600
ENV UPLOAD_RETRY_COUNT=3
ENV UPLOAD_CHUNK_SIZE_BYTES=8388608

# Switch to non-root user
USER converter

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=5s --retries=3 \
    CMD python -c "import urllib.request; urllib.request.urlopen('http://localhost:8000/health')" || exit 1

# Expose port
EXPOSE 8000

# Run with uvicorn
CMD ["python", "-m", "uvicorn", "app.main:app", "--host", "0.0.0.0", "--port", "8000", "--workers", "1"]
