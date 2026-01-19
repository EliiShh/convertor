# ==============================================================================
# GDAL JP2 Conversion Service - .NET 6 + Kakadu
# ==============================================================================
# Stage 1: Build the .NET application
FROM mcr.microsoft.com/dotnet/sdk:6.0 AS build
WORKDIR /src

# Copy project files
COPY src/ConvertorGDAL.Api/ConvertorGDAL.Api.csproj ./ConvertorGDAL.Api/
RUN dotnet restore ConvertorGDAL.Api/ConvertorGDAL.Api.csproj

# Copy source and build
COPY src/ConvertorGDAL.Api/ ./ConvertorGDAL.Api/
RUN dotnet publish ConvertorGDAL.Api/ConvertorGDAL.Api.csproj -c Release -o /app --no-restore

# ==============================================================================
# Stage 2: Runtime with your GDAL+Kakadu base image
# ==============================================================================
# IMPORTANT: Replace with your actual GDAL+Kakadu image
# FROM your-registry/gdal3.4.0-dotnet6-kakadu6:latest
FROM mcr.microsoft.com/dotnet/aspnet:6.0 AS runtime

# Install GDAL (for demo - your image should already have GDAL+Kakadu)
# Uncomment below if using the demo aspnet:6.0 image
# RUN apt-get update && apt-get install -y --no-install-recommends \
#     libgdal-dev \
#     && rm -rf /var/lib/apt/lists/*

WORKDIR /app

# Copy built application
COPY --from=build /app .

# Create temp directories
RUN mkdir -p /tmp/conversions /tmp/output

# Environment variables
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

# GDAL configuration
ENV GDAL_CACHEMAX=4096
ENV GDAL_NUM_THREADS=ALL_CPUS
ENV VSI_CACHE=TRUE
ENV VSI_CACHE_SIZE=268435456
ENV GDAL_SWATH_SIZE=268435456
ENV GDAL_DISABLE_READDIR_ON_OPEN=EMPTY_DIR
ENV CPL_VSIL_USE_TEMP_FILE_FOR_RANDOM_WRITE=YES
ENV GTIFF_DIRECT_IO=YES
ENV GDAL_PAM_ENABLED=NO

# Conversion settings
ENV Conversion__TempDir=/tmp/conversions
ENV Conversion__OutputDir=/tmp/output
ENV Conversion__MaxConcurrentJobs=2
ENV Conversion__TimeoutSeconds=7200

# JP2 settings (lossless)
ENV Jp2__Quality=100
ENV Jp2__Reversible=true
ENV Jp2__BlockXSize=1024
ENV Jp2__BlockYSize=1024
ENV Jp2__UseLazyCoding=true

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=5s --retries=3 \
    CMD curl -f http://localhost:8080/health || exit 1

EXPOSE 8080

ENTRYPOINT ["dotnet", "ConvertorGDAL.Api.dll"]
