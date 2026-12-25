namespace Registry.Web.Models.Configuration;

/// <summary>
/// Photogrammetry step by step in the browser of the user (<c>AppSettings:LocalProcessing</c>): the application under
/// <c>/websfm/</c> and the actions of the Hub that open it. <c>GET /sys/features</c> gives it to clients as it is.
/// </summary>
public class LocalProcessingSettings
{
    /// <summary>Whether <c>/websfm/</c> is served and the Hub shows the actions. Default: false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The most photos a computer may open, whatever it could process: it lowers the limit that clients calculate and
    /// never raises it. Empty (default): no limit of the administrator.
    /// </summary>
    public int? MaxPhotos { get; set; }

    /// <summary>The most photos a browser without WebGPU may open. Default: 50.</summary>
    public int MaxPhotosWithoutGpu { get; set; } = 50;
}
