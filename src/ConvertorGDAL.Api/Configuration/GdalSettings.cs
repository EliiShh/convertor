namespace ConvertorGDAL.Api.Configuration;

/// <summary>
/// GDAL-specific performance tuning settings.
/// </summary>
public class GdalSettings
{
    public const string SectionName = "Gdal";
    
    /// <summary>
    /// Cache size in MB (set to ~25% of available RAM).
    /// </summary>
    public int CacheMaxMb { get; set; } = 4096;
    
    /// <summary>
    /// Number of threads for GDAL operations.
    /// </summary>
    public string NumThreads { get; set; } = "ALL_CPUS";
    
    /// <summary>
    /// VSI cache size in bytes (256MB default).
    /// </summary>
    public long VsiCacheSize { get; set; } = 268435456;
    
    /// <summary>
    /// Swath size for large file processing.
    /// </summary>
    public long SwathSize { get; set; } = 268435456;
    
    /// <summary>
    /// Get GDAL configuration options as key-value pairs.
    /// </summary>
    public Dictionary<string, string> GetConfigOptions() => new()
    {
        ["GDAL_CACHEMAX"] = CacheMaxMb.ToString(),
        ["GDAL_NUM_THREADS"] = NumThreads,
        ["VSI_CACHE"] = "TRUE",
        ["VSI_CACHE_SIZE"] = VsiCacheSize.ToString(),
        ["GDAL_PAM_ENABLED"] = "NO",
        ["GDAL_DISABLE_READDIR_ON_OPEN"] = "EMPTY_DIR",
        ["CPL_VSIL_USE_TEMP_FILE_FOR_RANDOM_WRITE"] = "YES",
        ["GDAL_SWATH_SIZE"] = SwathSize.ToString(),
        ["GTIFF_DIRECT_IO"] = "YES"
    };
}

/// <summary>
/// JP2 encoding settings optimized for Kakadu driver.
/// </summary>
public class Jp2Settings
{
    public const string SectionName = "Jp2";
    
    /// <summary>
    /// Quality level (100 for lossless).
    /// </summary>
    public int Quality { get; set; } = 100;
    
    /// <summary>
    /// Use reversible DWT (lossless compression).
    /// </summary>
    public bool Reversible { get; set; } = true;
    
    /// <summary>
    /// Tile width in pixels.
    /// </summary>
    public int BlockXSize { get; set; } = 1024;
    
    /// <summary>
    /// Tile height in pixels.
    /// </summary>
    public int BlockYSize { get; set; } = 1024;
    
    /// <summary>
    /// Number of resolution levels (DWT decomposition levels + 1).
    /// </summary>
    public int ResolutionLevels { get; set; } = 6;
    
    /// <summary>
    /// Progression order (LRCP, RLCP, RPCL, PCRL, CPRL).
    /// </summary>
    public string ProgressionOrder { get; set; } = "LRCP";
    
    /// <summary>
    /// Codeblock width.
    /// </summary>
    public int CodeblockWidth { get; set; } = 64;
    
    /// <summary>
    /// Codeblock height.
    /// </summary>
    public int CodeblockHeight { get; set; } = 64;
    
    /// <summary>
    /// Use lazy coding mode (Cmodes=BYPASS) for faster encoding.
    /// </summary>
    public bool UseLazyCoding { get; set; } = true;
    
    /// <summary>
    /// Get JP2KAK creation options for gdal_translate.
    /// Optimized for maximum speed with lossless quality.
    /// </summary>
    public List<string> GetCreationOptions() 
    {
        var options = new List<string>
        {
            $"QUALITY={Quality}",
            $"BLOCKXSIZE={BlockXSize}",
            $"BLOCKYSIZE={BlockYSize}",
            "FLUSH=YES", // Flush tiles immediately for lower memory usage
            $"Clevels={ResolutionLevels - 1}", // DWT levels
            $"Corder={ProgressionOrder}",
            $"Cblk={{{CodeblockWidth},{CodeblockHeight}}}",
            "Clayers=1", // Single quality layer for fastest encoding
        };
        
        if (Reversible)
        {
            options.Add("Creversible=yes");
        }
        
        if (UseLazyCoding)
        {
            // BYPASS mode skips arithmetic coding for faster encoding
            options.Add("Cmodes=BYPASS");
        }
        
        return options;
    }
}

/// <summary>
/// Conversion job settings.
/// </summary>
public class ConversionSettings
{
    public const string SectionName = "Conversion";
    
    /// <summary>
    /// Temporary directory for output files.
    /// </summary>
    public string TempDir { get; set; } = "/tmp/conversions";
    
    /// <summary>
    /// Output directory for keeping files.
    /// </summary>
    public string OutputDir { get; set; } = "/tmp/output";
    
    /// <summary>
    /// Maximum concurrent conversion jobs per pod.
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 2;
    
    /// <summary>
    /// Timeout for conversion in seconds.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 7200;
    
    /// <summary>
    /// Skip upload step (for testing).
    /// </summary>
    public bool SkipUpload { get; set; } = false;
    
    /// <summary>
    /// Keep output file after conversion.
    /// </summary>
    public bool KeepOutput { get; set; } = false;
}

/// <summary>
/// HTTP upload settings for downstream service.
/// </summary>
public class UploadSettings
{
    public const string SectionName = "Upload";
    
    /// <summary>
    /// Downstream service URL.
    /// </summary>
    public string DownstreamUrl { get; set; } = "http://downstream-service/upload";
    
    /// <summary>
    /// Chunk size for streaming upload (8MB default).
    /// </summary>
    public int ChunkSizeBytes { get; set; } = 8388608;
    
    /// <summary>
    /// Upload timeout in seconds.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 3600;
    
    /// <summary>
    /// Number of retry attempts.
    /// </summary>
    public int RetryCount { get; set; } = 3;
    
    /// <summary>
    /// Delay between retries in seconds.
    /// </summary>
    public double RetryDelaySeconds { get; set; } = 5.0;
}
