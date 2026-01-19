# GDAL JP2 Converter - C# / .NET 6 / Kakadu

High-performance microservice for converting large raster images to lossless JPEG2000.

## 🚀 Key Features

- **Kakadu JP2KAK Driver** - 2-5x faster than OpenJPEG
- **Lossless Compression** - Zero quality loss (REVERSIBLE=YES)
- **Lazy Coding Mode** - Cmodes=BYPASS for faster encoding
- **.NET 6** - High-performance runtime with ThreadPool
- **Kubernetes-ready** - Health probes, HPA, Prometheus metrics

## 📦 Requirements

- Docker image with GDAL 3.4.0 + .NET 6 + Kakadu 6
- Or: Build from Dockerfile (requires Kakadu license)

## 🛠️ Quick Start

### Local Development

```bash
# Restore packages
dotnet restore

# Run
dotnet run --project src/ConvertorGDAL.Api

# Test
curl http://localhost:5000/health
```

### Docker

```bash
# Build
docker build -t gdal-converter-csharp .

# Run
docker-compose up
```

### Kubernetes

```bash
# Deploy
kubectl apply -f k8s/

# Check status
kubectl get pods -l app=gdal-converter
```

## 📡 API Endpoints

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/convert` | POST | Submit conversion job |
| `/jobs/{id}` | GET | Get job status |
| `/health` | GET | Liveness probe |
| `/ready` | GET | Readiness probe |
| `/metrics` | GET | Prometheus metrics |
| `/swagger` | GET | API documentation |

### Example: Convert an Image

```bash
curl -X POST http://localhost:8080/convert \
  -H "Content-Type: application/json" \
  -d '{
    "inputPath": "/data/input/large_image.tif"
  }'
```

Response:
```json
{
  "jobId": "a1b2c3d4-...",
  "status": "accepted",
  "message": "Conversion started. Use GET /jobs/{job_id} to check status.",
  "inputPath": "/data/input/large_image.tif",
  "inputSizeBytes": 42949672960
}
```

## ⚡ Performance Settings

| Setting | Value | Description |
|---------|-------|-------------|
| `Jp2__Quality` | 100 | Lossless mode |
| `Jp2__Reversible` | true | Lossless DWT |
| `Jp2__UseLazyCoding` | true | BYPASS mode (faster) |
| `Jp2__BlockXSize` | 1024 | Tile size |
| `GDAL_NUM_THREADS` | ALL_CPUS | Use all CPU cores |
| `GDAL_CACHEMAX` | 4096 | 4GB cache |

## 📊 Prometheus Metrics

- `conversion_duration_seconds` - Conversion time histogram
- `conversion_input_size_bytes` - Input file size histogram
- `upload_duration_seconds` - Upload time histogram
- `active_conversions` - Current active jobs gauge
- `conversion_total` - Total conversions counter (by status)
- `upload_total` - Total uploads counter (by status)

## 🔧 Environment Variables

```bash
# GDAL Performance
GDAL_CACHEMAX=4096
GDAL_NUM_THREADS=ALL_CPUS

# Conversion
Conversion__TempDir=/tmp/conversions
Conversion__MaxConcurrentJobs=2
Conversion__SkipUpload=false
Conversion__KeepOutput=false

# JP2 (Lossless)
Jp2__Quality=100
Jp2__Reversible=true
Jp2__UseLazyCoding=true

# Upload
Upload__DownstreamUrl=http://downstream-service/upload
```

## 📁 Project Structure

```
ConvertorGDAL.CSharp/
├── src/ConvertorGDAL.Api/
│   ├── Configuration/     # Settings classes
│   ├── Endpoints/         # API endpoints
│   ├── Models/            # DTOs and entities
│   ├── Services/          # Business logic
│   └── Program.cs         # Entry point
├── k8s/                   # Kubernetes manifests
├── Dockerfile
└── docker-compose.yaml
```

## 🐳 Using Your GDAL+Kakadu Image

Edit `Dockerfile` and replace:

```dockerfile
# FROM mcr.microsoft.com/dotnet/aspnet:6.0 AS runtime
FROM your-registry/gdal3.4.0-dotnet6-kakadu6:latest AS runtime
```
