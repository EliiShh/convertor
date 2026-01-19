using System.ComponentModel.DataAnnotations;

namespace ConvertorGDAL.Api.Models;

/// <summary>
/// Request to convert an image to JP2.
/// </summary>
public class ConversionRequest
{
    /// <summary>
    /// Filesystem path to input raster image.
    /// </summary>
    [Required]
    public string InputPath { get; set; } = string.Empty;
    
    /// <summary>
    /// Override downstream URL for this request.
    /// </summary>
    public string? DownstreamUrl { get; set; }
    
    /// <summary>
    /// JP2 compression quality (1-100, 100 = lossless).
    /// </summary>
    [Range(1, 100)]
    public int? Quality { get; set; }
    
    /// <summary>
    /// Tile size for JP2 encoding.
    /// </summary>
    [Range(256, 4096)]
    public int? TileSize { get; set; }
    
    /// <summary>
    /// Additional metadata to include in upload.
    /// </summary>
    public Dictionary<string, object>? Metadata { get; set; }
}

/// <summary>
/// Response from conversion endpoint.
/// </summary>
public class ConversionResponse
{
    public string JobId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string InputPath { get; set; } = string.Empty;
    public long? InputSizeBytes { get; set; }
}

/// <summary>
/// Status of a conversion job.
/// </summary>
public class JobStatusResponse
{
    public string JobId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string InputPath { get; set; } = string.Empty;
    public long InputSizeBytes { get; set; }
    public long? OutputSizeBytes { get; set; }
    public string? OutputPath { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public double? DurationSeconds { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Health check response.
/// </summary>
public class HealthResponse
{
    public string Status { get; set; } = "healthy";
    public int ActiveJobs { get; set; }
    public int MaxConcurrentJobs { get; set; }
    public bool TempDirAvailable { get; set; }
    public string? GdalVersion { get; set; }
    public bool SkipUpload { get; set; }
    public bool KeepOutput { get; set; }
}
