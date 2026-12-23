namespace RigProof.Core;

/// <summary>Publisher details shown in the app and the report. Change them here only.</summary>
public static class Branding
{
    public const string Publisher = "SouthOpsForge";
    public const string PublisherUrl = "https://southopsforge.com";
    public const string SourceUrl = "https://github.com/MOPSaaS/RigProof";

    // XAML needs Uri instances: x:Static does not convert strings.
    public static Uri PublisherUri { get; } = new(PublisherUrl);
    public static Uri SourceUri { get; } = new(SourceUrl);
}
