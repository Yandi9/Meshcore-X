namespace MC1.Core.Services;

/// <summary>When to warn about the radio's battery: once at the chosen level, and again at 5 %.</summary>
public static class LowBatteryAlerts
{
    public const int Critical = 5;
    public const int Maximum = 30;
    public const int Step = 5;
    public const int Default = 20;
    /// <summary>A warning can come again after the battery has risen this far above its level.</summary>
    private const int Rearm = 5;

    public static readonly IReadOnlyList<int> Choices = [5, 10, 15, 20, 25, 30];

    public static int Normalize(int threshold)
    {
        var v = Math.Clamp(threshold, Critical, Maximum);
        return Math.Min(Maximum, (v + Step / 2) / Step * Step);
    }

    public static IReadOnlyList<int> Levels(int threshold) => Normalize(threshold) is var t && t == Critical ? [Critical] : [t, Critical];

    /// <summary>
    /// True when a warning is due. <paramref name="notified"/> holds the levels already warned about, and is updated: a level
    /// is cleared once the battery is well above it again. Falling past both levels at once gives one warning.
    /// </summary>
    public static bool IsDue(int percent, int threshold, HashSet<int> notified)
    {
        notified.RemoveWhere(level => percent >= level + Rearm);
        var crossed = Levels(threshold).Where(level => percent <= level && !notified.Contains(level)).ToList();
        notified.UnionWith(crossed);
        return crossed.Count > 0;
    }
}
