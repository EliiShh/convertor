using System.Collections.Concurrent;
using ConvertorGDAL.Api.Configuration;
using ConvertorGDAL.Api.Models;
using Microsoft.Extensions.Options;
using Prometheus;

namespace ConvertorGDAL.Api.Services;

/// <summary>
/// Manages conversion jobs with concurrency control.
/// </summary>
public class ConversionJobManager : IDisposable
{
    private readonly ILogger<ConversionJobManager> _logger;
    private readonly IGdalConverter _converter;
    private readonly IUploadService _uploadService;
    private readonly ConversionSettings _conversionSettings;
    private readonly SemaphoreSlim _semaphore;
    
    private readonly ConcurrentDictionary<string, ConversionJob> _activeJobs = new();
    private readonly ConcurrentDictionary<string, ConversionJob> _completedJobs = new();
    
    // Prometheus metrics
    private static readonly Histogram ConversionDuration = Metrics.CreateHistogram(
        "conversion_duration_seconds",
        "Time spent converting images",
        new HistogramConfiguration
        {
            Buckets = new[] { 30, 60, 120, 300, 600, 900, 1200, 1800, 3600.0 }
        });
    
    private static readonly Histogram ConversionFileSize = Metrics.CreateHistogram(
        "conversion_input_size_bytes",
        "Size of input files in bytes",
        new HistogramConfiguration
        {
            Buckets = new[] { 1e8, 5e8, 1e9, 5e9, 1e10, 2e10, 4e10 }
        });
    
    private static readonly Histogram UploadDuration = Metrics.CreateHistogram(
        "upload_duration_seconds",
        "Time spent uploading files",
        new HistogramConfiguration
        {
            Buckets = new[] { 10, 30, 60, 120, 300, 600, 1200.0 }
        });
    
    private static readonly Gauge ActiveConversions = Metrics.CreateGauge(
        "active_conversions",
        "Number of currently running conversions");
    
    private static readonly Counter ConversionTotal = Metrics.CreateCounter(
        "conversion_total",
        "Total number of conversions",
        "status");
    
    private static readonly Counter UploadTotal = Metrics.CreateCounter(
        "upload_total",
        "Total number of uploads",
        "status");

    public ConversionJobManager(
        ILogger<ConversionJobManager> logger,
        IGdalConverter converter,
        IUploadService uploadService,
        IOptions<ConversionSettings> conversionSettings)
    {
        _logger = logger;
        _converter = converter;
        _uploadService = uploadService;
        _conversionSettings = conversionSettings.Value;
        _semaphore = new SemaphoreSlim(_conversionSettings.MaxConcurrentJobs);
    }

    /// <summary>
    /// Get number of active jobs.
    /// </summary>
    public int ActiveJobCount => _activeJobs.Count;

    /// <summary>
    /// Get maximum concurrent jobs.
    /// </summary>
    public int MaxConcurrentJobs => _conversionSettings.MaxConcurrentJobs;

    /// <summary>
    /// Check if at capacity.
    /// </summary>
    public bool IsAtCapacity => _activeJobs.Count >= _conversionSettings.MaxConcurrentJobs;

    /// <summary>
    /// Create a new conversion job.
    /// </summary>
    public ConversionJob CreateJob(string inputPath, int? quality = null, int? blockSize = null)
    {
        var job = new ConversionJob
        {
            InputPath = inputPath,
            Quality = quality,
            BlockSize = blockSize
        };

        if (File.Exists(inputPath))
        {
            job.InputSizeBytes = new FileInfo(inputPath).Length;
        }

        return job;
    }

    /// <summary>
    /// Get job by ID.
    /// </summary>
    public ConversionJob? GetJob(string jobId)
    {
        if (_activeJobs.TryGetValue(jobId, out var activeJob))
            return activeJob;
        
        if (_completedJobs.TryGetValue(jobId, out var completedJob))
            return completedJob;
        
        return null;
    }

