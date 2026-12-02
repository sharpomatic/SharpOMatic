namespace SharpOMatic.Engine.DTO;

/// <summary>
/// Settings the engine resolves for one model call and hands to the provider client it builds, so a host
/// that supplies its own client through an <see cref="IEngineNotification"/> override can honor them too.
/// </summary>
public sealed record ModelClientSettings(TimeSpan Timeout)
{
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>Name of the stored setting, editable on the Settings page, that holds the engine-wide timeout.</summary>
    public const string TimeoutSettingName = "ModelCallTimeoutSeconds";

    public static ModelClientSettings Default { get; } = new(TimeSpan.FromSeconds(DefaultTimeoutSeconds));

    /// <summary>The timeout for one provider try, in whole milliseconds, for SDKs that take an int.</summary>
    public int TimeoutMilliseconds => (int)Math.Min(Timeout.TotalMilliseconds, int.MaxValue);
}
