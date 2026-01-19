namespace ConvertorGDAL.Api.Models;

/// <summary>
/// Status of a conversion job.
/// </summary>
public enum ConversionStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Represents a single image conversion job.
/// </summary>
public class ConversionJob
{
    public string JobId { get; set; } = Guid.NewGuid().ToString();
    public string InputPath { get; set; } = string.Empty;
    public string? OutputPath { get; set; }
    public ConversionStatus Status { get; set; } = ConversionStatus.Pending;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? ErrorMessage { get; set; }
    public long InputSizeBytes { get; set; }
    public long OutputSizeBytes { get; set; }
    
    // Custom conversion parameters (optional overrides)
    public int? Quality { get; set; }
    public int? BlockSize { get; set; }
    
    /// <summary>
    /// Get duration in seconds.
    /// </summary>
    public double? DurationSeconds => 
        StartedAt.HasValue && CompletedAt.HasValue 
            ? (CompletedAt.Value - StartedAt.Value).TotalSeconds 
            : StartedAt.HasValue 
                ? (DateTime.UtcNow - StartedAt.Value).TotalSeconds 
                : null;
}

/// <summary>
/// Result of a conversion operation.
/// </summary>
public class ConversionResult
{
    public bool Success { get; set; }
    public ConversionJob Job { get; set; } = null!;
    public double DurationSeconds { get; set; }
    public string? OutputPath { get; set; }
}
