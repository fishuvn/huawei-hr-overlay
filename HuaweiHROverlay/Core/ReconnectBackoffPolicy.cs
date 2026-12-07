namespace HuaweiHROverlay.Core;

/// <summary>
/// Exponential backoff policy with bounded jitter for BLE auto-reconnection.
/// </summary>
public sealed class ReconnectBackoffPolicy
{
    public TimeSpan InitialDelay { get; }
    public TimeSpan MaxDelay { get; }
    public double Multiplier { get; }
    public double JitterRatio { get; }

    public static ReconnectBackoffPolicy Default { get; } = new(
        initialDelay: TimeSpan.FromSeconds(3.5),
        maxDelay: TimeSpan.FromSeconds(30),
        multiplier: 2.0,
        jitterRatio: 0.20);

    public ReconnectBackoffPolicy(
        TimeSpan initialDelay,
        TimeSpan maxDelay,
        double multiplier = 2.0,
        double jitterRatio = 0.20)
    {
        if (initialDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialDelay), "Initial delay cannot be negative.");
        if (maxDelay < initialDelay)
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be greater than or equal to initial delay.");
        if (multiplier < 1.0 || double.IsNaN(multiplier) || double.IsInfinity(multiplier))
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Multiplier must be a finite number >= 1.0.");
        if (jitterRatio < 0.0 || jitterRatio > 0.5 || double.IsNaN(jitterRatio))
            throw new ArgumentOutOfRangeException(nameof(jitterRatio), "Jitter ratio must be between 0.0 and 0.5.");

        InitialDelay = initialDelay;
        MaxDelay = maxDelay;
        Multiplier = multiplier;
        JitterRatio = jitterRatio;
    }

    /// <summary>
    /// Computes the retry delay for a zero-based attempt index (0 = first retry after disconnect).
    /// </summary>
    /// <param name="attemptIndex">Zero-based retry attempt number.</param>
    /// <param name="randomUnit">Optional deterministic value in [0, 1] for unit testing.</param>
    public TimeSpan GetDelay(int attemptIndex, double? randomUnit = null)
    {
        int clampedAttempt = Math.Max(0, attemptIndex);
        double baseMs = InitialDelay.TotalMilliseconds;
        double maxMs = MaxDelay.TotalMilliseconds;

        if (baseMs <= 0 || maxMs <= 0)
            return TimeSpan.Zero;

        double scaledMs = baseMs * Math.Pow(Multiplier, Math.Min(clampedAttempt, 30));
        if (double.IsInfinity(scaledMs) || double.IsNaN(scaledMs) || scaledMs > maxMs)
            scaledMs = maxMs;

        double jitteredMs = scaledMs;
        if (JitterRatio > 0)
        {
            double u = randomUnit ?? Random.Shared.NextDouble();
            u = Math.Clamp(u, 0.0, 1.0);
            double factor = 1.0 + ((u * 2.0) - 1.0) * JitterRatio;
            jitteredMs = scaledMs * factor;
        }

        double boundedMs = Math.Clamp(jitteredMs, 0.0, maxMs);
        return TimeSpan.FromMilliseconds(boundedMs);
    }
}
