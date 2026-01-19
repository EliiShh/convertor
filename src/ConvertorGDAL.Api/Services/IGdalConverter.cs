using ConvertorGDAL.Api.Models;

namespace ConvertorGDAL.Api.Services;

/// <summary>
/// Interface for GDAL-based image conversion.
/// </summary>
public interface IGdalConverter
{
    /// <summary>
    /// Validate input file exists and is a supported raster format.
    /// </summary>
    Task<(bool IsValid, string? ErrorMessage, long FileSize)> ValidateInputFileAsync(string inputPath, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Execute GDAL conversion for a single job.
    /// </summary>
    Task<ConversionResult> ConvertAsync(ConversionJob job, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Get GDAL version string.
    /// </summary>
    string? GetGdalVersion();
    
    /// <summary>
    /// Initialize GDAL with configuration options.
    /// </summary>
    void Initialize();
}
