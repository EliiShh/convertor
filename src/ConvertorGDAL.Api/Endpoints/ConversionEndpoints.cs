using Microsoft.Extensions.Options;
using ConvertorGDAL.Api.Configuration;
using ConvertorGDAL.Api.Models;
using ConvertorGDAL.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Prometheus;

namespace ConvertorGDAL.Api.Endpoints;

/// <summary>
/// API Endpoints for conversion service.
/// </summary>
public static class ConversionEndpoints
{
    public static void MapConversionEndpoints(this WebApplication app)
    {
        // POST /convert - Submit a conversion job
        app.MapPost("/convert", SubmitConversion)
            .WithName("SubmitConversion")
            .Produces<ConversionResponse>(StatusCodes.Status202Accepted)
            .Produces<ProblemDetails>(StatusCodes.Status400BadRequest)
            .Produces<ProblemDetails>(StatusCodes.Status503ServiceUnavailable);

        // GET /jobs/{jobId} - Get job status
        app.MapGet("/jobs/{jobId}", GetJobStatus)
            .WithName("GetJobStatus")
            .Produces<JobStatusResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound);

        // GET /health - Liveness probe
        app.MapGet("/health", GetHealth)
            .WithName("HealthCheck")
            .Produces<HealthResponse>(StatusCodes.Status200OK);

        // GET /ready - Readiness probe
        app.MapGet("/ready", GetReady)
            .WithName("ReadinessCheck")
            .Produces<object>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status503ServiceUnavailable);

        // GET /metrics - Prometheus metrics
        app.MapMetrics("/metrics");

        // GET / - Root endpoint
        app.MapGet("/", () => new
        {
            service = "gdal-jp2-converter",
            version = "2.0.0",
            runtime = "dotnet6-kakadu",
            docs = "/swagger",
            health = "/health",
            metrics = "/metrics"
        }).WithName("Root");
    }

    private static async Task<IResult> SubmitConversion(
        [FromBody] ConversionRequest request,
        [FromServices] IGdalConverter converter,
        [FromServices] ConversionJobManager jobManager,
        [FromServices] ILogger<ConversionRequest> logger)
    {
        logger.LogInformation("Received conversion request for {InputPath}", request.InputPath);

        // Check capacity
        if (jobManager.IsAtCapacity)
        {
            return Results.Problem(
                detail: $"At capacity: {jobManager.ActiveJobCount} active jobs. Try again later.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // Validate input file
        var (isValid, errorMessage, fileSize) = await converter.ValidateInputFileAsync(request.InputPath);
        
        if (!isValid)
        {
            return Results.Problem(
                detail: errorMessage,
                statusCode: StatusCodes.Status400BadRequest);
        }

        // Create job
        var job = jobManager.CreateJob(
            request.InputPath,
            request.Quality,
            request.TileSize);

        logger.LogInformation(
            "Accepted conversion request. Job: {JobId}, Size: {SizeGb:F2}GB",
            job.JobId,
            fileSize / (1024.0 * 1024.0 * 1024.0));

        // Start background pipeline
        _ = Task.Run(() => jobManager.RunConversionPipelineAsync(
            job,
            request.DownstreamUrl,
            request.Metadata));

        return Results.Accepted($"/jobs/{job.JobId}", new ConversionResponse
        {
            JobId = job.JobId,
            Status = "accepted",
            Message = "Conversion started. Use GET /jobs/{job_id} to check status.",
            InputPath = request.InputPath,
            InputSizeBytes = fileSize
        });
    }

    private static IResult GetJobStatus(
        string jobId,
        [FromServices] ConversionJobManager jobManager)
    {
        var job = jobManager.GetJob(jobId);
        
        if (job == null)
        {
            return Results.Problem(
                detail: $"Job not found: {jobId}",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Results.Ok(new JobStatusResponse
        {
            JobId = job.JobId,
            Status = job.Status.ToString().ToLowerInvariant(),
            InputPath = job.InputPath,
            InputSizeBytes = job.InputSizeBytes,
            OutputSizeBytes = job.OutputSizeBytes > 0 ? job.OutputSizeBytes : null,
            OutputPath = job.OutputPath,
            StartedAt = job.StartedAt,
            CompletedAt = job.CompletedAt,
            DurationSeconds = job.DurationSeconds.HasValue ? Math.Round(job.DurationSeconds.Value, 2) : null,
            ErrorMessage = job.ErrorMessage
        });
    }

    private static IResult GetHealth(
        [FromServices] IGdalConverter converter,
        [FromServices] ConversionJobManager jobManager,
        [FromServices] IOptions<ConversionSettings> settings)
    {
        var conversionSettings = settings.Value;
        var tempDirAvailable = Directory.Exists(conversionSettings.TempDir);

        return Results.Ok(new HealthResponse
        {
            Status = "healthy",
            ActiveJobs = jobManager.ActiveJobCount,
            MaxConcurrentJobs = jobManager.MaxConcurrentJobs,
            TempDirAvailable = tempDirAvailable,
            GdalVersion = converter.GetGdalVersion(),
            SkipUpload = conversionSettings.SkipUpload,
            KeepOutput = conversionSettings.KeepOutput
        });
    }

    private static IResult GetReady(
        [FromServices] ConversionJobManager jobManager,
        [FromServices] IOptions<ConversionSettings> settings)
    {
        var conversionSettings = settings.Value;

        // Check capacity
        if (jobManager.IsAtCapacity)
        {
            return Results.Problem(
                detail: "At capacity",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // Check temp directory
        if (!Directory.Exists(conversionSettings.TempDir))
        {
            return Results.Problem(
                detail: "Temp directory not available",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok(new { status = "ready" });
    }
}