    /// <summary>
    /// Start the conversion pipeline asynchronously.
    /// </summary>
    public async Task RunConversionPipelineAsync(
        ConversionJob job,
        string? downstreamUrl,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        ActiveConversions.Inc();
        _activeJobs[job.JobId] = job;

        try
        {
            _logger.LogInformation("Starting pipeline for job {JobId}: conversion phase", job.JobId);
            
            // Step 1: Convert
            var result = await _converter.ConvertAsync(job, cancellationToken);
            
            ConversionDuration.Observe(result.DurationSeconds);
            ConversionFileSize.Observe(job.InputSizeBytes);

            if (!result.Success)
            {
                ConversionTotal.WithLabels("failed").Inc();
                _logger.LogError("Pipeline failed at conversion for job {JobId}: {Error}", 
                    job.JobId, job.ErrorMessage);
                return;
            }

            ConversionTotal.WithLabels("success").Inc();

            // Step 2: Upload (skippable for testing)
            if (_conversionSettings.SkipUpload)
            {
                _logger.LogInformation("Skipping upload for job {JobId} (SKIP_UPLOAD=true)", job.JobId);
                UploadTotal.WithLabels("skipped").Inc();

                // Optionally keep output file
                if (_conversionSettings.KeepOutput && result.OutputPath != null)
                {
                    Directory.CreateDirectory(_conversionSettings.OutputDir);
                    var finalPath = Path.Combine(_conversionSettings.OutputDir, Path.GetFileName(result.OutputPath));
                    File.Move(result.OutputPath, finalPath, true);
                    job.OutputPath = finalPath;
                    _logger.LogInformation("Output file kept at {Path}", finalPath);
                }
            }
            else if (result.OutputPath != null)
            {
                _logger.LogInformation("Starting pipeline for job {JobId}: upload phase", job.JobId);
                
                var uploadStart = DateTime.UtcNow;
                var uploadResult = await _uploadService.UploadFileAsync(
                    result.OutputPath,
                    downstreamUrl,
                    job.JobId,
                    metadata,
                    cancellationToken);

                var uploadDuration = (DateTime.UtcNow - uploadStart).TotalSeconds;
                UploadDuration.Observe(uploadDuration);

                if (uploadResult.Success)
                {
                    UploadTotal.WithLabels("success").Inc();
                    _logger.LogInformation(
                        "Pipeline completed for job {JobId}. Upload took {Duration:F2}s",
                        job.JobId, uploadDuration);
                }
                else
                {
                    UploadTotal.WithLabels("failed").Inc();
                    job.Status = ConversionStatus.Failed;
                    job.ErrorMessage = $"Upload failed: {uploadResult.ErrorMessage}";
                    _logger.LogError("Pipeline failed at upload for job {JobId}: {Error}",
                        job.JobId, uploadResult.ErrorMessage);
                }
            }
        }
        finally
        {
            // Cleanup unless we're keeping the output
            if (!(_conversionSettings.SkipUpload && _conversionSettings.KeepOutput))
            {
                CleanupJobFiles(job);
            }

            // Move job to completed
            _activeJobs.TryRemove(job.JobId, out _);
            _completedJobs[job.JobId] = job;

            // Limit completed job history
            while (_completedJobs.Count > 1000)
            {
                var oldestKey = _completedJobs.Keys.FirstOrDefault();
                if (oldestKey != null)
                {
                    _completedJobs.TryRemove(oldestKey, out _);
                }
            }

            ActiveConversions.Dec();
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Clean up temporary files for a job.
    /// </summary>
    private void CleanupJobFiles(ConversionJob job)
    {
        if (job.OutputPath != null && File.Exists(job.OutputPath))
        {
            try
            {
                File.Delete(job.OutputPath);
                _logger.LogDebug("Cleaned up output file for job {JobId}: {Path}", 
                    job.JobId, job.OutputPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup output file for job {JobId}: {Path}",
                    job.JobId, job.OutputPath);
            }
        }
    }

    public void Dispose()
    {
        _semaphore.Dispose();
    }
}
