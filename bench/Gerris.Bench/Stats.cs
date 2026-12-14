namespace Gerris.Bench;

public static class Stats
{
    public static double Median(IReadOnlyList<double> values) => Percentile(values, 0.50);

    public static double P95(IReadOnlyList<double> values) => Percentile(values, 0.95);

    /// <summary>Nearest-rank percentile.</summary>
    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }
}
